using System.Collections.Generic;
using System.Text;
using UnityEngine;
using VContainer;
using PFE.Data.Definitions;
using PFE.Core.Input;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Audio;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Physics;
using PFE.Systems.RPG;
using PFE.Systems.Telekinesis;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Player telekinesis controller — AS3's <c>UnitPlayer.actTele</c>, hold tick, and <c>throwTele</c>.
    ///
    /// <para>Features:
    /// <list type="bullet">
    /// <item>Q press edge: grabs a liftable prop under the cursor, or drops the held prop. A prop in
    /// flight is grabbable — AS3's <c>actTele</c> does not test <c>stay</c>.</item>
    /// <item>Holding: updates the held prop's target to the cursor. The hold's mana cost is <b>not</b>
    /// charged here — <see cref="PlayerManaTicker"/> charges both pools once per tick from AS3's single
    /// mana block (<c>UnitPlayer.as:1302-1361</c>). Charging it here as well would double-charge.</item>
    /// <item>E / Action key: telekinetic throw imparting velocity, spending the magic-mana <b>budget</b>
    /// and wounding the <c>manaHp</c> organ (<c>UnitPlayer.as:1852-1866</c>).</item>
    /// <item>Automatic drop: triggers if target is out of range (<c>teleDist * 1.2</c>), the <b>budget</b>
    /// is exhausted, or the prop becomes unliftable (<c>UnitPlayer.as:1274</c>).</item>
    /// </list>
    /// </para>
    ///
    /// <para><b>Q is shared with the teleport, and a successful grab steals the key.</b> AS3 runs
    /// <c>actTele()</c> once on the press edge while holding Q charges the teleport; a grab clears
    /// <c>ctr.keyTele = false</c> (<c>UnitPlayer.as:1832</c>) so the rest of that press does not
    /// charge until the key is released. A Q-DROP (<c>:1749-1753</c>) does not clear the key and the
    /// charge proceeds. See <see cref="OnTeleportKeyPressed(bool, out bool)"/>.</para>
    ///
    /// <para><b>The room comes from the <c>LandMap</c>, not from <see cref="SetRoom"/>.</b>
    /// <c>SetRoom</c> is a fixture seam; gameplay gets its room via <see cref="SetLandMap"/>, wired in
    /// <c>MapBridge.SpawnPlayer</c>. See <see cref="SetLandMap"/> for why this component cannot rely
    /// on <c>[Inject]</c>.</para>
    /// </summary>
    public class PlayerTelekinesisController : MonoBehaviour
    {
        private CharacterStats _stats;
        private LandMap _landMap;
        private ITileQueryService _tileQueryService;
        private RoomInstance _currentRoom;
        private Camera _mainCamera;

        // The debug "infinite mana" switch lives on PlayerLocomotionAbilities as a plain bool
        // (`infiniteMana`, exposed as InfiniteMana). It is a flag, not an enforcement point, so every
        // spender has to ask for it. PlayerLocomotionController does; this component did not, so the
        // hold kept draining under a switch whose stated purpose is "test without mana drain", and
        // enough cumulative holding pushed the pool below MinManaToGrab and every later grab was
        // refused — permanently, with no way back short of a restart. That presents as "the grab
        // stopped working".
        //
        // An earlier revision of this comment justified the omission by claiming telekinesis read a
        // DIFFERENT pool from the one the switch guarded. That reason was wrong -- but the pool it
        // NAMED was wrong too, and both errors pointed the same way, which is why the fix survived
        // review. Telekinesis reads the magic-mana BUDGET (CharacterStats.MagicMana), which is AS3's
        // Unit.mana -- the same pool levitation drains and the same one the switch guards.
        //
        // (An intermediate revision made CharacterStats.manaHp a live property over UnitStats.Mana.Value
        // and read THAT. The property was removed in the 2026-10-02 pool split: manaHp is the wound
        // ORGAN, a plain field now, not the budget. If you are reading this looking for the line number
        // quoted above, it no longer exists -- check CharacterStats.MagicMana instead.)
        //
        // The reason this component must ask for the switch is that the switch is a flag, not that the
        // pool differs.
        private PlayerLocomotionAbilities _abilities;

        // The line-of-sight query is normally DERIVED from CurrentRoom instead of held, because a
        // query handed over once wraps one specific room and would go stale at the first door — see
        // SetLandMap. _tileQueryService stays as an explicit override for tests.
        private ITileQueryService _derivedTileQuery;
        private RoomInstance _derivedTileQueryRoom;

        private ObjectInstance _heldObject;

        /// <summary>
        /// The <b>floor loot</b> being carried, or <c>null</c>. The second half of what AS3 calls
        /// <c>teleObj</c>.
        ///
        /// <para><b>Why this is a second field and not a widened one.</b> AS3 has a single
        /// <c>Unit extends Obj</c> hierarchy and a single <c>loc.firstObj</c> list, so a crate and a
        /// cogwheel are the same kind of thing to <c>actTele</c>. The port does not: a prop is an
        /// <see cref="ObjectInstance"/> integrated by <c>RoomObjectPhysicsLayer</c>, and a dropped item is
        /// a <see cref="WorldItemPickup"/> that integrates itself. Two integrators means two held
        /// references, but the <i>decisions</i> — the gate, the drop rule, the throw — are shared, so this
        /// is a second pointer rather than a second implementation.</para>
        ///
        /// <para>Compared with <see cref="ReferenceEquals"/> when the question is "is a hold in
        /// progress": a pickup that was taken is destroyed, and Unity's <c>==</c> reports a destroyed
        /// object as null, which would silently look like "not holding" and leave a stale reference.</para>
        /// </summary>
        private WorldItemPickup _heldLoot;

        /// <summary>
        /// The <b>unit</b> being carried — AS3's <c>teleObj</c> when it is a <c>Unit</c>
        /// (<c>UnitPlayer.as:1263-1269, 1821-1824, 1873-1876</c>). Held through
        /// <see cref="UnitController.SetTelekineticHoldState"/> and moved with
        /// <see cref="UnitController.AddVelocityPixelsPerFrame"/>.
        /// </summary>
        private UnitController _heldUnit;

        /// <summary>
        /// The in-flight <see cref="ThrownObject"/> being carried — AS3 <c>teleObj</c> when it is a
        /// <c>PhisBullet</c>. It integrates its own hold step in <see cref="ThrownObject.SimTick"/>.
        /// </summary>
        private ThrownObject _heldThrown;

        private ThrownObject _lastHeldThrown;
        private bool _lastHoldWasThrown;

        private ISoundService _soundService;
        private RoomParticleEmitter _particleEmitter;

        /// <summary>Diagnostic/test seam: the last D_SPARK electro damage the player was asked to take.</summary>
        public float LastElectroDamage { get; private set; }

        /// <summary>Diagnostic/test seam: how many electro shocks this controller triggered.</summary>
        public int ElectroDamageEventCount { get; private set; }

        /// <summary>AS3 <c>levit_r</c> for the held unit (<c>Unit.as:3102-3138</c>).</summary>
        private int _heldUnitLevitR;

        /// <summary>
        /// The physics layer that accepted the held prop's grab. Drop/release always go through THIS
        /// layer, never <c>CurrentRoom</c>, so a room change cannot cross-register an old prop into a
        /// new room's layer (<c>L-01</c>).
        /// </summary>
        private RoomObjectPhysicsLayer _heldObjectLayer;

        private bool _lastHoldWasUnit;
        private PlayerAutoPickup _autoPickup;
        private bool _autoPickupResolved;

        private Vector2 _cursorRoomLocalPixels;
        private bool _cursorSetExternally;
        private Vector2? _explicitPlayerPositionPixels;

        // Counts UpdateHold calls so the hold trace can report about once a second instead of once a
        // frame. Only ever touched while the trace is on.
        private int _holdTraceTick;

        // The previous `tele probe` heartbeat sample. A single tick count proves nothing -- a room that
        // is stepping and a room that stepped once at load look the same. Two samples a second apart
        // give a delta, and a delta of zero is the whole answer. -1 means "no sample yet".
        private int _lastProbeTickCount = -1;
        private float _lastProbeTime;

        // The outcome of the most recent Q press, and a running count of them.
        //
        // <para><b>Why this lives on the component and not only in the log.</b> The trace is a stream
        // the reader has to copy correctly, and a console window is exactly where "did the press grab
        // it" gets lost: the unconditional `Q PRESSED` line sits above the interesting one, so a paste
        // that starts at `TryGrab: room=` has already dropped the context, and an abridged paste is
        // indistinguishable from a missing line. Keeping the verdict in state means `tele probe`
        // reports it in one self-contained block, with no dependence on what got copied.</para>
        private int _qPressCount;
        private string _lastKeyPress = "(no Q press since load)";

        // AS3's `UnitPlayer.teleReady` (UnitPlayer.as:145, :2143-2172) -- the press-edge latch. False
        // means "the next press is a fresh edge"; true means "this press has already been acted on and
        // the key is still held". Cleared on release, set when the action fires. See
        // OnTeleportKeyPressed for why the port needs it and what its absence cost.
        private bool _teleReady;

        // The outcome of the most recent grab attempt, recorded even when the trace is off.
        private string _lastGrabOutcome = "(no grab attempted since load)";

        // ── Hold post-mortem, kept so `tele probe` is useful AFTER the prop has been dropped ───────
        //
        // The natural thing to do is grab, watch the box not move, press Q again (which DROPS it) and
        // only then type `tele probe`. At that point `_heldObject` is null and [7] says "<none>", so the
        // one run that had the evidence in hand reports nothing about it. These counters survive the
        // drop and answer the two questions that matter:
        //
        //   * did UpdateHold run AT ALL while the prop was held? A hold whose `_holdUpdateTicks` is 0
        //     means this component's Update never drove it, so the target stayed frozen at whatever
        //     TrySetTelekineticHold wrote -- the grab-time cursor. If that cursor happened to be inside
        //     the 15 px deadzone, the prop can never move and no amount of aiming will change it.
        //   * if it did run, what did the hold COST? `allDManaMult` defaults to 1.0, so a hold that
        //     lasted more than a fraction of a second and shows `_holdManaDrained = 0` is itself proof
        //     the cost was never computed. NOTE (2026-10-02): this number is now an OBSERVATION, not a
        //     charge -- PlayerManaTicker.TickMana applies the real cost to both pools once per tick, and
        //     charging it here as well double-charged. The counter still means "what holding costs", so
        //     the reasoning above survives; what changed is who spends it.
        //
        // The first and last target together also show whether the target was tracking the cursor or
        // standing still, which distinguishes "Update is not running" from "Update is running and the
        // cursor is simply inside the deadzone" -- the same visible symptom, opposite fixes.
        private ObjectInstance _lastHeldObject;
        private string _lastHeldObjectId = "(nothing has been held yet)";
        private int _holdEntryTicks;
        private int _holdUpdateTicks;
        private int _holdTargetWrites;
        private Vector2 _holdFirstTarget;
        private Vector2 _holdLastTarget;
        private float _holdManaDrained;

        // Which half of the scan produced the last hold, and the pickup it produced.
        //
        // This matters because the two halves are integrated by DIFFERENT code: a prop by
        // `RoomObjectPhysicsLayer` (driven by the room's tick), loot by `WorldItemPickup.LevitateTick`
        // (driven by the pickup's own Update, a fixed 30 Hz accumulator). "The hold ran and nothing
        // moved" therefore has two different suspects, and a probe that does not say which integrator
        // was in play sends the next session to the wrong file. `_lastHeldLoot` is kept after the drop
        // for the same reason `_lastHeldObject` is -- see the block above.
        private WorldItemPickup _lastHeldLoot;
        private bool _lastHoldWasLoot;

        // Counts this component's own Update calls. "UpdateHold never ran" and "Update never ran" are
        // different bugs with different fixes, and nothing distinguished them before this.
        private int _updateCallCount;

        /// <summary>The prop being carried, or <c>null</c> when the hold is on loot (or nothing).</summary>
        public ObjectInstance HeldObject => _heldObject;

        /// <summary>The floor loot being carried, or <c>null</c>.</summary>
        public WorldItemPickup HeldLoot => _heldLoot;

        /// <summary>The unit being carried, or <c>null</c>.</summary>
        public UnitController HeldUnit => _heldUnit;

        /// <summary>The thrown object (grenade/bottle) being carried, or <c>null</c>.</summary>
        public ThrownObject HeldThrown => _heldThrown;

        /// <summary>
        /// Whether a hold is in progress — AS3's <c>if(this.teleObj)</c>. True for a prop, loot,
        /// a unit or an in-flight thrown object, because the oracle has one <c>teleObj</c> and every
        /// caller of this asks the same question. A caller that needs a specific kind reads the typed
        /// property.
        /// </summary>
        public bool IsHoldingObject =>
            _heldObject != null || LootHeld || _heldUnit != null || _heldThrown != null;

        /// <summary>
        /// AS3 <c>loc.gg.teleObj is Mine</c> (<c>UnitRaider.as:890</c>) — whether the player is
        /// <b>levitating a mine</b>, and where it is in world pixels.
        /// </summary>
        /// <remarks>
        /// <para><b>What the oracle means.</b> <c>findLevit()</c> (<c>Unit.as:4764-4782</c>) tests the
        /// player's single <c>teleObj</c>; the caller then asks <c>if(teleObj is Mine)</c> because a
        /// levitated crate is only worth a <c>tele</c> bark, while a levitated mine is a threat the
        /// raider either runs from or shoots (<c>UnitRaider.as:888-920</c>). A mine is a world object
        /// in AS3 (<c>Obj</c>), so levitation can pick one up.</para>
        ///
        /// <para><b>What this port can answer.</b> A <c>MineObject</c> body is a placed mine and is not
        /// in the telekinesis candidate scan, so the held objects that <i>can</i> be a mine here are the
        /// two carryable kinds: a floor loot pickup whose item id is a mine row, and a prop whose
        /// definition id is one. Both are real paths — mines are dropped as loot and rooms place mine
        /// props — so the query is live rather than a stub, and it widens automatically if mine bodies
        /// ever become liftable.</para>
        /// </remarks>
        public bool TryGetHeldMinePixels(out Vector2 mineCenterPx)
        {
            if (!TryGetHeldObjectPixels(out mineCenterPx, out bool isMine) || !isMine)
            {
                mineCenterPx = Vector2.zero;
                return false;
            }

            return true;
        }

        /// <summary>
        /// The player's <c>teleObj</c> as a point in world pixels — what AS3's <c>findLevit()</c>
        /// measures the raider's range and line of sight to (<c>Unit.as:4768-4776</c>).
        /// </summary>
        /// <param name="centrePx">The held object's centre, in world pixels.</param>
        /// <param name="isMine">
        /// <c>teleObj is Mine</c> — the branch that turns a bark into an alarm
        /// (<c>UnitRaider.as:890-914</c>).
        /// </param>
        /// <returns><c>false</c> when nothing is being levitated.</returns>
        public bool TryGetHeldObjectPixels(out Vector2 centrePx, out bool isMine)
        {
            centrePx = Vector2.zero;
            isMine = false;

            // A held unit — AS3's `teleObj is Unit`, which `findLevit` accepts and the mine test then
            // refuses. `GetUnitAimPixels` is not reachable from here, so the feet are used: the oracle's
            // `_loc2_` is the held object's centre, and a unit's feet differ from it by half a body.
            if (_heldUnit != null)
            {
                centrePx = (Vector2)_heldUnit.transform.position * TileQueryConstants.UnitToPixel;
                return true;
            }

            if (_heldThrown != null)
            {
                centrePx = _heldThrown.PositionWorldPixels;
                return true;
            }

            if (_heldLoot != null)
            {
                centrePx = (Vector2)_heldLoot.transform.position * TileQueryConstants.UnitToPixel;
                isMine = RoomMineFactory.IsMineId(_heldLoot.ItemId);
                return true;
            }

            if (_heldObject != null)
            {
                // `ObjectInstance.position` is room-local pixels; the oracle's `teleObj.X/Y` are world
                // pixels. The origin comes from the same tile query every other world-space read in
                // this class uses.
                ITileQueryService tileQuery = ResolveTileQuery();
                Vector2 originPx = tileQuery != null ? tileQuery.OriginPixel : Vector2.zero;
                centrePx = _heldObject.GetApproximateBounds().center + originPx;
                isMine = RoomMineFactory.IsMineId(_heldObject.objectId);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Feedback seam wired by <see cref="PlayerController"/> from its injected services so a
        /// throw can play AS3's <c>dash</c> sample and <c>throw</c> particle
        /// (<c>UnitPlayer.as:1880-1884</c>). Null is legitimate (bare fixture).
        /// </summary>
        public void SetFeedbackServices(ISoundService soundService, RoomParticleEmitter particleEmitter)
        {
            _soundService = soundService;
            _particleEmitter = particleEmitter;
        }

        /// <summary>
        /// "A loot hold is registered", including the frame in which the pickup was destroyed. See
        /// <see cref="_heldLoot"/> for why this is not <c>_heldLoot != null</c>.
        /// </summary>
        private bool LootHeld => !ReferenceEquals(_heldLoot, null);

        /// <summary>
        /// True when the debug "infinite mana" switch is on, meaning telekinesis must neither spend nor
        /// refuse on mana. See <c>_abilities</c> for why this component has to ask at all: the switch is
        /// a flag on <c>PlayerLocomotionAbilities</c> that each spender must honour, not something that
        /// suppresses the drain by itself. It does <i>not</i> guard a different pool — telekinesis and
        /// levitation both read the magic-mana budget, <c>CharacterStats.MagicMana</c>.
        /// </summary>
        private bool InfiniteMana
        {
            get
            {
                if (_abilities == null)
                {
                    _abilities = GetComponent<PlayerLocomotionAbilities>()
                                 ?? GetComponentInParent<PlayerLocomotionAbilities>();
                }

                return _abilities != null && _abilities.InfiniteMana;
            }
        }

        /// <summary>
        /// True when the debug "grab anything" switch is on, meaning the authored mass limit and range
        /// are ignored so any dynamic prop is reachable.
        ///
        /// <para><b>Only half of the switch is applied here.</b> The capability half lives in
        /// <c>ObjectInstance.SupportsTelekinesis</c>, because four gates there read that one predicate
        /// and they must widen together. The massa and teleDist terms live in the player, so they widen
        /// here. Both halves read the same flag, so they cannot disagree.</para>
        /// </summary>
        private bool GrabAnything => PFE.Core.DebugOverlays.Settings?.TelekinesisGrabAnything == true;

        /// <summary>
        /// The range used when <see cref="GrabAnything"/> is on.
        ///
        /// <para>A large <b>finite</b> number rather than <c>float.MaxValue</c>, deliberately:
        /// <c>MustDrop</c> multiplies the range by 1.2, and <c>float.MaxValue * 1.2f</c> overflows to
        /// <c>+Infinity</c>. That happens to compare the way we want, but an overflow that silently means
        /// "no limit" is exactly the sort of thing that reads as a bug three sessions later. 1e18 squared
        /// pixels is ~1e9 px of reach — far past any room in the game.</para>
        /// </summary>
        private const float GrabAnythingDistanceSquared = 1e18f;

        public CharacterStats Stats
        {
            get
            {
                if (_stats == null)
                {
                    _stats = GetComponent<CharacterStats>() ?? GetComponentInParent<CharacterStats>();
                    if (_stats == null)
                    {
                        _stats = gameObject.AddComponent<CharacterStats>();
                    }
                }
                return _stats;
            }
            set => _stats = value;
        }

        /// <summary>
        /// The room the player is standing in right now.
        ///
        /// <para><b>Read it from <see cref="LandMap"/> in game; <c>_currentRoom</c> is a test seam.</b>
        /// An explicitly-set room wins over the land map's, so anything that calls
        /// <see cref="SetRoom"/> once and stops has frozen the controller on that room for the rest
        /// of the session. That is the intended behaviour for a fixture that builds one room and
        /// never transitions, and precisely why no gameplay code calls it: an intra-land room change
        /// goes through <c>RoomTransitionManager</c> &rarr; <c>landMap.SetCurrentRoom</c> and never
        /// re-enters <c>MapBridge.SpawnPlayer</c>, so a room captured there would be the room the
        /// player left. <see cref="SetLandMap"/> is what keeps this live.</para>
        /// </summary>
        public RoomInstance CurrentRoom
        {
            get => _currentRoom ?? _landMap?.currentRoom;
            set => _currentRoom = value;
        }

        [Inject]
        public void Construct(LandMap landMap = null, ITileQueryService tileQueryService = null)
        {
            _landMap = landMap;
            _tileQueryService = tileQueryService;
        }

        /// <summary>
        /// Hands over the <see cref="LandMap"/> so <see cref="CurrentRoom"/> tracks room transitions.
        ///
        /// <para><b>Why the land map and not the room.</b> <c>MapBridge.SpawnPlayer</c> runs once per
        /// land load, but a door within the same land never re-enters it — it goes through
        /// <c>RoomTransitionManager</c>, which calls <c>landMap.SetCurrentRoom</c> and nothing else.
        /// So a room handed over at spawn time would be correct until the first door and wrong
        /// afterwards. Following the land map costs one property read and cannot go stale.</para>
        ///
        /// <para><b>Why this is called from <c>MapBridge</c> and not done by <c>[Inject]</c>.</b>
        /// <see cref="Construct"/> does carry the same parameter, but this component is created by
        /// <c>PlayerController.Awake</c> via <c>AddComponent</c>, and VContainer's
        /// <c>ExistingComponentProvider</c> injects only the component it was handed — the sibling
        /// <c>PlayerController</c>. A component that is not itself registered is therefore never
        /// injected, and its <c>[Inject]</c> method never runs. Registering it instead would need it
        /// on the player prefab, which is asset work; <c>MapBridge</c> already wires this same
        /// GameObject's <c>TilePhysicsController</c> and <c>PlayerActionInteractor</c>, so it is the
        /// established place for exactly this.</para>
        /// </summary>
        public void SetLandMap(LandMap landMap)
        {
            _landMap = landMap;
        }

        /// <summary>
        /// The tile query for the room the player is actually in.
        ///
        /// <para>An explicitly-set service (tests) always wins. Otherwise it is built from
        /// <see cref="CurrentRoom"/> and rebuilt when that room changes, which is what keeps
        /// <see cref="TryGrab"/>'s line-of-sight test pointing at the room the player is in. AS3
        /// gets this for free: its <c>loc.isLine</c> reads the current <c>loc</c>, which is swapped
        /// on every room change.</para>
        /// </summary>
        private ITileQueryService ResolveTileQuery()
        {
            if (_tileQueryService != null)
            {
                return _tileQueryService;
            }

            RoomInstance room = CurrentRoom;
            if (room == null)
            {
                return null;
            }

            if (_derivedTileQuery == null || !ReferenceEquals(_derivedTileQueryRoom, room))
            {
                _derivedTileQueryRoom = room;
                _derivedTileQuery = new UnifiedTileQueryService(room);
            }

            return _derivedTileQuery;
        }

        /// <summary>
        /// Hands over the mouse cursor as a <b>world</b> pixel position (that is what the camera projects
        /// into), and stores it in <b>room-local</b> pixels.
        ///
        /// <para><b>The conversion is here on purpose.</b> Everything this component compares a position
        /// against lives in room-local pixels: <c>ObjectInstance.position</c>, the candidate filter, and
        /// the <c>telekineticTarget</c> the hold step chases. The evidence is in the map layer --
        /// <c>RoomInstance.CheckCollision</c> is documented as taking <i>room-local</i> coordinates and
        /// adds the room origin itself, and <c>ClampToRoomBounds</c> clamps to
        /// <c>[0, room.width * TILE_SIZE]</c>. Meanwhile the player and the cursor are world pixels
        /// (<c>MapBridge</c> spawns at <c>room.landPosition + tile</c>). Mixing the two silently offsets
        /// every distance by the room origin -- a full 1920 px for a room at <c>landPosition.x = 1</c> --
        /// so every prop reads as "too far" no matter where the player aims. Doing it at this single
        /// boundary keeps the rest of the file free of the distinction.</para>
        /// </summary>
        public void SetCursorWorldPixels(Vector2 cursorPixels)
        {
            _cursorRoomLocalPixels = WorldToRoomLocal(cursorPixels);
            _cursorSetExternally = true;
        }

        /// <summary>
        /// The room's origin in world pixels. Uses the room's actual origin (<see cref="WorldCoordinates.RoomOriginPixel"/>)
        /// rather than the fixed cell modulo <see cref="WorldCoordinates.WorldToLocal"/> uses, so
        /// non-standard room dimensions and border offsets resolve correctly (<c>M-09</c>).
        /// </summary>
        private Vector2 CurrentRoomOriginPixels()
        {
            RoomInstance room = CurrentRoom;
            if (room != null)
            {
                return WorldCoordinates.RoomOriginPixel(room);
            }

            return _tileQueryService != null ? _tileQueryService.OriginPixel : Vector2.zero;
        }

        private Vector2 WorldToRoomLocal(Vector2 worldPixels)
        {
            return worldPixels - CurrentRoomOriginPixels();
        }

        private Vector2 RoomLocalToWorld(Vector2 roomLocalPixels)
        {
            return roomLocalPixels + CurrentRoomOriginPixels();
        }

        private void RefreshTakeWindowWhileHolding()
        {
            if (!_autoPickupResolved)
            {
                _autoPickupResolved = true;
                _autoPickup = GetComponent<PlayerAutoPickup>() ?? GetComponentInParent<PlayerAutoPickup>();
            }

            _autoPickup?.RefreshTakeWindowWhileHolding();
        }

        public void SetPlayerPositionPixels(Vector2 playerPixels)
        {
            _explicitPlayerPositionPixels = playerPixels;
        }

        public void SetRoom(RoomInstance room)
        {
            _currentRoom = room;
        }

        public void SetTileQueryService(ITileQueryService service)
        {
            _tileQueryService = service;
        }

        private void Awake()
        {
            _mainCamera = Camera.main;
            _stats = GetComponent<CharacterStats>() ?? GetComponentInParent<CharacterStats>();

            // Start a fresh flight log at the project root. See TelekinesisRecorder for why this is a
            // file and not a console line.
            TelekinesisRecorder.Begin(
                "=== telekinesis flight log ===\n" +
                $"session   {System.DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                $"unity     {Application.unityVersion}   platform {Application.platform}");
        }

        private void OnDisable()
        {
            Drop("component disabled");
        }

        private void OnDestroy()
        {
            Drop("component destroyed");
        }

        /// <summary>
        /// Handles the teleport key (Q) state transition.
        ///
        /// <para><b>The caller must NOT use the return value to suppress the teleport charge.</b> In
        /// AS3 the grab and the charge run side by side: <c>actTele()</c> fires once on the press edge
        /// while <c>t_port</c> increments every frame the key is held, and releasing fires
        /// <c>actPort()</c> if the charge reached <c>portTime</c> (<c>UnitPlayer.as:2141-2176</c>).
        /// <c>PlayerController</c> used to cancel the charge whenever this returned true, which meant
        /// that the moment grabbing started working, Q could no longer teleport at all.</para>
        /// </summary>
        /// <param name="isStarted">True on press edge, false on release.</param>
        /// <returns>True if telekinesis acted on this edge (grabbed or dropped). Informational only.</returns>
        public bool OnTeleportKeyPressed(bool isStarted)
        {
            return OnTeleportKeyPressed(isStarted, out _);
        }

        /// <summary>
        /// Handles the teleport key (Q) state transition and reports whether this press was a
        /// successful GRAB.
        ///
        /// <para><b>AS3's grab clears the shared key; a Q-drop does not.</b> A successful
        /// <c>actTele</c> grab sets <c>ctr.keyTele = false</c> (<c>UnitPlayer.as:1832</c>), so the
        /// rest of that physical press does not charge the teleport until a fresh keydown (the caller
        /// cancels the charge, <c>H-02</c>). The Q-drop branch (<c>:1749-1753</c>) leaves the key set,
        /// so releasing still teleports as normal.</para>
        /// </summary>
        /// <param name="isStarted">True on press edge, false on release.</param>
        /// <param name="grabbed">True only when the press edge actually grabbed an object.</param>
        /// <returns>True if telekinesis acted on this edge (grabbed or dropped).</returns>
        public bool OnTeleportKeyPressed(bool isStarted, out bool grabbed)
        {
            grabbed = false;

            if (!isStarted)
            {
                // AS3 clears the latch in the else branch (UnitPlayer.as:2172), which is what re-arms
                // the next press. This is the only thing that clears it.
                _teleReady = false;
                TelekinesisTrace.Log("Q RELEASED (teleport release edge -- telekinesis does nothing on release)");
                TelekinesisRecorder.Write("[EDGE]  isStarted=false  latch cleared");
                return false;
            }

            // M-01: AS3's keyTele handler sits inside the active control block and requires !keyAction
            // (`UnitPlayer.as:2081-2090, 2141`). A fixture without a PlayerController is not blocked.
            PlayerController owner = GetComponent<PlayerController>();
            if (owner != null)
            {
                if (!owner.ControlActive || owner.WorldPaused || owner.IsDowned)
                {
                    TelekinesisTrace.Log("Q PRESSED ignored: control inactive / world paused / downed");
                    return false;
                }

                InputReader ownerInput = owner.InputService;
                if (ownerInput != null && ownerInput.Interact != null && ownerInput.Interact.IsPressed())
                {
                    TelekinesisTrace.Log("Q PRESSED ignored: keyAction is held");
                    return false;
                }
            }

            // ── The press-edge latch — AS3's `teleReady` (UnitPlayer.as:2141-2157) ───────────────────
            //
            // AS3 acts on the press edge exactly ONCE per press-and-hold. Its `keyTele` branch is
            // entered on EVERY frame the key is held, so the action sits behind `if(!teleReady)`:
            //
            //     if(keyTele && ...) { if(!teleReady) { actTele(); teleReady = true; } ++t_port; }
            //     else               { if(teleReady) { ...actPort(); } teleReady = false; }
            //
            // — the action fires once, while the charge `t_port` keeps accumulating every frame.
            //
            // The port never had this latch, and it matters because the port does not read a held
            // boolean: it is driven by Teleport.started/canceled EVENTS. So any repeat of the press edge
            // ran the toggle twice. The first edge grabbed the prop and the second dropped it again —
            // and since both arrive within a frame, UpdateHold never got a single frame to run, so the
            // target stayed frozen at the grab-time cursor and the prop could never follow the mouse.
            // That is precisely the observed symptom: "the grab works, the crate never follows".
            //
            // The latch is the oracle's own answer, so it fixes the symptom at its cause rather than
            // papering over whichever layer produced the duplicate edge.
            if (_teleReady)
            {
                TelekinesisTrace.Log("Q PRESSED again while the press is already latched -- ignored (AS3 teleReady)");
                TelekinesisRecorder.Write("[EDGE]  isStarted=true  IGNORED (this press was already acted on)");
                return false;
            }

            _teleReady = true;

            TelekinesisTrace.Log($"Q PRESSED. IsHoldingObject={IsHoldingObject}");
            TelekinesisRecorder.Write($"[EDGE]  isStarted=true  LATCHED  holding={IsHoldingObject}");

            string heldBefore = HeldLabel();

            // Q press edge
            if (IsHoldingObject)
            {
                Drop("Q pressed while holding -- the key toggles");
                _qPressCount++;
                _lastKeyPress = $"#{_qPressCount} was holding {heldBefore} -> DROPPED it (the key toggles)";
                _lastGrabOutcome = "n/a -- this press released instead of grabbing";
                return true;
            }

            bool didGrab = TryGrab();
            grabbed = didGrab;
            _qPressCount++;
            _lastKeyPress = $"#{_qPressCount} holdingBefore={heldBefore} -> grabbed={didGrab}, " +
                            $"holdingAfter={HeldLabel()}";
            _lastGrabOutcome = didGrab
                ? $"SUCCEEDED -- holding {HeldLabel()}"
                : "REFUSED or FAILED -- see the [tele] trace for the named reason";
            return didGrab;
        }

        private string HeldLabel()
        {
            if (_heldObject != null) return _heldObject.objectId;
            if (_heldUnit != null) return "UNIT";
            if (_heldLoot != null) return _heldLoot.ItemId;
            if (_heldThrown != null) return "THROWN:" + _heldThrown.name;
            return "NOTHING";
        }

        private enum TeleTargetKind
        {
            None,
            Prop,
            Loot,
            Unit,
            Thrown
        }

        private struct TeleTarget
        {
            public TeleTargetKind Kind;
            public ObjectInstance Prop;
            public WorldItemPickup Loot;
            public UnitController Unit;
            public ThrownObject Thrown;
            public Rect Bounds;
            public Vector2 Centre;
            public Vector2 Bottom;
            public float Prior;
        }

        private static bool ContainsStrict(Rect rect, Vector2 point)
        {
            return point.x > rect.xMin && point.x < rect.xMax
                && point.y > rect.yMin && point.y < rect.yMax;
        }

        private static Vector2 UnitPixelSize(UnitController unit)
        {
            Vector2 size = unit != null ? unit.SpriteSizePixels : Vector2.zero;
            if (size.x <= 0f || size.y <= 0f)
            {
                size = new Vector2(50f, TelekinesisMath.PlayerBodyHeightPixels);
            }
            return size;
        }

        private static bool TryGetUnitTarget(UnitController unit, RoomInstance room, Vector2 roomOrigin,
                                             out TeleTarget target)
        {
            target = default;
            if (unit == null || !unit.IsAlive || unit.IsPlayer || !unit.LevitPoss)
            {
                return false;
            }

            Vector2 worldPx = (Vector2)unit.transform.position * TileQueryConstants.UnitToPixel;
            Vector2 bottom = worldPx - roomOrigin;
            Vector2 size = UnitPixelSize(unit);
            Rect bounds = new Rect(bottom.x - size.x * 0.5f, bottom.y, size.x, size.y);

            float maxX = room.width * WorldConstants.TILE_SIZE;
            float maxY = room.height * WorldConstants.TILE_SIZE;
            if (bounds.xMax < 0f || bounds.xMin > maxX || bounds.yMax < 0f || bounds.yMin > maxY)
            {
                return false;
            }

            target.Kind = TeleTargetKind.Unit;
            target.Unit = unit;
            target.Bottom = bottom;
            target.Bounds = bounds;
            target.Centre = bounds.center;
            target.Prior = 1f; // AS3 Unit.as:593 — prior = 1
            return true;
        }

        private static bool TryGetThrownTarget(ThrownObject thrown, RoomInstance room, Vector2 roomOrigin,
                                               out TeleTarget target)
        {
            target = default;
            if (thrown == null || !thrown.IsLiftable || thrown.IsHeldByTelekinesis)
            {
                return false;
            }

            Vector2 centre = thrown.RoomLocalPosition(roomOrigin);
            Rect bounds = thrown.GetRoomLocalBounds(roomOrigin);
            float maxX = room.width * WorldConstants.TILE_SIZE;
            float maxY = room.height * WorldConstants.TILE_SIZE;
            if (bounds.xMax < 0f || bounds.xMin > maxX || bounds.yMax < 0f || bounds.yMin > maxY)
            {
                return false;
            }

            target.Kind = TeleTargetKind.Thrown;
            target.Thrown = thrown;
            target.Bounds = bounds;
            target.Centre = centre;
            target.Bottom = centre;
            target.Prior = thrown.OnCursorPriority;
            return true;
        }

        private static bool IsFallbackCandidateThrown(ThrownObject thrown, float maxMassa)
        {
            return thrown != null && thrown.IsLiftable && !thrown.IsHeldByTelekinesis
                && thrown.GetAs3Massa() <= maxMassa;
        }

        private static bool HeldByPlayerOrUnowned(ObjectInstance prop)
        {
            if (prop == null || !prop.IsHeldByTelekinesis())
            {
                return false;
            }

            MapObjectDynamicStateData state = prop.runtimeState != null ? prop.runtimeState.dynamicState : null;
            return state == null || state.fracLevit == 0 || state.fracLevit == (int)FactionType.Player;
        }

        /// <summary>
        /// AS3 <c>Location.step</c> (<c>:3371-3374</c>): among every object whose AABB contains the
        /// cursor, the highest <c>prior</c> wins — Loot 3, Box <c>1 + 1/(scX*scY)</c>, Unit 1. This is
        /// the PRIMARY selection; the 50 px scan is only a fallback when there is no cursor object at
        /// all (<c>H-09</c>).
        /// </summary>
        private TeleTarget FindCursorTarget(RoomInstance room, Vector2 cursorPx, Vector2 roomOrigin)
        {
            TeleTarget best = default;
            bool found = false;
            float bestGap = float.MaxValue;

            void Consider(in TeleTarget candidate)
            {
                if (!ContainsStrict(candidate.Bounds, cursorPx))
                {
                    return;
                }

                float gap = (candidate.Centre - cursorPx).sqrMagnitude;
                if (!found || candidate.Prior > best.Prior + 1e-6f ||
                    (Mathf.Abs(candidate.Prior - best.Prior) <= 1e-6f && gap < bestGap))
                {
                    found = true;
                    best = candidate;
                    bestGap = gap;
                }
            }

            IReadOnlyList<ObjectInstance> props = room.ObjectPhysicsLayer.DynamicObjects;
            for (int i = 0; i < props.Count; i++)
            {
                ObjectInstance prop = props[i];
                if (prop == null || prop.IsDestroyed() || !prop.isActive || HeldByPlayerOrUnowned(prop))
                {
                    continue;
                }

                Rect bounds = prop.GetApproximateBounds();
                Vector2 size = bounds.size;
                float area = size.x * size.y;
                var target = new TeleTarget
                {
                    Kind = TeleTargetKind.Prop,
                    Prop = prop,
                    Bounds = bounds,
                    Centre = bounds.center,
                    Bottom = prop.position,
                    // AS3 Box.as:409 — `prior = 1; prior += 1 / (scX * scY)`.
                    Prior = 1f + (area > 0f ? 1f / area : 0f)
                };
                Consider(target);
            }

            var allLoot = WorldItemPickup.All;
            for (int i = 0; i < allLoot.Count; i++)
            {
                WorldItemPickup loot = allLoot[i];
                if (loot == null || loot.Room != room || loot.IsHeldByTelekinesis)
                {
                    continue;
                }

                var target = new TeleTarget
                {
                    Kind = TeleTargetKind.Loot,
                    Loot = loot,
                    Bounds = loot.RoomLocalBounds,
                    Centre = loot.CentreRoomLocalPixels,
                    Bottom = loot.BottomRoomLocalPixels,
                    Prior = 3f // AS3 Loot.as:65 — prior = 3
                };
                Consider(target);
            }

            UnitController[] units = Object.FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                UnitController unit = units[i];
                if (unit == null || unit.IsPlayer || !unit.IsAlive || !unit.LevitPoss)
                {
                    continue;
                }

                if (unit.IsHeldLevitated &&
                    (unit.FracLevit == 0 || unit.FracLevit == (int)FactionType.Player))
                {
                    continue;
                }

                if (TryGetUnitTarget(unit, room, roomOrigin, out TeleTarget target))
                {
                    Consider(target);
                }
            }

            ThrownObject[] thrownObjects = Object.FindObjectsByType<ThrownObject>(FindObjectsSortMode.None);
            for (int i = 0; i < thrownObjects.Length; i++)
            {
                if (TryGetThrownTarget(thrownObjects[i], room, roomOrigin, out TeleTarget target))
                {
                    Consider(target);
                }
            }

            return best;
        }

        private static bool IsFallbackCandidateProp(ObjectInstance prop, float maxMassa)
        {
            return prop != null && !prop.IsDestroyed() && prop.isActive && prop.IsLiftable()
                && !HeldByPlayerOrUnowned(prop) && prop.GetAs3Massa() <= maxMassa;
        }

        private static bool IsFallbackCandidateLoot(WorldItemPickup loot, RoomInstance room, float maxMassa)
        {
            return loot != null && loot.Room == room && loot.IsLiftable && !loot.IsHeldByTelekinesis
                && loot.GetAs3Massa() <= maxMassa;
        }

        private static bool IsFallbackCandidateUnit(UnitController unit, float maxMassa)
        {
            if (unit == null || !unit.IsAlive || unit.IsPlayer || !unit.LevitPoss || unit.Mass > maxMassa)
            {
                return false;
            }

            if (unit.IsHeldLevitated &&
                (unit.FracLevit == 0 || unit.FracLevit == (int)FactionType.Player))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.as:1758-1788</c> fallback — only when no object is under the cursor.
        /// It first requires the cursor-to-player-centre distance within <c>teleDist</c> and an
        /// eye→cursor line of sight, then selects the nearest eligible object centre strictly inside
        /// <c>50 * 50</c> px.
        /// </summary>
        private TeleTarget FindFallbackTarget(RoomInstance room, Vector2 cursorPx,
                                              float maxCursorDistancePixels, float maxMassa, Vector2 roomOrigin)
        {
            TeleTarget best = default;
            float bestGap = maxCursorDistancePixels * maxCursorDistancePixels;

            void Consider(in TeleTarget candidate, bool eligible)
            {
                if (!eligible)
                {
                    return;
                }

                float gap = (candidate.Centre - cursorPx).sqrMagnitude;
                if (gap < bestGap)
                {
                    bestGap = gap;
                    best = candidate;
                }
            }

            IReadOnlyList<ObjectInstance> props = room.ObjectPhysicsLayer.DynamicObjects;
            for (int i = 0; i < props.Count; i++)
            {
                ObjectInstance prop = props[i];
                if (!IsFallbackCandidateProp(prop, maxMassa))
                {
                    continue;
                }

                Rect bounds = prop.GetApproximateBounds();
                Vector2 size = bounds.size;
                float area = size.x * size.y;
                Consider(new TeleTarget
                {
                    Kind = TeleTargetKind.Prop,
                    Prop = prop,
                    Bounds = bounds,
                    Centre = bounds.center,
                    Bottom = prop.position,
                    Prior = 1f + (area > 0f ? 1f / area : 0f)
                }, true);
            }

            var allLoot = WorldItemPickup.All;
            for (int i = 0; i < allLoot.Count; i++)
            {
                WorldItemPickup loot = allLoot[i];
                Consider(new TeleTarget
                {
                    Kind = TeleTargetKind.Loot,
                    Loot = loot,
                    Bounds = loot != null ? loot.RoomLocalBounds : default,
                    Centre = loot != null ? loot.CentreRoomLocalPixels : Vector2.zero,
                    Bottom = loot != null ? loot.BottomRoomLocalPixels : Vector2.zero,
                    Prior = 3f
                }, IsFallbackCandidateLoot(loot, room, maxMassa));
            }

            UnitController[] units = Object.FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                UnitController unit = units[i];
                if (!IsFallbackCandidateUnit(unit, maxMassa))
                {
                    continue;
                }

                if (TryGetUnitTarget(unit, room, roomOrigin, out TeleTarget target))
                {
                    Consider(target, true);
                }
            }

            ThrownObject[] thrownObjects = Object.FindObjectsByType<ThrownObject>(FindObjectsSortMode.None);
            for (int i = 0; i < thrownObjects.Length; i++)
            {
                ThrownObject thrown = thrownObjects[i];
                if (!IsFallbackCandidateThrown(thrown, maxMassa))
                {
                    continue;
                }

                if (TryGetThrownTarget(thrown, room, roomOrigin, out TeleTarget target))
                {
                    Consider(target, true);
                }
            }

            return best;
        }

        private bool FallbackSearchAllowed(RoomInstance room, Vector2 cursorPx, Vector2 playerFeetPx,
                                           float teleDist, out string blocked)
        {
            blocked = null;

            Vector2 playerCentre = playerFeetPx + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);
            float cursorDistanceSq = (cursorPx - playerCentre).sqrMagnitude;
            if (cursorDistanceSq > teleDist)
            {
                blocked = $"cursor-to-player-centre distSq {cursorDistanceSq:F0} > teleDist {teleDist:F0}";
                return false;
            }

            ITileQueryService tileQuery = ResolveTileQuery();
            if (tileQuery == null)
            {
                return true;
            }

            Vector2 roomOrigin = CurrentRoomOriginPixels();
            Vector2 eyeWorld = playerFeetPx + roomOrigin
                + new Vector2(0f, TelekinesisMath.PlayerEyeHeightPixels);
            Vector2 cursorWorld = cursorPx + roomOrigin;
            Vector2 delta = cursorWorld - eyeWorld;
            float length = delta.magnitude;
            if (length <= 1e-4f)
            {
                return true;
            }

            var hit = tileQuery.Raycast(eyeWorld, delta / length, length);
            if (hit.HasValue && hit.Value.Tile != null)
            {
                blocked = $"eye→cursor ray hit {hit.Value.Tile.physicsType}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Attempts to grab a telekinetic object under/near the cursor.
        ///
        /// <para><b>Every refusal traces its reason</b> when <c>tele on</c> is set (see
        /// <see cref="TelekinesisTrace"/>). That is not decoration: a bare <c>false</c> from here is
        /// indistinguishable from "Q never arrived", and the two have completely different fixes. This
        /// path stayed broken through several rounds of correct-looking edits precisely because the only
        /// observable was "nothing happened".</para>
        /// </summary>
        public bool TryGrab()
        {
            RoomInstance room = CurrentRoom;
            if (room == null || room.ObjectPhysicsLayer == null)
            {
                TelekinesisTrace.Log(room == null
                    ? "TryGrab REFUSED: CurrentRoom is null -- nothing handed this controller a LandMap, or the LandMap has no current room. This is the FIRST guard; everything below is unreachable."
                    : "TryGrab REFUSED: room.ObjectPhysicsLayer is null");
                return false;
            }

            CharacterStats stats = Stats;
            if (stats == null)
            {
                TelekinesisTrace.Log("TryGrab REFUSED: Stats is null");
                return false;
            }

            UpdateCursorPositionIfNeeded();

            Vector2 roomOriginPx = CurrentRoomOriginPixels();
            Vector2 cursorPx = _cursorRoomLocalPixels;
            Vector2 playerFeetPx = GetPlayerPositionPixels();
            Vector2 playerEyeWorldPx = playerFeetPx + roomOriginPx
                + new Vector2(0f, TelekinesisMath.PlayerEyeHeightPixels);

            float maxTeleMassa = stats.MaxTeleMassa;
            float teleDist = stats.TeleDist;

            // AS3's actTele refuses on `mana < 200` at :1754, and that `mana` is Unit.mana -- the
            // regenerating BUDGET, not the manaHP wound organ. Reading the organ here made the gate
            // depend on a pool that never regenerates, so once it was spent the grab was refused for
            // good. The pool is the whole bug; the placement (inside the gate rather than before the
            // candidate scan) is a harmless simplification.
            float mana = stats.MagicMana;

            // The debug infinite-mana switch has to cover THIS pool too -- see the _abilities field.
            bool infiniteMana = InfiniteMana;
            float manaForGate = infiniteMana ? TelekinesisMath.MinManaToGrab : mana;

            // "Grab anything" removes the two authored limits that live in the player -- the mass ceiling
            // and the reach. The capability half of the same switch is applied in
            // ObjectInstance.SupportsTelekinesis, so a DynamicThrowable prop passes the candidate filter
            // and TrySetTelekineticHold as well.
            bool grabAnything = GrabAnything;
            if (grabAnything)
            {
                maxTeleMassa = float.MaxValue;
                teleDist = GrabAnythingDistanceSquared;
            }

            TelekinesisTrace.Log(
                $"TryGrab: room={room.id} cursor=({cursorPx.x:F1},{cursorPx.y:F1}) " +
                $"feet=({playerFeetPx.x:F1},{playerFeetPx.y:F1}) cursorSource=" +
                $"{(_cursorSetExternally ? "external(PlayerController)" : "camera-fallback")} " +
                $"maxTeleMassa={maxTeleMassa:F3} teleDist={teleDist:F0}({Mathf.Sqrt(teleDist):F1}px) " +
                $"budgetMana={mana:F1} infiniteMana={infiniteMana} grabAnything={grabAnything} telemaster={stats.Telemaster}");

            // AS3 `UnitPlayer.as:1758-1790`: an object whose AABB contains the cursor (`onCursor`,
            // ranked by `prior`) IS `celObj` and is grabbed-or-refused — no fallback scan is allowed
            // when one exists. Only with no cursor object at all does the 50 px centre scan run.
            const float MaxCursorDistancePixels = 50f;
            TeleTarget selection = FindCursorTarget(room, cursorPx, roomOriginPx);
            bool primary = selection.Kind != TeleTargetKind.None;

            if (!primary)
            {
                if (!FallbackSearchAllowed(room, cursorPx, playerFeetPx, teleDist, out string fallbackBlocked))
                {
                    TelekinesisTrace.Log(
                        $"TryGrab REFUSED: no object under the cursor and the 50px fallback is not allowed " +
                        $"({fallbackBlocked})");
                    return false;
                }

                selection = FindFallbackTarget(room, cursorPx, MaxCursorDistancePixels, maxTeleMassa, roomOriginPx);
            }

            if (selection.Kind == TeleTargetKind.None)
            {
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED: no candidate within {MaxCursorDistancePixels:F0}px of the cursor that is " +
                    $"liftable and <= {maxTeleMassa:F3} massa. Candidates:\n" +
                    DescribeCandidates(room, cursorPx, maxTeleMassa) +
                    $"\n  floor loot in this room: {DescribeLootCandidates(room, cursorPx, maxTeleMassa)}");
                return false;
            }

            if (selection.Kind == TeleTargetKind.Loot)
            {
                return TryGrabLoot(selection.Loot, cursorPx, playerFeetPx, playerEyeWorldPx, roomOriginPx,
                    maxTeleMassa, teleDist, manaForGate);
            }

            if (selection.Kind == TeleTargetKind.Unit)
            {
                return TryGrabUnit(selection.Unit, cursorPx, playerFeetPx, playerEyeWorldPx, roomOriginPx,
                    maxTeleMassa, teleDist, manaForGate);
            }

            if (selection.Kind == TeleTargetKind.Thrown)
            {
                return TryGrabThrown(selection.Thrown, cursorPx, playerFeetPx, playerEyeWorldPx,
                    roomOriginPx, maxTeleMassa, teleDist, manaForGate);
            }

            ObjectInstance candidate = selection.Prop;
            TelekinesisTrace.Log(
                $"TryGrab: candidate={candidate.objectId} at ({candidate.position.x:F1},{candidate.position.y:F1}) " +
                $"(primaryUnderCursor={primary})");

            // Distance check to player eye/feet
            float distSq = (candidate.position - playerFeetPx).sqrMagnitude;
            bool liftable = candidate.IsLiftable();
            float massa = candidate.GetAs3Massa();
            if (!TelekinesisMath.CanGrab(hasTarget: true,
                                        levitPoss: liftable,
                                        distanceSquared: distSq,
                                        teleDistSquared: teleDist,
                                        massa: massa,
                                        maxTeleMassa: maxTeleMassa,
                                        mana: manaForGate))
            {
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED by the gate: levitPoss={liftable} " +
                    $"(capability={candidate.GetResolvedPhysicalCapability()}, supportsTelekinesis={candidate.SupportsTelekinesis()}) | " +
                    $"distSq {distSq:F0} <= teleDist {teleDist:F0} ? {distSq <= teleDist} | " +
                    $"massa {massa:F3} <= maxTeleMassa {maxTeleMassa:F3} ? {massa <= maxTeleMassa} | " +
                    $"budgetMana {mana:F1} >= {TelekinesisMath.MinManaToGrab:F0} ? {mana >= TelekinesisMath.MinManaToGrab}");
                return false;
            }

            // Line-of-sight check: required when telemaster == 0, OR when the ROOM forbids teleportation.
            //
            // AS3's condition is `(this.pers.telemaster == 0 || !loc.portOn) && !loc.isLine(…)`
            // (UnitPlayer.as:1792) — a `<options portoff="1">` room makes every grab line-of-sight-bound
            // even for a maxed telemaster. That second clause was missing: the port ran the test only on
            // `telemaster == 0`, so a `portoff` challenge room let the player reach through walls.
            bool roomForbidsTeleport = room != null && room.environment != null &&
                                       room.environment.teleportOff;

            if (stats.Telemaster == 0 || roomForbidsTeleport)
            {
                ITileQueryService tileQuery = ResolveTileQuery();
                if (tileQuery == null)
                {
                    TelekinesisTrace.Log(
                        "TryGrab: WARNING the line-of-sight test SHOULD run (telemaster == 0 or the room " +
                        "authors portoff), but no tile query could be derived from the room -- the test is " +
                        "being SKIPPED. Grabs through walls would pass.");
                }
                else
                {
                    Vector2 candidateCenter = candidate.GetApproximateBounds().center;
                    Vector2 candidateCenterWorld = candidateCenter + roomOriginPx;
                    Vector2 rayDelta = candidateCenterWorld - playerEyeWorldPx;
                    float rayDist = rayDelta.magnitude;
                    if (rayDist > 1e-4f)
                    {
                        var hit = tileQuery.Raycast(playerEyeWorldPx, rayDelta / rayDist, rayDist);
                        if (hit.HasValue && hit.Value.Tile != null)
                        {
                            TelekinesisTrace.Log(
                                $"TryGrab REFUSED by line of sight: ray eye({playerEyeWorldPx.x:F1},{playerEyeWorldPx.y:F1}) -> " +
                                $"({candidateCenterWorld.x:F1},{candidateCenterWorld.y:F1}) hit {hit.Value.Tile.physicsType} " +
                                $"(telemaster={stats.Telemaster})");
                            return false;
                        }

                        TelekinesisTrace.Log($"TryGrab: line of sight clear over {rayDist:F1}px");
                    }
                }
            }

            // AS3 UnitPlayer.as:1797-1801 — `if(loc.electroDam && loc.celObj is Box && mat == 1) {
            // electroDamage(loc.electroDam, X, Y - scY/2); return; }`. A metal box in a live field
            // shocks the caster instead of being grabbed. Checked after the gate and LOS, exactly where
            // the oracle places it.
            float roomElectro = room.electroDamage;
            if (roomElectro > 0f &&
                candidate.GetMaterialCode() == ElectroFieldRule.ConductingMaterial)
            {
                Vector2 sizePixels = candidate.GetApproximatePixelSize();
                Vector2 sourceRoomLocal = new Vector2(
                    candidate.position.x, candidate.position.y - sizePixels.y * 0.5f);
                ApplyElectroDamage(roomElectro, sourceRoomLocal);
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED: metal box {candidate.objectId} in live electric field " +
                    $"({roomElectro:F0} dmg) -- electroDamage and refused (UnitPlayer.as:1797-1801).");
                TelekinesisRecorder.Write(
                    $"[GRAB]  REFUSED metal box {candidate.objectId} -- electroRoom={roomElectro:F0}");
                return false;
            }

            // Grab the object.
            //
            // The return value is CHECKED, and this is not defensive padding. TrySetTelekineticHold can
            // refuse — it requires SupportsTelekinesis() (capability == DynamicTelekinetic) and that the
            // layer actually tracks the object — and the previous code discarded that answer and logged
            // SUCCEEDED anyway. So the trace claimed a grab had happened while the object carried no
            // hold state at all and therefore could never move: a success line that cannot be false is
            // worse than no line, because it sends the next debugging session to the wrong half of the
            // system. Either this reports SUCCEEDED with isHeldByTelekinesis verified true, or it names
            // the term that refused.
            _heldObject = candidate;
            _heldThrown = null;
            // `this.teleObj.fracLevit = fraction;` (UnitPlayer.as:1830) — the player's own faction
            // rides on the prop, so Box.attDrop (:924) refuses to damage the player with the crate
            // they just threw. The faction is F_PLAYER (100), never 0, so the immunity is real.
            bool holdAccepted = room.ObjectPhysicsLayer.TrySetTelekineticHold(
                _heldObject, cursorPx, 0f, 0f, (int)PFE.Data.Definitions.FactionType.Player);
            if (!holdAccepted || !candidate.IsHeldByTelekinesis())
            {
                TelekinesisTrace.Log(
                    $"TryGrab FAILED at TrySetTelekineticHold: returned {holdAccepted}, " +
                    $"isHeldByTelekinesis={candidate.IsHeldByTelekinesis()}, " +
                    $"supportsTelekinesis={candidate.SupportsTelekinesis()}, " +
                    $"capability={candidate.GetResolvedPhysicalCapability()}, " +
                    $"layerObjects={room.ObjectPhysicsLayer.DynamicObjectCount}. " +
                    "The grab was abandoned rather than reported as a success.");
                _heldObject = null;
                _heldObjectLayer = null;
                return false;
            }

            _heldObjectLayer = room.ObjectPhysicsLayer;

            // Start a fresh hold post-mortem. `_lastHeldObject` deliberately keeps the reference after a
            // drop so `tele probe` can still report on it -- see the field block.
            _lastHeldObject = candidate;
            _lastHeldLoot = null;
            _lastHeldThrown = null;
            _lastHoldWasLoot = false;
            _lastHoldWasUnit = false;
            _lastHoldWasThrown = false;
            _lastHeldObjectId = candidate.objectId;
            _holdEntryTicks = 0;
            _holdUpdateTicks = 0;
            _holdTargetWrites = 0;
            _holdManaDrained = 0f;
            _holdFirstTarget = cursorPx;
            _holdLastTarget = cursorPx;

            // The heartbeat state goes on the SUCCESS line on purpose. "The grab succeeded and the box
            // did not move" is the whole complaint, and it has two causes -- the hold was refused, or
            // nothing is stepping the room -- so the one line that reports the success also has to
            // report whether the room is alive. Otherwise the next step is always another round trip
            // through `tele probe`, and a console is where that distinction gets lost.
            TelekinesisTrace.Log(
                $"TryGrab SUCCEEDED: holding {candidate.objectId} (massa={massa:F3}) | " +
                $"room.isActive={room.isActive} layerTicks={room.ObjectPhysicsLayer.TickCount} " +
                $"lastDt={room.ObjectPhysicsLayer.LastTickDeltaTime:F4}s " +
                $"(if layerTicks is 0 or never changes, the room is not being stepped and the prop cannot move)");

            TelekinesisRecorder.Write(
                $"[GRAB]  {candidate.objectId} massa={massa:F3} cursor=({cursorPx.x:F1},{cursorPx.y:F1}) " +
                $"pos=({candidate.position.x:F1},{candidate.position.y:F1}) " +
                $"centre=({candidate.GetApproximateBounds().center.x:F1},{candidate.GetApproximateBounds().center.y:F1}) " +
                $"gapToCentre={(_cursorRoomLocalPixels - candidate.GetApproximateBounds().center).magnitude:F1}px " +
                $"deadzone={TelekinesisMath.Deadzone:F0}  roomActive={room.isActive} layerTicks={room.ObjectPhysicsLayer.TickCount}");
            return true;
        }

        // ── Floor loot as a telekinesis target ───────────────────────────────────────────────────
        //
        // AS3 lifts loot exactly like a crate: `Loot extends Obj`, `levitPoss` is true, `massa` is 0.1,
        // and `actTele`'s scan walks a list that contains both. The port had no loot half at all —
        // only props live in `RoomObjectPhysicsLayer` — which is why "you could lift crates but not a
        // cogwheel" was not a bug in the gate but a missing target type.

        /// <summary>
        /// The nearest liftable pickup under the cursor, or <c>null</c>.
        ///
        /// <para><b>Same three terms as the prop filter, from the same oracle line</b>
        /// (<c>UnitPlayer.as:1769-1783</c>): within the 50 px cursor box, <c>levitPoss</c>, and
        /// <c>massa &lt;= maxTeleMassa</c>. <c>stay</c> is deliberately absent, for the same reason it is
        /// absent on the prop side: AS3 will grab an item that is still falling.</para>
        ///
        /// <para><b>Scoped to the current room.</b> <see cref="WorldItemPickup.All"/> is a global list
        /// (the F2 drop tab shows all of it), and the cursor is room-local, so an unscoped search would
        /// compare a cursor against pickups in a room the player is not standing in — every room's loot
        /// sits at its own room-local coordinates, so they would all look "right next to the cursor".</para>
        /// </summary>
        private static WorldItemPickup FindLootCandidate(RoomInstance room, Vector2 cursorPx,
                                                        float maxCursorDistancePixels, float maxMassa)
        {
            WorldItemPickup best = null;
            float bestGap = maxCursorDistancePixels * maxCursorDistancePixels;

            var all = WorldItemPickup.All;
            for (int i = 0; i < all.Count; i++)
            {
                WorldItemPickup pickup = all[i];
                if (pickup == null || pickup.Room != room) continue;
                if (!pickup.IsLiftable || pickup.IsHeldByTelekinesis) continue;
                if (pickup.GetAs3Massa() > maxMassa) continue;

                float gap = (pickup.CentreRoomLocalPixels - cursorPx).sqrMagnitude;
                if (gap >= bestGap) continue;

                bestGap = gap;
                best = pickup;
            }

            return best;
        }

        /// <summary>
        /// The loot half of the "no candidate" trace — one line per pickup in this room, with the terms
        /// the filter tests. A refusal that names nothing is what made the first crate bug take four
        /// sessions; there is no reason to repeat that for loot.
        /// </summary>
        private static string DescribeLootCandidates(RoomInstance room, Vector2 cursorPx, float maxMassa)
        {
            var all = WorldItemPickup.All;
            var sb = new System.Text.StringBuilder();
            int shown = 0;

            for (int i = 0; i < all.Count; i++)
            {
                WorldItemPickup pickup = all[i];
                if (pickup == null || pickup.Room != room) continue;

                Vector2 centre = pickup.CentreRoomLocalPixels;
                sb.Append("\n  loot ").Append(pickup.ItemId)
                  .Append(" x").Append(pickup.Quantity)
                  .Append(" centre=(").Append(centre.x.ToString("F1")).Append(',')
                  .Append(centre.y.ToString("F1")).Append(')')
                  .Append(" gap=").Append((centre - cursorPx).magnitude.ToString("F1")).Append("px")
                  .Append(" massa=").Append(pickup.GetAs3Massa().ToString("F3"))
                  .Append(" levitPoss=").Append(pickup.IsLiftable)
                  .Append(" held=").Append(pickup.IsHeldByTelekinesis);
                shown++;
            }

            if (shown == 0) sb.Append("\n  (no floor loot in this room)");
            return sb.ToString();
        }

        /// <summary>
        /// Grab a pickup — the loot arm of <c>UnitPlayer.actTele</c> (<c>UnitPlayer.as:1749-1833</c>).
        ///
        /// <para><b>Identical gate, identical line of sight, different integrator.</b> The four terms,
        /// the mana floor and the <c>telemaster == 0</c> ray are the oracle's and are shared with the prop
        /// arm; only the hold call differs, because the pickup integrates its own motion
        /// (<see cref="WorldItemPickup.TryBeginTelekineticHold"/>).</para>
        /// </summary>
        private bool TryGrabLoot(WorldItemPickup loot, Vector2 cursorPx, Vector2 playerFeetPx,
                                 Vector2 playerEyeWorldPx, Vector2 roomOriginPx, float maxTeleMassa,
                                 float teleDist, float manaForGate)
        {
            // `celDist` is player-to-object and measured to the object's ORIGIN (`Location.as:3494`),
            // which is the loot's bottom — not its centre. Same reference as the prop arm's
            // `candidate.position`.
            float distSq = (loot.BottomRoomLocalPixels - playerFeetPx).sqrMagnitude;
            bool liftable = loot.IsLiftable;
            float massa = loot.GetAs3Massa();

            if (!TelekinesisMath.CanGrab(hasTarget: true,
                                        levitPoss: liftable,
                                        distanceSquared: distSq,
                                        teleDistSquared: teleDist,
                                        massa: massa,
                                        maxTeleMassa: maxTeleMassa,
                                        mana: manaForGate))
            {
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED by the gate (loot {loot.ItemId}): levitPoss={liftable} | " +
                    $"distSq {distSq:F0} <= teleDist {teleDist:F0} ? {distSq <= teleDist} | " +
                    $"massa {massa:F3} <= maxTeleMassa {maxTeleMassa:F3} ? {massa <= maxTeleMassa} | " +
                    $"budgetMana {manaForGate:F1} >= {TelekinesisMath.MinManaToGrab:F0}");
                return false;
            }

            CharacterStats stats = Stats;

            // The same two-clause condition as the prop arm: `telemaster == 0 || !loc.portOn`
            // (UnitPlayer.as:1792). A `portoff` room makes the grab line-of-sight-bound for everyone.
            RoomInstance lootRoom = CurrentRoom;
            bool lootRoomForbidsTeleport = lootRoom != null && lootRoom.environment != null &&
                                           lootRoom.environment.teleportOff;

            if (stats != null && (stats.Telemaster == 0 || lootRoomForbidsTeleport) &&
                !LootLineOfSightClear(loot, playerEyeWorldPx, roomOriginPx, out string blocked))
            {
                TelekinesisTrace.Log($"TryGrab REFUSED by line of sight (loot {loot.ItemId}): {blocked}");
                return false;
            }

            if (!loot.TryBeginTelekineticHold(cursorPx) || !loot.IsHeldByTelekinesis)
            {
                TelekinesisTrace.Log(
                    $"TryGrab FAILED at TryBeginTelekineticHold (loot {loot.ItemId}): the pickup has no " +
                    "room to resolve its tile grid against, so it could not be carried. The grab was " +
                    "abandoned rather than reported as a success.");
                return false;
            }

            _heldObject = null;
            _heldUnit = null;
            _heldObjectLayer = null;
            _heldThrown = null;
            _heldLoot = loot;

            // The post-mortem is shared with the prop arm — `tele probe` reports one hold, and which
            // integrator is behind it is the `loot` flag on the same block.
            _lastHeldObject = null;
            _lastHeldLoot = loot;
            _lastHeldThrown = null;
            _lastHoldWasLoot = true;
            _lastHoldWasUnit = false;
            _lastHoldWasThrown = false;
            _lastHeldObjectId = loot.ItemId;
            _holdEntryTicks = 0;
            _holdUpdateTicks = 0;
            _holdTargetWrites = 0;
            _holdManaDrained = 0f;
            _holdFirstTarget = cursorPx;
            _holdLastTarget = cursorPx;

            TelekinesisTrace.Log(
                $"TryGrab SUCCEEDED: holding loot {loot.ItemId} x{loot.Quantity} (massa={massa:F3}) | " +
                $"room.isActive={CurrentRoom?.isActive}");

            TelekinesisRecorder.Write(
                $"[GRAB]  loot {loot.ItemId} x{loot.Quantity} massa={massa:F3} " +
                $"cursor=({cursorPx.x:F1},{cursorPx.y:F1}) " +
                $"bottom=({loot.BottomRoomLocalPixels.x:F1},{loot.BottomRoomLocalPixels.y:F1}) " +
                $"centre=({loot.CentreRoomLocalPixels.x:F1},{loot.CentreRoomLocalPixels.y:F1})");
            return true;
        }

        // ── In-flight thrown objects as telekinesis targets (AS3 PhisBullet) ─────────────────────

        private void HandleThrownDropBeforeDetonation(ThrownObject thrown)
        {
            if (!ReferenceEquals(_heldThrown, thrown))
            {
                return;
            }

            Drop("thrown object fuse expiring");
        }

        private bool TryGrabThrown(ThrownObject thrown, Vector2 cursorPx, Vector2 playerFeetPx,
                                   Vector2 playerEyeWorldPx, Vector2 roomOriginPx, float maxTeleMassa,
                                   float teleDist, float manaForGate)
        {
            Vector2 centreLocal = thrown.RoomLocalPosition(roomOriginPx);
            float distSq = (centreLocal - playerFeetPx).sqrMagnitude;
            bool liftable = thrown.IsLiftable;
            float massa = thrown.GetAs3Massa();

            if (!TelekinesisMath.CanGrab(hasTarget: true,
                                        levitPoss: liftable,
                                        distanceSquared: distSq,
                                        teleDistSquared: teleDist,
                                        massa: massa,
                                        maxTeleMassa: maxTeleMassa,
                                        mana: manaForGate))
            {
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED by the gate (thrown {thrown.name}): levitPoss={liftable} | " +
                    $"distSq {distSq:F0} <= teleDist {teleDist:F0} ? {distSq <= teleDist} | " +
                    $"massa {massa:F3} <= maxTeleMassa {maxTeleMassa:F3} ? {massa <= maxTeleMassa} | " +
                    $"budgetMana {manaForGate:F1} >= {TelekinesisMath.MinManaToGrab:F0}");
                return false;
            }

            CharacterStats stats = Stats;
            RoomInstance room = CurrentRoom;
            bool roomForbidsTeleport = room != null && room.environment != null &&
                                       room.environment.teleportOff;
            if (stats != null && (stats.Telemaster == 0 || roomForbidsTeleport))
            {
                ITileQueryService tileQuery = ResolveTileQuery();
                if (tileQuery != null)
                {
                    Vector2 centreWorld = centreLocal + roomOriginPx;
                    Vector2 delta = centreWorld - playerEyeWorldPx;
                    float length = delta.magnitude;
                    if (length > 1e-4f)
                    {
                        var hit = tileQuery.Raycast(playerEyeWorldPx, delta / length, length);
                        if (hit.HasValue && hit.Value.Tile != null)
                        {
                            TelekinesisTrace.Log(
                                $"TryGrab REFUSED by line of sight (thrown {thrown.name}): eye->centre hit " +
                                $"{hit.Value.Tile.physicsType}");
                            return false;
                        }
                    }
                }
            }

            if (!thrown.TryBeginTelekineticHold(FactionType.Player) || !thrown.IsHeldByTelekinesis)
            {
                TelekinesisTrace.Log(
                    $"TryGrab FAILED at TryBeginTelekineticHold (thrown {thrown.name}): the throw is no " +
                    "longer in flight or not initialized; grab abandoned.");
                return false;
            }

            thrown.SetTelekineticTarget(cursorPx);
            thrown.OnTelekineticDropRequested = HandleThrownDropBeforeDetonation;

            _heldObject = null;
            _heldLoot = null;
            _heldUnit = null;
            _heldObjectLayer = null;
            _heldThrown = thrown;

            _lastHeldObject = null;
            _lastHeldLoot = null;
            _lastHeldThrown = thrown;
            _lastHoldWasLoot = false;
            _lastHoldWasUnit = false;
            _lastHoldWasThrown = true;
            _lastHeldObjectId = thrown.name;
            _holdEntryTicks = 0;
            _holdUpdateTicks = 0;
            _holdTargetWrites = 0;
            _holdManaDrained = 0f;
            _holdFirstTarget = cursorPx;
            _holdLastTarget = cursorPx;

            TelekinesisTrace.Log(
                $"TryGrab SUCCEEDED: holding THROWN {thrown.name} (massa={massa:F3}) | " +
                $"room.isActive={room?.isActive}");
            TelekinesisRecorder.Write(
                $"[GRAB]  THROWN {thrown.name} massa={massa:F3} cursor=({cursorPx.x:F1},{cursorPx.y:F1}) " +
                $"centre=({centreLocal.x:F1},{centreLocal.y:F1})");
            return true;
        }

        // ── Units as telekinesis targets ─────────────────────────────────────────────────────────
        //
        // AS3 `Unit extends Obj`, so the player's single `loc.firstObj` scan reaches enemy units too
        // (`UnitPlayer.as:1769-1783`). Grab sets `levit`/`fracLevit` and calls `alarma` (`:1821-1830`);
        // the hold tick accelerates the unit and tracks `levit_r` against `levit_max * unitLevitMult`
        // (`:1263-1269`); a throw sets `t_throw = 45` (`:1873-1876`).

        private static Vector2 UnitRoomLocalBottom(UnitController unit, Vector2 roomOriginPx)
        {
            Vector2 worldPx = (Vector2)unit.transform.position * TileQueryConstants.UnitToPixel;
            return worldPx - roomOriginPx;
        }

        private static Vector2 UnitRoomLocalCentre(UnitController unit, Vector2 roomOriginPx)
        {
            Vector2 bottom = UnitRoomLocalBottom(unit, roomOriginPx);
            return bottom + new Vector2(0f, UnitPixelSize(unit).y * 0.5f);
        }

        private bool TryGrabUnit(UnitController unit, Vector2 cursorPx, Vector2 playerFeetPx,
                                 Vector2 playerEyeWorldPx, Vector2 roomOriginPx, float maxTeleMassa,
                                 float teleDist, float manaForGate)
        {
            RoomInstance room = CurrentRoom;
            Vector2 unitBottom = UnitRoomLocalBottom(unit, roomOriginPx);
            float distSq = (unitBottom - playerFeetPx).sqrMagnitude;
            bool liftable = unit.LevitPoss;
            float massa = unit.Mass;

            if (!TelekinesisMath.CanGrab(hasTarget: true,
                                        levitPoss: liftable,
                                        distanceSquared: distSq,
                                        teleDistSquared: teleDist,
                                        massa: massa,
                                        maxTeleMassa: maxTeleMassa,
                                        mana: manaForGate))
            {
                TelekinesisTrace.Log(
                    $"TryGrab REFUSED by the gate (unit {unit.name}): levitPoss={liftable} | " +
                    $"distSq {distSq:F0} <= teleDist {teleDist:F0} ? {distSq <= teleDist} | " +
                    $"massa {massa:F3} <= maxTeleMassa {maxTeleMassa:F3} ? {massa <= maxTeleMassa} | " +
                    $"budgetMana {manaForGate:F1} >= {TelekinesisMath.MinManaToGrab:F0}");
                return false;
            }

            CharacterStats stats = Stats;
            bool roomForbidsTeleport = room != null && room.environment != null && room.environment.teleportOff;
            if (stats != null && (stats.Telemaster == 0 || roomForbidsTeleport))
            {
                ITileQueryService tileQuery = ResolveTileQuery();
                if (tileQuery == null)
                {
                    TelekinesisTrace.Log(
                        "TryGrab (unit): WARNING line-of-sight test SHOULD run but no tile query could be " +
                        "derived from the room -- the test is being SKIPPED.");
                }
                else
                {
                    Vector2 centreWorld = UnitRoomLocalCentre(unit, roomOriginPx) + roomOriginPx;
                    Vector2 delta = centreWorld - playerEyeWorldPx;
                    float length = delta.magnitude;
                    if (length > 1e-4f)
                    {
                        var hit = tileQuery.Raycast(playerEyeWorldPx, delta / length, length);
                        if (hit.HasValue && hit.Value.Tile != null)
                        {
                            TelekinesisTrace.Log(
                                $"TryGrab REFUSED by line of sight (unit {unit.name}): eye->centre hit " +
                                $"{hit.Value.Tile.physicsType}");
                            return false;
                        }
                    }
                }
            }

            Vector2 playerWorldPx = playerFeetPx + roomOriginPx;
            unit.Alarma(playerWorldPx.x, playerWorldPx.y);
            unit.SetTelekineticHoldState(2, FactionType.Player, showAura: true);

            _heldObject = null;
            _heldLoot = null;
            _heldObjectLayer = null;
            _heldThrown = null;
            _heldUnit = unit;
            _heldUnitLevitR = 0;

            _lastHeldObject = null;
            _lastHeldLoot = null;
            _lastHeldThrown = null;
            _lastHoldWasLoot = false;
            _lastHoldWasUnit = true;
            _lastHoldWasThrown = false;
            _lastHeldObjectId = unit.Definition != null && !string.IsNullOrEmpty(unit.Definition.id)
                ? unit.Definition.id
                : unit.name;
            _holdEntryTicks = 0;
            _holdUpdateTicks = 0;
            _holdTargetWrites = 0;
            _holdManaDrained = 0f;
            _holdFirstTarget = cursorPx;
            _holdLastTarget = cursorPx;

            TelekinesisTrace.Log(
                $"TryGrab SUCCEEDED: holding UNIT {_lastHeldObjectId} (massa={massa:F3}) | " +
                $"room.isActive={room?.isActive}");
            TelekinesisRecorder.Write(
                $"[GRAB]  UNIT {_lastHeldObjectId} massa={massa:F3} cursor=({cursorPx.x:F1},{cursorPx.y:F1}) " +
                $"bottom=({unitBottom.x:F1},{unitBottom.y:F1})");
            return true;
        }

        /// <summary>
        /// The <c>telemaster == 0</c> line-of-sight ray, to a pickup's centre
        /// (<c>UnitPlayer.as:1792</c>). Split out because the loot arm and the prop arm must ask the same
        /// question — two copies of this ray is how one of them ends up testing a different point.
        /// </summary>
        private bool LootLineOfSightClear(WorldItemPickup loot, Vector2 playerEyeWorldPx,
                                          Vector2 roomOriginPx, out string blocked)
        {
            blocked = null;

            ITileQueryService tileQuery = ResolveTileQuery();
            if (tileQuery == null)
            {
                // Same warning the prop arm emits: the test SHOULD run and cannot. Returning "clear"
                // keeps the grab usable, and the line says the grab passed through walls because a
                // query was missing rather than because nothing was in the way.
                TelekinesisTrace.Log(
                    "TryGrab (loot): WARNING telemaster == 0 so the line-of-sight test SHOULD run, but no " +
                    "tile query could be derived from the room -- the test is being SKIPPED.");
                return true;
            }

            // Raycast takes WORLD pixels; the loot's centre is room-local.
            Vector2 target = loot.CentreRoomLocalPixels + roomOriginPx;
            Vector2 rayDelta = target - playerEyeWorldPx;
            float rayDist = rayDelta.magnitude;
            if (rayDist <= 1e-4f) return true;

            var hit = tileQuery.Raycast(playerEyeWorldPx, rayDelta / rayDist, rayDist);
            if (hit.HasValue && hit.Value.Tile != null)
            {
                blocked = $"ray eye({playerEyeWorldPx.x:F1},{playerEyeWorldPx.y:F1}) -> ({target.x:F1},{target.y:F1}) " +
                          $"hit {hit.Value.Tile.physicsType}";
                return false;
            }

            TelekinesisTrace.Log($"TryGrab (loot): line of sight clear over {rayDist:F1}px");
            return true;
        }

        /// <summary>
        /// The point a telekinesis distance is measured to: the object's AABB centre.
        ///
        /// <para><b>Deliberately not <c>position</c>.</b> <c>position</c> is the object's <i>bottom</i> --
        /// <c>GetApproximateBounds</c> builds <c>Rect(x - w/2, y, w, h)</c> and <c>Rect.y</c> is the
        /// bottom edge in a y-up world. The filter and the hold step use the centre, and so does AS3: the
        /// scan is <c>(celX - obj.X)² + (celY - (obj.Y - obj.scY/2))²</c> with <c>Y2 = Y</c> the bottom
        /// (<c>Box.as:171</c>), so <c>Y - scY/2</c> is the vertical middle. Changing this to the top or
        /// the bottom moves every telekinesis distance by half the object's height.</para>
        /// </summary>
        private static string _heldObjectIdOrName(UnitController unit)
        {
            if (unit == null) return "(unit)";
            return unit.Definition != null && !string.IsNullOrEmpty(unit.Definition.id)
                ? unit.Definition.id
                : unit.name;
        }

        private static Vector2 ReferencePoint(ObjectInstance obj)
        {
            return obj == null ? Vector2.zero : obj.GetApproximateBounds().center;
        }

        /// <summary>
        /// Identifies a camera in a probe line, including its instance id, so two cameras that share a
        /// name (or a null) can still be told apart. See <c>Probe</c>'s [3b] block.
        /// </summary>
        private static string DescribeCameraRef(Camera camera)
        {
            if (camera == null)
            {
                return "<NULL>";
            }

            return $"{camera.name} id={camera.GetInstanceID()} depth={camera.depth} enabled={camera.enabled}";
        }

        /// <summary>
        /// The [7c] deadzone analysis for one hold subject, given its centre.
        ///
        /// <para><b>Shared by the prop and the loot arm on purpose.</b> The nudge is the same function of
        /// the centre on both sides (<see cref="TelekinesisMath.HoldAccelStep"/> against
        /// <see cref="TelekinesisMath.Deadzone"/>), so two copies would be two places for the advice to
        /// drift apart -- and the advice is the whole point of the block. A cursor parked inside the
        /// deadzone, or below the centre of something resting on the floor, produces "grabbed, holding,
        /// and inert", which is correct behaviour that reads exactly like a bug.</para>
        /// </summary>
        private static void AppendDeadzoneAnalysis(StringBuilder sb, string label,
                                                   Vector2 subjectCenter, Vector2 cursor)
        {
            float speedCap = TelekinesisMath.PerFrameVelocityToPerSecond(TelekinesisMath.PlayerTeleSpeed);
            float accel = TelekinesisMath.PerFrameAccelToPerSecondSquared(TelekinesisMath.PlayerTeleAccel);
            float nudgeX = TelekinesisMath.HoldAccelStep(subjectCenter.x, cursor.x, 0f, speedCap, accel, TelekinesisMath.Deadzone);
            float nudgeY = TelekinesisMath.HoldAccelStep(subjectCenter.y, cursor.y, 0f, speedCap, accel, TelekinesisMath.Deadzone);

            sb.AppendLine($"[7c] deadzone : {label} centre=({subjectCenter.x:F1},{subjectCenter.y:F1})  " +
                          $"cursor=({cursor.x:F1},{cursor.y:F1})  deadzone=+/-{TelekinesisMath.Deadzone:F0}px");
            sb.AppendLine($"    nudge    : x={(nudgeX > 0f ? "+" : nudgeX < 0f ? "-" : "0")}  " +
                          $"y={(nudgeY > 0f ? "+ (UP)" : nudgeY < 0f ? "- (DOWN)" : "0")}   " +
                          $"(to lift this object the cursor must be above its centre by more than " +
                          $"{TelekinesisMath.Deadzone:F0}px, i.e. y > {subjectCenter.y + TelekinesisMath.Deadzone:F1})");

            if (nudgeX == 0f && nudgeY == 0f)
            {
                sb.AppendLine("    !! The cursor is INSIDE the deadzone on BOTH axes, so the hold applies no nudge at");
                sb.AppendLine("       all and the object is inert BY DESIGN. Move the cursor more than 15 px away from");
                sb.AppendLine("       its centre and it will follow.");
            }
            else if (nudgeY < 0f)
            {
                sb.AppendLine("    NOTE: the cursor is BELOW the object's centre, so the hold is pushing it DOWN -- into");
                sb.AppendLine("          the floor it is already resting on, which refuses. Nothing can move. Aim above");
                sb.AppendLine("          the centre to lift it. AS3 behaves the same way (UnitPlayer.as:1254-1262).");
            }
        }

        private string DescribeCandidates(RoomInstance room, Vector2 cursorPx, float maxTeleMassa)
        {
            IReadOnlyList<ObjectInstance> objects = room.ObjectPhysicsLayer.DynamicObjects;
            if (objects == null || objects.Count == 0)
            {
                return "    (the physics layer holds NO dynamic objects at all -- nothing registered for this room)";
            }

            // Measure to the SAME point the filter uses -- GetApproximateBounds().center -- not to
            // `position`. `position` is the object's BOTTOM (Rect.y is the bottom edge in y-up), so a
            // cursor aimed at the middle of a 40 px crate is 20 px further away here than the filter
            // sees it. Printing a different metric than the filter uses is how a correct filter got
            // blamed for a failed grab.
            //
            // The centre is also what AS3 measures to: the scan uses `celY - (obj.Y - obj.scY/2)` and
            // `Y2 = Y` is the bottom (`Box.as:171`), so `Y - scY/2` is half the height above the
            // bottom -- the vertical middle. This matches; do not "fix" it to the top or the bottom.
            var ordered = new List<ObjectInstance>(objects);
            ordered.Sort((a, b) =>
                (ReferencePoint(a) - cursorPx).sqrMagnitude.CompareTo(
                    (ReferencePoint(b) - cursorPx).sqrMagnitude));

            var sb = new StringBuilder();
            int shown = 0;
            foreach (ObjectInstance obj in ordered)
            {
                if (obj == null) continue;

                Vector2 reference = ReferencePoint(obj);
                float dCursor = Mathf.Sqrt((reference - cursorPx).sqrMagnitude);
                string reject =
                    !obj.isActive ? "REJECT inactive" :
                    !obj.IsLiftable() ? $"REJECT not liftable (capability={obj.GetResolvedPhysicalCapability()})" :
                    obj.IsHeldByTelekinesis() ? "REJECT already held" :
                    obj.GetAs3Massa() > maxTeleMassa ? $"REJECT too heavy ({obj.GetAs3Massa():F3} > {maxTeleMassa:F3})" :
                    dCursor > 50f ? $"REJECT too far from cursor ({dCursor:F1}px > 50)" :
                    "ACCEPTABLE";

                sb.AppendLine(
                    $"    {obj.objectId,-14} at ({obj.position.x,7:F1},{obj.position.y,7:F1})  " +
                    $"d(cursor)={dCursor,7:F1}px  massa={obj.GetAs3Massa(),8:F3}  stay={obj.IsAtRest()}  -> {reject}");

                if (++shown >= 12)
                {
                    sb.AppendLine($"    ... ({ordered.Count - shown} more not shown)");
                    break;
                }
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// A dump of everything <see cref="TryGrab"/> looks at, in the order it tests it, without
        /// pressing anything. Console: <c>tele probe</c>.
        ///
        /// <para><b>Why a probe and not just the trace.</b> "I press Q and nothing happens" has four
        /// unrelated causes that are indistinguishable from the outside: the key never arrives, the room
        /// is null, the cursor is nowhere near a prop, or one specific gate term refuses. Each is a
        /// separate numbered line below, and the last line names the verdict — so the report itself
        /// identifies the broken link instead of requiring another round of guessing.</para>
        /// </summary>
        public string Probe()
        {
            // The recorder sits on THIS side of the call so that every early return inside ProbeCore is
            // captured too -- an early return is exactly the interesting case, and it is the one a
            // wrapper added at the end of the method would miss.
            string report = ProbeCore();
            TelekinesisRecorder.Write("[PROBE]\n" + report);
            return report;
        }

        private string ProbeCore()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== telekinesis probe ===");
            sb.AppendLine($"trace        : {(TelekinesisTrace.Enabled ? "ON" : "OFF -- run `tele on` for the live per-press trace")}");
            sb.AppendLine($"component    : enabled={enabled}  activeInHierarchy={gameObject.activeInHierarchy}");

            RoomInstance room = CurrentRoom;
            string source = _currentRoom != null
                ? "SetRoom (a TEST SEAM -- gameplay must use SetLandMap)"
                : (_landMap != null ? "LandMap (correct)" : "none");
            sb.AppendLine($"[1] room     : {(room == null ? "<NULL>" : room.id)}   via {source}");
            if (room == null)
            {
                sb.AppendLine("    STOP. With no room nothing can ever be grabbed. MapBridge.SpawnPlayer must");
                sb.AppendLine("    call SetLandMap; look for '[MapBridge] Telekinesis connected to LandMap' or");
                sb.AppendLine("    its warning in the log.");
                return sb.ToString();
            }

            RoomObjectPhysicsLayer layer = room.ObjectPhysicsLayer;
            sb.AppendLine($"    layer    : {(layer == null ? "<NULL>" : "present")}   dynamicObjects={(layer != null ? layer.DynamicObjectCount : 0)}");
            if (layer == null)
            {
                sb.AppendLine("    STOP. The room has no physics layer, so it holds no grabbable props.");
                return sb.ToString();
            }

            // [1b] The room heartbeat, sampled twice.
            //
            // A grab can succeed and still move nothing, because moving a held prop is done by
            // RoomObjectPhysicsLayer.StepHeldObject -- driven by RoomInstance.Update, which itself
            // early-returns when the room is inactive. The hold tick in this component only writes a
            // target; it never moves anything. So "the trace says SUCCEEDED and the box sits still" has
            // two causes that look identical from outside -- the hold was refused, or the room is not
            // stepping -- and they need opposite fixes. One counter, read twice, separates them: run
            // `tele probe`, wait a second, run it again, and read `sinceLastProbe`. Zero ticks with the
            // game running is the answer.
            int ticksNow = layer.TickCount;
            float sampleTime = UnityEngine.Time.realtimeSinceStartup;
            string sinceLast = _lastProbeTickCount < 0
                ? "(first sample -- run `tele probe` again in a second to measure)"
                : $"{ticksNow - _lastProbeTickCount} ticks in {sampleTime - _lastProbeTime:F2}s";
            sb.AppendLine($"[1b] heartbeat: room.isActive={room.isActive}  layer.TickCount={ticksNow}  " +
                          $"lastDt={layer.LastTickDeltaTime:F4}s  layerObjectsAtLastTick={layer.LastTickDynamicObjectCount}  " +
                          $"sinceLastProbe: {sinceLast}");
            if (_lastProbeTickCount >= 0 && ticksNow == _lastProbeTickCount)
            {
                sb.AppendLine("    !! The room has NOT stepped the physics layer since the previous probe. Nothing");
                sb.AppendLine("       inside the room can move -- not the props, and not a held one. If room.isActive");
                sb.AppendLine("       is false above, that is the cause: RoomInstance.Update returns before the");
                sb.AppendLine("       physics layer is ever reached, so nothing activated the room");
                sb.AppendLine("       (RoomStreamingManager.ActivateRoom). If isActive is true, the heartbeat itself");
                sb.AppendLine("       is not being driven -- check for '[GameLoopManager] Room heartbeat attached to");
                sb.AppendLine("       SimLoop' and note that with SimTickRoom on, the per-frame path stands down.");
            }
            _lastProbeTickCount = ticksNow;
            _lastProbeTime = sampleTime;

            // [1c] What the last Q press actually did. This is the link that `tele on` covers only if
            // the reader copies the console faithfully -- the unconditional `Q PRESSED` line sits above
            // it, so an abridged paste loses the context and looks exactly like a missing line. Read
            // here, it cannot be lost.
            sb.AppendLine($"[1c] last Q  : {_lastKeyPress}   (total presses since load: {_qPressCount})");
            sb.AppendLine($"    grab     : {_lastGrabOutcome}");
            if (_qPressCount > 0 && _heldObject == null)
            {
                sb.AppendLine("    NOTE: the last press left NOTHING held. Either the grab was refused (its");
                sb.AppendLine("          reason is named in the [tele] trace and reproduced by [4]-[6] below), or");
                sb.AppendLine("          it grabbed and something released it -- a second Q press toggles it off,");
                sb.AppendLine("          and the action key / right-click DROPS it while throwForce is 0.00 (see");
                sb.AppendLine("          [2]: an unskilled throw is a drop in place, AS3 Pers.as:237).");
            }

            CharacterStats stats = Stats;
            sb.AppendLine($"[2] stats    : {(stats == null ? "<NULL>" : "present")}");
            if (stats == null)
            {
                sb.AppendLine("    STOP. No CharacterStats on or above this GameObject.");
                return sb.ToString();
            }

            sb.AppendLine($"    maxTeleMassa={stats.MaxTeleMassa:F3}  teleDist={stats.TeleDist:F0} ({Mathf.Sqrt(stats.TeleDist):F1}px)  " +
                          $"telePorog={stats.TelePorog:F2}  teleMult={stats.TeleMult:F2}  " +
                          $"throwForce={stats.ThrowForce:F2}  telemaster={stats.Telemaster}");
            sb.AppendLine($"    budgetMana={stats.MagicMana:F1} / {stats.MaxMagicMana:F0}   (a grab needs >= {TelekinesisMath.MinManaToGrab:F0})   " +
                          $"organManaHp={stats.manaHp:F1}  infiniteMana={InfiniteMana}");
            if (stats.MagicMana < TelekinesisMath.MinManaToGrab && !InfiniteMana)
            {
                sb.AppendLine("    !! THE MAGIC BUDGET IS BELOW THE GRAB FLOOR. This pool DOES regenerate --");
                sb.AppendLine("       PlayerManaTicker adds recMana * shtrManaRes per tick whenever nothing is held,");
                sb.AppendLine("       so the grab recovers on its own. If it is still refused after several");
                sb.AppendLine("       seconds, the ticker is not registered (check 'mana tick' in the console).");
                sb.AppendLine("       This is CharacterStats.MagicMana == AS3 Unit.mana -- NOT manaHp, which is");
                sb.AppendLine("       the wound organ printed above and is not what the grab gate reads.");
            }

            UpdateCursorPositionIfNeeded();
            Vector2 cursor = _cursorRoomLocalPixels;
            Vector2 feet = GetPlayerPositionPixels();
            Vector2 eye = feet + new Vector2(0f, TelekinesisMath.PlayerEyeHeightPixels);
            // Label the space explicitly. The cursor and the feet are ROOM-LOCAL (that is the space the
            // props live in), and printing them without saying so is how a 1920 px room-origin offset
            // went unnoticed for a whole debugging session: the numbers looked like a range problem.
            Vector2 roomOriginPx = CurrentRoomOriginPixels();
            Vector2 eyeWorld = eye + roomOriginPx;
            sb.AppendLine($"[3] cursor   : ({cursor.x:F1},{cursor.y:F1}) px  ROOM-LOCAL  " +
                          $"(world ({cursor.x + roomOriginPx.x:F1},{cursor.y + roomOriginPx.y:F1}))   source=" +
                          $"{(_cursorSetExternally ? "external (PlayerController.HandleMovementInput)" : "camera fallback inside this component")}");
            sb.AppendLine($"    roomOrigin=({roomOriginPx.x:F1},{roomOriginPx.y:F1}) px  landPosition={room?.landPosition}");
            sb.AppendLine($"    feet     : ({feet.x:F1},{feet.y:F1}) px  ROOM-LOCAL    eye=({eye.x:F1},{eye.y:F1}) px");
            if (_cursorSetExternally && cursor == Vector2.zero)
            {
                sb.AppendLine("    !! The cursor is exactly (0,0) AND was set externally. That is the signature");
                sb.AppendLine("       of PlayerController forwarding a zero placeholder because its camera was");
                sb.AppendLine("       null -- which also disables this component's own fallback. No grab can work.");
            }

            // [3b] The projection itself. This block exists because "[3] cursor is nowhere near the box"
            // has two completely different causes that look identical from the outside: the projection
            // is wrong, or the box is not on screen where the player thinks it is. Printing the camera's
            // real state, the mouse in screen space, AND each prop's screen position separates them.
            Camera cam = _mainCamera != null ? _mainCamera : Camera.main;
            Camera mainCam = Camera.main;
            sb.AppendLine($"[3b] camera  : _mainCamera={DescribeCameraRef(_mainCamera)}   Camera.main={DescribeCameraRef(mainCam)}");
            if (_mainCamera != null && mainCam != null && !ReferenceEquals(_mainCamera, mainCam))
            {
                sb.AppendLine("    !! MISMATCH: this component projects with a DIFFERENT camera than Camera.main.");
                sb.AppendLine("       Anything else in the project that uses Camera.main is looking at a different");
                sb.AppendLine("       frustum, so the cursor and the rendered scene disagree.");
            }

            if (cam == null)
            {
                sb.AppendLine("    !! NO CAMERA AT ALL -- the cursor cannot be projected, so no grab can ever hit.");
            }
            else
            {
                Transform ct = cam.transform;
                sb.AppendLine($"    orthographic={cam.orthographic}  orthoSize={cam.orthographicSize:F2}  fov={cam.fieldOfView:F1}  " +
                              $"pos=({ct.position.x:F3},{ct.position.y:F3},{ct.position.z:F3})");
                sb.AppendLine($"    screen   = {Screen.width} x {Screen.height}   mouseRaw=({Input.mousePosition.x:F1},{Input.mousePosition.y:F1},{Input.mousePosition.z:F1})   mousePresent={Input.mousePresent}");

                Vector3 probeScreen = Input.mousePosition;
                float zUsed = probeScreen.z;
                if (!cam.orthographic)
                {
                    zUsed = -ct.position.z;
                    probeScreen.z = zUsed;
                }

                Vector3 probeWorld = cam.ScreenToWorldPoint(probeScreen);
                sb.AppendLine($"    proj     : z passed={zUsed:F3}   (orthographic => x/y ignore z)");
                sb.AppendLine($"    mouseWorld = ({probeWorld.x:F3},{probeWorld.y:F3}) units  =>  ({probeWorld.x * TileQueryConstants.UnitToPixel:F1},{probeWorld.y * TileQueryConstants.UnitToPixel:F1}) px");

                // The decisive comparison: where each prop is ON SCREEN. Put the mouse on a box you can
                // see and read its screen coords here -- if mouseRaw is not near them, the box you are
                // aiming at is not the box this system thinks it is.
                sb.AppendLine("    props on screen (put the mouse on a visible box and compare with mouseRaw):");
                foreach (ObjectInstance probeObj in layer.DynamicObjects)
                {
                    if (probeObj == null) { continue; }

                    // `position` is ROOM-LOCAL, so the room origin has to go back on before asking the
                    // camera where this prop is on screen. Skipping that would make this diagnostic
                    // itself lie by exactly the offset it exists to detect.
                    Vector3 worldPos = WorldCoordinates.PixelToUnity(
                        WorldCoordinates.RoomLocalToWorld(probeObj.position, room));
                    Vector3 screenPos = cam.WorldToScreenPoint(worldPos);
                    sb.AppendLine(
                        $"      {probeObj.objectId,-14} localPx=({probeObj.position.x,7:F1},{probeObj.position.y,7:F1})" +
                        $"  ->  screen=({screenPos.x,7:F1},{screenPos.y,7:F1})  inFront={screenPos.z > 0f}");
                }
            }

            sb.AppendLine($"[4] candidates ({layer.DynamicObjectCount} in the layer, nearest to cursor first)");
            sb.AppendLine(DescribeCandidates(room, cursor, stats.MaxTeleMassa));
            sb.AppendLine("    floor loot in this room (the other half of AS3's single `loc.firstObj` scan --");
            sb.AppendLine("    `Loot extends Obj`, so a cogwheel is a telekinesis target exactly like a crate):");
            sb.Append(DescribeLootCandidates(room, cursor, stats.MaxTeleMassa));
            sb.AppendLine();

            // [5]/[6] -- the candidate, reported by whichever HALF of the scan produced it.
            //
            // This block used to search props only, and returned "VERDICT: TryGrab would REFUSE at the
            // candidate search" the moment no prop was in range. With loot in the scan that verdict is
            // simply false: a cogwheel under the cursor is a candidate, `TryGrab` takes it, and the
            // probe would have said the grab was impossible. A diagnostic that contradicts the code it
            // diagnoses is worse than no diagnostic, because the next session believes it.
            //
            // So both halves are searched here, with the SAME nearest-wins tie-break `TryGrab` uses,
            // and the winner is the one reported. The two halves keep separate reports because their
            // gate inputs differ in one place that matters: `celDist` is measured to the prop's
            // `position` (its bottom) and to the pickup's `BottomRoomLocalPixels` (its origin, also its
            // bottom) -- never to the centre the cursor filter uses.
            const float MaxCursorDistancePixels = 50f;
            bool hasProp = layer.TryFindTelekineticCandidate(
                cursor, MaxCursorDistancePixels, stats.MaxTeleMassa, out ObjectInstance candidate);
            WorldItemPickup lootCandidate = FindLootCandidate(
                room, cursor, MaxCursorDistancePixels, stats.MaxTeleMassa);

            if (hasProp && lootCandidate != null)
            {
                float propGap = (ReferencePoint(candidate) - cursor).sqrMagnitude;
                float lootGap = (lootCandidate.CentreRoomLocalPixels - cursor).sqrMagnitude;
                sb.AppendLine($"    tie-break: prop {candidate.objectId} at {Mathf.Sqrt(propGap):F1}px vs " +
                              $"loot {lootCandidate.ItemId} at {Mathf.Sqrt(lootGap):F1}px -> " +
                              $"{(lootGap < propGap ? "LOOT wins (it is the nearer of the two)" : "prop wins (it is the nearer of the two)")}");
                if (lootGap < propGap)
                {
                    hasProp = false;
                    candidate = null;
                }
                else
                {
                    lootCandidate = null;
                }
            }

            if (!hasProp && lootCandidate == null)
            {
                sb.AppendLine($"[5] gate     : NO candidate within {MaxCursorDistancePixels:F0}px of the cursor, in EITHER half -- the props are listed above [4] and the floor loot under it, each with the term that rejected it.");
                sb.AppendLine("VERDICT: TryGrab would REFUSE at the candidate search.");
                return sb.ToString();
            }

            if (lootCandidate != null)
            {
                Vector2 lootCentre = lootCandidate.CentreRoomLocalPixels;
                Vector2 lootBottom = lootCandidate.BottomRoomLocalPixels;
                float lootDistSq = (lootBottom - feet).sqrMagnitude;
                bool lootLiftable = lootCandidate.IsLiftable;
                float lootMassa = lootCandidate.GetAs3Massa();
                bool lootGate = TelekinesisMath.CanGrab(true, lootLiftable, lootDistSq, stats.TeleDist,
                                                        lootMassa, stats.MaxTeleMassa, stats.MagicMana);

                sb.AppendLine($"[5] candidate: LOOT {lootCandidate.ItemId} x{lootCandidate.Quantity}   (the pickup half of the scan)");
                sb.AppendLine($"    centre=({lootCentre.x:F1},{lootCentre.y:F1})  bottom=({lootBottom.x:F1},{lootBottom.y:F1})  " +
                              $"d(cursor)={(lootCentre - cursor).magnitude:F1}px  d(feet->bottom)={Mathf.Sqrt(lootDistSq):F1}px");
                sb.AppendLine($"    levitPoss = {lootLiftable}   (Loot.as:10 inherits Obj.levitPoss, Obj.as:32)");
                sb.AppendLine($"    distSq    = {lootDistSq:F0}  <= teleDist {stats.TeleDist:F0} ?  {lootDistSq <= stats.TeleDist}   (measured to the BOTTOM, not the centre)");
                sb.AppendLine($"    massa     = {lootMassa:F3}  <= maxTeleMassa {stats.MaxTeleMassa:F3} ?  {lootMassa <= stats.MaxTeleMassa}   (Loot.as:81)");
                sb.AppendLine($"    budgetMana = {stats.MagicMana:F1}  >= {TelekinesisMath.MinManaToGrab:F0} ?  {stats.MagicMana >= TelekinesisMath.MinManaToGrab}");
                if (!lootGate)
                {
                    sb.AppendLine("VERDICT: TryGrab would REFUSE at the gate -- the term marked 'False' above is the one.");
                    return sb.ToString();
                }

                if (stats.Telemaster == 0)
                {
                    if (!LootLineOfSightClear(lootCandidate, eyeWorld, roomOriginPx, out string lootBlocked))
                    {
                        sb.AppendLine($"[6] LOS      : BLOCKED -- {lootBlocked}");
                        sb.AppendLine("VERDICT: TryGrab would REFUSE at line of sight.");
                        return sb.ToString();
                    }

                    sb.AppendLine($"[6] LOS      : telemaster=0 so the ray runs: eye -> loot centre over " +
                                  $"{(lootCentre - eye).magnitude:F1}px : clear");                }
                else
                {
                    sb.AppendLine($"[6] LOS      : not tested (telemaster={stats.Telemaster} bypasses it, UnitPlayer.as:1792)");
                }
            }
            else
            {
                sb.AppendLine($"[5] candidate: {candidate.objectId} at ({candidate.position.x:F1},{candidate.position.y:F1})");
                float distSq = (candidate.position - feet).sqrMagnitude;
                bool liftable = candidate.IsLiftable();
                float massa = candidate.GetAs3Massa();
                bool gate = TelekinesisMath.CanGrab(true, liftable, distSq, stats.TeleDist,
                                                    massa, stats.MaxTeleMassa, stats.MagicMana);
                sb.AppendLine($"    levitPoss = {liftable}   (capability={candidate.GetResolvedPhysicalCapability()}, supportsTelekinesis={candidate.SupportsTelekinesis()})");
                sb.AppendLine($"    distSq    = {distSq:F0}  <= teleDist {stats.TeleDist:F0} ?  {distSq <= stats.TeleDist}");
                sb.AppendLine($"    massa     = {massa:F3}  <= maxTeleMassa {stats.MaxTeleMassa:F3} ?  {massa <= stats.MaxTeleMassa}");
                sb.AppendLine($"    budgetMana = {stats.MagicMana:F1}  >= {TelekinesisMath.MinManaToGrab:F0} ?  {stats.MagicMana >= TelekinesisMath.MinManaToGrab}");
                if (!gate)
                {
                    sb.AppendLine("VERDICT: TryGrab would REFUSE at the gate -- the term marked 'False' above is the one.");
                    return sb.ToString();
                }

                if (stats.Telemaster == 0)
                {
                    ITileQueryService query = ResolveTileQuery();
                    if (query == null)
                    {
                        sb.AppendLine("[6] LOS      : SKIPPED -- no tile query could be derived from the room (the ray would have run).");
                    }
                    else
                    {
                        Vector2 center = candidate.GetApproximateBounds().center;
                        Vector2 centerWorld = center + roomOriginPx;
                        Vector2 delta = centerWorld - eyeWorld;
                        float len = delta.magnitude;
                        string blockedBy = null;
                        if (len > 1e-4f)
                        {
                            var hit = query.Raycast(eyeWorld, delta / len, len);
                            if (hit.HasValue && hit.Value.Tile != null)
                            {
                                blockedBy = hit.Value.Tile.physicsType.ToString();
                            }
                        }

                        sb.AppendLine($"[6] LOS      : telemaster=0 so the ray runs: eye -> ({centerWorld.x:F1},{centerWorld.y:F1}) over {len:F1}px : " +
                                      (blockedBy != null ? $"BLOCKED by {blockedBy}" : "clear"));
                        if (blockedBy != null)
                        {
                            sb.AppendLine("VERDICT: TryGrab would REFUSE at line of sight.");
                            return sb.ToString();
                        }
                    }
                }
                else
                {
                    sb.AppendLine($"[6] LOS      : not tested (telemaster={stats.Telemaster} bypasses it, UnitPlayer.as:1792)");
                }
            }

            // [7] The hold, as its integrator sees it.
            //
            // `_heldObject` non-null while isHeldByTelekinesis reads false is the signature of a hold
            // that was never accepted or was cleared afterwards -- the state that reads from the outside
            // as "the grab succeeded but nothing moves". The target and velocity here are the two values
            // StepHeldObject consumes, so a target that follows the cursor while velocity stays (0,0)
            // and position never changes means the step is not running, which [1b] confirms.
            //
            // Loot is reported in the SAME block rather than a separate one, because the question the
            // block answers ("is anything held, and is it being driven?") is the same question. What
            // differs is the witness: a prop's hold state lives on the layer's dynamic state, a
            // pickup's lives on the MonoBehaviour. Reading only `_heldObject` here reported
            // "<none> (nothing is held right now)" while a cogwheel was in the air -- the exact
            // failure this block exists to prevent, reintroduced for the new target type.
            MapObjectDynamicStateData heldState = _heldObject?.runtimeState?.dynamicState;
            string heldDescription =
                _heldObject != null ? _heldObject.objectId + "   (LIVE, prop -- integrator: RoomObjectPhysicsLayer)" :
                _heldUnit != null ? _heldObjectIdOrName(_heldUnit) + "   (LIVE, unit -- integrator: UnitController)" :
                _heldThrown != null ? _heldThrown.name + "   (LIVE, thrown -- integrator: ThrownObject.SimTick)" :
                LootHeld ? $"{_heldLoot.ItemId} x{_heldLoot.Quantity}   (LIVE, floor loot -- integrator: WorldItemPickup.LevitateTick)" :
                "<none> (nothing is held right now)";
            sb.AppendLine($"[7] held     : {heldDescription}");
            if (_heldObject != null)
            {
                sb.AppendLine($"    pos=({_heldObject.position.x:F1},{_heldObject.position.y:F1})  " +
                              $"isHeldByTelekinesis={_heldObject.IsHeldByTelekinesis()}  " +
                              $"isDynamic={heldState?.isDynamic}  " +
                              $"hasTarget={heldState?.hasTelekineticTarget}  " +
                              $"target=({heldState?.telekineticTarget.x:F1},{heldState?.telekineticTarget.y:F1})  " +
                              $"vel=({heldState?.velocity.x:F1},{heldState?.velocity.y:F1})");
            }
            else if (LootHeld)
            {
                // `IsHeldByTelekinesis` is the pickup's own `_levitating`; `IsLiftable` is `_levitPoss`,
                // which the oracle clears on magnet/take (`Loot.as:304,316`) but NOT on a throw. A
                // levitating=true / liftable=false pair is therefore legitimate mid-throw, not a bug.
                Vector2 lootCentre = _heldLoot.CentreRoomLocalPixels;
                Vector2 lootBottom = _heldLoot.BottomRoomLocalPixels;
                sb.AppendLine($"    centre=({lootCentre.x:F1},{lootCentre.y:F1})  bottom=({lootBottom.x:F1},{lootBottom.y:F1})  " +
                              $"isHeldByTelekinesis={_heldLoot.IsHeldByTelekinesis}  levitPoss={_heldLoot.IsLiftable}  " +
                              $"massa={_heldLoot.GetAs3Massa():F3}  falling={_heldLoot.IsFalling}");
                sb.AppendLine("    !! The pickup integrates this hold ITSELF, on its own fixed 30 Hz accumulator.");
                sb.AppendLine("       A [1b] layerTickCount that never moves does NOT explain a loot that will not");
                sb.AppendLine("       follow -- the room's layer is not in that path at all. Use [7a]'s target");
                sb.AppendLine("       writes and [7c]'s nudge instead.");
            }

            if (_heldObject != null || LootHeld)
            {
                sb.AppendLine("    Note: while something is held, pressing Q again DROPS it -- release before the next grab.");
            }

            // [7a] Post-mortem of the last hold, whether or not it is still alive.
            //
            // The natural sequence is grab -> watch nothing happen -> press Q again (which DROPS the
            // prop) -> type `tele probe`. At that moment `_heldObject` is null, so a [7] that reads only
            // the live hold reports "<none>" on the one run that actually had the evidence in hand.
            // These counters survive the drop and answer the decisive question directly: did
            // `UpdateHold` run at all while the object was held?
            //
            // If it did not, the target stayed frozen at whatever the grab wrote -- `TrySetTelekineticHold`
            // for a prop, `TryBeginTelekineticHold` for a pickup -- the grab-time cursor -- and a grab-time
            // cursor that happens to sit inside the 15 px deadzone means the object can never move, no
            // matter where the player aims afterwards. That is a completely different bug from "the cursor
            // is in the wrong place now", and the two look identical from the screen.
            //
            // `_holdManaDrained` is NOT a witness that the tick ran, and an earlier revision wrongly used
            // it as one. The drain is legitimately zero whenever infinite mana is on, and also whenever
            // `massa <= telePorog` -- "a light object costs nothing to hold" is the oracle's own rule
            // (UnitPlayer.as:1807-1813). `_holdUpdateTicks` counts reaching the drain LINE, which is the
            // fact that actually distinguishes "ran" from "did not run".
            //
            // The counters are shared by both arms because both arms reach the drain through
            // `UpdateHold` (which routes to `UpdateLootHold`), so the same number means the same thing in
            // both cases. What the counters CANNOT say is which integrator was supposed to consume the
            // target afterwards -- that is the `integrator` term on the [7a] line, and it decides which
            // file to open next.
            sb.AppendLine($"[7a] last hold: {_lastHeldObjectId}");
            // Kept as a local rather than inlined into the interpolation: `_lastHoldWasLoot` inside a
            // string literal is invisible to the source lints, and the lint that pins this line is the
            // only thing that can catch the two halves being reported by one integrator's name.
            string integrator = _lastHoldWasLoot
                ? "WorldItemPickup.LevitateTick (the pickup's own Update, fixed 30 Hz)"
                : _lastHoldWasThrown
                    ? "ThrownObject.SimTick (the throw's own sim tick, fixed 30 Hz)"
                    : _lastHoldWasUnit
                        ? "UnitController (velocity + levitation damping)"
                        : "RoomObjectPhysicsLayer (the room's tick)";
            sb.AppendLine($"    integrator : {integrator}");
            sb.AppendLine($"    UpdateHold : entered={_holdEntryTicks}  reached-the-drain={_holdUpdateTicks}  " +
                          $"target writes={_holdTargetWrites}  mana drained={_holdManaDrained:F1}");
            if (_lastHeldObjectId != "(nothing has been held yet)")
            {
                sb.AppendLine($"    target     : first=({_holdFirstTarget.x:F1},{_holdFirstTarget.y:F1})  " +
                              $"last=({_holdLastTarget.x:F1},{_holdLastTarget.y:F1})");
            }

            bool heldSomething = _lastHeldObjectId != "(nothing has been held yet)";
            if (heldSomething && _holdEntryTicks == 0)
            {
                sb.AppendLine("    !! ENTERED 0 TIMES for the last hold. This component's Update never called UpdateHold");
                sb.AppendLine("       while the object was held, so the target was never refreshed and stayed frozen at");
                sb.AppendLine("       the cursor the grab wrote (TrySetTelekineticHold for a prop, TryBeginTelekineticHold");
                sb.AppendLine("       for a pickup). If that cursor sat inside the 15 px deadzone of the centre, the");
                sb.AppendLine("       object can NEVER move, however the player aims afterwards. Check [1c] above: if it");
                sb.AppendLine("       says the last press was 'holding X -> DROPPED it', the hold survived across presses,");
                sb.AppendLine("       so this counter cannot be 0 and something else is wrong with this report.");
            }
            else if (heldSomething && _holdEntryTicks > 0 && _holdUpdateTicks == 0)
            {
                sb.AppendLine("    !! Entered UpdateHold but never reached the drain. Something between the entry");
                sb.AppendLine("       counter and the mana line returns every frame -- the only `return` there is");
                sb.AppendLine("       MustDrop, which DROPS the prop. Look for a '[tele] DROPPED' line naming the term.");
            }
            else if (heldSomething && _holdUpdateTicks > 0 && _holdManaDrained <= 0f)
            {
                sb.AppendLine("    NOT a bug -- the hold tick ran and drained nothing, which is expected here:");
                sb.AppendLine($"      infiniteMana={InfiniteMana} (if true the drain is skipped by design), and");
                sb.AppendLine("      HoldManaDrain returns 0 when massa <= telePorog (a light prop is free to hold).");
                sb.AppendLine("    Do NOT read an unchanged mana value as 'the hold tick never ran'.");
            }

            // [7c] Would the hold move this object RIGHT NOW, from where the cursor actually is?
            //
            // A held object only accelerates when the cursor is MORE than 15 px outside its centre on some
            // axis (UnitPlayer.as:1247-1262), and it can only travel where the tiles allow. A cursor
            // parked in the lower half of a box that is resting on the floor therefore produces
            // "grabbed, holding, and never moves" -- correct behaviour that reads exactly like a bug.
            // Printing the nudge the controller would apply removes that ambiguity.
            //
            // The order is live-before-stale and prop-before-loot: a LIVE hold is always the subject when
            // there is one, because that is what the player is looking at. Only when nothing is live does
            // the post-mortem reference get analysed, which is the `grab -> drop -> probe` case this
            // block was written for.
            if (_heldObject != null && !_heldObject.IsDestroyed())
            {
                AppendDeadzoneAnalysis(sb, _heldObject.objectId,
                                       _heldObject.GetApproximateBounds().center, cursor);
            }
            else if (LootHeld && _heldLoot != null)
            {
                AppendDeadzoneAnalysis(sb, "LOOT " + _heldLoot.ItemId,
                                       _heldLoot.CentreRoomLocalPixels, cursor);
            }
            else if (_heldThrown != null)
            {
                AppendDeadzoneAnalysis(sb, "THROWN " + _heldThrown.name,
                                       _heldThrown.RoomLocalPosition(CurrentRoomOriginPixels()), cursor);
            }
            else if (_lastHeldObject != null && !_lastHeldObject.IsDestroyed())
            {
                AppendDeadzoneAnalysis(sb, _lastHeldObject.objectId,
                                       _lastHeldObject.GetApproximateBounds().center, cursor);
            }
            else if (_lastHeldLoot != null)
            {
                // A pickup that was TAKEN is destroyed, and Unity's == on a destroyed MonoBehaviour is
                // true, so this branch silently disappears for one -- which is correct: there is no
                // centre left to analyse.
                AppendDeadzoneAnalysis(sb, "LOOT " + _lastHeldLoot.ItemId,
                                       _lastHeldLoot.CentreRoomLocalPixels, cursor);
            }

            // [7b] Why a held prop did not move.
            //
            // "The grab succeeded and the box still sits still" has no observable inside the hold
            // path: `UpdateHold` writes a target, `StepHeldObject` integrates a velocity, and
            // `MoveWithCollision` then asks `HasCollision` about each sub-step. A refused sub-step
            // leaves the position untouched -- no error, no refusal, nothing in the trace -- so the
            // prop is frozen by a decision made three layers below anything that logs. The layer now
            // records the refused position on the held object's state, and this block names the tile
            // that refused it. That is the difference between "the mover is not running" ([1b]/[7])
            // and "the mover is running and being blocked" (here), which have opposite fixes.
            //
            // The comparison is room-local on both sides. `TileData.GetBounds()` is room-local, and
            // although `RoomInstance.CheckCollision` converts to world before testing, the room
            // origin is added to both the bounds and the tile there, so it cancels -- local-vs-local
            // is the same test.
            if (_heldObject != null && heldState != null && heldState.hasRejectedMove)
            {
                Vector2 refused = heldState.rejectedMoveCandidate;
                Vector2 heldSize = _heldObject.GetApproximatePixelSize();
                Rect heldBounds = new Rect(
                    refused.x - heldSize.x * 0.5f,
                    refused.y,
                    heldSize.x,
                    heldSize.y);

                sb.AppendLine($"[7b] blocked  : the last REFUSED move was " +
                              $"{(heldState.rejectedMoveVertical ? "VERTICAL" : "HORIZONTAL")} " +
                              $"-> room-local ({refused.x:F1},{refused.y:F1})  tick={heldState.rejectedMoveTick} " +
                              $"(layer now at {layer.TickCount})");
                sb.AppendLine($"    candidate AABB: x[{heldBounds.xMin:F1}..{heldBounds.xMax:F1}] " +
                              $"y[{heldBounds.yMin:F1}..{heldBounds.yMax:F1}]   size=({heldSize.x:F1},{heldSize.y:F1})");

                float roomW = room.width * WorldConstants.TILE_SIZE;
                float roomH = room.height * WorldConstants.TILE_SIZE;
                bool outside = heldBounds.xMin < 0f || heldBounds.yMin < 0f ||
                               heldBounds.xMax > roomW || heldBounds.yMax > roomH;
                if (outside)
                {
                    sb.AppendLine($"    !! OUT OF ROOM BOUNDS -- the room is {roomW:F0}x{roomH:F0} px and this AABB is not");
                    sb.AppendLine("       inside it. HasCollision refuses on that alone, before any tile is consulted.");
                }

                int btLeft = Mathf.FloorToInt(heldBounds.xMin / WorldConstants.TILE_SIZE);
                int btRight = Mathf.FloorToInt(heldBounds.xMax / WorldConstants.TILE_SIZE);
                int btBottom = Mathf.FloorToInt(heldBounds.yMin / WorldConstants.TILE_SIZE);
                int btTop = Mathf.FloorToInt(heldBounds.yMax / WorldConstants.TILE_SIZE);
                for (int ty = btBottom; ty <= btTop; ty++)
                {
                    for (int tx = btLeft; tx <= btRight; tx++)
                    {
                        TileData tile = room.GetTileAtCoord(new Vector2Int(tx, ty));
                        if (tile == null) { continue; }

                        Rect tileBounds = tile.GetBounds();
                        bool overlaps = heldBounds.Overlaps(tileBounds);
                        if (!overlaps && tile.physicsType != TilePhysicsType.Wall) { continue; }

                        sb.AppendLine($"      tile({tx},{ty}) {tile.physicsType,-9} " +
                                      $"x[{tileBounds.xMin:F1}..{tileBounds.xMax:F1}] y[{tileBounds.yMin:F1}..{tileBounds.yMax:F1}] " +
                                      $"overlaps={overlaps}" +
                                      (overlaps ? "   <-- this is the refusal" : ""));
                    }
                }

                sb.AppendLine("    A Wall tile that merely TOUCHES the body is enough: the port tests the whole");
                sb.AppendLine("    AABB, where AS3 probes only the leading edge (Box.as:1035-1141). An overlapping");
                sb.AppendLine("    tile here that the leading edge would not have reached is that divergence biting.");
            }

            sb.AppendLine("VERDICT: TryGrab would SUCCEED -- every gate above passed. If pressing Q still does");
            sb.AppendLine("         nothing, the remaining links are: (a) the key edge never reaching this component");
            sb.AppendLine("         (run `tele on` and look for '[tele] Q PRESSED'), (b) the hold being refused, which");
            sb.AppendLine("         now logs 'TryGrab FAILED at TrySetTelekineticHold' instead of a false SUCCEEDED, or");
            sb.AppendLine("         (c) the room not stepping -- read [1b] above and re-run this probe to get a tick delta.");
            return sb.ToString();
        }

        /// <summary>
        /// Throws the held object towards the cursor, consuming mana and applying impulse.
        /// AS3's <c>UnitPlayer.throwTele</c>.
        /// </summary>
        public bool TryThrow()
        {
            if (!IsHoldingObject)
            {
                return false;
            }

            // AS3 `UnitPlayer.as:1842-1846`: `if(pers.spellsPoss <= 0) { dropTeleObj(); return; }`.
            // A player whose mana organ is destroyed (trauma stage 4) drops rather than throws.
            if (Stats != null && Stats.spellsPoss <= 0)
            {
                Drop("spellsPoss <= 0");
                return true;
            }

            if (_heldThrown != null)
            {
                return TryThrowThrown();
            }

            if (_heldUnit != null)
            {
                return TryThrowUnit();
            }

            // ── The loot arm ────────────────────────────────────────────────────────────────────────
            //
            // `throwTele` is written over `teleObj` and never asks what it is (`UnitPlayer.as:1836-1887`):
            // direction from the object's centre, impulse scaled by `pers.throwForce`, cost
            // `massa * throwDmagic * allDManaMult`. A pickup's massa is 0.1, so the cost is 1/5 of a
            // crate's and the impulse — thrown by mass — sends it much further, which is why a thrown
            // cogwheel is a real action and not a curiosity.
            if (LootHeld)
            {
                return TryThrowLoot();
            }

            CharacterStats stats = Stats;
            RoomInstance room = CurrentRoom;
            if (stats == null || room == null || room.ObjectPhysicsLayer == null)
            {
                Drop($"throw could not resolve stats/room/layer (stats={stats != null} room={room != null})");
                return true;
            }

            float massa = _heldObject.GetAs3Massa();
            float throwForce = stats.ThrowForce;

            // With throwForce <= 0 (rank-0 default) AS3's ThrowCost is 0 and `norma(vec, 0)` emits a
            // zero vector, but the release STILL runs through throwTele's Box branch: `isThrow = true;
            // t_throw = 2;` and the existing momentum is preserved (`M-10`). No early Drop here.
            float cost = TelekinesisMath.ThrowCost(massa, throwForce, stats.ThrowDmagic, stats.AllDManaMult);

            // The BUDGET pool. AS3's throw spends `mana` (Unit.mana, 1000), not the mana organ —
            // `UnitPlayer.as:1856` is `if(_loc2_ <= mana)` against that same field.
            float currentMana = stats.MagicMana;

            Vector2 playerFeetPx = GetPlayerPositionPixels();
            Vector2 objCenterPx = _heldObject.GetApproximateBounds().center;
            Vector2 playerCenterPx = playerFeetPx + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);

            // In AS3 coordinates: +Y is down. In Unity coordinates: +Y is up.
            // Map into AS3 coordinates for ThrowImpulse:
            float as3ObjY = -objCenterPx.y;
            float as3PlayerY = -playerCenterPx.y;

            TelekinesisMath.ThrowImpulse(
                objCenterPx.x, as3ObjY, 0f,
                playerCenterPx.x, as3PlayerY, 0f,
                throwForce, currentMana, cost,
                out float as3ImpulseX, out float as3ImpulseY);

            // Convert back to Unity coordinates:
            float impulseX = as3ImpulseX;
            float impulseY = -as3ImpulseY;

            // Convert per-frame velocity (px/frame) to per-second (px/s)
            Vector2 releaseVelocity = new Vector2(
                TelekinesisMath.PerFrameVelocityToPerSecond(impulseX),
                TelekinesisMath.PerFrameVelocityToPerSecond(impulseY));

            // Deduct mana -- unless the debug infinite-mana switch is on. See the _abilities field:
            // the switch is a flag each spender must honour, and this is telekinesis' spender.
            //
            // BOTH pools move, with different scalars. AS3 UnitPlayer.as:1856-1866 spends the
            // BUDGET (`mana -= _loc2_`) and wounds the ORGAN (`pers.manaDamage(_loc2_ * throwDmanaMult)`)
            // in the same branch; on the unaffordable path it spends whatever is left and wounds by
            // that instead. The port previously moved one pool and skipped the wound entirely, which
            // is what made the throw unable to ever hurt the caster's mana organ.
            if (!InfiniteMana)
            {
                float budgetSpend = Mathf.Min(cost, currentMana);

                if (cost <= currentMana)
                {
                    stats.MagicMana -= cost;
                }
                else
                {
                    stats.MagicMana = 0f;
                }

                stats.ApplyManaDamage(budgetSpend * stats.throwDmanaMult);
            }

            // Release hold as throw
            string thrownId = _heldObject.objectId;
            bool treatAsThrow = _heldObject.CanBeThrown();

            // The player is the ONLY thrower in the oracle that also stamps a damage grace on the prop
            // (`UnitPlayer.as:1870-1871`: `isThrow = true; t_throw = 2;`). Two prop steps, because the
            // crate leaves the player's hands from inside its own bounding box — without them the
            // thrower would damage themselves on release. An enemy throw passes nothing here on
            // purpose; see `PropThrowGrace`. Release through the owning layer (L-01).
            RoomObjectPhysicsLayer owningLayer = _heldObjectLayer ?? room.ObjectPhysicsLayer;
            owningLayer.TryReleaseTelekineticHold(
                _heldObject,
                releaseVelocity,
                treatAsThrow: true,
                throwGraceTicks: PropThrowGrace.PlayerThrowTicks);
            _heldObjectLayer = null;

            if (throwForce > 0f)
            {
                EmitThrowFeedback(objCenterPx, new Vector2(as3ImpulseX, as3ImpulseY));
            }

            // Recorded because a throw was the one action on this path with no record at all: a press
            // that reached here left only a `[DROP]`-shaped silence behind, so "I threw it at the wall"
            // could not be told apart from "the throw never fired". `CanBeThrown` is printed because
            // `isThrown` (and with it AS3's damage-on-impact window) is gated on it -- see the four-gap
            // report in docs/Research/TELEKINESIS_PROPS_AND_UNITS_GAPS_2026-10-02.md.
            TelekinesisRecorder.Write(
                $"[THROW] {thrownId} -- releaseVelocity=({releaseVelocity.x:F1},{releaseVelocity.y:F1}) " +
                $"throwForce={throwForce:F2} massa={massa:F3} cost={cost:F2} budgetBefore={currentMana:F1} " +
                $"canBeThrown={treatAsThrow} infiniteMana={InfiniteMana}\n" +
                $"        objCentre=({objCenterPx.x:F1},{objCenterPx.y:F1}) " +
                $"playerCentre=({playerCenterPx.x:F1},{playerCenterPx.y:F1})");

            _lastHoldWasUnit = false;
            _heldObject = null;
            return true;
        }

        /// <summary>
        /// Throw the carried unit — AS3 <c>UnitPlayer.throwTele</c>'s <c>is Unit</c> branch
        /// (<c>UnitPlayer.as:1847-1879</c>): same vector/cost as a prop, additive to the unit's
        /// velocity, and sets <c>t_throw = 45</c> (<c>:1873-1876</c>).
        /// </summary>
        private bool TryThrowUnit()
        {
            CharacterStats stats = Stats;
            UnitController unit = _heldUnit;
            if (stats == null || unit == null)
            {
                Drop($"throw could not resolve stats or the unit (stats={stats != null} unit={unit != null})");
                return true;
            }

            if (stats.spellsPoss <= 0)
            {
                Drop("spellsPoss <= 0");
                return true;
            }

            float massa = unit.Mass;
            float throwForce = stats.ThrowForce;
            float cost = TelekinesisMath.ThrowCost(massa, throwForce, stats.ThrowDmagic, stats.AllDManaMult);
            float currentMana = stats.MagicMana;

            Vector2 roomOrigin = CurrentRoomOriginPixels();
            Vector2 unitCentrePx = UnitRoomLocalCentre(unit, roomOrigin);
            Vector2 playerFeetPx = GetPlayerPositionPixels();
            Vector2 playerCenterPx = playerFeetPx + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);

            TelekinesisMath.ThrowImpulse(
                unitCentrePx.x, -unitCentrePx.y, 0f,
                playerCenterPx.x, -playerCenterPx.y, 0f,
                throwForce, currentMana, cost,
                out float as3ImpulseX, out float as3ImpulseY);

            Vector2 impulsePerFrame = new Vector2(as3ImpulseX, -as3ImpulseY);

            if (!InfiniteMana)
            {
                float budgetSpend = Mathf.Min(cost, currentMana);
                if (cost <= currentMana)
                {
                    stats.MagicMana -= cost;
                }
                else
                {
                    stats.MagicMana = 0f;
                }

                stats.ApplyManaDamage(budgetSpend * stats.throwDmanaMult);
            }

            if (impulsePerFrame.sqrMagnitude > 0f)
            {
                unit.AddVelocityPixelsPerFrame(impulsePerFrame);
            }

            string thrownId = _lastHeldObjectId;
            // `if(teleObj is Unit) { teleObj.t_throw = 45; }` (UnitPlayer.as:1873-1876).
            // The wall-slam damage is the unit's own `<move damwall>` value, level-scaled (Unit.as:1622).
            unit.SetThrowState(45, unit.ConfiguredWallDamage);

            _heldUnit = null;
            _heldUnitLevitR = 0;
            _lastHoldWasUnit = false;
            unit.ClearTelekineticHoldState();

            if (throwForce > 0f)
            {
                EmitThrowFeedback(unitCentrePx, new Vector2(as3ImpulseX, as3ImpulseY));
            }

            TelekinesisRecorder.Write(
                $"[THROW] UNIT {thrownId} -- impulse=({impulsePerFrame.x:F1},{impulsePerFrame.y:F1})px/frame " +
                $"throwForce={throwForce:F2} massa={massa:F3} cost={cost:F2} budgetBefore={currentMana:F1} " +
                $"t_throw=45 infiniteMana={InfiniteMana}");
            return true;
        }

        /// <summary>
        /// Throw the carried in-flight object — AS3 <c>throwTele</c>'s <c>PhisBullet</c> branch, the
        /// same vector/cost as a prop, additive to its current velocity (<c>UnitPlayer.as:1847-1884</c>).
        /// </summary>
        private bool TryThrowThrown()
        {
            CharacterStats stats = Stats;
            ThrownObject thrown = _heldThrown;
            if (stats == null || thrown == null)
            {
                Drop($"throw could not resolve stats or the throw (stats={stats != null} thrown={thrown != null})");
                return true;
            }

            if (stats.spellsPoss <= 0)
            {
                Drop("spellsPoss <= 0");
                return true;
            }

            float massa = thrown.GetAs3Massa();
            float throwForce = stats.ThrowForce;
            float cost = TelekinesisMath.ThrowCost(massa, throwForce, stats.ThrowDmagic, stats.AllDManaMult);
            float currentMana = stats.MagicMana;

            Vector2 roomOrigin = CurrentRoomOriginPixels();
            Vector2 objCenterPx = thrown.RoomLocalPosition(roomOrigin);
            Vector2 playerFeetPx = GetPlayerPositionPixels();
            Vector2 playerCenterPx = playerFeetPx + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);

            TelekinesisMath.ThrowImpulse(
                objCenterPx.x, -objCenterPx.y, 0f,
                playerCenterPx.x, -playerCenterPx.y, 0f,
                throwForce, currentMana, cost,
                out float as3ImpulseX, out float as3ImpulseY);

            Vector2 releaseVelocity = new Vector2(
                TelekinesisMath.PerFrameVelocityToPerSecond(as3ImpulseX),
                TelekinesisMath.PerFrameVelocityToPerSecond(-as3ImpulseY));

            if (!InfiniteMana)
            {
                float budgetSpend = Mathf.Min(cost, currentMana);
                if (cost <= currentMana)
                {
                    stats.MagicMana -= cost;
                }
                else
                {
                    stats.MagicMana = 0f;
                }

                stats.ApplyManaDamage(budgetSpend * stats.throwDmanaMult);
            }

            string thrownId = thrown.name;
            _heldThrown = null;
            thrown.OnTelekineticDropRequested = null;
            thrown.ReleaseTelekineticHold(releaseVelocity, isThrow: true);

            if (throwForce > 0f)
            {
                EmitThrowFeedback(objCenterPx, new Vector2(as3ImpulseX, as3ImpulseY));
            }

            TelekinesisRecorder.Write(
                $"[THROW] THROWN {thrownId} -- releaseVelocity=({releaseVelocity.x:F1},{releaseVelocity.y:F1}) " +
                $"throwForce={throwForce:F2} massa={massa:F3} cost={cost:F2} budgetBefore={currentMana:F1} " +
                $"infiniteMana={InfiniteMana}");
            _lastHoldWasThrown = false;
            return true;
        }

        /// <summary>
        /// Throw the carried pickup — the loot arm of <c>throwTele</c> (<c>UnitPlayer.as:1836-1887</c>).
        ///
        /// <para><b>Same maths as the prop throw, deliberately, including the unskilled case.</b> With
        /// <c>throwForce = 0</c> (the rank-0 default, <c>Pers.as:237</c>) the oracle normalises by zero and
        /// releases the object with no added impulse, preserving its current momentum — the same path
        /// this uses, rather than inventing a minimum throw.</para>
        /// </summary>
        private bool TryThrowLoot()
        {
            CharacterStats stats = Stats;
            WorldItemPickup loot = _heldLoot;
            if (stats == null || loot == null)
            {
                Drop($"throw could not resolve stats or the pickup (stats={stats != null} loot={loot != null})");
                return true;
            }

            if (stats.spellsPoss <= 0)
            {
                Drop("spellsPoss <= 0");
                return true;
            }

            float massa = loot.GetAs3Massa();
            float throwForce = stats.ThrowForce;

            // Unskilled (throwForce 0) still releases through the throw path with a zero impulse, so
            // the pickup keeps its existing momentum (`M-10`, `UnitPlayer.as:1852-1879`).
            float cost = TelekinesisMath.ThrowCost(massa, throwForce, stats.ThrowDmagic, stats.AllDManaMult);
            float currentMana = stats.MagicMana;

            Vector2 playerFeetPx = GetPlayerPositionPixels();
            Vector2 objCenterPx = loot.CentreRoomLocalPixels;
            Vector2 playerCenterPx = playerFeetPx + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);

            // ThrowImpulse speaks AS3's y-down space; the port is y-up, so both axes are negated on the
            // way in and the y is negated again on the way out. Identical to the prop arm above — the
            // conversion is the same conversion.
            TelekinesisMath.ThrowImpulse(
                objCenterPx.x, -objCenterPx.y, 0f,
                playerCenterPx.x, -playerCenterPx.y, 0f,
                throwForce, currentMana, cost,
                out float as3ImpulseX, out float as3ImpulseY);

            Vector2 releaseVelocity = new Vector2(
                TelekinesisMath.PerFrameVelocityToPerSecond(as3ImpulseX),
                TelekinesisMath.PerFrameVelocityToPerSecond(-as3ImpulseY));

            if (!InfiniteMana)
            {
                float budgetSpend = Mathf.Min(cost, currentMana);

                if (cost <= currentMana)
                {
                    stats.MagicMana -= cost;
                }
                else
                {
                    stats.MagicMana = 0f;
                }

                stats.ApplyManaDamage(budgetSpend * stats.throwDmanaMult);
            }

            string thrownId = loot.ItemId;
            _heldLoot = null;
            loot.ReleaseTelekineticHold(releaseVelocity);

            if (throwForce > 0f)
            {
                EmitThrowFeedback(objCenterPx, new Vector2(as3ImpulseX, as3ImpulseY));
            }

            TelekinesisRecorder.Write(
                $"[THROW] loot {thrownId} -- releaseVelocity=({releaseVelocity.x:F1},{releaseVelocity.y:F1}) " +
                $"throwForce={throwForce:F2} massa={massa:F3} cost={cost:F2} budgetBefore={currentMana:F1} " +
                $"infiniteMana={InfiniteMana}");

            return true;
        }

        /// <summary>
        /// Drops the held object without throwing. AS3's <c>UnitPlayer.dropTeleObj</c>.
        /// </summary>
        public void Drop(string reason = null)
        {
            if (!IsHoldingObject)
            {
                return;
            }

            // ── The thrown-object arm ───────────────────────────────────────────────────────────────
            //
            // `dropTeleObj` clears `levit` and leaves the object's momentum untouched; for a thrown
            // object that is `ReleaseTelekineticHold(zero, isThrow:false)`.
            if (_heldThrown != null)
            {
                ThrownObject thrown = _heldThrown;
                string thrownId = thrown != null ? thrown.name : _lastHeldObjectId;
                _heldThrown = null;
                _lastHoldWasThrown = false;
                if (thrown != null)
                {
                    thrown.OnTelekineticDropRequested = null;
                    thrown.ReleaseTelekineticHold(Vector2.zero, isThrow: false);
                }

                TelekinesisTrace.Log($"DROPPED thrown {thrownId} -- {reason ?? "unspecified"}");
                TelekinesisRecorder.Write($"[DROP]  thrown {thrownId} -- {reason ?? "unspecified"}");
                return;
            }

            // ── The unit arm ────────────────────────────────────────────────────────────────────────
            //
            // AS3 `dropTeleObj` only sets `teleObj.levit = 0` (`UnitPlayer.as:1904-1920`) — the unit's
            // velocity is untouched (`C-05`). `ClearTelekineticHoldState` clears levit, the holder
            // faction and the glow together.
            if (_heldUnit != null)
            {
                UnitController unit = _heldUnit;
                string unitId = _lastHeldObjectId;
                _heldUnit = null;
                _heldUnitLevitR = 0;
                _lastHoldWasUnit = false;
                unit.ClearTelekineticHoldState();
                TelekinesisTrace.Log($"DROPPED unit {unitId} -- {reason ?? "unspecified"}");
                TelekinesisRecorder.Write($"[DROP]  unit {unitId} -- {reason ?? "unspecified"}");
                return;
            }

            // ── The loot arm ────────────────────────────────────────────────────────────────────────
            //
            // `dropTeleObj` in the oracle is one method over `teleObj`, whatever it is: it clears
            // `levit`, restores the visual, and — for loot — leaves the object to its own step. The
            // pickup's `ReleaseTelekineticHold` is that, and passing a zero velocity is the "drop, do not
            // throw" case.
            if (LootHeld)
            {
                WorldItemPickup loot = _heldLoot;
                string lootId = loot != null ? loot.ItemId : _lastHeldObjectId;
                _heldLoot = null;
                _lastHoldWasLoot = false;
                if (loot != null) loot.ReleaseTelekineticHold(Vector2.zero);

                TelekinesisTrace.Log($"DROPPED loot {lootId} -- {reason ?? "unspecified"}");
                TelekinesisRecorder.Write($"[DROP]  loot {lootId} -- {reason ?? "unspecified"}");
                return;
            }

            // Release through the layer that accepted the grab (L-01): never CurrentRoom, which after a
            // room transition would cross-register the old prop into the new room.
            RoomInstance room = CurrentRoom;
            RoomObjectPhysicsLayer owningLayer = _heldObjectLayer
                ?? (room != null ? room.ExistingObjectPhysicsLayer : null);
            if (owningLayer != null)
            {
                owningLayer.TryReleaseTelekineticHold(_heldObject, Vector2.zero, treatAsThrow: false);
            }
            _heldObjectLayer = null;

            TelekinesisTrace.Log($"DROPPED {_heldObject.objectId} -- {reason ?? "unspecified"}");

            // The one record that survives the drop and answers the decisive question without any
            // copying: did UpdateHold run while the prop was held, and did it write a target?
            TelekinesisRecorder.Write(
                $"[DROP]  {_heldObject.objectId} -- {reason ?? "unspecified"}\n" +
                $"        UpdateHold entered={_holdEntryTicks}  reachedDrain={_holdUpdateTicks}  " +
                $"targetWrites={_holdTargetWrites}  manaDrained={_holdManaDrained:F2}\n" +
                $"        target first=({_holdFirstTarget.x:F1},{_holdFirstTarget.y:F1}) " +
                $"last=({_holdLastTarget.x:F1},{_holdLastTarget.y:F1})\n" +
                $"        final pos=({_heldObject.position.x:F1},{_heldObject.position.y:F1})  " +
                $"component Update calls={_updateCallCount}");
            _heldObject = null;
            _lastHoldWasUnit = false;
            _lastHoldWasLoot = false;
            _lastHoldWasThrown = false;
        }

        /// <summary>
        /// The per-frame tick of a carried <b>unit</b> — AS3's hold block over a <c>Unit</c>
        /// (<c>UnitPlayer.as:1247-1270</c>): accelerate its centre toward the cursor within the
        /// player's speed/accel/deadzone constants, charge/observe mana via the ticker, and drop on
        /// `levit_max * unitLevitMult` (<c>:1263-1269</c>) or the ordinary drop rule.
        ///
        /// <para><b>Damping is applied by the unit itself.</b> <c>UnitController.ApplyGravity</c>
        /// already multiplies a levitated unit's velocity by <c>0.8</c> per AS3 frame
        /// (<c>Unit.as:1919-1924</c>), so this tick only adds the acceleration delta and must not apply
        /// the 0.8 again.</para>
        /// </summary>
        private void UpdateUnitHold(float deltaTime)
        {
            UnitController unit = _heldUnit;
            if (unit == null)
            {
                ClearUnitHold("the unit was destroyed");
                return;
            }

            if (!unit.IsAlive)
            {
                Drop("the unit died");
                return;
            }

            if (!unit.IsLevitated || !unit.IsHeldLevitated || unit.FracLevit != (int)FactionType.Player)
            {
                Drop("the unit hold was lost");
                return;
            }

            UpdateCursorPositionIfNeeded();

            Vector2 roomOrigin = CurrentRoomOriginPixels();
            Vector2 cursorPx = _cursorRoomLocalPixels;
            Vector2 playerFeetPx = GetPlayerPositionPixels();

            CharacterStats stats = Stats;
            if (stats == null)
            {
                Drop("Stats is null while holding a unit");
                return;
            }

            // `levit_r` accumulates every held tick (Unit.as:3102-3109); the drop compares it to
            // `levit_max * pers.unitLevitMult` (UnitPlayer.as:1265-1269).
            _heldUnitLevitR++;

            // `if(this.fixed) { if(this.levit_r > 75) this.otryv(); }` (Unit.as:3124-3136) — a fixed
            // turret tears off its mount after 75 held ticks.
            if (TelekinesisMath.ShouldTearOffFixedUnit(_heldUnitLevitR, unit.IsFixed))
            {
                unit.Otryv();
            }

            float levitMax = unit.LevitMax;
            if (levitMax > 0f && _heldUnitLevitR > levitMax * stats.unitLevitMult)
            {
                Drop($"levit_max exceeded ({_heldUnitLevitR} > {levitMax * stats.unitLevitMult:F1})");
                return;
            }

            float teleDist = GrabAnything ? GrabAnythingDistanceSquared : stats.TeleDist;
            Vector2 unitBottom = UnitRoomLocalBottom(unit, roomOrigin);
            float distSq = (unitBottom - playerFeetPx).sqrMagnitude;
            float mana = stats.MagicMana;
            bool infiniteMana = InfiniteMana;

            if (TelekinesisMath.MustDrop(distSq, teleDist, mana, unit.LevitPoss, infiniteMana))
            {
                Drop($"MustDrop (unit) -- distSq={distSq:F0} teleDist={teleDist:F0} " +
                     $"budgetMana={mana:F1} levitPoss={unit.LevitPoss}");
                return;
            }

            float drainThisStep = infiniteMana
                ? 0f
                : TelekinesisMath.HoldManaDrain(unit.Mass, stats.TelePorog, stats.TeleMult)
                  * stats.AllDManaMult * deltaTime * TelekinesisMath.As3FramesPerSecond;
            _holdUpdateTicks++;
            _holdManaDrained += drainThisStep;

            // Accelerate toward the cursor using the player's per-axis hold controller. Velocity is in
            // AS3 px/frame (UnitController.VelocityPixelsPerFrame), same space as HoldAccelStep.
            Vector2 unitCentre = UnitRoomLocalCentre(unit, roomOrigin);
            Vector2 velocity = unit.VelocityPixelsPerFrame;
            float nextX = TelekinesisMath.HoldAccelStep(unitCentre.x, cursorPx.x, velocity.x,
                TelekinesisMath.PlayerTeleSpeed, TelekinesisMath.PlayerTeleAccel, TelekinesisMath.Deadzone);
            float nextY = TelekinesisMath.HoldAccelStep(unitCentre.y, cursorPx.y, velocity.y,
                TelekinesisMath.PlayerTeleSpeed, TelekinesisMath.PlayerTeleAccel, TelekinesisMath.Deadzone);
            Vector2 delta = new Vector2(nextX, nextY) - velocity;
            if (delta.sqrMagnitude > 0f)
            {
                unit.AddVelocityPixelsPerFrame(delta);
            }

            _holdTargetWrites++;
            _holdLastTarget = cursorPx;
        }

        private void ClearUnitHold(string reason)
        {
            string id = _lastHeldObjectId;
            _heldUnit = null;
            _heldUnitLevitR = 0;
            _lastHoldWasUnit = false;
            TelekinesisTrace.Log($"DROPPED unit {id} -- {reason}");
            TelekinesisRecorder.Write($"[DROP]  unit {id} -- {reason}");
        }

        /// <summary>
        /// Updates the held object's tracking over <paramref name="deltaTime"/>, and observes what the
        /// hold costs. It does <b>not</b> spend mana — <see cref="PlayerManaTicker"/> owns that, once per
        /// tick, for both pools. See the drain block below for why charging here as well was a bug.
        /// </summary>
        public void UpdateHold(float deltaTime)
        {
            // The per-frame telekinesis path. It returns immediately unless a prop is actually held,
            // so in the camp — where nothing is held — this should read ~0 calls of real work. If it
            // does NOT, the guard has been bypassed and the hold path is running every frame.
            using (PFE.Core.Profiling.PfeProfiler.Region("tele.updateHold",
                "telekinesis: per-frame hold tick. Returns immediately unless a prop is held."))
            {
            if (!IsHoldingObject)
            {
                return;
            }

            // First post-mortem counter, and it is deliberately the FIRST statement after the guard.
            // `_holdEntryTicks > 0` with `_holdUpdateTicks == 0` means the method was entered but never
            // reached the drain -- i.e. something between here and there throws or returns, and Unity
            // would be logging that exception every frame. Both counters at zero with a non-null
            // `_heldObject` means Update never called this at all. Those are different bugs.
            _holdEntryTicks++;
            RefreshTakeWindowWhileHolding();

            // The three integrators split here and nowhere else: everything below this block is the prop
            // path, UpdateLootHold is the pickup path, UpdateThrownHold the thrown-object path,
            // UpdateUnitHold the unit path. The gate, the drop rule and the throw stay shared.
            if (_heldThrown != null)
            {
                UpdateThrownHold(deltaTime);
                return;
            }

            if (_heldUnit != null)
            {
                UpdateUnitHold(deltaTime);
                return;
            }

            if (LootHeld)
            {
                UpdateLootHold(deltaTime);
                return;
            }

            if (_holdEntryTicks == 1 || _holdEntryTicks % 30 == 0)
            {
                TelekinesisRecorder.Write(
                    $"[HOLD]  entered #{_holdEntryTicks}  obj={_heldObject.objectId}  " +
                    $"pos=({_heldObject.position.x:F1},{_heldObject.position.y:F1})  " +
                    $"centre=({_heldObject.GetApproximateBounds().center.x:F1},{_heldObject.GetApproximateBounds().center.y:F1})");
            }

            if (_heldObject.IsDestroyed())
            {
                Drop("the object was destroyed");
                return;
            }

            UpdateCursorPositionIfNeeded();

            Vector2 cursorPx = _cursorRoomLocalPixels;
            Vector2 playerFeetPx = GetPlayerPositionPixels();
            float distSq = (_heldObject.position - playerFeetPx).sqrMagnitude;

            CharacterStats stats = Stats;

            // The same widening as TryGrab. Without it, "grab anything" would let you pick up a prop and
            // then drop it the instant it travelled past the authored 600 px — a grab that works and a
            // hold that silently refuses, which is the failure shape this file has already fought twice.
            float teleDist = GrabAnything ? GrabAnythingDistanceSquared : stats.TeleDist;

            // AS3's drop gate is `loc.celDist > pers.teleDist * 1.2 || mana <= 0 || !teleObj.levitPoss`
            // (UnitPlayer.as:1274). That `mana` is Unit.mana -- the regenerating BUDGET. It was read from
            // the manaHp organ here, which is the pool that does NOT regenerate, so a spent organ ended
            // the hold for reasons the player could not see or fix.
            float mana = stats.MagicMana;
            bool infiniteMana = InfiniteMana;

            // Check if object must be dropped
            if (TelekinesisMath.MustDrop(distSq, teleDist, mana, _heldObject.IsLiftable(), infiniteMana))
            {
                Drop($"MustDrop -- distSq={distSq:F0} teleDist={teleDist:F0} (drop past x1.2 = {teleDist * TelekinesisMath.DropDistanceMultiplier:F0}) " +
                     $"budgetMana={mana:F1} liftable={_heldObject.IsLiftable()}");
                return;
            }

            // The hold's mana cost is NOT charged here. AS3 has no drain in its hold block at all -- the
            // cost of holding lives in the single per-tick mana block (UnitPlayer.as:1302-1361) as
            // `dmana -= teleSqrtMassa * pers.teleMult`, which PlayerManaTicker.TickMana now reproduces
            // for BOTH pools. An earlier revision charged it here too, from this component's Update, on a
            // frame clock with a `* As3FramesPerSecond` fudge -- so the cost was applied twice, once at
            // tick rate and once at frame rate, and the two disagreed whenever the frame rate did.
            //
            // What is left to do here is only to observe the drain for the post-mortem counters. That
            // observation reads the same quantity the ticker charges, so `_holdManaDrained` still means
            // "what holding this prop costs", which is what a probe taken after the drop needs.
            float drainThisStep = infiniteMana
                ? 0f
                : TelekinesisMath.HoldManaDrain(_heldObject.GetAs3Massa(), stats.TelePorog, stats.TeleMult)
                  * stats.AllDManaMult * deltaTime * TelekinesisMath.As3FramesPerSecond;

            // Post-mortem counters -- see the field block. These are what make a probe taken AFTER the
            // drop able to say whether this method ran at all during the hold. `_holdUpdateTicks`
            // counts reaching this line, NOT the size of the drain: with infinite mana on the drain is
            // deliberately zero, and a zero drain must not be mistaken for "the hold tick never ran".
            _holdUpdateTicks++;
            _holdManaDrained += drainThisStep;

            // Update the target position on the dynamic state.
            //
            // `hasTelekineticTarget` is re-asserted here, not only the target, and that is load-bearing.
            // StepHeldObject reads
            //     targetPosition = state.hasTelekineticTarget ? state.telekineticTarget : obj.position;
            // so a cleared flag makes the held object chase ITS OWN position: the difference is always
            // inside the deadzone, velocity stays exactly zero, and the prop hangs motionless with no
            // error, no refusal and nothing in the trace. `TryApplyImpulse` and
            // `TryReleaseTelekineticHold` both clear that flag, so any knockback or impact that lands on
            // a held prop would silently freeze the hold.
            //
            // AS3 has no such flag to go stale: its player tick writes the object's dx/dy directly every
            // frame (UnitPlayer.as:1247-1262), so the intent is unconditional for as long as the object
            // is held. Re-asserting it here restores that -- and the only thing that may end the hold is
            // this component dropping it, which also clears the flag through TryReleaseTelekineticHold.
            if (_heldObject.runtimeState != null && _heldObject.runtimeState.dynamicState != null)
            {
                _heldObject.runtimeState.dynamicState.telekineticTarget = cursorPx;
                _heldObject.runtimeState.dynamicState.hasTelekineticTarget = true;
                _holdTargetWrites++;
                _holdLastTarget = cursorPx;
                if (_holdTargetWrites == 1 || _holdTargetWrites % 30 == 0)
                {
                    MapObjectDynamicStateData written = _heldObject.runtimeState.dynamicState;
                    TelekinesisRecorder.Write(
                        $"[HOLD]  write #{_holdTargetWrites}  target=({cursorPx.x:F1},{cursorPx.y:F1})  " +
                        $"pos=({_heldObject.position.x:F1},{_heldObject.position.y:F1})  " +
                        $"vel=({written.velocity.x:F1},{written.velocity.y:F1})  " +
                        $"grounded={written.isGrounded}  infiniteMana={infiniteMana}  budgetMana={stats.MagicMana:F1}");
                }
            }

            // Bounded hold trace: about once a second while a prop is held. This answers a question the
            // grab trace cannot -- "the grab succeeded, so why does nothing move?". Movement is NOT done
            // here; RoomObjectPhysicsLayer.StepHeldObject does it, driven by the room heartbeat. So a
            // target that follows the cursor while `pos` and `vel` stay put means the room heartbeat is
            // not ticking, which is a completely different bug from a refused grab.
            if (TelekinesisTrace.Enabled)
            {
                _holdTraceTick++;
                if (_holdTraceTick >= 30)
                {
                    _holdTraceTick = 0;
                    MapObjectDynamicStateData state = _heldObject.runtimeState?.dynamicState;
                    Vector2 velocity = state != null ? state.velocity : Vector2.zero;
                    float gap = (_heldObject.position - cursorPx).magnitude;
                    TelekinesisTrace.Log(
                        $"hold {_heldObject.objectId}: pos=({_heldObject.position.x:F1},{_heldObject.position.y:F1}) " +
                        $"target=({cursorPx.x:F1},{cursorPx.y:F1}) gap={gap:F1}px vel=({velocity.x:F1},{velocity.y:F1}) " +
                        $"budgetMana={stats.MagicMana:F1} heldFlag={(state != null && state.isHeldByTelekinesis)} " +
                        $"grounded={(state != null && state.isGrounded)} stay={_heldObject.IsAtRest()}");
                }
            }
            }
        }

        /// <summary>
        /// The per-frame tick of a thrown-object carry — the caster writes the target, and
        /// <see cref="ThrownObject.SimTick"/> runs the real per-30Hz-frame hold step (accel + 0.8
        /// damping, no gravity). Same split as loot.
        /// </summary>
        private void UpdateThrownHold(float deltaTime)
        {
            if (_heldThrown == null)
            {
                ClearThrownHold("the thrown object was destroyed");
                return;
            }

            UpdateCursorPositionIfNeeded();

            Vector2 cursorPx = _cursorRoomLocalPixels;
            Vector2 playerFeetPx = GetPlayerPositionPixels();

            CharacterStats stats = Stats;
            if (stats == null)
            {
                Drop("Stats is null while holding a thrown object");
                return;
            }

            float teleDist = GrabAnything ? GrabAnythingDistanceSquared : stats.TeleDist;
            Vector2 centre = _heldThrown.RoomLocalPosition(CurrentRoomOriginPixels());
            float distSq = (centre - playerFeetPx).sqrMagnitude;
            float mana = stats.MagicMana;
            bool infiniteMana = InfiniteMana;

            if (TelekinesisMath.MustDrop(distSq, teleDist, mana, _heldThrown.IsLiftable, infiniteMana))
            {
                Drop($"MustDrop (thrown) -- distSq={distSq:F0} teleDist={teleDist:F0} " +
                     $"budgetMana={mana:F1} levitPoss={_heldThrown.IsLiftable}");
                return;
            }

            float drainThisStep = infiniteMana
                ? 0f
                : TelekinesisMath.HoldManaDrain(_heldThrown.GetAs3Massa(), stats.TelePorog, stats.TeleMult)
                  * stats.AllDManaMult * deltaTime * TelekinesisMath.As3FramesPerSecond;

            _holdUpdateTicks++;
            _holdManaDrained += drainThisStep;

            _heldThrown.SetTelekineticTarget(cursorPx);
            _holdTargetWrites++;
            _holdLastTarget = cursorPx;

            if (_holdTargetWrites == 1 || _holdTargetWrites % 30 == 0)
            {
                TelekinesisRecorder.Write(
                    $"[HOLD]  thrown write #{_holdTargetWrites}  target=({cursorPx.x:F1},{cursorPx.y:F1})  " +
                    $"centre=({centre.x:F1},{centre.y:F1})  infiniteMana={infiniteMana}  budgetMana={stats.MagicMana:F1}");
            }
        }

        private void ClearThrownHold(string reason)
        {
            string id = _lastHeldObjectId;
            _heldThrown = null;
            _lastHoldWasThrown = false;
            TelekinesisTrace.Log($"DROPPED thrown {id} -- {reason}");
            TelekinesisRecorder.Write($"[DROP]  thrown {id} -- {reason}");
        }

        /// <summary>
        /// The per-frame tick of a <b>loot</b> carry — AS3's <c>if(this.teleObj)</c> block
        /// (<c>UnitPlayer.as:1231-1290</c>) applied to a <see cref="WorldItemPickup"/>.
        ///
        /// <para><b>What it does NOT do: move the pickup.</b> The caster writes the target and the pickup
        /// integrates it in its own 30 Hz tick (<see cref="WorldItemPickup.SetTelekineticTarget"/> →
        /// <c>LevitateTick</c>), which is the same split AS3 has — the player writes
        /// <c>teleObj.dx/dy</c> and <c>Loot.step</c> does <c>run()</c>. The prop path splits the same way
        /// (<c>StepHeldObject</c>), so a bug in one half has the same shape in both.</para>
        /// </summary>
        private void UpdateLootHold(float deltaTime)
        {
            // A pickup that was taken (cursor or magnet) is destroyed, and Unity reports it as null.
            // Clearing here rather than in Drop keeps the "was it destroyed" question in one place.
            if (_heldLoot == null)
            {
                ClearLootHold("the pickup was taken or destroyed");
                return;
            }

            UpdateCursorPositionIfNeeded();

            Vector2 cursorPx = _cursorRoomLocalPixels;
            Vector2 playerFeetPx = GetPlayerPositionPixels();

            CharacterStats stats = Stats;
            if (stats == null)
            {
                Drop("Stats is null while holding loot");
                return;
            }

            float teleDist = GrabAnything ? GrabAnythingDistanceSquared : stats.TeleDist;
            float distSq = (_heldLoot.BottomRoomLocalPixels - playerFeetPx).sqrMagnitude;
            float mana = stats.MagicMana;
            bool infiniteMana = InfiniteMana;

            // `loc.celDist > pers.teleDist * 1.2 || mana <= 0 || !teleObj.levitPoss` (UnitPlayer.as:1274).
            // The third term is the one that fires in practice: the take window clears `levitPoss` as it
            // magnetises a pickup (Loot.as:316), so walking over a carried item makes the player put it
            // down — which is the oracle's behaviour, not a fight between two systems.
            if (TelekinesisMath.MustDrop(distSq, teleDist, mana, _heldLoot.IsLiftable, infiniteMana))
            {
                Drop($"MustDrop (loot) -- distSq={distSq:F0} teleDist={teleDist:F0} " +
                     $"(drop past x1.2 = {teleDist * TelekinesisMath.DropDistanceMultiplier:F0}) " +
                     $"budgetMana={mana:F1} levitPoss={_heldLoot.IsLiftable}");
                return;
            }

            // Observed, not charged — the real cost is the per-tick `dmana -= teleSqrtMassa * teleMult`
            // in PlayerManaTicker. For loot it is zero anyway: massa 0.1 is at or below `telePorog`, so
            // `HoldManaDrain` answers 0 (`UnitPlayer.as:1807-1813`).
            float drainThisStep = infiniteMana
                ? 0f
                : TelekinesisMath.HoldManaDrain(_heldLoot.GetAs3Massa(), stats.TelePorog, stats.TeleMult)
                  * stats.AllDManaMult * deltaTime * TelekinesisMath.As3FramesPerSecond;

            _holdUpdateTicks++;
            _holdManaDrained += drainThisStep;

            _heldLoot.SetTelekineticTarget(cursorPx);
            _holdTargetWrites++;
            _holdLastTarget = cursorPx;

            if (_holdTargetWrites == 1 || _holdTargetWrites % 30 == 0)
            {
                TelekinesisRecorder.Write(
                    $"[HOLD]  loot write #{_holdTargetWrites}  target=({cursorPx.x:F1},{cursorPx.y:F1})  " +
                    $"bottom=({_heldLoot.BottomRoomLocalPixels.x:F1},{_heldLoot.BottomRoomLocalPixels.y:F1})  " +
                    $"levitPoss={_heldLoot.IsLiftable}  infiniteMana={infiniteMana}  budgetMana={stats.MagicMana:F1}");
            }
        }

        /// <summary>
        /// Forget a loot hold without a release — the pickup is already gone. Only the bookkeeping is
        /// cleared; calling <c>ReleaseTelekineticHold</c> on a destroyed object would be a no-op at best.
        /// </summary>
        private void ClearLootHold(string reason)
        {
            string id = _lastHeldObjectId;
            _heldLoot = null;
            TelekinesisTrace.Log($"DROPPED loot {id} -- {reason}");
            TelekinesisRecorder.Write($"[DROP]  loot {id} -- {reason} (view destroyed)");
        }

        private void Update()
        {
            // Frame-level wrapper for the telekinesis component, so `tele.update` minus
            // `tele.updateHold` is the component's own per-frame bookkeeping.
            using (PFE.Core.Profiling.PfeProfiler.Region("tele.update",
                "telekinesis: the component's Update — once per frame. Child is tele.updateHold."))
            {
            _updateCallCount++;
            if (_updateCallCount == 1 || _updateCallCount % 300 == 0)
            {
                TelekinesisRecorder.Write(
                    $"[UPDATE] call #{_updateCallCount}  holding={IsHoldingObject}  " +
                    $"enabled={enabled}  activeInHierarchy={gameObject.activeInHierarchy}");
            }

            UpdateHold(Time.deltaTime);
            }
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.as:1880-1884</c>: when <c>throwForce &gt; 0</c>, emit the <c>throw</c>
        /// particle at the object's vertical middle with its velocity rotation, and play the
        /// <c>dash</c> sample. Both services are optional so a bare fixture throws silently.
        /// </summary>
        private void EmitThrowFeedback(Vector2 roomLocalCentrePx, Vector2 as3ImpulsePxPerFrame)
        {
            if (_soundService == null && _particleEmitter == null)
            {
                return;
            }

            Vector2 worldPx = RoomLocalToWorld(roomLocalCentrePx);
            Vector3 worldPos = WorldCoordinates.PixelToUnity(worldPx);

            _soundService?.Play("dash", worldPos);

            if (_particleEmitter != null)
            {
                float rotation = Mathf.Atan2(as3ImpulsePxPerFrame.y, as3ImpulsePxPerFrame.x) * Mathf.Rad2Deg;
                _particleEmitter.Emit("throw", worldPos, new ParticleSpec { Rotation = rotation });
            }
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.otbrosTele</c> (<c>UnitPlayer.as:1620-1623</c>) — a blocked shield bullet
        /// spends <c>pers.teleMult * knock * 5</c> from the magic-mana budget. Deliberately no
        /// <c>allDManaMult</c>, matching the oracle.
        /// </summary>
        public void OtbrosTele(float knock)
        {
            if (knock <= 0f)
            {
                return;
            }

            CharacterStats stats = Stats;
            if (stats == null || InfiniteMana)
            {
                return;
            }

            float cost = TelekinesisMath.OtbrosTeleManaCost(stats.TeleMult, knock);
            stats.MagicMana = Mathf.Max(0f, stats.MagicMana - cost);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.electroDamage</c> (<c>UnitPlayer.as:3345-3372</c>) — route D_SPARK
        /// damage to the owning <see cref="PlayerController"/> (if any) and record the event for
        /// diagnostics/fixtures.
        /// </summary>
        public void ApplyElectroDamage(float damage, Vector2? sourceRoomLocalPx = null)
        {
            if (damage <= 0f)
            {
                return;
            }

            LastElectroDamage = damage;
            ElectroDamageEventCount++;

            PlayerController owner = GetComponent<PlayerController>() ?? GetComponentInParent<PlayerController>();
            owner?.ApplyElectroDamage(damage, sourceRoomLocalPx);
        }

        /// <summary>
        /// The held-shield half of AS3 <c>Bullet.as:584-595</c> / <c>Box.udarBullet(0)</c>
        /// (<c>Box.as:757-772</c>): if the player holds a shield prop whose AABB intersects the
        /// bullet's world-pixel segment and the deflection roll succeeds, knock the prop, drain mana
        /// through <see cref="OtbrosTele"/> and report <c>true</c> so the projectile consumes itself.
        /// Non-shield props never block.
        /// </summary>
        public bool TryDeflectBulletAlongSegment(
            Vector2 fromWorldPx, Vector2 toWorldPx,
            FactionType shooterFaction, float bulletKnock, Vector2 bulletKnockDir,
            System.Func<float> nextRandom,
            out float hitT, out int surfaceMaterial)
        {
            hitT = -1f;
            surfaceMaterial = 0;

            if (shooterFaction == FactionType.Player)
            {
                return false;
            }

            ObjectInstance held = _heldObject;
            if (held == null || held.IsDestroyed())
            {
                return false;
            }

            float bulChance = held.GetBulletShieldChance();
            if (bulChance <= 0f)
            {
                return false;
            }

            Vector2 roomOrigin = CurrentRoomOriginPixels();
            Rect bounds = held.GetApproximateBounds();
            if (!TelekinesisMath.TrySegmentRectHit(
                    fromWorldPx - roomOrigin, toWorldPx - roomOrigin, bounds, out float enterT))
            {
                hitT = -1f;
                return false;
            }

            hitT = enterT;
            if (nextRandom == null)
            {
                return false;
            }

            float chanceRoll = nextRandom();
            if (!TelekinesisMath.ShieldBulletDeflects(bulChance, chanceRoll))
            {
                return false;
            }

            float knockRoll = nextRandom();
            float massa = held.GetAs3Massa();
            float scale = TelekinesisMath.ShieldBulletKnockScale(knockRoll, massa);

            Vector2 deltaPerSecond = new Vector2(
                TelekinesisMath.PerFrameVelocityToPerSecond(bulletKnockDir.x * bulletKnock * scale),
                TelekinesisMath.PerFrameVelocityToPerSecond(bulletKnockDir.y * bulletKnock * scale));
            RoomObjectPhysicsLayer layer = _heldObjectLayer ?? CurrentRoom?.ExistingObjectPhysicsLayer;
            layer?.TryApplyImpulse(held, deltaPerSecond);
            OtbrosTele(bulletKnock * scale);

            surfaceMaterial = held.GetMaterialCode();
            return true;
        }

        /// <summary>
        /// The player's feet in <b>room-local</b> pixels -- the same space as
        /// <c>ObjectInstance.position</c>, which is what every distance in this file is measured
        /// against. All three sources below are world pixels (see <see cref="SetCursorWorldPixels"/>
        /// for why the two spaces differ), so the conversion happens once, here, rather than at each
        /// caller.
        /// </summary>
        private Vector2 GetPlayerPositionPixels()
        {
            return WorldToRoomLocal(GetPlayerPositionWorldPixels());
        }

        /// <summary>The player's feet in world pixels, before the room-origin conversion above.</summary>
        private Vector2 GetPlayerPositionWorldPixels()
        {
            if (_explicitPlayerPositionPixels.HasValue)
            {
                return _explicitPlayerPositionPixels.Value;
            }

            var tilePhysics = GetComponent<TilePhysicsController>();
            if (tilePhysics != null)
            {
                return tilePhysics.PixelPosition;
            }

            return new Vector2(
                transform.position.x * TileQueryConstants.UnitToPixel,
                transform.position.y * TileQueryConstants.UnitToPixel);
        }

        private void UpdateCursorPositionIfNeeded()
        {
            if (_cursorSetExternally)
            {
                return;
            }

            if (_mainCamera == null)
            {
                _mainCamera = Camera.main ?? FindFirstObjectByType<Camera>();
            }

            if (_mainCamera != null && Input.mousePresent)
            {
                Vector3 mouseScreen = Input.mousePosition;
                if (!_mainCamera.orthographic)
                {
                    mouseScreen.z = -_mainCamera.transform.position.z;
                }

                Vector3 mouseWorld = _mainCamera.ScreenToWorldPoint(mouseScreen);
                // The camera projects into WORLD pixels; the rest of this file works in ROOM-LOCAL
                // pixels (see SetCursorWorldPixels). Convert here too, or this fallback path quietly
                // reintroduces the room-origin offset that the external path has already removed --
                // and the two paths would then disagree about which space the cursor is in.
                _cursorRoomLocalPixels = WorldToRoomLocal(new Vector2(
                    mouseWorld.x * TileQueryConstants.UnitToPixel,
                    mouseWorld.y * TileQueryConstants.UnitToPixel));
            }
        }
    }

    /// <summary>
    /// A file-backed flight recorder for the telekinesis path.
    ///
    /// <para><b>Why a file and not a console line.</b> The console is a stream the reader has to copy,
    /// and across three debugging rounds every paste silently omitted whole blocks — including the
    /// unconditional <c>Q PRESSED</c> line that always precedes a grab, and the <c>[7a]</c> block added
    /// specifically to answer "did the hold tick run". An abridged paste is indistinguishable from a
    /// missing line, so a conclusion drawn from one is not evidence. This writes the same facts to disk
    /// where they can be read back verbatim.</para>
    ///
    /// <para><b>Location.</b> <c>&lt;project&gt;/telekinesis_flight.log</c> — beside <c>Assets/</c>, so
    /// it is trivially findable and is not inside the imported asset tree.</para>
    ///
    /// <para><b>Never throws into gameplay.</b> Every write is wrapped, and the first failure latches
    /// the recorder off, so a read-only directory cannot spam the console from the per-frame hold
    /// path.</para>
    /// </summary>
    public static class TelekinesisRecorder
    {
        private static string _path;
        private static bool _disabled;
        private static bool _announced;

        /// <summary>
        /// Where the log is being written, or null before the first record. Resolves on demand, so
        /// reading this before anything has been logged still names the file.
        /// </summary>
        public static string Path
        {
            get
            {
                EnsurePath();
                return _path;
            }
        }

        /// <summary>
        /// The places the log may live, best first.
        ///
        /// <para>The project root comes first because it is trivially findable from outside the editor.
        /// <c>Application.persistentDataPath</c> is the fallback for the case that matters: a read-only
        /// or virtualised project directory. One candidate that silently fails is how a diagnostic ends
        /// up producing nothing while looking like it is working — which is the exact failure this class
        /// exists to avoid.</para>
        /// </summary>
        private static string[] CandidatePaths()
        {
            string projectRoot = null;
            try
            {
                projectRoot = System.IO.Path.GetFullPath(
                    System.IO.Path.Combine(Application.dataPath, "..", "telekinesis_flight.log"));
            }
            catch
            {
                projectRoot = null;
            }

            string persistent = null;
            try
            {
                persistent = System.IO.Path.Combine(Application.persistentDataPath, "telekinesis_flight.log");
            }
            catch
            {
                persistent = null;
            }

            return new[] { projectRoot, persistent };
        }

        /// <summary>
        /// Picks a writable path and remembers it. Never truncates, so it is safe to call from the
        /// per-frame <see cref="Write"/> path as well as from <see cref="Begin"/>.
        /// </summary>
        private static bool EnsurePath()
        {
            if (_path != null)
            {
                return true;
            }

            if (_disabled)
            {
                return false;
            }

            foreach (string candidate in CandidatePaths())
            {
                if (string.IsNullOrEmpty(candidate))
                {
                    continue;
                }

                try
                {
                    // Touch it now so a read-only directory is detected here, once, rather than throwing
                    // on every subsequent record.
                    System.IO.File.AppendAllText(candidate, string.Empty);
                    _path = candidate;
                    Announce();
                    return true;
                }
                catch
                {
                    // Try the next candidate.
                }
            }

            _disabled = true;
            Debug.LogWarning(
                "[tele] TelekinesisRecorder: no writable path for the flight log (tried the project " +
                "root and Application.persistentDataPath). The hold diagnostics are console-only.");
            return false;
        }

        /// <summary>Announces the chosen path once, so 'where did the log go' is answerable from the Console.</summary>
        private static void Announce()
        {
            if (_announced)
            {
                return;
            }

            _announced = true;
            Debug.Log($"[tele] flight log -> {_path}");
        }

        /// <summary>
        /// Rolls the previous run aside and writes a header for this one. Called once from <c>Awake</c>.
        ///
        /// <para><b>Why the roll and not a plain truncate.</b> This log is the only surviving record of
        /// a play session, and <c>WriteAllText</c> used to destroy it on the <i>next</i> launch. That
        /// happened for real: the run that located the double-<c>Construct</c> root cause was wiped by
        /// the following play-test, and the file went from 36 kB of evidence to a fresh 690-byte header
        /// between two reads. A diagnostic that deletes its own evidence is worse than no diagnostic,
        /// because the loss is silent — the file still looks like a log.</para>
        ///
        /// <para>One previous run is kept, as <c>telekinesis_flight.prev.log</c>, rather than appending
        /// forever: the question a reader asks is "what did the last session do", and an unbounded
        /// append makes that progressively harder to answer. If the roll fails the header is still
        /// written, so a locked destination degrades to the old behaviour instead of losing both runs.
        /// </para>
        /// </summary>
        public static void Begin(string header)
        {
            if (!EnsurePath())
            {
                return;
            }

            try
            {
                string previous = _path + ".prev";
                if (System.IO.File.Exists(_path))
                {
                    if (System.IO.File.Exists(previous))
                    {
                        System.IO.File.Delete(previous);
                    }

                    System.IO.File.Move(_path, previous);
                }
            }
            catch
            {
                // A locked or unreadable destination must not stop the header from being written.
            }

            try
            {
                System.IO.File.WriteAllText(_path, header + "\n");
            }
            catch
            {
                _disabled = true;
            }
        }

        /// <summary>Appends one timestamped record. Never throws.</summary>
        public static void Write(string line)
        {
            if (!EnsurePath())
            {
                return;
            }

            try
            {
                System.IO.File.AppendAllText(
                    _path, $"{UnityEngine.Time.realtimeSinceStartup,8:F2}s  {line}\n");
            }
            catch
            {
                _disabled = true;
            }
        }
    }

    /// <summary>
    /// The telekinesis / teleport trace: one flag, one prefix, so <c>grep "[tele]"</c> in the Console
    /// returns the whole Q path in order.
    ///
    /// <para><b>Why this exists.</b> The grab path has four independent ways to do nothing, and from the
    /// player's seat they are indistinguishable: the key never arrives, the controller has no room, the
    /// cursor is nowhere near a prop, or one gate term refuses. Every one of them used to be silent. A
    /// diagnostic that can only report "it did not work" is what let this feature stay broken through
    /// several correct-looking fixes, so each refusal now names itself.</para>
    ///
    /// <para><b>Reads through, never caches.</b> The flag lives in
    /// <see cref="PFE.Core.PfeDebugSettings"/> and is read live through
    /// <see cref="PFE.Core.DebugOverlays.Settings"/>, so the console (<c>tele on</c>) and the Inspector
    /// drive one value and there is no second copy to fall out of step.</para>
    ///
    /// <para><b>Deliberately not gated by <c>runtimeLoggingEnabled</c>.</b> This is the instrument you
    /// switch on *because* something is broken; a master switch that could silence it would make it lie
    /// about the exact thing it was opened to find.</para>
    /// </summary>
    public static class TelekinesisTrace
    {
        /// <summary>Every line this trace emits starts with this, so the path is greppable as one block.</summary>
        public const string Prefix = "[tele] ";

        /// <summary>Is the trace on? False when the project has no debug-settings asset.</summary>
        public static bool Enabled
        {
            get
            {
                PFE.Core.PfeDebugSettings settings = PFE.Core.DebugOverlays.Settings;
                return settings != null && settings.LogTelekinesisTrace;
            }
        }

        /// <summary>
        /// Emit one trace line, or nothing at all when the toggle is off.
        ///
        /// <para>Callers on a per-frame path should test <see cref="Enabled"/> first: the string
        /// interpolation happens at the call site, so it allocates whether or not this emits.</para>
        /// </summary>
        public static void Log(string message)
        {
            if (Enabled)
            {
                Debug.Log(Prefix + message);
            }
        }
    }
}
