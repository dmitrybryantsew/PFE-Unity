using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Audio;
using PFE.Systems.Physics;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Room instance data.
    /// From AS3: Location class - individual room with tile grid and entities.
    /// </summary>
    [Serializable]
    public class RoomInstance
    {
        // Identification
        public string id;
        public string templateId;
        public Vector3Int landPosition;

        /// <summary>
        /// AS3 <c>Location.landProb</c> (<c>Land.as:790</c>): the <c>&lt;prob id&gt;</c> this room is, for a
        /// detached prob room. Empty for every room that sits on a land grid.
        ///
        /// <para><b>It is the identity of a prob room, not a coordinate.</b> AS3 keys prob rooms by this
        /// string (<c>this.probs[nprob]</c>) rather than by position, because they are not on the land
        /// grid — <c>loc.noMap = true</c> keeps them off the minimap and out of the land's own lookup
        /// (<c>:791</c>). Detaching is carried by <i>not being registered in the land map</i> plus
        /// <c>ProbTransition.AdmitsGridStep</c> refusing a grid step out of one — <b>not</b> by
        /// <see cref="noMap"/>, which exists for a different reason (a registered room that must not be
        /// drawn). It is also what lets the runtime find the room and return the player to the land they
        /// came from (<c>Land.as:1393-1408</c>).</para>
        ///
        /// <para><b>Off the grid does not mean "no position".</b> A prob room's coordinate is still real
        /// — the origin (<c>ProbTransition.ProbRoomLandPosition</c>) — and every world quantity derived
        /// from a room (render origin, collision geometry, player spawn) comes from it. Detaching by a
        /// sentinel coordinate instead placed the room ~4e10 units from the player; see that constant.
        /// </para>
        /// </summary>
        public string probId = string.Empty;

        // Tile grid
        public TileData[,] tiles;

        // Dimensions
        public int width = WorldConstants.ROOM_WIDTH;
        public int height = WorldConstants.ROOM_HEIGHT;
        
        // Border offset (tiles added on each side when border is applied)
        // Used to convert between room-local and world pixel coordinates
        public int borderOffset = 0;

        // Room state
        public bool isActive = false;
        public bool isVisited = false;

        // Room properties
        public RoomDifficulty difficulty = new RoomDifficulty();
        public RoomEnvironment environment = new RoomEnvironment();

        /// <summary>
        /// AS3 <c>Location.biom</c> — the land's theme, copied in by <c>Land.newLoc</c>
        /// (<c>Land.as:948</c> <c>_loc6_.biom = this.act.biom</c>). <c>-1</c> = unknown.
        ///
        /// <para>Read by <c>Location.randomUnit</c> and <c>randomCid</c>; it decides which family a
        /// random enemy point resolves to, so it is not cosmetic. It lives on the room rather than on the
        /// difficulty record because that is where the oracle keeps it, and because
        /// <c>randomUnit</c>'s water test (<c>Location.as:1156</c>) reads <c>biom</c> too.</para>
        /// </summary>
        public int biome = -1;

        /// <summary>
        /// AS3 <c>land.act.conf</c> — the land's assembly config. <c>-1</c> = unknown. Read by
        /// <c>randomCid</c>'s <c>ranger</c> arm (<c>Location.as:1776</c> <c>land.act.conf == 7</c>) and
        /// by the layout planner.
        /// </summary>
        public int landConfig = -1;

        /// <summary>
        /// AS3 <c>Location.noHolesPlace</c> — the constructor's third argument, which <c>Land.newLoc</c>
        /// always passes as <c>this.rnd</c> (<c>Land.as:947</c>). True for procedural lands.
        ///
        /// <para>Two oracle rules are gated on it: <c>setObjects</c> skips an object whose definition
        /// carries <c>rem</c> when the tile is not placeable (<c>Location.as:1017</c>), and
        /// <c>setRandomUnits</c> drops enemy points that landed on unplaceable tiles
        /// (<c>Location.as:1062-1074</c>). The port applied the first unconditionally — a superset — so
        /// this field exists to make the second faithful rather than to change the first.</para>
        /// </summary>
        public bool noHolesPlace = false;

        /// <summary>
        /// AS3 <c>Location.homeStable</c> (<c>Location.as:189, 323-326</c>): a base location, set by
        /// <c>Land.as:356-373</c>'s conf-10 cells (<c>&lt;options home="1"&gt;</c>). Every unit
        /// <c>Location.createUnit</c> spawns here is forced to <see cref="FactionType.Player"/> and
        /// <c>warn = 0</c> (<c>Location.as:1224-1228</c>), and the location raises no XP scatter
        /// (<c>Location.as:2145-2148</c>, already modelled by <c>LandCellPlan.XpBonuses</c>).
        /// </summary>
        public bool homeStable = false;

        /// <summary>
        /// AS3 <c>Location.homeAtk</c> (<c>Location.as:191, 327-330</c>): an attack-variant base,
        /// set by <c>Land.as:374-386</c>'s conf-11 cells (<c>stable_pi_atk</c>). Every spawned
        /// <c>UnitTurret</c> gets <c>hack(2)</c> — <see cref="FactionType.Player"/> and
        /// <see cref="UnitInstance.reprogrammed"/> (<c>Location.as:1229-1238</c>).
        /// </summary>
        public bool homeAtk = false;

        // Lists of entities
        [NonSerialized]
        public List<UnitInstance> units = new List<UnitInstance>();

        [NonSerialized]
        public List<ObjectInstance> objects = new List<ObjectInstance>();

        /// <summary>
        /// Loot lying on this room's floor — the port's counterpart to the <c>Loot</c> objects AS3
        /// registers in <c>loc.objs</c> (<c>fe/loc/Loot.as:246</c>, <c>this._loc.addObj(this)</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why this list has to exist at all.</b> A dropped item used to be a bare
        /// <c>GameObject</c> in a static list (<c>WorldItemPickup.Live</c>) with nothing on the room
        /// pointing at it. That is not a view/record split, it is a leak: the room view is destroyed and
        /// rebuilt on every transition (<c>RoomVisualController.ClearVisuals</c>), so a drop had no owner
        /// to survive it, and the F2 overlay's <c>DespawnAll</c> was the only thing that ever removed one.
        /// The three symptoms were one cause — loot missing from saves, loot from the previous land still
        /// lying around after a land change, and a drop that only survived a room transition because the
        /// GameObject happened to be parented to nothing.</para>
        ///
        /// <para><b>Position is room-local pixels</b>, the same space as
        /// <see cref="UnitInstance.position"/> and <see cref="ObjectInstance.position"/>, so a record is
        /// meaningful without a view and without a land coordinate. The pickup converts through
        /// <c>WorldCoordinates.RoomOriginPixel</c> on both sides; storing world coordinates instead would
        /// silently break in every room that is not at land (0,0).</para>
        ///
        /// <para><b><c>[NonSerialized]</c> for the same reason as <see cref="units"/> and
        /// <see cref="objects"/>:</b> this is runtime state and the save file is
        /// <c>RoomStateSnapshot</c>, which carries it as <c>droppedItems</c>. Unity's serializer would
        /// otherwise write a second, divergent copy.</para>
        /// </remarks>
        [NonSerialized]
        public List<DroppedItemInstance> droppedItems = new List<DroppedItemInstance>();

        public List<DoorInstance> doors = new List<DoorInstance>();
        public List<SpawnPoint> spawnPoints = new List<SpawnPoint>();
        public List<BackgroundDecorationInstance> backgroundDecorations = new List<BackgroundDecorationInstance>();

        /// <summary>
        /// AS3 <c>Location.unitCoord</c> (<c>Location.as:3427</c>, created by
        /// <c>UnitBossEncl.putLoc():105-110</c>): the Enclave Commander arena's shared rotation, one per
        /// room.
        ///
        /// <para><b>Why it lives on the room and not on a commander.</b> The three commanders take turns
        /// firing through one timer, and the timer has to survive a commander's death — <c>die()</c>
        /// clears <c>coord["liv"+tr]</c> (<c>:99</c>) and <c>Coord.step()</c> reads that flag to skip the
        /// dead (<c>Coord.as:72</c>). Three per-unit copies would drift apart the moment one of them
        /// died, and the fight would end up with three independent firing rights.</para>
        ///
        /// <para><b>Created lazily, by the first commander to tick.</b> AS3 creates it inside
        /// <c>putLoc</c>, which runs at placement; the port's placement hook may run before the room is
        /// resolvable, so the brain creates it on the first tick that has one
        /// (<c>BossEnclBrain.EnsureCoord</c>). A room rebuild drops this reference with the old
        /// <see cref="RoomInstance"/>, and each surviving commander re-marks itself live on its next
        /// tick — which is the same end state as a fresh <c>putLoc</c> for the ones still standing.</para>
        ///
        /// <para><b><c>[NonSerialized]</c>: it is a live timer, not room data.</b> Nothing about a
        /// half-expired firing window belongs in a save file, and Unity's serializer would otherwise try
        /// to walk the delegate the constructor holds.</para>
        /// </summary>
        [NonSerialized]
        public PFE.Systems.Combat.BossEnclCoord bossCoord;

        /// <summary>
        /// AS3 <c>Location.ups</c> (<c>Location.as:333-336</c>), as a count per <c>kolEn</c> slot: how
        /// many authored enemy points the room's template holds for each of the five point groups.
        ///
        /// <para><b>This is a capacity, and it is the other half of the enemy budget.</b>
        /// <c>RoomDifficulty.enemyCounts</c> is the <c>kolEn</c> budget that <c>Land.setLocDif</c> draws
        /// from the land's difficulty, and it is computed <i>without looking at the room at all</i>. The
        /// points are the room's own authoring. AS3 places
        /// <c>min(kolEn[i], ups[i].length)</c> enemies per group — the guard is
        /// <c>if(this.kolEn[_loc1_] &gt; 0 &amp;&amp; Boolean(this.ups[_loc1_].length))</c>
        /// (<c>Location.as:1060</c>) — so a room with a large budget and no points places nothing, and
        /// that is the oracle's behaviour rather than a fault. Recording the capacity is what lets a
        /// reader tell those two cases apart.</para>
        ///
        /// <para><b>It is the authored count, captured before the pass consumes it.</b>
        /// <c>setRandomUnits</c> splices points out of <c>ups[i]</c> as it places them (and clears the
        /// list outright once one remains), so by the end of the pass the array is empty and cannot be
        /// read back. The port captures it at partition time, which is the only point where the authored
        /// figure still exists. It is therefore an upper bound on what the pass can place, not a
        /// guarantee: <c>noHolesPlace</c> rooms additionally drop points that landed on a tile which
        /// cannot take an object (<c>Location.as:1062-1074</c>).</para>
        ///
        /// <para><b><c>[NonSerialized]</c>, deliberately.</b> It is derived from the template every time
        /// the room is populated, exactly like <c>units</c> and <c>objects</c>. Serialising it would let a
        /// stale capacity outlive the run that wrote it — the failure mode where scene-serialised output
        /// survives a domain reload while the lists that produced it do not.</para>
        /// </summary>
        [NonSerialized]
        public int[] upPointCounts = new int[LocationEnemySelector.GroupCount];

        // Special features
        public bool hasBackgroundLayer = false;

        /// <summary>
        /// AS3 <c>Location.noMap</c> (<c>Land.as:402</c>): this room sits on the land grid but must not be
        /// drawn on the minimap.
        ///
        /// <para><b>Set for the <c>z = 1</c> interior of a cell</b> — the room a <c>comein</c> (Z door)
        /// toggles to. AS3 builds it from the cell's <c>&lt;options back="…"&gt;</c> and stores it at
        /// <c>locs[x][y][1]</c> with <c>noMap = true</c> (<c>Land.as:392-406</c>), so the interior shares its
        /// cell's minimap tile with the exterior rather than adding a second one. The port's minimap is keyed
        /// on <c>x</c>/<c>y</c> only (<c>LandMinimapComposer</c>), so without this flag the two layers would
        /// draw over each other in the same cell — whichever the dictionary happened to yield last.</para>
        ///
        /// <para>It is deliberately a separate flag from <see cref="probId"/>: a prob room is kept off the
        /// grid by <i>not being registered in the land map at all</i>, whereas this room <b>is</b> registered
        /// (that registration is exactly what makes the Z-door toggle resolve) and only the drawing is
        /// suppressed.</para>
        /// </summary>
        public bool noMap = false;

        [NonSerialized]
        public RoomInstance backgroundRoom;

        // Metadata
        public string roomType = "";  // beg0, pass, roof, etc.

        [NonSerialized]
        private RoomObjectPhysicsLayer _objectPhysicsLayer;

        /// <summary>
        /// The service this room's physics layer plays prop landing samples through — thread E,
        /// replacing the retired <c>SoundBus.Current</c>. Stamped each heartbeat by <c>LandMap</c> (the
        /// one owner that sees every live room, generated or save-restored), so both the lazy creation
        /// below and an already-created layer receive it.
        /// </summary>
        [NonSerialized]
        private ISoundService _soundService;

        /// <summary>
        /// The service prop landing samples in this room play through; null is the soundless-scene
        /// answer. The setter propagates to a layer that already exists, so a late stamp is not lost.
        /// </summary>
        public ISoundService SoundService
        {
            get => _soundService;
            set
            {
                _soundService = value;
                if (_objectPhysicsLayer != null)
                {
                    _objectPhysicsLayer.SoundService = value;
                }
            }
        }

        public RoomObjectPhysicsLayer ObjectPhysicsLayer
        {
            get
            {
                if (_objectPhysicsLayer == null)
                {
                    _objectPhysicsLayer = new RoomObjectPhysicsLayer { SoundService = _soundService };
                }

                return _objectPhysicsLayer;
            }
        }

        /// <summary>
        /// The physics layer <b>if one already exists</b>, without creating one. Null for a room that
        /// has never had an object added nor been rebuilt.
        /// </summary>
        /// <remarks>
        /// <para><b>For read-only consumers only.</b> <see cref="ObjectPhysicsLayer"/> is lazy and
        /// allocates on first touch, so a diagnostic that read it would manufacture the very object it
        /// was trying to report on — and an empty layer is indistinguishable from a room with no props,
        /// which is the worst possible answer for a tool whose whole job is to report that count.</para>
        ///
        /// <para>Every room that has gone through <see cref="AddObject"/> or
        /// <see cref="RebuildRuntimeLayers"/> already has one, so null here means "this room genuinely
        /// has no physics layer", which is a fact worth reporting rather than papering over.</para>
        /// </remarks>
        public RoomObjectPhysicsLayer ExistingObjectPhysicsLayer => _objectPhysicsLayer;

        // ── Moving platforms ────────────────────────────────────────────────────────────────

        [NonSerialized]
        private MovingPlatformSystem _movingPlatforms;

        /// <summary>
        /// This room's moving platforms — the states behind AS3's <c>isMove</c>
        /// (<c>serv/Interact.as:130-152</c>).
        ///
        /// <para><b>Owned by the room because that is where the oracle keeps them.</b> In AS3 the state
        /// lives on each object's own <c>Interact</c>, which is created by <c>Location.setObjects</c>
        /// and destroyed with the location — so a room rebuild resets every platform, and nothing
        /// survives a land transition. Hanging the system off <see cref="RoomInstance"/> reproduces that
        /// lifecycle for free, and it is the same shape as <see cref="ObjectPhysicsLayer"/> directly
        /// above.</para>
        ///
        /// <para><b>Lazy, and rebuilt rather than replaced.</b> A room with no platforms — which is 542
        /// of the 639 imported rooms, since only 97 author an <c>allact</c> and only 73 <c>move</c> nodes
        /// exist in the whole game — should not pay for a dictionary. Once built it is rebuilt in place
        /// on every object-list change, so a caller holding the reference keeps a live one.</para>
        /// </summary>
        public MovingPlatformSystem MovingPlatforms => _movingPlatforms ??= new MovingPlatformSystem(this);

        /// <summary>
        /// The prob room's per-step driver — AS3 <c>Location.step</c>'s
        /// <c>if(this.prob) this.prob.step()</c> (<c>Location.as:3355-3358</c>).
        ///
        /// <para><b>Why a hook on the room rather than a call in the renderer.</b> The wave countdown is
        /// measured in <i>frames at 30 fps</i> (<c>t_wave</c>, <c>World.fps</c>), and this method is the
        /// port's one room step: it runs once per sim tick at exactly that rate
        /// (<c>SimTickOrder.RoomState</c>). Driving <c>prob.step()</c> from a <c>MonoBehaviour</c>'s
        /// <c>LateUpdate</c> would run it once per <i>rendered</i> frame, so a 15-second wave would
        /// arrive in 3 seconds on a 144 Hz display — a bug that looks like "the waves are too fast" and
        /// has nothing to do with the wave data.</para>
        ///
        /// <para><b>One slot, set by the room's own controller.</b> <see cref="ProbRoomSessions"/> is
        /// owned by the scene, not by the room, so the binding is a delegate the renderer installs when
        /// it presents the room and that no-ops when it is asked about a room it no longer presents. A
        /// room with no prob has no session and the delegate answers null on the first dictionary miss —
        /// the same cheap answer AS3's <c>if(this.prob)</c> gives.</para>
        /// </summary>
        public Action<RoomInstance> ProbStepHook;

        /// <summary>
        /// The <c>autoclose</c> countdown's fire slot — AS3 <c>Interact.step</c>'s
        /// <c>if(this.t_autoClose == 1) this.command("close")</c> (<c>serv/Interact.as:630-637</c>).
        ///
        /// <para><b>The countdown is advanced here; the <i>close</i> is not decided here.</b> The
        /// arithmetic is frame-exact and belongs to the one 30 Hz room step for the same reason
        /// <see cref="ProbStepHook"/> does, but firing <c>command("close")</c> means running a verb —
        /// which needs a dispatcher, and a room must not hold one. So the room decrements and calls this,
        /// and the binder runs the verb.</para>
        ///
        /// <para><b>Authority is the binder's question, not the room's.</b> In a co-op session both peers
        /// step the room, so both counters advance; only the host may run the resulting <c>close</c>,
        /// because that verb re-enters the object's <c>allAct</c> and would otherwise apply its effect
        /// twice. A client learns the door closed from <c>SimRoomDelta.DoorStates</c>, which replicates
        /// <c>runtimeState.isOpen</c> in both polarities. See
        /// <c>RoomVisualController.StepAutoClose</c> for the gate.</para>
        ///
        /// <para>Null is legitimate — an offline fixture, or a room presented by nothing — and makes the
        /// countdown count down to 1 and stop there, which is what AS3 does when <c>command</c> reaches a
        /// detached object.</para>
        /// </summary>
        public Action<RoomInstance, ObjectInstance> AutoCloseHook;

        /// <summary>
        /// The <c>moln</c> emitter's discharge slot — AS3 <c>Box.as:554-569</c>'s
        /// <c>if(this.moln_t &gt;= this.molnPeriod) { this.moln_t = 0; this.attMoln(); … }</c>.
        ///
        /// <para><b>The countdown is advanced here; the damage is not dealt here.</b> Same split as
        /// <see cref="AutoCloseHook"/> and for the same reason: the arithmetic is frame-exact and
        /// belongs to the one 30 Hz room step, while <c>attMoln</c> has to reach every live body in the
        /// room — and a room holds unit <i>records</i>, not bodies. So the room ticks and calls this,
        /// and the binder (which owns the spawned controllers) does the sweep.</para>
        ///
        /// <para><b>Authority is the binder's question.</b> Both peers advance the counter — it is a
        /// pure function of ticks elapsed, so they cannot disagree — but only the host may report the
        /// damage, because that is a write to authoritative health. The client learns it from the
        /// replicated <c>SimUnitState.Health</c>, exactly as it learns every other damage number.</para>
        ///
        /// <para>Null is legitimate (an offline fixture, a room presented by nothing) and makes the
        /// plates tick silently — the same shape AS3 has for a room whose <c>loc.units</c> is empty.</para>
        /// </summary>
        public Action<RoomInstance, ObjectInstance> MolnHook;

        /// <summary>
        /// AS3 <c>Location.electroDam</c> (<c>Location.as:213</c>) — the room's live electric field, in
        /// damage per shock, recomputed by <see cref="RecomputeElectro"/>.
        ///
        /// <para><b>Not a serialized setting; a derived reading of the room's own plates.</b>
        /// <c>Location.setObjects</c> computes it once at build (<c>:2029-2035</c>) and
        /// <c>Location.electroCheck</c> recomputes it on demand (<c>:2887-2898</c>) — nowhere else. A
        /// plate that opens or closes mid-room therefore does <b>not</b> change the field until someone
        /// presses an <c>elpanel</c>, which is the oracle's behaviour and the reason the panel exists as
        /// a verb at all. Folding it every tick would quietly make the switch pointless.</para>
        ///
        /// <para><b>Zero is the ordinary answer</b>: no room outside the <c>electro</c> family places a
        /// closed <c>elpanel</c>, and the plates in the boss enclosures and on the lands are authored
        /// <c>open="1"</c> or locked behind a door.</para>
        /// </summary>
        public float electroDamage;

        /// <summary>
        /// Whether <see cref="electroDamage"/> still needs recomputing — set by <see cref="Activate"/>
        /// and cleared once every object's emitter state has resolved.
        ///
        /// <para><b>Why a retry at all.</b> <see cref="Activate"/> runs before the presenters have
        /// resolved each object's <c>MapObjectDefinition</c> (that happens during the visual build), so
        /// the first fold can see definitions that are still null and would latch a field of zero for a
        /// room that is lethal. The retry is bounded — see <see cref="_electroRetryTicks"/> — so a room
        /// with a permanently missing definition does not pay a full object scan every tick for ever.
        /// </para>
        /// </summary>
        bool _electroPending = true;

        /// <summary>
        /// How many more ticks <see cref="_electroPending"/> may re-fold before it gives up. Two
        /// seconds at 30 fps: a definition that has not loaded by then is not going to, and a scan of a
        /// six-hundred-object room is not something to do per frame indefinitely.
        /// </summary>
        int _electroRetryTicks = 60;

        /// <summary>
        /// Whether a platform system has already been built. Lets a diagnostic ask without
        /// manufacturing one — the same reason <see cref="ExistingObjectPhysicsLayer"/> exists.
        /// </summary>
        public bool HasMovingPlatforms => _movingPlatforms != null;

        /// <summary>
        /// Re-scan the object list for platforms, <b>if a system has already been built</b>. Called from
        /// <see cref="AddObject"/>, <see cref="RemoveObject"/> and <see cref="RebuildRuntimeLayers"/>;
        /// deliberately a no-op otherwise, so populating a room does not allocate a system per prop.
        /// </summary>
        public void RefreshMovingPlatforms()
        {
            _movingPlatforms?.Rebuild();
        }

        // ── Tile mutation notification ──────────────────────────────────────────────────────

        /// <summary>
        /// Raised when tiles in this room change by a path outside the motor's own move
        /// resolution — tile destruction today, scripted edits and streaming later.
        ///
        /// <para>The region is in ROOM-LOCAL tile coordinates and <b>includes a one-tile border
        /// around the change</b>. That is not padding: derived geometry is built from runs of
        /// adjacent solid tiles, so removing one tile changes the surfaces of its neighbours too
        /// (a run splits in two, a vertical face appears). A listener that rebuilt only the exact
        /// tile would leave stale geometry one tile out.</para>
        ///
        /// <para>Listeners holding derived geometry — today the LowLevelPhysics2D chain mirror —
        /// rebuild here. This is a host-authoritative mutation notification, not Sim state;
        /// replication of the change itself is P4's concern.</para>
        /// </summary>
        public event Action<RoomInstance, RectInt> TilesMutated;

        /// <summary>
        /// Announces that tiles changed. Called by tile destruction and forwarded by
        /// <see cref="ITileQueryService.NotifyTilesMutated"/>. Safe to call with no listeners.
        ///
        /// <para><b>It also raises the relight request, unless <paramref name="relight"/> says
        /// otherwise.</b> AS3 sets <c>isRebuild</c> when a solid tile changes (<c>Location.as:2525</c>,
        /// <c>:2586</c>) and the room's step gate ORs <c>isRebuild</c> into the condition that runs
        /// the full <c>lighting()</c> pass (<c>Location.as:3398</c>) — so destroying a wall re-lights
        /// the room. The port raises this notification from exactly those paths (tile destruction in
        /// <c>TileDamageApplicator</c>, the damage path in <c>UnifiedTileQueryService</c>), so it is
        /// the same trigger, fed to the same request the door raises.</para>
        ///
        /// <para><b>The door is the exception, and the parameter exists for it.</b> AS3's
        /// <c>Box.setDoor</c> sets <c>isRebuild</c>/<c>isRelight</c> only when the door is OPENING
        /// (<c>Box.as:688-692</c> guards both with <c>if(param1)</c>) — closing a door deliberately
        /// buys no full light pass. But the port's chain mirror goes stale in BOTH directions (the
        /// door writes <c>phis</c> on every covered cell either way), so <c>DoorPropPresenter.SetOpen</c>
        /// and the script path must still notify on a close — with <c>relight: false</c>.</para>
        /// </summary>
        /// <param name="relight">Whether this mutation also requests the full light pass. Destruction
        /// and damage paths leave the default (<c>true</c>); door toggles pass <c>open</c>.</param>
        public void NotifyTilesMutated(RectInt tileRegion, bool relight = true)
        {
            if (relight)
            {
                RequestRelight();
            }

            TilesMutated?.Invoke(this, tileRegion);
        }

        /// <summary>
        /// Where this room's tiles stamp the decals a hit leaves — AS3's <c>Grafon.frontBmp</c>, minus
        /// the bitmap. Owned by the room's <c>RoomVisualController</c>, which sets it when it builds
        /// the decal layer and clears it when the visuals are torn down.
        ///
        /// <para><b>Nullable on purpose, and not a missing-feature apology.</b> AS3 guards every decal
        /// with <c>if(this.active)</c> — a hit in a room nobody is looking at is real and invisible.
        /// The port's equivalent of "nobody is looking" is "no layer to stamp into": a test, the
        /// headless harness and a host-simulated room the host is not drawing all leave this null,
        /// and <see cref="TileDamageApplicator"/> treats that as the oracle's guard rather than an
        /// error.</para>
        /// </summary>
        public TileDecalLayer Decals { get; set; }

        /// <summary>
        /// "The light field is stale — re-run the full pass next frame." The port of AS3's
        /// <c>Location.isRelight</c> (<c>Location.as:121</c>).
        ///
        /// <para><b>Why this lives on the room and not on the renderer.</b> AS3 keeps the flag on the
        /// <c>Location</c> — the room — and both the writer (<c>Box.setDoor</c>, a prop) and the
        /// reader (<c>Location.step</c>) reach it through the room. <see cref="RoomInstance"/> is the
        /// port's <c>Location</c>, and both <c>DoorPropPresenter</c> and <c>RoomBackdropRenderer</c>
        /// already hold one, so no new wiring is needed and the flag survives either side being
        /// recreated.</para>
        ///
        /// <para><b>One-shot, like the oracle.</b> AS3 clears it unconditionally every frame
        /// (<c>Location.as:3407</c>) and re-arms it from the event, so a request means "relight once",
        /// not "relight until cancelled". <see cref="ConsumeRelightRequest"/> is the read-and-clear;
        /// polling it twice returns <c>true</c> then <c>false</c>.</para>
        ///
        /// <para><b>Writers:</b> <see cref="NotifyTilesMutated"/> (a solid tile changed — AS3
        /// <c>isRebuild</c>) and the door-open path (<c>Box.as:688-691</c> — AS3 <c>isRelight</c>).
        /// <b>Reader:</b> the visibility-mask refresh gate.</para>
        /// </summary>
        public void RequestRelight()
        {
            _relightRequested = true;
        }

        /// <summary>
        /// Reads and clears the pending relight request. Returns <c>true</c> exactly once per
        /// <see cref="RequestRelight"/> — see that method for why it is one-shot.
        /// </summary>
        public bool ConsumeRelightRequest()
        {
            if (!_relightRequested)
            {
                return false;
            }

            _relightRequested = false;
            return true;
        }

        private bool _relightRequested;

        public void RebuildRuntimeLayers()
        {
            ObjectPhysicsLayer.Rebuild(objects);
            RefreshMovingPlatforms();
        }

        public void AddObject(ObjectInstance obj)
        {
            if (obj == null)
            {
                return;
            }

            obj.EnsureStructuredData();

            // Assigned once, here, so it is a function of population order and never of list position.
            // Every add path (authored table, prob room, runtime spawn) funnels through this method,
            // which is why a single line is enough to give every object a stable identity.
            if (obj.spawnIndex < 0)
            {
                obj.spawnIndex = objects.Count;
            }

            // AS3 `Obj.begX/begY` — the authored spot, recorded once. `RestoreFallenProps` writes it
            // back when a prop that fell out of a bottomless room is brought back on the next visit
            // (`Box.setNull(true)`, `Box.as:483-491`). Guarded rather than unconditional so a re-add of
            // an object already moved by the simulation does not overwrite the authored position with
            // its current one.
            if (!obj.spawnPositionCaptured)
            {
                obj.spawnPosition = obj.position;
                obj.spawnPositionCaptured = true;
            }

            objects.Add(obj);
            ObjectPhysicsLayer.Register(obj);
            RefreshMovingPlatforms();
        }

        public bool RemoveObject(ObjectInstance obj)
        {
            if (obj == null)
            {
                return false;
            }

            bool removed = objects.Remove(obj);
            if (removed)
            {
                ObjectPhysicsLayer.Unregister(obj);
                RefreshMovingPlatforms();
            }

            return removed;
        }

        public void ClearObjects()
        {
            objects.Clear();
            RebuildRuntimeLayers();
        }

        /// <summary>
        /// Register a dropped item on this room's floor. See <see cref="droppedItems"/>.
        /// </summary>
        /// <remarks>
        /// No <c>ObjectPhysicsLayer</c> registration and no <c>RefreshMovingPlatforms</c>: loot is not a
        /// prop. AS3's <c>Loot</c> derives from <c>Obj</c> but never takes part in <c>Box.forces()</c> or
        /// <c>checkShelf</c>, and the port's pickup is a trigger collider that nothing can stand on. A
        /// record here is a <i>fact about the room</i>, not a body in it.
        ///
        /// <para><b>This is where a stack gets its identity.</b> Minting here rather than at the drop
        /// site means every path that files a record — the pickup's own spawn, the save loader, a
        /// restored room — gets an id without having to remember. A caller that already has one keeps
        /// it, so re-adding a record is not a re-identity.</para>
        /// </remarks>
        public void AddDroppedItem(DroppedItemInstance item)
        {
            if (item == null)
            {
                return;
            }

            item.entityHash = PFE.Core.Ids.DroppedItemIdentityRules.Resolve(
                item.entityHash, PFE.Core.RuntimeEntityIdContext.AllocateRuntimeId);

            droppedItems ??= new List<DroppedItemInstance>();
            droppedItems.Add(item);
        }

        /// <summary>Forget a dropped item — it was taken, or its view is being torn down for good.</summary>
        public bool RemoveDroppedItem(DroppedItemInstance item)
        {
            if (item == null || droppedItems == null)
            {
                return false;
            }

            return droppedItems.Remove(item);
        }

        public bool TryFindNearestTelekineticObject(Vector2 origin, float maxDistancePixels, out ObjectInstance obj)
        {
            ObjectPhysicsLayer.EnsureSynchronized(objects);
            return ObjectPhysicsLayer.TryFindNearestTelekineticObject(origin, maxDistancePixels, out obj);
        }

        /// <param name="holderFraction">
        /// AS3 <c>fracLevit = fraction</c> — see <c>RoomObjectPhysicsLayer.TrySetTelekineticHold</c>.
        /// The three live grab sites (<c>PlayerTelekinesisController</c>,
        /// <c>AlicornTelekinesis</c>, <c>BossAlicornTelekinesis</c>) call the layer directly because
        /// they need the holder's <c>teleSpeed</c>/<c>teleAccel</c> too, so this wrapper is for a
        /// caller that has nothing but a faction — and it must pass it, or the prop it hands over
        /// will happily damage its own thrower (<c>Box.as:924</c>).
        /// </param>
        public bool TryHoldObject(ObjectInstance obj, Vector2 targetPosition, int holderFraction = 0)
        {
            ObjectPhysicsLayer.EnsureSynchronized(objects);
            return ObjectPhysicsLayer.TrySetTelekineticHold(obj, targetPosition, 0f, 0f, holderFraction);
        }

        public bool TryReleaseHeldObject(ObjectInstance obj, Vector2 releaseVelocity, bool treatAsThrow = true,
                                         int throwGraceTicks = 0)
        {
            ObjectPhysicsLayer.EnsureSynchronized(objects);
            return ObjectPhysicsLayer.TryReleaseTelekineticHold(obj, releaseVelocity, treatAsThrow, throwGraceTicks);
        }

        public bool TryApplyObjectImpulse(ObjectInstance obj, Vector2 deltaVelocity, bool treatAsThrow = false,
                                          int throwGraceTicks = 0)
        {
            ObjectPhysicsLayer.EnsureSynchronized(objects);
            return ObjectPhysicsLayer.TryApplyImpulse(obj, deltaVelocity, treatAsThrow, throwGraceTicks);
        }

        /// <summary>
        /// Initialize tile grid.
        /// </summary>
        public void InitializeTiles()
        {
            tiles = new TileData[width, height];
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    tiles[x, y] = new TileData
                    {
                        gridPosition = new Vector2Int(x, y)
                    };
                }
            }
        }

        /// <summary>
        /// Get tile at pixel position.
        /// </summary>
        public TileData GetTileAt(Vector2 pixelPos)
        {
            Vector2Int tileCoord = WorldCoordinates.PixelToTile(pixelPos);
            return GetTileAtCoord(tileCoord);
        }

        /// <summary>
        /// Get tile at tile coordinates.
        /// </summary>
        public TileData GetTileAtCoord(Vector2Int coord)
        {
            // The `tiles == null` test is load-bearing, not defensive padding. `width`/`height` have
            // non-zero defaults (WorldConstants.ROOM_WIDTH/HEIGHT) while `tiles` has no initialiser,
            // so a RoomInstance that exists but has not been filled in yet passes the bounds check
            // below and dereferences a null array. That is reachable in practice: Unity cannot
            // serialise a multidimensional array, so `tiles` is also lost when a script recompile
            // triggers a domain reload while the game is running. Returning null — "no tile here" —
            // is exactly what the bounds check already means, so this keeps one contract.
            if (tiles == null ||
                coord.x < 0 || coord.x >= width ||
                coord.y < 0 || coord.y >= height)
            {
                return null;
            }
            return tiles[coord.x, coord.y];
        }

        /// <summary>
        /// Check collision with tiles at position (room-local coordinates).
        /// Converted to world-pixel bounds and evaluated against unified tile collision logic.
        /// </summary>
        public bool CheckCollision(Vector2 pos, Vector2 size)
        {
            float roomWorldPixelX = WorldCoordinates.RoomOriginPixelX(landPosition.x, borderOffset);
            float roomWorldPixelY = WorldCoordinates.RoomOriginPixelY(landPosition.y, borderOffset);

            Rect worldBounds = new Rect(pos.x + roomWorldPixelX, pos.y + roomWorldPixelY, size.x, size.y);

            return TileCollisionMath.CheckCollision(
                this,
                worldBounds,
                roomWorldPixelX,
                roomWorldPixelY,
                platformThreshold: TileQueryConstants.PorogGrounded,
                isTransparent: false,
                canFallThroughPlatforms: false,
                velocityY: 0f);
        }

        /// <summary>
        /// Get ground height at position (handles slopes).
        /// </summary>
        public float GetGroundHeight(Vector2 pos)
        {
            TileData tile = GetTileAt(pos);
            if (tile != null)
            {
                return tile.GetGroundHeight(pos.x);
            }
            return pos.y;
        }

        /// <summary>
        /// Whether the two tiles directly beneath a pair of feet are <b>walls</b> — AS3
        /// <c>UnitZombie.setPos</c>'s bury test (<c>UnitZombie.as:197-199</c>):
        /// <c>kop1 = loc.getAbsTile(X - 10, Y + 10); kop2 = loc.getAbsTile(X + 10, Y + 10);
        /// kop1.phis &gt; 0 &amp;&amp; kop2.phis &gt; 0</c>.
        ///
        /// <para><b>The offsets are the oracle's and they are feet-relative.</b> <c>Y + 10</c> is 10 px
        /// <i>below</i> the feet and <c>X ± 10</c> is the left and right foot, so the two probes name the
        /// single tile the unit is standing on, sampled at each foot. AS3 Y runs downward and this
        /// room's does not, so "below" is <c>y - 10</c> here — the mirror, not a floor.</para>
        ///
        /// <para><b>Why <c>physicsType == Wall</c> and not <see cref="TileData.IsSolid"/>.</b>
        /// <c>phis &gt; 0</c> is exactly "this cell is a real wall", and the decoder preserves that 1:1 —
        /// <c>TileDecoder.MapPhysicsType</c> maps every non-zero <c>phis</c> to <c>Wall</c>, while
        /// <c>Platform</c> is written only for a <c>shelf</c> form and <c>Stair</c> only for a
        /// <c>stair</c> overlay, both of which AS3 leaves at <c>phis == 0</c>
        /// (<c>Tile.as:182-186</c>). <see cref="TileData.IsSolid"/> is <c>&gt;= Wall</c>, so it would also
        /// admit catwalks and slopes — tiles AS3's test says are <i>not</i> solid ground. That difference
        /// is observable: an ambusher standing on a catwalk would bury here and would not in the
        /// oracle.</para>
        ///
        /// <para><b>Same expression as <c>ProjectileOcclusionRule.BlocksProjectile</c>, different
        /// question.</b> That rule asks "does this tile stop a bullet"; this asks "can a unit hide in the
        /// floor here". They coincide today because both reduce to <c>phis &gt; 0</c>. Do not merge them —
        /// one of the two will want to change.</para>
        /// </summary>
        /// <param name="roomLocalFeetPixels">
        /// The feet in <b>room-local pixels</b> — the space <c>UnitInstance.position</c> is in, i.e.
        /// world pixels with <c>ITileQueryService.OriginPixel</c> subtracted. Not world pixels: the
        /// origin is non-zero for every room but the one at land (0,0).
        /// </param>
        public bool HasWallUnderFeet(Vector2 roomLocalFeetPixels)
        {
            const float footOffsetPixels = 10f;

            return IsWallAtRoomLocalPixels(new Vector2(
                       roomLocalFeetPixels.x - footOffsetPixels,
                       roomLocalFeetPixels.y - footOffsetPixels))
                && IsWallAtRoomLocalPixels(new Vector2(
                       roomLocalFeetPixels.x + footOffsetPixels,
                       roomLocalFeetPixels.y - footOffsetPixels));
        }

        /// <summary>
        /// Whether the single tile containing a <b>room-local pixel point</b> is a <b>wall</b> —
        /// the general form of the probe <see cref="HasWallUnderFeet"/> is built from.
        ///
        /// <para><b>Same predicate as <see cref="HasWallUnderFeet"/>, one point instead of two.</b> That
        /// method's doc explains why "wall" means <c>physicsType == TilePhysicsType.Wall</c> and not
        /// <see cref="TileData.IsSolid"/>; the same reasoning applies verbatim here, so it is not
        /// repeated. Read that first.</para>
        ///
        /// <para><b>Why this exists as a public point probe.</b> AS3 asks the same
        /// "is the tile at this point a wall" question at points that are <i>not</i> the feet:
        /// <c>UnitZombie.checkJump</c> (<c>UnitZombie.as:465-484</c>) samples four headroom points
        /// 85 and 125 px above the feet plus 40 px ahead, and the walk loop's wall test
        /// (<c>UnitZombie.as:753-763</c>) samples the tile ahead at body height. Both are the same
        /// <c>phis &gt; 0</c> test at a different offset. Exposing one point probe means the bury test,
        /// the jump's headroom test and the wander's wall test cannot drift apart into three subtly
        /// different notions of "wall".</para>
        /// </summary>
        /// <param name="roomLocalPixels">
        /// Any point in <b>room-local pixels</b> — the space <c>UnitInstance.position</c> is in, i.e.
        /// world pixels with <c>ITileQueryService.OriginPixel</c> subtracted. The point is floored to a
        /// tile, so it need not be the centre or a corner of one.
        /// </param>
        public bool IsWallAtRoomLocalPixels(Vector2 roomLocalPixels)
        {
            return IsWallAtTile(WorldCoordinates.PixelToTile(roomLocalPixels));
        }

        bool IsWallAtTile(Vector2Int coord)
        {
            // GetTileAtCoord already answers null for an out-of-bounds coordinate, which is the right
            // answer here: there is no floor outside the room, so an ambusher cannot bury there and a
            // jumper cannot claim headroom there.
            TileData tile = GetTileAtCoord(coord);
            return tile != null && tile.physicsType == TilePhysicsType.Wall;
        }

        /// <summary>
        /// Whether the single tile containing a <b>room-local pixel point</b> is something a unit could
        /// hop <b>onto</b> — AS3 <c>UnitZombie.as:794</c>/<c>:813</c>,
        /// <c>_loc1_.phis == 1 || _loc1_.shelf</c>.
        ///
        /// <para><b>Why this is not <see cref="IsWallAtRoomLocalPixels"/> plus a shelf test at the call
        /// site.</b> The two mappings are the subtle part and they belong in one place, next to each
        /// other so they can be read against each other. <c>TileDecoder.MapPhysicsType</c> maps
        /// <b>every</b> non-zero <c>phis</c> to <see cref="TilePhysicsType.Wall"/>, and
        /// <see cref="TilePhysicsType.Platform"/> is written <i>only</i> for a <c>shelf</c> form on a
        /// <c>phis == 0</c> base — so the oracle's two terms are exactly <c>Wall || Platform</c>.
        /// <see cref="TileData.IsSolidOrShelf"/> is that predicate and carries the full reasoning,
        /// including why it is deliberately not <see cref="TileData.IsSolid"/>.</para>
        ///
        /// <para><b>Out of bounds is <c>false</c>, which is AS3's answer and not a fallback.</b>
        /// <c>Location.getAbsTile</c> returns the sentinel <c>otstoy = new Tile(-1,-1)</c>
        /// (<c>Location.as:269</c>) for a point outside the room, and <c>Tile</c>'s fields are declared
        /// <c>phis:int = 0</c> / <c>shelf:Boolean = false</c> (<c>Tile.as:18</c>, <c>:20</c>) — so the
        /// oracle reads "nothing there" too. <see cref="GetTileAtCoord"/> answers <c>null</c> for the
        /// same point; the two agree by construction, and a test asserts it.</para>
        /// </summary>
        /// <param name="roomLocalPixels">
        /// Any point in <b>room-local pixels</b> — the space <c>UnitInstance.position</c> is in. Floored
        /// to a tile, so it need not be a centre or a corner.
        /// </param>
        public bool IsSolidOrShelfAtRoomLocalPixels(Vector2 roomLocalPixels)
        {
            TileData tile = GetTileAt(roomLocalPixels);
            return tile != null && tile.IsSolidOrShelf();
        }

        /// <summary>
        /// Activate this room (called when player enters).
        /// From AS3: Location.reactivate()
        /// </summary>
        public void Activate()
        {
            isActive = true;
            isVisited = true;

            // A new visit starts with every area unseen — AS3 builds the Location's Areas here. See
            // ResetAreaLatches for why a rebuild must NOT go through this.
            ResetAreaLatches();

            RebuildRuntimeLayers();

            // AS3 `Location.setObjects` folds the electric field once, at build (`:2029-2035`). Done
            // here rather than in the constructor because the object list is not complete until the
            // room is populated, and re-armed on every visit because a plate opened last time is part
            // of the saved state this room was rebuilt from.
            _electroPending = true;
            _electroRetryTicks = 60;
            RecomputeElectro();

            // Activate units
            foreach (var unit in units)
            {
                if (unit != null && !unit.IsDead)
                {
                    unit.Activate();
                }
            }

            // Activate objects
            foreach (var obj in objects)
            {
                if (obj != null)
                {
                    obj.Activate();
                }
            }

            RestoreFallenProps();
        }

        /// <summary>
        /// AS3 <c>Location.reactivate</c>'s <c>_loc2_.setNull(...)</c> pass
        /// (<c>Location.as:2216-2225</c>) — the half of it that matters here: a prop that fell out of a
        /// bottomless room comes back.
        ///
        /// <para><b>The oracle's restore is <c>Box.setNull(true)</c></b> (<c>Box.as:483-491</c>):
        /// <c>if(!dead &amp;&amp; invis &amp;&amp; param1) { invis = false; X = begX; Y = begY; dx = dy = 0;
        /// ... }</c>. So the prop returns to its <i>authored</i> position with no velocity, not to
        /// wherever it was when it left. That is what this does: <c>position</c> is reset from the
        /// template's placement, which the room kept.</para>
        ///
        /// <para><b>Restores only the props that fell, never a scripted <c>off</c>.</b> That is the whole
        /// reason <see cref="ObjectInstance.fellOutOfWorld"/> is a separate field — see its doc.</para>
        ///
        /// <para><b>One recorded divergence.</b> The oracle gates the restore on
        /// <c>param1 - this.nAct &gt; 2 || param1 == 0 || prob &amp;&amp; !prob.closed</c>, i.e. it skips
        /// it for a room the player re-enters within two room-activations. The port has no per-visit
        /// counter, so it restores on every <c>Activate</c>. The visible difference is a prop
        /// reappearing after a walk-out-and-back that AS3 would have left gone for one more visit —
        /// strictly more forgiving, and never a prop that AS3 restores and the port does not.</para>
        /// </summary>
        public void RestoreFallenProps()
        {
            if (objects == null) return;

            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance obj = objects[i];
                if (obj == null || !obj.fellOutOfWorld) continue;

                obj.fellOutOfWorld = false;
                obj.isActive = true;

                // `X = this.begX; Y = this.begY; dx = dy = 0;` — the authored placement, not the
                // position the prop had when it went over the edge.
                obj.position = obj.spawnPosition;
                obj.EnsureStructuredData();
                obj.runtimeState.dynamicState.velocity = Vector2.zero;
                obj.runtimeState.dynamicState.isGrounded = false;
                obj.runtimeState.dynamicState.isThrown = false;
                obj.runtimeState.dynamicState.isHeldByTelekinesis = false;
                obj.runtimeState.dynamicState.hasTelekineticTarget = false;
                obj.runtimeState.dynamicState.throwGraceTicks = 0;
            }
        }

        /// <summary>
        /// Forgets every area's occupancy and <c>@port</c> latch, so the next poll sees a fresh visit.
        ///
        /// <para><b>Called when the room becomes active, and nowhere else.</b> That is the exact
        /// lifetime AS3 gives <c>preactive</c>: a <c>Location</c> and its <c>Area</c> objects are built
        /// when the player enters and discarded when he leaves, so the latch is per <i>visit</i>.</para>
        ///
        /// <para>This distinction is the whole fix. A rebuild or a same-room save load re-renders the
        /// room but never leaves it — <c>RoomStreamingManager.ActivateRoom</c> refuses to reactivate the
        /// room already presented — so the latch survives and the story script does not replay. Walking
        /// out through a door and back does reactivate, so the latch clears and the areas that are
        /// supposed to fire on <i>every</i> entry still do.</para>
        /// </summary>
        public void ResetAreaLatches()
        {
            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance obj = objects[i];
                if (obj == null) continue;
                obj.areaOccupantMask = 0;
                obj.areaPortWasActive = false;
            }
        }

        /// <summary>
        /// Drop every corpse from <see cref="units"/> — AS3 <c>Location.resetUnits()</c>
        /// (<c>Location.as:2243</c>), whose body is <c>units = units.filter(u =&gt; u.sost &lt; 4)</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle drops corpses on re-entry, not at death, and that timing is load-bearing.</b>
        /// A prob room counts its waves off this list during the fight (<c>ProbRoomSession</c> reads
        /// <c>IsStanding = !IsDead</c>), so removing a record the frame it dies would complete a wave a
        /// beat early. Called from <c>RoomUnitSpawner.RefreshAll</c>, which is the port's reactivate
        /// moment: <c>RoomVisualController.Initialize</c> runs it on every room build, including the one
        /// a door transition triggers.</para>
        ///
        /// <para><b>Why a prune is needed at all, now that <c>isDead</c> is written at death.</b> Without
        /// it the list grows for the whole session, and two things read it as "what is in this room": a
        /// script's <c>@targ</c> lookup (<c>RoomUnitSpawner.UnitCommand</c>), which would still resolve a
        /// unit the player killed three rooms ago, and the debug counters. AS3 has the same two readers
        /// and the same prune for the same reason.</para>
        /// </remarks>
        /// <returns>How many records were dropped.</returns>
        public int PruneDeadUnits()
        {
            // The rule is in RoomStateRules so it can be fixture-pinned offline; this method exists so a
            // caller does not have to reach through `room.units` to ask the room to tidy itself.
            return RoomStateRules.PruneDeadUnits(units);
        }

        /// <summary>
        /// Deactivate this room (called when player leaves).
        /// </summary>
        public void Deactivate()
        {
            isActive = false;

            // AS3's `gwalls` takes its `else` arm — `t_ghost = 0; dieTile()` — for every ghost wall in a
            // location that is not active (`Location.as:3078-3082`), so walking out of a room does not
            // leave its walls standing for whenever the player comes back. The sweep only runs from
            // `Update`, which returns early on an inactive room, so this is the only place that can do
            // it.
            PFE.Systems.Magic.GhostWallPlacer.ClearAll(this);

            // Deactivate units
            foreach (var unit in units)
            {
                if (unit != null)
                {
                    unit.Deactivate();
                }
            }

            // Deactivate objects
            foreach (var obj in objects)
            {
                if (obj != null)
                {
                    obj.Deactivate();
                }
            }
        }

        /// <summary>
        /// Update room (called every frame if active).
        /// From AS3: Location.step()
        /// </summary>
        /// <remarks>
        /// Uses <see cref="RoomObjectPhysicsLayer.LegacyPerFrameDeltaTime"/>, the historical hardcoded
        /// 1/60 step, so the per-frame driver's behaviour is unchanged by the sim-tick work. The
        /// sim-driven heartbeat calls <see cref="Update(float)"/> with <c>SimClock.SimDt</c> instead.
        /// </remarks>
        public void Update()
        {
            Update(RoomObjectPhysicsLayer.LegacyPerFrameDeltaTime);
        }

        /// <summary>
        /// Update room with an explicit simulation step. One call advances the room by
        /// <paramref name="deltaTime"/> seconds; at <c>SimClock.SimDt</c> that is exactly one AS3
        /// frame at 30 fps.
        /// </summary>
        public void Update(float deltaTime)
        {
            if (!isActive) return;

            // The electric field's first fold can run before the definitions are attached — see
            // `RecomputeElectro`. Bounded retry rather than a per-tick scan for ever.
            if (_electroPending && _electroRetryTicks > 0)
            {
                _electroRetryTicks--;
                RecomputeElectro();
            }

            // `sp_gwall`'s tiles age here, before anything reads the grid this step — AS3 ages them in
            // `Location.step` (`:3417-3424`), at the same point in the frame. Outside the profiler
            // region on purpose: the sweep is one float compare per cell and would otherwise be charged
            // to `room.tick`'s self time, where it would read as the room step getting slower.
            PFE.Systems.Magic.GhostWallPlacer.Sweep(this, deltaTime);

            // `room.tick` is the per-frame room step (called from the sim tick when the sim drives,
            // and from the legacy Update otherwise). `room.tick.units` / `room.tick.objects` are the
            // two loops that scale with how many of each the room holds — which is the whole
            // difference between the camp and a corridor.
            using (PFE.Core.Profiling.PfeProfiler.Region("room.tick",
                "physics: one room step. Children are the prop layer and the unit/object loops; self is the rest."))
            {
            // AS3 `Location.step` steps the prob BEFORE the object list (`Location.as:3355-3358`), and
            // before the unit/object loops here for the same reason: a wave it spawns this step is
            // appended to `units`, and the loop below then reads the list with the new bodies in it.
            //
            // Rare enough to sit outside its own profiler region: a wave fires four times per room, and
            // everything else is a null-conditional on a delegate.
            ProbStepHook?.Invoke(this);

            using (PFE.Core.Profiling.PfeProfiler.Region("phys.objects.tick",
                "physics: RoomObjectPhysicsLayer.Update — the prop physics tick (sync + every dynamic prop's step)."))
            {
                ObjectPhysicsLayer.Update(this, deltaTime);
            }

            // Update units
            using (PFE.Core.Profiling.PfeProfiler.Region("room.tick.units",
                "physics: per-frame unit loop. ObjectInstance.Update/UnitInstance.Update are empty, so this should be ~0."))
            {
                // No prune here. This loop used to remove dead units from `units` on the tick they died,
                // which was both unreachable in gameplay (nothing ever set `isDead` at death — only the
                // save loader did) and in the wrong place: AS3 drops corpses on re-entry, in
                // `resetUnits()` (`Location.as:2243`), and a prob room counts its waves off this list
                // during the fight. `Activate` is now the one owner of that prune.
                for (int i = 0; i < units.Count; i++)
                {
                    if (units[i] != null && !units[i].IsDead)
                    {
                        units[i].Update();
                    }
                }
            }

            // Update objects
            using (PFE.Core.Profiling.PfeProfiler.Region("room.tick.objects",
                "physics: per-frame prop loop. ObjectInstance.Update is empty, so this should be ~0."))
            {
                foreach (var obj in objects)
                {
                    if (obj != null)
                    {
                        obj.Update();
                        StepAutoClose(obj);
                        StepMoln(obj);
                    }
                }
            }
            }
        }

        /// <summary>
        /// One <c>Interact.step</c> for one object's <c>autoclose</c> countdown
        /// (<c>serv/Interact.as:630-637</c>).
        ///
        /// <para><b>Inline rather than in a second loop.</b> AS3's countdown lives inside the same
        /// per-object <c>step</c> as everything else the object does, and folding it into the loop that is
        /// already walking <c>objects</c> costs one int compare for the 600-odd objects that author no
        /// <c>autoclose</c> — cheaper than a second traversal, and it keeps the fire ordered with the
        /// object's own tick.</para>
        ///
        /// <para><b>Armed objects only.</b> The guard is <c>ticks &gt; 0</c>, i.e. exactly AS3's, so an
        /// object that never arms pays a single comparison.</para>
        /// </summary>
        private void StepAutoClose(ObjectInstance obj)
        {
            if (obj.runtimeState == null || obj.runtimeState.autoCloseTicks <= 0)
            {
                return;
            }

            if (PFE.Systems.Map.Actions.AutoCloseRule.Step(ref obj.runtimeState.autoCloseTicks))
            {
                AutoCloseHook?.Invoke(this, obj);
            }
        }

        /// <summary>
        /// One <c>Box.step</c> of one prop's <c>moln</c> countdown — AS3 <c>Box.as:554-569</c>.
        ///
        /// <para><b>Inline in the same loop as <see cref="StepAutoClose"/>, for the same reason:</b>
        /// the oracle keeps both counters inside the object's own <c>step</c>, so folding them into the
        /// traversal the room already does costs one delegate-null test and one float compare for the
        /// 600-odd props that author no <c>moln</c>, instead of a second walk over the room.</para>
        ///
        /// <para><b>The first call resolves the prop's emitter state and seeds the phase.</b> The
        /// definition is attached during the visual build, so this cannot be done at
        /// <see cref="AddObject"/> time; <see cref="ObjectInstance.TryResolveEmitter"/> answers
        /// <c>false</c> until it can, and the call is simply retried on the next tick.</para>
        /// </summary>
        private void StepMoln(ObjectInstance obj)
        {
            if (obj.runtimeState == null || !obj.TryResolveEmitter() || obj.molnDamage <= 0f)
            {
                return;
            }

            if (MolnRule.Step(ref obj.runtimeState.molnTicks, obj.molnPeriod))
            {
                MolnHook?.Invoke(this, obj);
            }
        }

        /// <summary>
        /// Recompute <see cref="electroDamage"/> from the room's own plates — AS3
        /// <c>Location.electroCheck</c> (<c>Location.as:2887-2898</c>) and the identical fold inlined in
        /// <c>setObjects</c> (<c>:2029-2035</c>).
        ///
        /// <para><b>Called from <see cref="Activate"/> and from the <c>electro_check</c> terminal, and
        /// nowhere else.</b> Those are the oracle's only two call sites. In particular it is <i>not</i>
        /// called when a plate opens: <c>Interact.setAct</c> does not recompute the field, so a room
        /// whose plates are opened by a script keeps its old reading until an <c>elpanel</c> is pressed.
        /// </para>
        ///
        /// <para><b>The fold keeps the retry latch honest.</b> A null definition on any object means
        /// "not resolved yet", not "no charge", so the pending flag survives and
        /// <see cref="Update(float)"/> tries again — bounded by <see cref="_electroRetryTicks"/>.</para>
        /// </summary>
        public void RecomputeElectro()
        {
            float field = 0f;
            bool allResolved = true;

            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance obj = objects[i];
                if (obj == null)
                {
                    continue;
                }

                if (!obj.TryResolveEmitter())
                {
                    allResolved = false;
                    continue;
                }

                bool open = obj.runtimeState != null && obj.runtimeState.isOpen;
                field = ElectroFieldRule.Stronger(field, ElectroFieldRule.Contribution(open, obj.electroDamage));
            }

            electroDamage = field;
            _electroPending = !allResolved;
            _electroRetryTicks = allResolved ? 0 : _electroRetryTicks;
        }

        /// <summary>
        /// Limited update (called for previous room).
        /// From AS3: Location.stepInvis()
        /// </summary>
        public void UpdateLimited()
        {
            // Only update active objects, no AI
            foreach (var obj in objects)
            {
                if (obj != null && obj.isActive)
                {
                    obj.UpdateLimited();
                }
            }
        }

        /// <summary>
        /// The player's spawn position in this room, in <b>room-local</b> pixels.
        /// </summary>
        /// <remarks>
        /// <para>Delegates to <see cref="RoomSetup.FindPlayerSpawnPixels"/>, the port's single spawn
        /// resolver: it mirrors the stored AS3 row, applies AS3's own bottom-centre anchor, refuses a
        /// spawn point that names a wall, and spirals for a standable tile when it must. This method
        /// used to re-implement Priority 1/2 with a raw <c>tileCoord * TILE_SIZE</c>, which is the
        /// duplicated seam that let the two answers disagree in the first place.</para>
        /// <para>Room-local, not world. For the prob-door and land-entry paths use
        /// <see cref="GetPlayerSpawnWorldPoint"/> / <see cref="GetPlayerSpawnWorldUnity"/>.</para>
        /// </remarks>
        public Vector2 GetPlayerSpawnPoint()
        {
            return RoomSetup.FindPlayerSpawnPixels(this);
        }

        /// <summary>
        /// The player's spawn position in <b>world</b> pixels — room-local plus the room's origin.
        /// </summary>
        /// <remarks>
        /// A prob room is off the land grid but still has a real coordinate
        /// (<c>ProbTransition.ProbRoomLandPosition</c>), and this port's own contract is that every
        /// world quantity derived from a room comes from that origin — see the <c>probId</c> remarks
        /// above. It is zero for a room at land (0,0), which is why an omitted origin survives casual
        /// testing.
        /// </remarks>
        public Vector2 GetPlayerSpawnWorldPoint()
        {
            return GetPlayerSpawnPoint() + WorldCoordinates.RoomOriginPixel(this);
        }

        /// <summary>
        /// The player's spawn position as a Unity <b>world</b> position.
        /// </summary>
        public Vector3 GetPlayerSpawnWorldUnity()
        {
            return WorldCoordinates.PixelToUnity(GetPlayerSpawnWorldPoint());
        }

        /// <summary>
        /// Save room state.
        /// </summary>
        public void SaveState()
        {
            // Save tile modifications
            foreach (var tile in tiles)
            {
                if (tile != null)
                {
                    // Tile state is serialized automatically
                }
            }

            // Save entity states
            foreach (var unit in units)
            {
                unit.SaveState();
            }

            foreach (var obj in objects)
            {
                obj.SaveState();
            }
        }

        /// <summary>
        /// Load room state.
        /// </summary>
        public void LoadState()
        {
            // Load entity states
            foreach (var unit in units)
            {
                unit.LoadState();
            }

            foreach (var obj in objects)
            {
                obj.LoadState();
            }

            RebuildRuntimeLayers();
        }
    }

    /// <summary>
    /// Placeholder for Unit instance (will be implemented separately).
    /// </summary>
    [Serializable]
    public class UnitInstance
    {
        public string unitId;
        public string entityId = "";
        public string unitType = "";

        /// <summary>
        /// The <c>uid</c> the room authored on this placement, or <c>""</c>.
        ///
        /// <para><b>Why a unit needs one at all.</b> AS3 keeps <i>one</i> lookup table per land —
        /// <c>Script.as:218-236</c> resolves every <c>@targ</c> through
        /// <c>this.land.uidObjs[param1.targ]</c>, and units are registered into it at spawn alongside
        /// objects. The port's script lookup read <c>room.objects</c> only, so a <c>@targ</c> naming a
        /// <i>unit</i> could never match — <c>surfStory</c>'s <c>surfCalam</c> is exactly that, and every
        /// one of its five actions was dropped with "no object in the room matches that uid or code".
        /// This field is the unit half of that table.</para>
        ///
        /// <para><b>It is a placement property, not an attribute.</b> The room assets carry
        /// <c>uid</c>/<c>code</c> as their own YAML keys, and
        /// <see cref="MapObjectDataUtility.ParseLegacyParameters"/> routes those two names to out-params
        /// rather than into the attribute list — so unlike <c>npc</c> or <c>turn</c> they are <b>not</b>
        /// reachable through <see cref="GetAttribute"/>.</para>
        /// </summary>
        public string uid = "";

        /// <summary>
        /// The generated <c>code</c> on this placement, or <c>""</c>. The second key the oracle's table
        /// is addressable by — see <see cref="uid"/>.
        /// </summary>
        public string code = "";

        /// <summary>
        /// The <c>&lt;item&gt;</c> children this placement authored — the unit's own death drop.
        ///
        /// <para><b>What AS3 calls this.</b> <c>Location.createUnit</c> hands the placed node to
        /// <c>Unit.create</c>, whose base constructor builds an <c>Interact</c> from it
        /// (<c>Unit.as:440-452</c> builds <c>inter</c> from the node's <c>&lt;item&gt;</c> children).
        /// <c>Unit.dropLoot</c> then opens with <c>if(inter) { inter.loot(); }</c>
        /// (<c>Unit.as:4450-4455</c>) <i>before</i> the essence and gem rolls, so this table is what drops
        /// first and what decides whether anything drops at all.</para>
        ///
        /// <para><b>Why this field exists even though the type is already on
        /// <c>ObjectInstance</c>.</b> The parse was never the hole: <c>AS3RoomParser.cs:382-390</c> reads
        /// the <c>&lt;item&gt;</c> nodes, <c>AS3ToUnityConverter.ConvertItems</c> projects them, and
        /// <c>RoomObjectData.items</c> carries them onto the room asset. They were dropped one step
        /// later — <see cref="RoomPopulator.CreateUnit"/> took <c>attributes</c>, <c>turn</c>, <c>uid</c>
        /// and <c>code</c> off the placement and had <b>no parameter for items at all</b>. A box got them
        /// (<c>CreateObject</c> at <c>RoomPopulator.cs:690</c> clones them), so a safe opened with its
        /// <c>alc1</c> while the boss that was supposed to drop the key dropped nothing.</para>
        ///
        /// <para><b>Null, not empty, when nothing was authored</b> — <c>RollPlacedItems</c> returns
        /// immediately for a null or empty list, and an empty list keeps the field out of the way of the
        /// Inspector.</para>
        /// </summary>
        public List<MapObjectItemData> items = null;

        public Vector2 position;
        public bool isDead = false;
        public bool IsDead => isDead;
        public float currentHealth = 100f;
        public float maxHealth = 100f;

        /// <summary>
        /// Whether <see cref="currentHealth"/> / <see cref="maxHealth"/> describe a live unit rather than
        /// the field defaults.
        /// </summary>
        /// <remarks>
        /// <para><b>A latch, because the defaults are not a safe sentinel.</b> <c>100</c> is a plausible
        /// health value for a real unit, so "currentHealth != 100 means it is real" both misreads a
        /// 100-HP unit at full health and, worse, would spawn a 300-HP unit at 100 because its untouched
        /// default looks like data. A boolean says what is meant.</para>
        ///
        /// <para><b>Set by every writer, and that is the contract.</b> The death path sets it
        /// (<c>RoomUnitSpawner.OnUnitDied</c>), the view-teardown path sets it
        /// (<c>RoomUnitSpawner</c>'s write-back before destroying a controller), and the save loader sets
        /// it from <c>UnitStateSnapshot.hasRuntimeHealth</c>. The single reader is
        /// <c>RoomUnitSpawner.Spawn</c>, which applies the value only when the latch is set — so a unit
        /// that has never been hurt keeps the health its definition and difficulty give it, including the
        /// elite multiplier applied in <c>ApplyPlacement</c>.</para>
        /// </remarks>
        public bool hasRuntimeHealth = false;

        /// <summary>
        /// The AS3 controller class name that <c>Unit.as:708</c> switches on to pick a controller class
        /// — e.g. <c>"UnitTrain"</c> for the training dummy.
        ///
        /// <para><b>Where it actually comes from.</b> <c>cl</c> lives on the <c>&lt;obj&gt;</c>
        /// <i>definition</i> row — <c>AllData.as:5048</c>
        /// <c>&lt;obj ed='13' ico='pon' tip='unit' id='training' cl='UnitTrain' …/&gt;</c>. <c>Unit.as:702</c>
        /// rebinds its local <c>node</c> with <c>node = AllData.d.obj.(@id == id)[0]</c> and <c>:708</c>
        /// reads <c>node.@cl</c> from that; <c>param3</c>, the <i>placed</i> node, is a different variable
        /// and never carries <c>cl</c> (0 of the 564 room assets in <c>Resources/Rooms</c> do). A comment
        /// here used to claim the opposite.</para>
        ///
        /// <para>Because the lookup is keyed on the unit id alone, one id always resolves to one
        /// controller (67 <c>cl=</c> rows; <c>npc</c> and <c>vendor</c> share <c>UnitNPC</c>, no id has
        /// two). This field is therefore a <b>cache of a definition-level value</b>, carried on the
        /// placement so <c>RoomUnitSpawner</c> can build the right controller without re-resolving the
        /// definition — not an independent per-placement property.</para>
        ///
        /// <para><b>Careful with the lookalike.</b> <c>UnitDefinition.controllerId</c> is populated by
        /// <c>UnitDataImporter</c> from the <c>cont=</c> attribute on <c>&lt;unit&gt;</c> rows (40 of
        /// them), while the controller selector is <c>cl=</c> on <c>&lt;obj&gt;</c> rows. They are
        /// different attributes on different elements and they are not interchangeable.</para>
        /// </summary>
        public string controllerId = "";

        /// <summary>
        /// The placement attributes from the source <c>&lt;obj&gt;</c> row (<c>turn</c>, <c>fix</c>,
        /// <c>tr</c>, <c>light</c>, …).
        ///
        /// <para>These used to be dropped at population: <c>RoomPopulator.CreateUnit</c> took only a
        /// unit id. But a controller reads them in its constructor — <c>UnitTrain.as:16-38</c> takes
        /// <c>turn</c> for facing, <c>tr</c> for the armoured variant and <c>fix</c> for immobility, and
        /// <c>tr == 1</c> is what sets <c>skin = 20</c> (<c>:41-49</c>). Without them the armoured dummy
        /// is indistinguishable from the plain one.</para>
        /// </summary>
        public List<MapObjectAttributeData> attributes = new List<MapObjectAttributeData>();

        /// <summary>
        /// The faction this <i>placement</i> authored, or <c>null</c> when the <c>&lt;obj&gt;</c> row
        /// said nothing.
        ///
        /// <para><b>Nullable on purpose.</b> <c>Neutral = 0</c> is a real AS3 value
        /// (<c>Unit.as:454</c>), so a non-nullable field could not tell "the placement said
        /// <c>fraction='0'</c>" from "the placement had no <c>fraction</c> attribute" — and those are
        /// different answers: the first is an instruction, the second means fall back to the unit
        /// definition.</para>
        ///
        /// <para><b>Why the placement wins.</b> <c>UnitTurret.as:140-142</c> is the canonical case:
        /// <c>if(param3 &amp;&amp; param3.@fraction.length()) fraction = param3.@fraction;</c> — the placed
        /// node overrides the unit's own value. The camp turrets depend on it: every one of them is
        /// authored <c>fraction="100"</c> (<c>RoomsCamp.as:86-90, 127-130, 794</c>) while the
        /// <c>turret</c> unit row (<c>AllData.as:1758</c> <c>&lt;unit id='turret' cat='2'/&gt;</c>)
        /// carries <b>no</b> <c>fraction</c> at all, so the placement is the only source. Note that
        /// <c>UnitTurret</c> does <i>not</i> default to <c>F_PLAYER</c> in its constructor — only
        /// <c>hack()</c> (<c>:397-410</c>) assigns it, which is the capture-a-turret feature. So a
        /// silent placement means the unit definition's value, not the player's.</para>
        /// </summary>
        public FactionType? fraction = null;

        /// <summary>
        /// AS3 <c>UnitTurret.reprog</c> (<c>UnitTurret.as:23</c>) as a placement fact: true when the
        /// spawn path applies <c>hack(2)</c> (homeAtk, <c>Location.as:1229-1238</c>) or a saved
        /// reprogrammed turret. <c>UnitController.IsReprogrammed</c> reads this at
        /// <c>ApplyPlacement</c>; it is what lets a reprogrammed turret scan every room unit
        /// (<c>UnitTurret.as:525-560</c>) without making an ordinary authored <c>fraction="100"</c>
        /// camp turret scan the room it is meant to calmly guard.
        /// </summary>
        public bool reprogrammed = false;

        /// <summary>
        /// The facing this placement resolved to: 1 = right, -1 = left.
        ///
        /// <para>Resolved once by <c>RoomPopulator</c> from the <c>turn</c> attribute
        /// (<c>Unit.as:596-611</c>), because the "absent <c>turn</c>" case is a coin flip on the spawn
        /// RNG and that stream belongs to the generation layer. Storing the answer keeps the presenter
        /// pure and the value reproducible.</para>
        /// </summary>
        public int facingDirection = 1;

        /// <summary>
        /// AS3 <c>UnitZombie.digger</c> — <b>0</b> never buries, <b>1</b> buried ambusher, <b>2</b>
        /// buried with a sharp ear, <b>3</b> buried and inert. Non-zero only for the zombie family.
        ///
        /// <para><b>Rolled per placement, not authored per definition.</b> <c>UnitZombie.as:120-127</c>
        /// reads the <i>placed</i> node first — <c>if(param3 &amp;&amp; param3.@dig.length())
        /// this.digger = param3.@dig;</c> — and otherwise rolls
        /// <c>isrnd(Math.min(param2 / 20 + 0.25, 0.75))</c>, where <c>param2</c> is the
        /// <b>difficulty</b> handed to the constructor (<c>Unit.create</c> is
        /// <c>(id, dif, xml, loadObj, ncid)</c> and <c>Location.as:1175/1187</c> passes
        /// <c>this.locDifLevel</c>). So the chance is <b>25 % at difficulty 0</b> and saturates at 75 %
        /// from difficulty 10 — <i>not</i> a constant, and not derived from the unit's hp.</para>
        ///
        /// <para><b>Why it lives on the placement.</b> The same <c>zombie0</c> asset must be able to
        /// spawn as a plain ghoul in one room and an ambusher in the next; a definition-level flag could
        /// not express that, and the oracle does not try to.</para>
        /// </summary>
        public int digger = 0;

        /// <summary>
        /// Whether this placement is a <b>slime mine</b> — AS3 <c>UnitSlime.isMine</c>
        /// (<c>UnitSlime.as:32-36</c>): <c>tr &gt;= 10</c>, the tens digit of the variant selector.
        ///
        /// <para><b>Why it cannot be derived from the id.</b> The bit is subtracted before the id is
        /// chosen (<c>tr -= 10</c>), so <c>tr = 12</c> and <c>tr = 2</c> both spawn a
        /// <c>pinkslime</c> — one an invisible proximity mine, the other an ordinary walker. The
        /// selector is consumed by <c>UnitVariantResolver</c>, which is why the flag is resolved there
        /// and carried on the record rather than re-parsed here: the random <c>slmine</c> group id
        /// carries its bit in a <i>rolled</i> cid, and a second parse would consume a draw from the
        /// shared spawn stream.</para>
        ///
        /// <para><b>Read once, at spawn.</b> <c>BeastController.ApplyPlacement</c> hands it to the
        /// brain; a mine is invisible, pinned and detonates on proximity for its whole life, so there
        /// is no re-derivation to get wrong.</para>
        /// </summary>
        public bool isMine = false;

        /// <summary>
        /// Whether this placement resolved to a <b>buried</b> spawn — AS3's <c>setPos</c> gate
        /// (<c>UnitZombie.as:192-213</c>): <c>digger != 0</c> <i>and</i> both tiles under the feet have
        /// <c>phis &gt; 0</c>.
        ///
        /// <para>Resolved once, at population time, because that is where AS3 resolves it — inside
        /// <c>setPos</c>, which <c>Location.createUnit</c> reaches through <c>putLoc</c> immediately
        /// after the constructor. The tiles are final by then (<c>RoomSetup.FinalizeRoom</c> applies the
        /// border and carves the doors <i>before</i> it populates), so the test sees the room the player
        /// will actually walk into.</para>
        ///
        /// <para><b>This is not re-derived at runtime, on purpose.</b> AS3's bury is a one-way door:
        /// <c>aiState</c> never returns to 5 (see <see cref="PFE.Entities.Enemies.EnemyAIState.Buried"/>),
        /// so a risen ambusher stays risen. Keeping the decision on the record means a risen zombie
        /// cannot re-bury itself by re-evaluating the same tiles.</para>
        /// </summary>
        public bool ambushArmed = false;

        /// <summary>
        /// AS3 <c>Unit.trup = false</c> written by the spawner rather than the row — the wave half of
        /// the corpse flag (<c>Location.waveSpawn</c>, <c>Location.as:3019</c>).
        ///
        /// <para><b>Why it cannot be a definition field.</b> <c>trup</c> is per instance: the same
        /// <c>raider</c> row leaves a body when it is placed in a room and none when it arrives in a
        /// prob wave. The record is the only thing that differs between those two spawns, so the flag
        /// lives here and <see cref="PFE.Entities.Units.UnitController.SetRuntimeNoCorpse"/> carries it
        /// onto the controller at <c>ApplyPlacement</c>.</para>
        /// </summary>
        public bool runtimeNoCorpse = false;

        /// <summary>
        /// The <c>&lt;scr&gt;</c> children this placement authored — the unit's death script
        /// (<c>eve="die"</c> or no <c>eve</c> at all) and its alarm script (<c>eve="alarm"</c>).
        ///
        /// <para><b>Why a unit needs these and the field was missing.</b> <c>Unit.as:1566-1575</c> walks
        /// <c>mapxml.scr</c> exactly as <c>Box.as:313-340</c> does for a box, but keeps the result in a
        /// <i>different</i> slot: <c>if(_loc5_.eve == "die" || _loc5_.eve == null) this.scrDie = _loc5_;</c>
        /// and <c>eve == "alarm"</c> → <c>scrAlarm</c>. <c>scrDie.start()</c> then runs from
        /// <c>runScript()</c> (<c>Unit.as:4483-4489</c>), which <c>die()</c> calls at <c>:4392</c>.
        /// </para>
        ///
        /// <para><b>Seventeen shipped placements author a death script and two an alarm script</b>
        /// (across 12 room assets) — <c>workshop/room_0_2</c>'s four platform operators
        /// (<c>open plat1m…plat5</c>), <c>prob/pit</c>'s three (<c>up pitU1…</c>), the
        /// <c>allact open</c> gates in <c>mbase/конец</c> and <c>конец1</c>, and <c>prob/lair</c>'s
        /// <c>stage killMadfox</c>. Before this field existed the parse survived all the way to
        /// <c>RoomPopulator.CreateUnit</c>, which had no parameter for it — the same one-step-later drop
        /// that <see cref="items"/> documents.</para>
        ///
        /// <para><b>Not the same thing as the <c>scr</c> attribute.</b> <c>@scr</c> is a <i>reference</i>
        /// to a <c>&lt;scr id&gt;</c> in the campaign data and lands in <see cref="attributes"/>; it is
        /// read by the death latch too, and it <b>overrides</b> this list when both exist
        /// (<c>Unit.as:1580-1582</c> assigns <c>scrDie</c> after the loop).</para>
        /// </summary>
        public List<MapObjectScriptData> scripts = new List<MapObjectScriptData>();

        public string GetAttribute(string key, string defaultValue = "")
        {
            return MapObjectDataUtility.GetAttribute(attributes, key, defaultValue);
        }

        public void SetAttribute(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;
            attributes ??= new List<MapObjectAttributeData>();
            for (int i = 0; i < attributes.Count; i++)
            {
                if (string.Equals(attributes[i].key, key, StringComparison.OrdinalIgnoreCase))
                {
                    attributes[i] = new MapObjectAttributeData { key = key, value = value ?? string.Empty };
                    return;
                }
            }
            attributes.Add(new MapObjectAttributeData { key = key, value = value ?? string.Empty });
        }

        public void Activate() { }
        public void Deactivate() { }
        public void Update() { }
        public void SaveState() { }
        public void LoadState() { }
    }

    /// <summary>
    /// Placeholder for Object instance (will be implemented separately).
    /// </summary>
    [Serializable]
    public class ObjectInstance
    {
        public string objectId;
        public string entityId = "";
        public string objectType = "";
        public string definitionId = "";
        public MapObjectDefinition definition;
        public string code = "";
        public string uid = "";

        /// <summary>
        /// This object's position in <see cref="RoomInstance.objects"/> at the moment it was added, or
        /// <c>-1</c> if it was never added through <see cref="RoomInstance.AddObject"/>.
        ///
        /// <para><b>Why a stored index and not the list position.</b> The list position is not stable:
        /// <see cref="RoomInstance.RemoveObject"/> closes the gap and every later object shifts down.
        /// A container's identity has to survive that, because it decides what the container holds —
        /// a shifted index would silently give the chest a different inventory the next time the room
        /// streams in.</para>
        ///
        /// <para><b>Why it is a valid identity at all.</b> <c>room.objects</c> is filled by
        /// <c>RoomPopulator</c> walking the template's authored object table in order, so two peers
        /// generating the same room produce the same object at the same index. That is what makes
        /// <c>(roomKey, spawnIndex)</c> a key two machines can agree on without a handshake.</para>
        ///
        /// <para><b>Serialized, deliberately.</b> It is content identity, not runtime state: a loaded
        /// save must keep the same index or its containers roll different contents than the run that
        /// wrote it.</para>
        /// </summary>
        public int spawnIndex = -1;
        public List<MapObjectAttributeData> attributes = new List<MapObjectAttributeData>();
        public List<MapObjectItemData> items = new List<MapObjectItemData>();
        public List<MapObjectScriptData> scripts = new List<MapObjectScriptData>();
        public string parameters = "";
        public Vector2 position;
        public bool isActive = true;
        public MapObjectRuntimeStateData runtimeState = new MapObjectRuntimeStateData();

        /// <summary>
        /// Whether the placement's <c>open</c> attribute has already been applied to
        /// <see cref="runtimeState"/>.
        ///
        /// <para><b>AS3 applies it exactly once, when the location is built.</b> <c>Interact</c>'s
        /// constructor ends with <c>if(this.xml.@open.length()) { this.setAct("open",1); this.update(); }</c>
        /// (<c>Interact.as:325-329</c>), and an <c>Interact</c> is constructed per location build — so a
        /// door authored <c>open="1"</c> starts open, and the player's later toggle survives until the
        /// room is rebuilt.</para>
        ///
        /// <para><b>The port needs the latch because presenters are re-created far more often than
        /// locations are.</b> <see cref="PFE.Systems.Map.Rendering.DoorPropPresenter"/> is rebuilt every
        /// time a room streams back in, while this instance (and its runtime state) survives. Re-applying
        /// on each <c>Initialize</c> would re-open a platform the player had just closed, every time they
        /// walked out of the room and back.</para>
        ///
        /// <para>Not serialized: after a load the saved <c>isOpen</c> is the authority, and re-deriving it
        /// from the placement would overwrite it.</para>
        /// </summary>
        [NonSerialized] public bool initialOpenApplied;

        /// <summary>
        /// Whether this prop's emitter state (<see cref="molnDamage"/>, <see cref="molnPeriod"/>,
        /// <see cref="electroDamage"/>) has been read off its definition and placement yet.
        /// </summary>
        [NonSerialized] public bool emitterResolved;

        /// <summary>
        /// AS3 <c>Box.invis</c> in the one case that matters — <b>this prop has fallen out of a
        /// bottomless room's floor</b> (<c>Box.as:1057-1063</c>).
        ///
        /// <para><b>Why a second flag instead of just clearing <see cref="isActive"/>.</b> The port's
        /// <c>isActive</c> is written by three unrelated rules — AS3 <c>Interact.command("off")</c>
        /// (<c>ObjectVerbCommand</c>), a room teardown, and now this — so a restore pass that simply
        /// re-activated every inactive object would un-<c>off</c> every prop a script had switched off.
        /// AS3 keeps <c>invis</c> and <c>active</c> as separate fields for the same reason; this is the
        /// <c>invis</c> half, and <c>RoomInstance.Activate</c> is what clears it
        /// (<c>Box.setNull(true)</c>, <c>Box.as:483-491</c>).</para>
        ///
        /// <para><b>Not serialized, on purpose.</b> AS3 does not persist <c>invis</c> either: it is
        /// restored wholesale by <c>Location.reactivate</c> (<c>Location.as:2216-2225</c>), which runs on
        /// every room entry. Persisting it would leave a prop gone for ever in a save written while the
        /// player was standing in a bottomless room, with no <c>setNull</c> pass left to bring it
        /// back.</para>
        /// </summary>
        [NonSerialized] public bool fellOutOfWorld;

        /// <summary>
        /// AS3 <c>Box.begX</c>/<c>begY</c> — the prop's <b>authored</b> position, captured once when the
        /// room is populated.
        ///
        /// <para><b>Why the port has to keep a copy at all.</b> AS3's <c>Obj</c> remembers
        /// <c>begX/begY</c> from construction, and <c>Box.setNull(true)</c> writes them back when a room
        /// is reactivated (<c>Box.as:483-491</c>). The port has no such field: <c>position</c> is the
        /// only positional state an <see cref="ObjectInstance"/> carries, so once a prop has been
        /// pushed, thrown or dropped out of the world the authored spot is gone. Without this,
        /// <see cref="RoomInstance.RestoreFallenProps"/> could only re-activate the prop where it fell
        /// — hovering on the room's bottom edge — instead of putting it back.</para>
        ///
        /// <para>Captured in <see cref="RoomInstance.AddObject"/>, which every add path funnels through
        /// (authored table, prob room, runtime spawn, snapshot restore), so it is one line and cannot be
        /// missed by a new path. <c>[NonSerialized]</c> because the snapshot carries it explicitly —
        /// see <c>RoomStateSnapshot.ObjectStateSnapshot.spawnX</c>.</para>
        /// </summary>
        [NonSerialized] public Vector2 spawnPosition;

        /// <summary>Whether <see cref="spawnPosition"/> has been captured yet — see its doc.</summary>
        [NonSerialized] public bool spawnPositionCaptured;

        /// <summary>
        /// AS3 <c>Box.molnDam</c> for <b>this placement</b> — the <c>@moln</c> of the placement row when
        /// it authors one, otherwise the definition's.
        ///
        /// <para><b>The placement wins, and that is the oracle's precedence, not a convenience.</b>
        /// <c>Box.as:204-208</c> reads <c>node.@moln</c> (the definition) into the field, and
        /// <c>:361-365</c> then re-reads <c>xml.@moln</c> (the placement) over it. The shipped data
        /// relies on the second: every <c>moln1</c> placement that authors a <c>period</c> also varies
        /// its <c>phase</c>, and several override the period itself (40 on the definition, 30 on the
        /// floor plates of the <c>moln</c> room).</para>
        ///
        /// <para>Resolved once, because reading it per tick means a string scan per prop per frame —
        /// six hundred props at 30 Hz for one that is an emitter.</para>
        /// </summary>
        [NonSerialized] public float molnDamage;

        /// <summary>
        /// AS3 <c>Box.molnPeriod</c> for this placement — <c>@period</c> from the placement, else the
        /// definition's, else <c>60</c> (<c>Box.as:78</c>, <c>:210-214</c>, <c>:367-370</c>).
        /// </summary>
        [NonSerialized] public int molnPeriod = MolnRule.DefaultPeriodTicks;

        /// <summary>
        /// AS3 <c>Box.electroDam</c> for this placement — <c>@electro</c> from the placement, else the
        /// definition's (<c>Box.as:62</c>, <c>:200-203</c>).
        /// </summary>
        [NonSerialized] public float electroDamage;

        /// <summary>
        /// Read this prop's emitter state off its definition and placement, once.
        ///
        /// <para><b>Returns <c>false</c> while the definition is still null</b> — the presenter attaches
        /// it during the visual build, which happens after <see cref="RoomInstance.AddObject"/> and can
        /// happen after <see cref="RoomInstance.Activate"/>. A caller therefore retries rather than
        /// latching "no emitter" for a plate that simply had not loaded yet.</para>
        ///
        /// <para><b>The phase seeds the countdown, and only here.</b> <c>Box.as:371</c> is
        /// <c>this.moln_t = xml.@phase</c>, so a row of plates authored with different phases fires in
        /// sequence. Without it every plate in the <c>moln</c> room discharges on the same frame and the
        /// room is impassable rather than hard.</para>
        /// </summary>
        public bool TryResolveEmitter()
        {
            if (emitterResolved)
            {
                return true;
            }

            if (definition == null)
            {
                return false;
            }

            emitterResolved = true;

            molnDamage = MapObjectDataUtility.TryGetFloatAttribute(attributes, "moln", out float placementMoln)
                ? placementMoln
                : definition.GetMolnDamage();

            molnPeriod = MapObjectDataUtility.TryGetIntAttribute(attributes, "period", out int placementPeriod)
                ? placementPeriod
                : definition.GetMolnPeriod();

            electroDamage = MapObjectDataUtility.TryGetFloatAttribute(attributes, "electro", out float placementElectro)
                ? placementElectro
                : definition.GetElectroDamage();

            int phase = MapObjectDataUtility.TryGetIntAttribute(attributes, "phase", out int placementPhase)
                ? placementPhase
                : 0;

            if (runtimeState != null)
            {
                runtimeState.molnTicks = phase;
            }

            return true;
        }

        /// <summary>
        /// Which player slots are standing inside this area right now, as a bitmask — the port's
        /// replacement for AS3 <c>Area.preactive</c> (<c>Area.as:25</c>, compared at <c>:338-373</c>).
        ///
        /// <para><b>Why the latch lives on the record and not on the presenter.</b> AS3 keeps
        /// <c>preactive</c> on the <c>Area</c> object, which outlives a redraw; the port used to keep it
        /// on <c>AreaTriggerPresenter</c>, which <c>RoomVisualController.ClearVisuals</c> destroys on
        /// every room rebuild. A rebuilt room therefore manufactured an enter edge for a player who had
        /// never left — the opening cutscene replayed, and the same shape re-fired every <c>@port</c>
        /// teleport. This field is the object's own memory of "he is already in here", so a rebuild
        /// changes nothing.</para>
        ///
        /// <para><b>A mask rather than a bool</b> because host-authoritative co-op evaluates the area
        /// once per player body: bit <c>n</c> is controller slot <c>n</c>. Single-player only ever
        /// touches bit 0, so the extra bits cost nothing today.</para>
        ///
        /// <para>Not serialized, deliberately. A same-land reload rebuilds the presenters but not the
        /// room objects, so the latch survives it and a load does not re-fire the story scripts the
        /// player is standing in. A load that rebuilds the land gets fresh objects and therefore a
        /// legitimate first-entry edge, which is what a land entry script is for.</para>
        /// </summary>
        [NonSerialized] public int areaOccupantMask;

        /// <summary>
        /// Whether this area's <c>@port</c> teleport was already armed on the previous poll — the
        /// rising-edge latch, same argument as <see cref="areaOccupantMask"/>: it must outlive the
        /// presenter that <c>ClearVisuals</c> destroys, or a rebuilt room re-teleports a player who is
        /// still standing on the portal.
        ///
        /// <para>Kept separate from <see cref="areaOccupantMask"/> rather than sharing bit 0 the way
        /// AS3 shares one <c>preactive</c>, because the two polls are not the same predicate: the
        /// overlap latch asks "is the <i>local player</i> in the rect", while the port latch also
        /// accepts the enemy-activator arm (<c>AreaTriggerSystem.cs:1324</c>,
        /// <c>_areaUnitHost.HasUnitInArea</c>). Folding them would make a wandering NPC arm — and
        /// thereby consume — the player's teleport edge.</para>
        ///
        /// <para>Not serialized, for the same reason as the mask.</para>
        /// </summary>
        [NonSerialized] public bool areaPortWasActive;

        /// <summary>
        /// The <see cref="parameters"/> value the one-time legacy migration has already run on, or null
        /// if it has not run. Not serialized — it is a per-run cache, so the room assets are unchanged.
        ///
        /// <para><b>Why the existing guard is not enough.</b> The migration is gated on "we have no
        /// attributes yet" (<c>attributes.Count == 0</c>), but an authored prop ships
        /// <c>attributes: []</c> together with <c>parameters: code="..."</c> — and
        /// <see cref="MapObjectDataUtility.ParseLegacyParameters"/> routes <c>code</c>/<c>uid</c> to its
        /// out-params and adds <b>nothing</b> to the returned list, so the list comes back empty,
        /// "no attributes yet" stays true, and the regex re-runs on <i>every</i> call, forever. This is
        /// not a rare shape: it is every box in the workshop rooms.</para>
        ///
        /// <para><b>Why that costs a frame.</b> <see cref="EnsureStructuredData"/> is called from every
        /// predicate on the physics hot path (<see cref="IsDestroyed"/>, <see cref="IsShelf"/>,
        /// <see cref="ShouldSimulateDynamicPhysics"/>, <see cref="ShouldTrackInPhysicsLayer"/>, and via
        /// <see cref="GetApproximatePixelSize"/>), several times per prop per tick. Measured in the camp:
        /// <c>phys.objects.step</c> self <b>814.2 ms over 191 ticks and 38 tracked props = 112 µs per prop
        /// per tick</b>, for a loop whose own arithmetic is a handful of float ops.</para>
        ///
        /// <para>Keyed on the <i>value</i> rather than a plain "attempted" flag, so a caller that assigns
        /// <see cref="parameters"/> after construction still gets its migration; an unchanged string
        /// skips only a parse whose result we already hold.</para>
        /// </summary>
        private string _migratedFromParameters;

        public void EnsureStructuredData()
        {
            if (string.IsNullOrWhiteSpace(definitionId) && !string.IsNullOrWhiteSpace(objectId))
            {
                definitionId = objectId;
            }

            // The third clause is load-bearing: a `parameters` string holding only `code="..."` parses to
            // ZERO attributes, which leaves `attributes` empty — the very condition that lets this branch
            // run. Without the memo the regex re-runs on every call, several times per prop per tick.
            // See _migratedFromParameters.
            if ((attributes == null || attributes.Count == 0) &&
                !string.IsNullOrWhiteSpace(parameters) &&
                !string.Equals(parameters, _migratedFromParameters, StringComparison.Ordinal))
            {
                _migratedFromParameters = parameters;
                attributes = MapObjectDataUtility.ParseLegacyParameters(parameters, out string parsedCode, out string parsedUid);
                if (string.IsNullOrEmpty(code))
                {
                    code = parsedCode;
                }

                if (string.IsNullOrEmpty(uid))
                {
                    uid = parsedUid;
                }
            }

            attributes ??= new List<MapObjectAttributeData>();
            items ??= new List<MapObjectItemData>();
            scripts ??= new List<MapObjectScriptData>();
            runtimeState ??= new MapObjectRuntimeStateData();
            runtimeState.dynamicState ??= new MapObjectDynamicStateData();
        }

        public string GetAttribute(string key, string defaultValue = "")
        {
            EnsureStructuredData();

            if (string.Equals(key, "code", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrEmpty(code) ? defaultValue : code;
            }

            if (string.Equals(key, "uid", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrEmpty(uid) ? defaultValue : uid;
            }

            return MapObjectDataUtility.GetAttribute(attributes, key, defaultValue);
        }

        /// <summary>
        /// How long the player must hold the action key on this object before it acts, in frames —
        /// AS3 <c>Interact.t_action</c>.
        ///
        /// <para><b>Where the number comes from.</b> The authored <c>time</c> attribute. AS3 reads it
        /// from the object <i>definition</i> row first (<c>Interact.as:308-311</c>,
        /// <c>param2.@time</c>) and then lets the <i>placed</i> node override it (<c>:399-402</c>,
        /// <c>this.xml.@time</c>), each guarded by <c>.length()</c> — so the placed value wins only
        /// when it is actually present. Same shape as <c>cl</c>, and the same reason: a per-placement
        /// override of a definition-level value.</para>
        ///
        /// <para><b>Absent means instant, and that is the overwhelmingly common case.</b> Only 22 of
        /// the 19,461 <c>&lt;obj&gt;</c> definition rows in AllData author a <c>time</c> — the seven Z
        /// doors (<c>indoor1..4</c>, <c>instdoor</c>, <c>inbasedoor</c>, <c>inencldoor</c>, all
        /// <c>time='10'</c>), the metal doors and the terminals. Every plain <c>door1</c>,
        /// <c>door2</c>, <c>hatch</c> and <c>instr</c> row omits it, so returning 0 here is what keeps
        /// those acting on the press exactly as they do today. AS3's <c>t_action</c> also defaults to
        /// 0 (<c>Interact.as:102</c>), and its zero branch fires <c>is_act</c> directly without ever
        /// arming a timer (<c>UnitPlayer.as:1985-1988</c>).</para>
        ///
        /// <para><b>Note the two <c>comein</c> doors that are instant:</b> <c>door_st1</c> and
        /// <c>door_st2</c> carry <c>allact='comein'</c> but no <c>time</c>. They are not an oversight
        /// to correct — AS3 gives them no hold, and neither does this.</para>
        /// </summary>
        public int GetHoldFrames()
        {
            EnsureStructuredData();

            // The placed node wins when it carries a usable number, and an explicit 0 counts as usable:
            // AS3's guard is `.length()`, so a present `time='0'` assigns t_action = 0 and the action
            // fires at once rather than inheriting the definition's hold. Treating 0 as "absent" here
            // would hand a deliberately instant placement the definition's duration.
            if (TryParseHoldFrames(MapObjectDataUtility.GetAttribute(attributes, "time", string.Empty), out int placedFrames))
            {
                return placedFrames;
            }

            if (definition != null &&
                TryParseHoldFrames(definition.GetAttribute("time", string.Empty), out int definitionFrames))
            {
                return definitionFrames;
            }

            return 0;
        }

        /// <summary>
        /// The object's <c>allact</c> script id, or empty when it has none.
        ///
        /// <para><b>Placement first, then definition</b> — the same order as <see cref="GetHoldFrames"/>
        /// and the same order AS3 uses: <c>Interact.as:287-289</c> copies <c>param2.@allact</c> (the
        /// definition row) and <c>:383-385</c> then lets the placed node override it with
        /// <c>this.xml.@allact</c>.</para>
        ///
        /// <para><b>Why the definition half is load-bearing.</b> The seven Z doors author
        /// <c>allact='comein'</c> on the <i>definition</i> (<c>AllData.as:4916-4922</c>) and say nothing
        /// about it on the placement — <c>RoomsCamp.as:115</c> is
        /// <c>&lt;obj id="indoor2" code="BJ1whp5k1LO1jk6w" x="16" y="15" locktip="0" lock="1"
        /// uid="doorRBL1"/&gt;</c>. Reading only the placement therefore reported "no script" for every Z
        /// door in the camp, so <c>ObjectActionDispatcher</c> returned <c>NotApplicable</c> and
        /// <c>DoorPropPresenter.Interact</c> fell through to opening the door instead of moving the
        /// player to the other layer.</para>
        ///
        /// <para>Only 4 of the 639 imported room assets carry an <c>allact</c> on a placement (the
        /// <c>doorboss</c> nodes); the rest — the Z doors among them — rely on this fallback.</para>
        /// </summary>
        public string GetAllAct()
        {
            EnsureStructuredData();

            string placed = MapObjectDataUtility.GetAttribute(attributes, "allact", string.Empty);
            if (!string.IsNullOrWhiteSpace(placed))
            {
                return placed;
            }

            return definition != null ? definition.GetAttribute("allact", string.Empty) : string.Empty;
        }

        /// <summary>
        /// The object's <c>prob</c> id — the detached room its interaction enters — or empty when it has
        /// none.
        ///
        /// <para><b>Placement only.</b> AS3 reads <c>prob</c> from the placed node and nowhere else:
        /// <c>if(this.xml.@prob.length()) this.prob = this.xml.@prob</c> (<c>Interact.as:391-393</c>).
        /// The definition half of <c>Interact.init</c> (<c>param2</c>, <c>:287-289</c>) copies
        /// <c>allact</c>, <c>inter</c>, <c>time</c> and a dozen more, but <b>never</b> <c>prob</c> — so
        /// unlike <see cref="GetAllAct"/> this must not fall back to the definition.</para>
        ///
        /// <para><b>Present-and-empty is absent, and that is load-bearing.</b> The guard is
        /// <c>.length()</c>, so a <c>prob=''</c> leaves AS3's field <c>null</c> and the entry branch is
        /// skipped. <see cref="RoomPopulator.PlaceReturnDoor"/> writes exactly that on the <c>doorout</c>
        /// box on purpose: the empty attribute documents "this object does <i>not</i> enter a prob room,
        /// its own <c>allact='probreturn'</c> runs instead". This accessor returns <c>""</c> for both the
        /// absent and the empty case, which is the same falsy answer AS3 gets — so callers test
        /// <c>Length &gt; 0</c> rather than presence. See lesson #134: a present-but-empty value is not
        /// the same as an absent one in general, and here AS3's <c>.length()</c> is what makes it so.</para>
        ///
        /// <para><b>Read before the <c>allact</c> switch, never instead of the lookup.</b>
        /// <c>Interact.allAct</c> tests <c>prob</c> first and reaches its <c>allact</c> chain only in the
        /// <c>else</c> (<c>:1558-1565</c>). That single ordering is what makes the descent loop work: the
        /// bottom-row exit box carries <c>prob='exit_&lt;land&gt;'</c> <i>and</i> inherits
        /// <c>allact='exit'</c> from its definition (<c>AllData.as:5016</c>), so it must enter the exit
        /// room rather than advance the level. The exit room's own box carries no <c>prob</c> — which is
        /// the only reason <c>exit</c> ever fires.</para>
        /// </summary>
        public string GetProb()
        {
            EnsureStructuredData();
            return MapObjectDataUtility.GetAttribute(attributes, "prob", string.Empty);
        }

        /// <summary>
        /// The object's <c>allid</c> — the tag the <c>allact</c> broadcast targets by — or empty when it
        /// has none.
        ///
        /// <para><b>Placement first, then definition</b>, the same order as <see cref="GetAllAct"/> and
        /// the same order AS3 uses: <c>Interact.init</c> copies the definition's value
        /// (<c>Interact.as:287-289</c>) and the placed node then overrides it
        /// (<c>:383-389</c>, guarded by <c>.length()</c> so an absent attribute does not erase what the
        /// definition supplied).</para>
        ///
        /// <para><b>The definition half is empty in the shipped data, and that is worth stating.</b> All
        /// 202 definition assets carry <c>allId:</c> blank — no <c>&lt;obj&gt;</c> row in
        /// <c>AllData.as</c> authors one. So in practice every <c>allid</c> comes from a placement, and
        /// the fallback exists to keep the read order identical to <c>allact</c>'s rather than because
        /// something depends on it today. If a definition ever does carry one, a placement that omits it
        /// inherits it — which is the oracle's behaviour and would be a silent divergence if this read
        /// the placement alone.</para>
        ///
        /// <para><b>Why it matters at all.</b> It is the targeting key of
        /// <c>Location.allAct(obj, verb, allid)</c> (<c>Location.as:2835-2860</c>), which is the
        /// <i>default</i> branch of AS3's <c>Interact.allAct</c> chain (<c>:1645-1647</c>). Every
        /// placement-level <c>allact</c> in the shipped rooms is carried by a button
        /// (<c>knop1</c>–<c>knop4</c>, <c>term*</c>, <c>area</c>, <c>trlaser</c>) and every one of them
        /// except the four <c>comein</c> doors also carries an <c>allid</c> — so without this accessor
        /// the buttons have no way to name what they act on. The distribution is
        /// <c>open</c>×94, <c>move3</c>×36, <c>swap</c>×32, <c>spawn</c>×17, <c>unlock</c>×10,
        /// <c>onoff</c>×9, <c>close</c>×5, <c>comein</c>×4, <c>move</c>×2, <c>pop</c>×2, <c>hack</c>×2,
        /// <c>activate</c>×1.</para>
        /// </summary>
        public string GetAllId()
        {
            EnsureStructuredData();

            string placed = MapObjectDataUtility.GetAttribute(attributes, "allid", string.Empty);
            if (!string.IsNullOrWhiteSpace(placed))
            {
                return placed;
            }

            if (definition == null)
            {
                return string.Empty;
            }

            // The definition's allId is a typed field set by the importer from the row's `allid` attribute
            // (MapObjectDefinitionImporter), and the same key is skipped out of legacyAttributes — so
            // reading GetAttribute here would always come back empty. The field is the real answer.
            if (!string.IsNullOrWhiteSpace(definition.allId))
            {
                return definition.allId;
            }

            return definition.GetAttribute("allid", string.Empty);
        }

        /// <summary>
        /// The placement's <c>&lt;move&gt;</c> child node, if it has one. False means "not a moving
        /// platform" and leaves <paramref name="move"/> meaningless.
        ///
        /// <para><b>Placement only, and by construction.</b> AS3 reads <c>this.xml.move</c> — the
        /// <i>placed</i> node's child element (<c>Interact.as:427</c>) — and the definition half of
        /// <c>Interact.init</c> never looks for one. The importer flattens the node into
        /// <c>move_dx</c>/<c>move_dy</c>/<c>move_tstay</c>/<c>move_tmove</c>/<c>move_on</c> plus a
        /// <c>move_present</c> marker, because a room asset's attribute list is flat and the node is
        /// not an attribute. See <see cref="MapObjectMoveData"/> for the population and for why the
        /// existing 639 room assets still answer false.</para>
        /// </summary>
        public bool TryGetMoveNode(out MapObjectMoveData move)
        {
            EnsureStructuredData();

            move = MapObjectMoveData.FromAttributes(
                (key, fallback) => MapObjectDataUtility.GetAttribute(attributes, key, fallback),
                mirror: false,
                out bool present);

            return present;
        }

        /// <summary>
        /// Whether this object is a <b>door box</b> in AS3's sense — i.e. its <i>definition</i> row
        /// authors <c>door=</c>.
        ///
        /// <para><b>The oracle is the attribute, not the id and not the family.</b>
        /// <c>Box.as:290-297</c> reads <c>node.@door</c> — and <c>node</c> is the definition row,
        /// <c>AllData.d.obj.(@id == id)[0]</c> (<c>:155</c>) — and only then calls <c>initDoor()</c>,
        /// which is what stamps the box's tiles solid (<c>:653-673</c>) and what <c>setDoor()</c>
        /// toggles (<c>:679</c>). Exactly 21 <c>&lt;obj&gt;</c> rows in AllData declare it:
        /// <c>door1..4</c>, <c>hatch1/2</c>, <c>stdoor</c>, <c>basedoor</c>, <c>encldoor</c>,
        /// <c>enclpole</c>, <c>alib1/2</c>, <c>septum</c>, <c>grate</c>, <c>hgrate</c>,
        /// <c>platform1</c>, <c>window1/2</c> — and the same 21 definition assets carry
        /// <c>legacyAttributes: door=…</c>.</para>
        ///
        /// <para><b>The Z doors are not door boxes.</b> <c>indoor1..4</c>, <c>instdoor</c>,
        /// <c>inbasedoor</c>, <c>inencldoor</c> declare <c>allact='comein'</c>, <c>inter='8'</c> and
        /// <c>open='…'</c> but <b>no</b> <c>door=</c> — so AS3 never runs <c>initDoor</c> on them, never
        /// stamps their tiles, and never gives them an open/close state. They are interactive
        /// <c>Box</c> props whose interaction happens to be a layer toggle. Their tiles are open
        /// ground (<c>RoomsCamp.as</c> places <c>indoor2</c> at 16,15 and 16,7; both are <c>_</c> in the
        /// imported tile map), so stamping them solid would wall off the doorway the player has to walk
        /// into.</para>
        ///
        /// <para><b>A missing definition answers <c>true</c>, on purpose.</b> With no definition row
        /// there is no <c>door=</c> to read, so the question is unanswerable; this returns the
        /// <i>historical</i> answer rather than the strict one, because the only caller is a presenter
        /// that routing sent here precisely because the object looked like a door. Answering
        /// <c>false</c> would let a broken definition reference silently un-stamp a real door — the
        /// same "keep the incumbent so the outcome is deterministic" choice <c>LandMap.AddRoom</c>
        /// makes for a coordinate clash. A real imported object always has a definition, so this branch
        /// is reachable only from a hand-built fixture or a missing GUID.</para>
        /// </summary>
        public bool IsDoorBox()
        {
            EnsureStructuredData();

            if (definition == null)
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(definition.GetAttribute("door", string.Empty));
        }

        /// <summary>
        /// Whether this placement is one AS3 builds a <c>Box</c> for — <c>tip == "box" || tip == "door"</c>
        /// (<c>Location.as:1999-2001</c>).
        ///
        /// <para><b>Why a class question has to be asked at all.</b> <c>@scr</c> is two different latches
        /// on two different classes: on a <c>Box</c> it is the click script
        /// (<c>Box.as:341</c> → <c>inter.scrAct</c>), and on a <c>Unit</c> it is the <i>death</i> script
        /// (<c>Unit.as:1580-1582</c> → <c>scrDie</c>). Six shipped unit placements author it —
        /// <c>megaboss</c>/<c>megaboss2</c> (<c>thunder</c>), <c>zebra</c> (<c>hql</c>), a ranger
        /// (<c>mbase/конец.зад</c>) and two in <c>comm/room_2_0</c> — so a consumer that keyed on the
        /// attribute without asking this would turn a boss's death script into a button.</para>
        ///
        /// <para><see cref="objectType"/> is the imported <c>tip</c>, which is exactly the value
        /// <c>Location.as</c> branches on.</para>
        /// </summary>
        public bool IsBoxPlacement =>
            string.Equals(objectType, "box", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(objectType, "door", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Parses a <c>time</c> attribute. False means "no usable number here, try the next source" —
        /// i.e. the attribute is absent, blank, or not a number.
        ///
        /// <para>A present but non-positive number is a <b>usable</b> answer, not a miss: it parses to 0,
        /// which is the authored way of saying "no hold". A negative is clamped to 0 rather than
        /// rejected, because it can only ever be a typo for 0 and 0 is the safe reading.</para>
        /// </summary>
        private static bool TryParseHoldFrames(string raw, out int frames)
        {
            frames = 0;

            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return false;
            }

            frames = parsed > 0 ? parsed : 0;
            return true;
        }

        public string GetResolvedDefinitionId()
        {
            if (definition != null && !string.IsNullOrWhiteSpace(definition.objectId))
            {
                return definition.objectId;
            }

            if (!string.IsNullOrWhiteSpace(definitionId))
            {
                return definitionId;
            }

            return objectId ?? string.Empty;
        }

        public MapObjectPhysicalCapability GetResolvedPhysicalCapability()
        {
            EnsureStructuredData();

            if (definition != null)
            {
                return definition.GetResolvedPhysicalCapability();
            }

            return MapObjectDefinitionClassifier.ResolvePhysicalCapability(
                objectId,
                ResolveFallbackFamily(),
                GetAttribute("tip", objectType),
                key => GetAttribute(key, string.Empty));
        }

        public bool IsDynamicPhysicalProp()
        {
            MapObjectPhysicalCapability capability = GetResolvedPhysicalCapability();
            return capability == MapObjectPhysicalCapability.DynamicPassive ||
                   capability == MapObjectPhysicalCapability.DynamicThrowable ||
                   capability == MapObjectPhysicalCapability.DynamicTelekinetic;
        }

        public bool SupportsTelekinesis()
        {
            // AS3's gate is `levitPoss` (default true, cleared only for wall > 0 — Box.as:390-395) and
            // the runtime `massa <= maxTeleMassa` (UnitPlayer.as:1769-1790). Every non-wall dynamic prop
            // is therefore eligible regardless of the classifier's DynamicThrowable/DynamicPassive tier;
            // Static (wall > 0) has no dynamic state and stays unliftable.
            return IsDynamicPhysicalProp();
        }

        public bool CanBeThrown()
        {
            MapObjectPhysicalCapability capability = GetResolvedPhysicalCapability();
            return capability == MapObjectPhysicalCapability.DynamicThrowable ||
                   capability == MapObjectPhysicalCapability.DynamicTelekinetic;
        }

        /// <summary>
        /// AS3 <c>Obj.shelf</c> (<c>Box.as:22</c>) — can a unit stand on this prop, and can another prop
        /// stack on it. The rule lives in <see cref="MapObjectShelfRule"/>; this is the instance-side
        /// entry point, which reads the definition when there is one and the instance's own attributes
        /// when there is not — the same two-step shape as
        /// <see cref="GetApproximatePixelSize"/> and <see cref="GetAs3Massa"/>.
        ///
        /// <para><b>Note the word collision with tiles.</b> <c>TileData.shelf</c> is the one-way catwalk
        /// tile and has nothing to do with this. A crate is not a tile, so no tile query can answer this
        /// question — which is exactly why a unit standing on a crate needed a second, prop-aware ground
        /// test rather than a wider tile query.</para>
        /// </summary>
        public bool IsShelf()
        {
            EnsureStructuredData();

            if (definition != null)
            {
                return definition.IsShelf();
            }

            int wall = TryParseIntAttribute("wall", TryParseIntAttribute("stena", 0));

            return MapObjectShelfRule.IsShelf(
                MapObjectDataUtility.HasAttribute(attributes, "shelf"),
                wall > 0,
                MapObjectShelfRule.ResolveWidthPixels(
                    GetAttribute("scx", string.Empty),
                    // No definition here, so no sprite to measure — the footprint is all this path has.
                    0f,
                    TryParseIntAttribute("size", 1)));
        }

        /// <summary>
        /// AS3 <c>Obj.levitPoss</c> — whether this <i>instance</i> is liftable right now. This is the
        /// term the grab gate reads (<c>UnitPlayer.as:1790</c>), and it is <b>not</b>
        /// <see cref="SupportsTelekinesis"/>: that answers a per-definition question from the authored
        /// <c>wall</c>/<c>tip</c>/<c>massa</c> data, while this is a per-instance flag AS3 mutates at
        /// runtime. Both have to hold — a prop can be the right kind and still be unliftable because
        /// something cleared the flag this frame.
        /// </summary>
        public bool IsLiftable()
        {
            EnsureStructuredData();
            return SupportsTelekinesis() && runtimeState.dynamicState.levitPoss;
        }

        /// <summary>
        /// AS3 <c>Obj.stay</c> — at rest. Maintained by <c>RoomObjectPhysicsLayer</c> from contact and
        /// speed (<c>Box.as</c> sets it on landing, clears it while moving; <c>UnitPlayer.as:1831</c>
        /// clears it on grab).
        ///
        /// <para><b>Nothing in the grab path reads this, deliberately.</b> AS3's <c>actTele</c>
        /// (<c>UnitPlayer.as:1769-1790</c>) does not test <c>stay</c>; only the HUD hint at
        /// <c>GUI.as:1326</c> does. The port used to gate grabs on it, which refused props caught
        /// mid-flight — a grab AS3 allows. See the field's own remarks for the full citation.</para>
        ///
        /// <para>Kept as the accessor for real oracle state so the HUD hint can read it; if you are
        /// about to use it as a precondition, read the field's remarks first.</para>
        /// </summary>
        public bool IsAtRest()
        {
            EnsureStructuredData();
            return runtimeState.dynamicState.stay;
        }

        /// <summary>
        /// Is this prop already held by telekinesis right now.
        ///
        /// <para><b>Why this is a separate question from <see cref="IsAtRest"/>.</b> The grab
        /// candidate search used to exclude held props by testing <c>stay</c>, because
        /// <c>RoomObjectPhysicsLayer.StepHeldObject</c> clears <c>stay</c> while an object is held.
        /// That conflated two different things, and <c>stay</c> is the wrong one to gate on: AS3's
        /// <c>actTele</c> never tests it (see <c>MapObjectDynamicStateData.stay</c>). Now that the
        /// candidate search matches the oracle and ignores <c>stay</c>, "already held" needs to be
        /// asked directly — otherwise a held prop becomes a candidate again and can be re-grabbed
        /// mid-flight.</para>
        /// </summary>
        public bool IsHeldByTelekinesis()
        {
            EnsureStructuredData();
            return runtimeState.dynamicState.isHeldByTelekinesis;
        }

        public float GetResolvedMass()
        {
            EnsureStructuredData();

            if (definition != null)
            {
                return definition.GetResolvedMass();
            }

            float massMultiplier = TryParseFloatAttribute("massaMult", 1f);
            float explicitMass = TryParseFloatAttribute("massa", 0f);
            if (explicitMass > 0f)
            {
                return explicitMass * Mathf.Max(0.01f, massMultiplier);
            }

            Vector2 sizePixels = GetApproximatePixelSize();
            float derivedMass = Mathf.Max(1f, (sizePixels.x / WorldConstants.TILE_SIZE) * (sizePixels.y / WorldConstants.TILE_SIZE) * 50f);
            return derivedMass * Mathf.Max(0.01f, massMultiplier);
        }

        /// <summary>
        /// AS3's <c>Obj.massa</c>, in AS3's own scale — 50x smaller than
        /// <see cref="GetResolvedMass"/>. See <see cref="MapObjectDefinition.GetAs3Massa"/> for why the
        /// two are separate. The telekinesis gate reads this one.
        /// </summary>
        public float GetAs3Massa()
        {
            EnsureStructuredData();

            if (definition != null)
            {
                return definition.GetAs3Massa();
            }

            float explicitMass = TryParseFloatAttribute("massa", 0f);
            if (explicitMass > 0f)
            {
                // Box.as:283 — @massa / 50, and massaMult is overwritten rather than applied.
                return explicitMass / 50f;
            }

            // Box.as:280 — `scX * scY * scY / 250000 * massaMult`, using the already-resolved footprint
            // (authored scx/scy → imported art → tile fallback). Same helper as the definition side.
            Vector2 sizePixels = GetApproximatePixelSize();
            return MapObjectDefinition.ComputeDerivedAs3Massa(
                sizePixels.x, sizePixels.y, TryParseFloatAttribute("massaMult", 1f));
        }

        public float GetResolvedBuoyancyFactor()
        {
            EnsureStructuredData();

            if (definition != null)
            {
                return definition.GetResolvedBuoyancyFactor();
            }

            return TryParseFloatAttribute("plav", 0f);
        }

        /// <summary>
        /// AS3 <c>Box.bulChance</c> (<c>Box.as:88,186</c>) — the chance a held shield box deflects an
        /// incoming bullet. Placement wins over the definition because <c>Box</c> parses the
        /// definition first and then re-reads the placement over the top, the same precedence as
        /// <c>@moln</c>/<c>@electro</c>/<c>@lock</c>.
        /// </summary>
        public float GetBulletShieldChance()
        {
            EnsureStructuredData();

            if (MapObjectDataUtility.TryGetFloatAttribute(attributes, "shield", out float placementShield))
            {
                return placementShield;
            }

            return definition != null
                ? definition.GetBulletShieldChance()
                : TryParseFloatAttribute("shield", 0f);
        }

        /// <summary>
        /// AS3 <c>Box.mat</c> (<c>Box.as:48</c>; <c>mat == 1</c> is metal for the electric floor).
        /// Placement wins over the definition, matching the importer's placement-over-definition
        /// attribute rule.
        /// </summary>
        public int GetMaterialCode()
        {
            EnsureStructuredData();

            if (MapObjectDataUtility.TryGetIntAttribute(attributes, "mat", out int placementMat))
            {
                return placementMat;
            }

            return definition != null
                ? definition.GetMaterialCode()
                : TryParseIntAttribute("mat", 0);
        }

        /// <summary>
        /// AS3 <c>Box.molnDam</c> — the lightning damage this placement carries (<c>Box.as:76</c>,
        /// <c>:204-208</c>, <c>:361-365</c>). Placement wins over definition; the resolved field is
        /// returned when <see cref="TryResolveEmitter"/> has run, otherwise the same placement-first
        /// read is made on demand so the prop-impact path works before the room's emitter pass.
        /// </summary>
        public float GetMolnDamage()
        {
            EnsureStructuredData();

            if (emitterResolved)
            {
                return molnDamage;
            }

            if (MapObjectDataUtility.TryGetFloatAttribute(attributes, "moln", out float placementMoln))
            {
                return placementMoln;
            }

            return definition != null ? definition.GetMolnDamage() : 0f;
        }

        /// <summary>
        /// The prop's physical size in pixels — AS3 <c>Box.scX</c>/<c>scY</c>
        /// (<c>fe/loc/Box.as:158-167</c>). <see cref="PropFootprintMath"/> owns the precedence.
        ///
        /// <para><b>This used to skip the sprite entirely.</b> The old body read the placement's
        /// <c>scx</c>/<c>scy</c> and then fell back to <c>size * TILE_SIZE</c> — a whole number of
        /// tiles — which is not what the oracle does. <c>Box.as:158</c> is <c>scX = vis.width</c>: the
        /// <b>sprite's</b> width, overridden only by an authored <c>node.@scx</c>. Every prop without
        /// that attribute therefore had a box that disagreed with its own art, anchored to the same
        /// point — which is exactly what "the crate has a gap between its sprite and its physical
        /// object" looks like from the inside. Measured on the shipped catalog: 105 of 139 definitions
        /// with an imported visual disagree with their tile footprint; <c>mcrate1</c> is 60x60 of art
        /// inside an 80x80 box.</para>
        ///
        /// <para><b>Two things the old body also missed.</b> The authored <c>scx</c>/<c>scy</c> live on
        /// the <i>definition</i> row in AS3 (<c>node = AllData.d.obj.(@id == id)[0]</c>, read at
        /// <c>:160-167</c>), and five shipped definitions author one (<c>reactor</c> <c>scy=220</c>,
        /// <c>himlab</c> <c>scy=33</c>, <c>smotr</c> <c>scy=40</c>, <c>couch</c> <c>scy=20</c>,
        /// <c>door2a</c> <c>scx=40</c>); the port only ever looked at the placement, so all five were
        /// ignored here. The placement is still checked <i>first</i> — no shipped room authors one, but
        /// it is the port's per-instance escape hatch and the platform fixtures drive it — then the
        /// definition, then the art.</para>
        ///
        /// <para><b>Area triggers keep their footprint.</b> AS3's <c>area</c> is not a <c>Box</c>; it is
        /// an <c>Area</c> scaled by its authored <c>w</c>/<c>h</c> (<c>visArea</c> is a plain marker
        /// rectangle), so its art size carries no physical meaning. Passing <c>zero</c> here is what
        /// keeps <c>visArea</c>'s 100x100 frame from becoming a 100x100 collider.</para>
        /// </summary>
        /// <summary>
        /// Cache for <see cref="GetApproximatePixelSize"/>. Every input the resolution reads —
        /// the runtime attributes, the definition, and <see cref="objectType"/> — is fixed for the
        /// object's life: the migration in <see cref="EnsureStructuredData"/> REPLACES the
        /// <c>attributes</c> list rather than mutating it, so keying on the references invalidates
        /// exactly when an input changes. Without this, the physics layer re-parses <c>scx</c>/<c>scy</c>
        /// and re-runs the footprint math several times per prop per substep
        /// (<c>HasCollision</c> asks for bounds twice per call; the shelf scans ask per candidate),
        /// which is most of what <c>phys.objects.step</c> self cost after the drawn-footprint work made
        /// this method resolve art bounds and definition fallbacks too.
        /// </summary>
        private List<MapObjectAttributeData> _pixelSizeCacheForAttributes;
        private MapObjectDefinition _pixelSizeCacheForDefinition;
        private string _pixelSizeCacheForObjectType;
        private Vector2 _pixelSizeCache;

        public Vector2 GetApproximatePixelSize()
        {
            EnsureStructuredData();

            if (ReferenceEquals(attributes, _pixelSizeCacheForAttributes) &&
                ReferenceEquals(definition, _pixelSizeCacheForDefinition) &&
                ReferenceEquals(objectType, _pixelSizeCacheForObjectType))
            {
                return _pixelSizeCache;
            }

            float widthPixels = TryParseFloatAttribute("scx", 0f);
            float heightPixels = TryParseFloatAttribute("scy", 0f);

            if (widthPixels <= 0f) widthPixels = ParseDefinitionFloat("scx");
            if (heightPixels <= 0f) heightPixels = ParseDefinitionFloat("scy");

            Vector2 artPixels = IsAreaTrigger() ? Vector2.zero : ResolveArtPixelSize();

            int widthTiles = definition != null ? Mathf.Max(1, definition.size) : TryParseIntAttribute("size", 1);
            int heightTiles = definition != null ? Mathf.Max(1, definition.width) : TryParseIntAttribute("wid", 1);

            Vector2 resolved = PropFootprintMath.ResolvePixelSize(
                widthPixels, heightPixels, artPixels, widthTiles, heightTiles);

            _pixelSizeCacheForAttributes = attributes;
            _pixelSizeCacheForDefinition = definition;
            _pixelSizeCacheForObjectType = objectType;
            _pixelSizeCache = resolved;
            return resolved;
        }

        /// <summary>
        /// AS3 <c>vis.width</c>/<c>vis.height</c> — the sprite's <b>drawn</b> size, or
        /// <c>Vector2.zero</c> when this object has no imported art.
        ///
        /// <para><b>Drawn, not framed.</b> <see cref="MapObjectVisualDefinition.ArtBoundsPixels"/> is
        /// the tight mesh's extent; <c>pixelSize</c> is the export canvas, which is larger for every
        /// symbol with empty margins (<c>vishgrate</c>: 120x120 of canvas around 120x40 of art). AS3
        /// reads the drawn bounds, so this does too.</para>
        /// </summary>
        Vector2 ResolveArtPixelSize()
        {
            MapObjectVisualDefinition visual = definition != null ? definition.visual : null;
            if (visual == null) return Vector2.zero;

            Vector2Int art = visual.ArtBoundsPixels;
            if (art.x <= 0 || art.y <= 0) return Vector2.zero;

            return new Vector2(art.x, art.y);
        }

        /// <summary>
        /// A numeric attribute from the <i>definition</i> row, or <c>0</c> when absent or unparseable.
        /// The instance-side <see cref="TryParseFloatAttribute"/> only sees placement attributes.
        /// </summary>
        float ParseDefinitionFloat(string key)
        {
            if (definition == null) return 0f;

            string raw = definition.GetAttribute(key, string.Empty);
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : 0f;
        }

        /// <summary>
        /// Is this the AS3 <c>Area</c> pseudo-object (a scaled marker rectangle) rather than a prop?
        /// Same discriminator the importer and the capability classifier use.
        /// </summary>
        bool IsAreaTrigger()
        {
            if (definition != null && definition.family == MapObjectFamily.AreaTrigger)
            {
                return true;
            }

            return string.Equals(objectType, "area", StringComparison.OrdinalIgnoreCase);
        }

        public Rect GetApproximateBounds()
        {
            return GetApproximateBounds(position);
        }

        public Rect GetApproximateBounds(Vector2 targetPosition)
        {
            Vector2 sizePixels = GetApproximatePixelSize();
            return new Rect(
                targetPosition.x - sizePixels.x * 0.5f,
                targetPosition.y,
                sizePixels.x,
                sizePixels.y);
        }

        /// <summary>
        /// Bounds built from a size the caller has already resolved, at this object's <b>live</b>
        /// position.
        ///
        /// <para><b>Why this overload exists.</b> <see cref="GetApproximatePixelSize"/> re-parses the
        /// <c>scx</c>/<c>scy</c> attributes on every call — <c>GetAttribute</c> plus a culture-aware
        /// <c>float.TryParse</c> — and the prop queries ask for bounds once per <i>candidate</i>. A
        /// caller walking a candidate list can therefore resolve the size once per prop and build the
        /// rect per candidate from here. The position is still read fresh, so the only thing reused is
        /// the part that cannot move: a prop's size does not change as it falls.</para>
        ///
        /// <para>Kept separate from <see cref="GetApproximateBounds(Vector2)"/> rather than replacing it
        /// with an optional parameter, so that every existing call site keeps resolving its own size and
        /// no caller can silently pass a stale one.</para>
        /// </summary>
        public Rect GetApproximateBoundsWithSize(Vector2 sizePixels)
        {
            return new Rect(
                position.x - sizePixels.x * 0.5f,
                position.y,
                sizePixels.x,
                sizePixels.y);
        }

        public void InitializeDynamicRuntimeState()
        {
            EnsureStructuredData();
            runtimeState.dynamicState.isDynamic = ShouldTrackInPhysicsLayer();
            if (!runtimeState.dynamicState.isDynamic)
            {
                runtimeState.dynamicState.isGrounded = false;
                runtimeState.dynamicState.isHeldByTelekinesis = false;
                runtimeState.dynamicState.isThrown = false;
                runtimeState.dynamicState.hasTelekineticTarget = false;
                runtimeState.dynamicState.velocity = Vector2.zero;
                runtimeState.dynamicState.telekineticTarget = Vector2.zero;
                runtimeState.dynamicState.throwGraceTicks = 0;
                runtimeState.dynamicState.lastImpactSpeed = 0f;
            }
        }

        public bool ShouldTrackInPhysicsLayer()
        {
            EnsureStructuredData();
            return IsDynamicPhysicalProp() && !runtimeState.isDestroyed;
        }

        public bool ShouldSimulateDynamicPhysics()
        {
            EnsureStructuredData();
            return ShouldTrackInPhysicsLayer() && isActive && runtimeState.dynamicState.isDynamic;
        }

        public bool IsDestroyed()
        {
            EnsureStructuredData();
            return runtimeState.isDestroyed;
        }

        public float GetEstimatedImpactDamage(float impactSpeed)
        {
            if (impactSpeed <= 0f || !IsDynamicPhysicalProp())
            {
                return 0f;
            }

            // AS3 `Unit.as:4237` — `massa * (vel2 - 50) * World.boxDamage`. The speed comes in as
            // px/second (the port's native unit), so convert it once to AS3's px/frame squared and hand
            // the same AS3-scale mass the real impact path uses (`PropImpactMath`).
            float velocitySquaredPerFrame =
                PropImpactMath.VelocitySquaredPixelsPerFrame(new Vector2(impactSpeed, 0f));
            return PropImpactMath.ImpactDamage(GetAs3Massa(), velocitySquaredPerFrame);
        }

        public bool HasEnabledLightFlag()
        {
            string rawValue = GetAttribute("light", string.Empty);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return false;
            }

            return rawValue == "1" ||
                rawValue.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                rawValue.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                rawValue.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        public void RefreshLegacyParameters()
        {
            EnsureStructuredData();
            parameters = MapObjectDataUtility.BuildLegacyParameters(code, uid, attributes);
        }

        MapObjectFamily ResolveFallbackFamily()
        {
            if (string.Equals(objectType, "door", StringComparison.OrdinalIgnoreCase))
            {
                return MapObjectFamily.Door;
            }

            if (string.Equals(objectType, "trap", StringComparison.OrdinalIgnoreCase))
            {
                return MapObjectFamily.Trap;
            }

            if (string.Equals(objectType, "checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                return MapObjectFamily.Checkpoint;
            }

            if (string.Equals(objectType, "area", StringComparison.OrdinalIgnoreCase))
            {
                return MapObjectFamily.AreaTrigger;
            }

            if (string.Equals(objectType, "bonus", StringComparison.OrdinalIgnoreCase))
            {
                return MapObjectFamily.Bonus;
            }

            return MapObjectFamily.GenericObject;
        }

        float TryParseFloatAttribute(string key, float defaultValue)
        {
            string rawValue = GetAttribute(key, string.Empty);
            return float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedValue)
                ? parsedValue
                : defaultValue;
        }

        int TryParseIntAttribute(string key, int defaultValue)
        {
            string rawValue = GetAttribute(key, string.Empty);
            return int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
                ? parsedValue
                : defaultValue;
        }

        public void Activate() { }
        public void Deactivate() { }
        public void Update() { }
        public void UpdateLimited() { }
        public void SaveState() { }
        public void LoadState() { }
    }

    /// <summary>
    /// Runtime room background decoration placement.
    /// </summary>
    [Serializable]
    public class BackgroundDecorationInstance
    {
        public string decorationId;
        public Vector2Int tileCoord;
    }

    /// <summary>
    /// One stack of loot lying on a room's floor — the record behind a <c>WorldItemPickup</c> view.
    /// See <see cref="RoomInstance.droppedItems"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>This is the owner, and the pickup GameObject is the projection.</b> Every field a pickup
    /// needs in order to be rebuilt is here, and nothing a pickup needs is anywhere else — which is the
    /// property that makes a room survive its view being destroyed. The one thing deliberately absent is
    /// the view itself: the record is plain data, the lookup goes the other way (a pickup knows its
    /// record), and that keeps <c>PFE.Systems.Map</c> free of a reference into the pickup's component
    /// graph.</para>
    ///
    /// <para><b>What is <i>not</i> here is as deliberate.</b> Velocity and the falling flag are view
    /// state: a drop is only ever rebuilt at rest, because a room cannot be left mid-flight — the
    /// transition destroys the view at a frame boundary and the player is not in the room while it
    /// falls. Persisting a mid-air position instead would restore loot hovering over a floor it already
    /// passed.</para>
    /// </remarks>
    [Serializable]
    public class DroppedItemInstance
    {
        /// <summary>The item or weapon id — which table it belongs to is <see cref="isWeapon"/>.</summary>
        public string itemId;

        /// <summary>
        /// True when <see cref="itemId"/> names a <c>WeaponDefinition</c> rather than an
        /// <c>ItemDefinition</c>. The two are disjoint tables in the oracle too
        /// (<c>AllData.d.weapon</c> vs <c>AllData.d.item</c>), so the id alone cannot say which.
        /// </summary>
        public bool isWeapon;

        /// <summary>How many are in this stack.</summary>
        public int quantity = 1;

        /// <summary>AS3 <c>Item.variant</c> — the <c>^N</c> tier, <c>0</c> for a plain weapon.</summary>
        public int variant;

        /// <summary>AS3 <c>sost * multHP</c> — condition, <c>1</c> = pristine.</summary>
        public float condition = 1f;

        /// <summary>
        /// Whether the player picks this up by walking over it. AS3 passes <c>vsos</c> at the three drop
        /// sites; see <c>WorldItemPickup.AutoCollect</c>.
        /// </summary>
        public bool autoCollect;

        /// <summary>Room-local pixels — see <see cref="RoomInstance.droppedItems"/>.</summary>
        public Vector2 position;

        /// <summary>
        /// The host-assigned replication id for this stack — §10.2 gap 2.
        ///
        /// <para><b>Assigned once, by <see cref="RoomInstance.AddDroppedItem"/>.</b> It is what lets
        /// two identical stacks on one pixel be two stacks, and what lets a stack that moves keep its
        /// identity. <see cref="PFE.Core.Ids.DroppedItemIdentityRules.Unassigned"/> means "not assigned
        /// yet"; a record in that state must not reach a snapshot, because the receiver rejects a zero
        /// id as the <c>(content id, position)</c> conflation the payload exists to remove.</para>
        ///
        /// <para><b>Deliberately not in <c>DroppedItemSnapshot</c>.</b> A saved serial was minted by a
        /// previous run's allocator, and the next run starts counting from zero — so honouring it could
        /// hand a fresh drop the same id as a restored one, and a duplicate id inside one room makes the
        /// receiver reject the whole loot set. A save/load is a new replication lifetime with a new
        /// <c>WorldRevision</c> anyway, so identity only has to survive a room rebuild, which it does by
        /// the record object being re-added rather than recreated.</para>
        /// </summary>
        public ulong entityHash;
    }
}
