using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using VContainer;
// Required, not decorative: `ISubscriber<T>.Subscribe(Action<T>)` is an extension method declared in
// this namespace, so without the using the only visible overload is the one taking an
// IMessageHandler<T> and the handler method group will not convert.
using MessagePipe;
using PFE.Core;
using PFE.Sim.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Generation;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Streaming;

/// <summary>
/// Land-transition choreography — the scene half of a land change. Owns the coroutine that disables
/// the player, clears the room, drives the build, re-activates the streaming manager and re-enables
/// the player; owns the <c>LandBuildRequestMessage</c> subscription; owns player spawn/bootstrap.
///
/// <para><b>What no longer lives here (Wave 2, thread G).</b> The bridge used to be three jobs in
/// one component: this choreography, the authoritative entry decisions (which collection, which
/// entry cell, what run difficulty, which checkpoint resumes, the <c>visited</c>/<c>firstroom</c>
/// campaign writes), and the presentation handovers (render assets, damage authority, particles,
/// the land <c>fon</c> plane). The decisions moved to <see cref="LandSessionService"/> — plain C#,
/// constructible in a fixture, no scene knowledge — and the handovers to
/// <see cref="RoomPresentationCoordinator"/> with the render lookups grouped in
/// <see cref="RoomRenderAssetBundle"/>. What remains here is exactly the part that needs frames:
/// yields, scene-object creation and enable/disable ordering.</para>
/// </summary>
public class MapBridge : MonoBehaviour
{
    [SerializeField] private RoomVisualController _visualController;

    /// <summary>
    /// The particle adapter this bridge was constructed with, kept only to hand to
    /// <c>RoomTransitionManager</c> — the prob registry needs it for <c>inter.shine()</c> on the doors
    /// <c>doorsOnOff</c> hides. Not serialized: it is a DI singleton, not scene data.
    /// </summary>
    private PFE.Systems.Particles.Adapters.RoomParticleEmitter _particleEmitter;

    public RoomVisualController VisualController => _visualController;

    /// <summary>
    /// The live <see cref="LandMap"/> — every room in the land the player is in right now.
    ///
    /// <para><b>Why this is a property on the bridge rather than a lookup at the caller.</b> The map is
    /// owned by <c>GameManager</c> and handed to the bridge by injection; the debug overlay is
    /// bootstrapped at runtime and has no resolver, so without this it can only reach the single
    /// <c>RoomStreamingManager.CurrentRoom</c> and has no way to ask "how many rooms does this land have,
    /// and is every one of them reachable". That question is the whole point of the Land State tab.</para>
    ///
    /// <para>Null before the first land transition — the overlay must treat null as "no land built yet"
    /// rather than as an error.</para>
    /// </summary>
    public LandMap CurrentLandMap => _gameManager != null ? _gameManager.GetLandMap() : null;

    [Header("Player Spawning")]
    [Tooltip("Tag of the player GameObject to find and spawn")]
    [SerializeField] private string _playerTag = "Player";

    [Tooltip("Offset from bottom-left of walkable tile when spawning player")]
    [SerializeField] private Vector3 _spawnOffset = new Vector3(0.5f, 0.5f, 0);

    [Header("Debug Room Override")]
    [SerializeField] private bool _useRoomOverride = false;
    [SerializeField] private RoomTemplate _overrideRoomTemplate;
    [SerializeField] private string _overrideTemplateId = "";
    [SerializeField] private string _overrideRoomType = "";

    /// <summary>
    /// Whether the debug room override actually applies to THIS boot, decided once in
    /// <see cref="Construct"/>.
    ///
    /// <para><b>A pending load outranks the override.</b> The override is a shortcut for pressing Play
    /// on a single room: it skips the world build and drops the player into one template. That is the
    /// wrong boot for a save, whose rooms live in the land it was made in. The scene ships with
    /// <c>_useRoomOverride: 1</c>, so with the override winning unconditionally every main-menu load
    /// skipped <c>TryBuildPendingSaveLandAsync</c>, built the override's collection (<c>rooms_rbl</c>,
    /// land <c>begin</c>) instead of the saved land (<c>thunder</c>), and restored the save's room
    /// coordinates into a land that does not have them — the cross-land warning in the log. A boot
    /// with no pending load (plain Play, New Game) keeps the override exactly as before.</para>
    ///
    /// <para><b>Captured, not re-read.</b> The pending load is consumed by <c>GameManager.Start</c>
    /// before the first room is shown, so <c>WaitForInitialization</c> can no longer ask
    /// <c>GameBootData.HasPendingLoad</c> — it has to remember the answer Construct saw.</para>
    /// </summary>
    private bool _roomOverrideActive;

    private GameManager _gameManager;
    private RoomGenerator _roomGenerator;
    private Transform _playerTransform;
    private PFE.Core.PfeDebugSettings _debugSettings;

    /// <summary>
    /// The authoritative half of a land transition — entry plan, checkpoint activation, the
    /// campaign writes that end an entry. Injected; the manual-caller path
    /// (<c>MapRendererBootstrapper</c>) may pass null, in which case a bare instance is used —
    /// the service is stateless, so the default-constructed copy is functionally identical.
    /// </summary>
    private LandSessionService _session;

    /// <summary>
    /// The container's campaign singleton (thread E) — entry plans, debug-room override reports and
    /// land builds all read it. Null when the bridge was built without a container (the manual
    /// bootstrapper path); every site falls back to <c>CampaignManager.Current</c>, which tracks the
    /// same instance for exactly those containerless paths.
    /// </summary>
    private PFE.Systems.Campaign.CampaignManager _campaign;

    /// <summary>
    /// The container's script system, resolved from <c>objectResolver</c> so land transitions can
    /// abort any in-flight cutscene and release its control lock/overlay before building the next land.
    /// Falls back to <see cref="PFE.Systems.Map.Scripting.ScriptSystem.Current"/> on containerless paths.
    /// </summary>
    private PFE.Systems.Map.Scripting.ScriptSystem _scriptSystem;

    /// <summary>
    /// The presentation half of this bridge — visual-service handovers, room show/clear, the land
    /// <c>fon</c> plane. Built in <see cref="Construct"/> from the injected render bundle; never null.
    /// </summary>
    private RoomPresentationCoordinator _presentation;

    private PFE.Core.SimClock _simClock;
    private PFE.Core.SimLoop _simLoop;
    private PFE.Systems.Physics.IPhysicsWorldService _physicsWorldService;
    private PFE.Data.ProceduralLandRegistry _proceduralRegistry;
    private PFE.ModAPI.IProceduralLandProvider _activeProceduralProvider;
    private string _activeProceduralLandId;

    /// <summary>
    /// The authored land whose look the live procedural land borrowed — see
    /// <c>CampaignCatalog.GetBiomeLand</c>. Held for the same reason as the provider id: a land that
    /// GROWS adds rooms later, and a room added by the growth path must be built with the same backwall
    /// fallback as the ones that were built on entry, or the land's newest cells look like a different
    /// biome.
    /// </summary>
    private PFE.Data.Definitions.Campaign.LandDefinition _activeProceduralLookLand;
    private readonly Dictionary<Vector3Int, RoomTemplate> _activeProceduralTemplates = new Dictionary<Vector3Int, RoomTemplate>();
    private RoomTransitionManager _hookedTransitionManager;
    private ModConsoleContext _modConsoleContext;

    /// <summary>
    /// The injected <see cref="PFE.Core.Messages.LandBuildRequestMessage"/> source. Stored here and
    /// subscribed in <see cref="Start"/>, not in <see cref="Construct"/> — see
    /// <see cref="_landBuildSubscription"/> for why the timing matters.
    /// </summary>
    private MessagePipe.ISubscriber<PFE.Core.Messages.LandBuildRequestMessage> _landBuildSubscriber;

    /// <summary>
    /// The subscription to <see cref="PFE.Core.Messages.LandBuildRequestMessage"/> — the one seam that
    /// actually rebuilds the world.
    ///
    /// <para>Before this, the only thing that rebuilt was <c>RoomVisualController.OnGotoLand</c>, raised
    /// by a map object's <c>gotoland</c> script action. <c>CampaignManager</c> logged a transition and
    /// moved two reactive properties nobody read (<c>docs/LandGameplayLoop/03_GAP_LEDGER.md</c> §1, D1),
    /// so the camp's wall map could not reach the builder at all. Now the campaign publishes a request
    /// and this component — the one that owns the build choreography — consumes it.</para>
    ///
    /// <para><b>Why it is created in <c>Start</c> and not in <c>Construct</c>.</b> VContainer runs
    /// <c>CampaignManager.Initialize</c> during the lifetime scope's <c>Awake</c>, and that call ends in
    /// <c>TransitionToLand(startingLand)</c> — i.e. it publishes a build request for the land the game
    /// boots into. But that land is already built by <c>GameManager.BuildWorldAsync</c>
    /// (<c>GameManager.cs:93/176</c>), and <c>WaitForInitialization</c> only *renders* the result. A
    /// subscription live during <c>Awake</c> would therefore consume that boot request and rebuild the
    /// starting land a second time, in the same frame, right after the first build. Subscribing in
    /// <c>Start</c> — the same place <c>OnGotoLand</c> is wired — skips exactly that one request and
    /// takes every later one. Collapsing the boot build into this seam is the real fix and is a separate,
    /// owner-only change (it moves who builds the first room).</para>
    ///
    /// <para>Held as <see cref="IDisposable"/> rather than a raw handler reference because MessagePipe's
    /// <c>Subscribe</c> returns the unsubscribe token; disposing it in <see cref="OnDestroy"/> is what
    /// stops a destroyed bridge being called by a broker that outlives the scene.</para>
    /// </summary>
    private IDisposable _landBuildSubscription;

    /// <summary>
    /// The LowLevelPhysics2D world service, for the debug overlay.
    ///
    /// <para><b>Why this is exposed at all.</b> The chain mirror is Box2D geometry inside a
    /// <c>PhysicsWorld</c> — there is no GameObject and no <c>Collider2D</c> to find by type, so
    /// <c>ColliderDebugOverlay</c>'s usual <c>FindObjectsByType</c> route cannot reach it. This
    /// property is the seam that lets <c>col on physics</c> draw the geometry a projectile actually
    /// sweeps against. Null until <see cref="Construct"/> has run.</para>
    /// </summary>
    public PFE.Systems.Physics.IPhysicsWorldService PhysicsWorldService => _physicsWorldService;

    // Inject GameManager via VContainer
    //
    // Note: C# default values do NOT make a parameter optional here. VContainer's
    // ResolveOrParameter never consults ParameterInfo.HasDefaultValue — it checks only explicitly
    // supplied inject parameters, then calls Resolve(type) and throws if that fails. So every
    // parameter below must be registered, and the `= null` on the last few is DECORATIVE, not an
    // escape hatch: the container still throws when a type is missing. They are safe only because
    // GameLifetimeScope registers each of them unconditionally. This comment previously claimed the
    // defaults were "deliberately omitted" while the line beneath it carried three — the code is the
    // truth, and it is why a scene cannot opt out of a registration by relying on the default.
    [Inject]
    public void Construct(GameManager gameManager, RoomGenerator roomGenerator, RoomRenderAssetBundle renderAssets, PFE.Core.PfeDebugSettings debugSettings, PFE.Core.SimClock simClock, PFE.Core.SimLoop simLoop, PFE.Systems.Physics.IPhysicsWorldService physicsWorldService, PFE.Systems.Combat.DamageSystem damageSystem, LandSessionService landSession = null, PFE.Data.ContentRegistry registry = null, PFE.Systems.Particles.ParticleWorld particleWorld = null, PFE.Systems.Particles.Rendering.ParticleSpriteCatalog particleCatalog = null, PFE.Systems.Particles.Adapters.TileQueryParticleWater particleTileWater = null, PFE.Systems.Particles.Adapters.RoomParticleEmitter particleEmitter = null, VContainer.IObjectResolver objectResolver = null, MessagePipe.ISubscriber<PFE.Core.Messages.LandBuildRequestMessage> landBuildSubscriber = null, PFE.Systems.Campaign.CampaignManager campaign = null, PFE.Data.ProceduralLandRegistry proceduralRegistry = null)
    {
        _gameManager = gameManager;
        _roomGenerator = roomGenerator;
        _debugSettings = debugSettings;
        _simClock = simClock;
        _simLoop = simLoop;
        _physicsWorldService = physicsWorldService;
        _session = landSession ?? new LandSessionService();

        // Thread E: the container's campaign singleton. Every read site falls back to
        // CampaignManager.Current so a fixture-built bridge (no container) keeps working — the static
        // is set for exactly the containerless paths this file's other lookups document.
        _campaign = campaign;
        if (objectResolver != null && objectResolver.TryResolve(out PFE.Systems.Map.Scripting.ScriptSystem scriptSystem))
        {
            _scriptSystem = scriptSystem;
        }
        _proceduralRegistry = proceduralRegistry;
        if (_proceduralRegistry != null)
        {
            _modConsoleContext = new ModConsoleContext(this);
            _proceduralRegistry.ModConsoleContext = _modConsoleContext;
        }

        // Kept, not subscribed, until Start — see the field remark. A null here is legal and is what a
        // test rig or a scene without the broker registration gets: the bridge then rebuilds only on
        // OnGotoLand, which is the pre-L0 behaviour, rather than throwing at injection time.
        _landBuildSubscriber = landBuildSubscriber;

        // The presentation half: render lookups, visual-service handovers, room show/clear, fon plane.
        // The handover chain (damage authority, effect resolver, particles, combat services, sim
        // attach) lives on the coordinator — see its docs for why each layer exists.
        _presentation = new RoomPresentationCoordinator(_visualController, renderAssets, debugSettings);
        _particleEmitter = _presentation.ConfigureVisualServices(
            damageSystem, registry, particleWorld, particleCatalog,
            particleTileWater, particleEmitter, objectResolver, simClock, simLoop);

        // A pending load from the menu outranks the debug room override: the save's rooms belong to
        // the land it was made in, so boot has to build THAT land (`TryBuildPendingSaveLandAsync`),
        // which is skipped when `skipWorldBuild` is set. See `_roomOverrideActive`.
        _roomOverrideActive = _useRoomOverride && !GameBootData.HasPendingLoad;
        if (_useRoomOverride && !_roomOverrideActive)
        {
            Debug.Log("[MapBridge] debug room override suppressed: a pending save load takes priority, " +
                      "so the save's own land is built and restored.");
        }
        if (_roomOverrideActive)
            gameManager.SetSkipWorldBuild(true);
    }

    private void Start()
    {
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log("[MapBridge] Start() called - waiting for world generation...");

        if (_visualController == null)
        {
            Debug.LogError("[MapBridge] RoomVisualController is not assigned! Assign it in the inspector.");
            return;
        }

        // L0's consumer half: CampaignManager owns campaign *state* and publishes a build request; this
        // component performs the build. Wired here rather than in Construct so the boot-time request is
        // not consumed twice — see _landBuildSubscription.
        if (_landBuildSubscriber != null)
        {
            _landBuildSubscription = _landBuildSubscriber.Subscribe(HandleLandBuildRequest);

            // ...and `OnGotoLand` is deliberately NOT wired when that seam exists.
            //
            // `gotoland` reaches the builder through BOTH wires, and the two start two independent
            // `PerformLandTransition` coroutines for one trigger. `AreaTriggerSystem.GotoLand` raises
            // `OnGotoLand` first (`AreaTriggerSystem.cs:860`) and only then calls the campaign host
            // (`:861`), which publishes the build request — so both fire, in the same frame, for the
            // same land.
            //
            // That is not harmless duplication, and it is why `nio` looked empty when entered through
            // the plant exit corridor but fine from the F2 Lands tab (which only publishes a request).
            // Measured in Editor.log for one corridor entry: two `Starting land transition to 'nio'`,
            // then the first coroutine's `RoomVisualController.Initialize` is followed by the second's,
            // which calls `ClearVisuals()` and destroys the objects and units the first had just built.
            // The first then activates the room and the second's `RoomStreamingManager.ActivateRoom`
            // **early-returns** — "Don't reactivate the same room" (`RoomStreamingManager.cs:94`) — so
            // the room is left activated by one coroutine and populated by the other. Only one
            // `Activating` line appears in the log for two transitions; that missing line is the bug.
            //
            // The oracle has one path: `Script.as:443-456` calls `Game.gotoLand` once. Keeping
            // `OnGotoLand` as a *fallback only* — for a scene or test rig with no campaign broker —
            // preserves the pre-L0 behaviour where it is still the only route, and removes the
            // double-build where it is not.
        }
        else
        {
            _visualController.OnGotoLand += HandleGotoLand;
        }

        // Wait for Game Manager to finish generating the world
        StartCoroutine(WaitForInitialization());
    }

    private IEnumerator WaitForInitialization()
    {
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log("[MapBridge] Coroutine started - checking GameManager...");

        // Wait for GameManager to exist and be injected
        int waitFrames = 0;
        while (_gameManager == null && waitFrames < 300)
        {
            waitFrames++;
            yield return null;
        }

        if (_gameManager == null)
        {
            Debug.LogError("[MapBridge] GameManager was never injected! Check VContainer setup.");
            PFE.UI.Loading.LoadingScreenController.NotifyMapBridgeReady();
            yield break;
        }

        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log($"[MapBridge] GameManager found after {waitFrames} frames, waiting for initialization...");

        // Wait until GameManager says it's ready (poll every frame)
        float timeout = 30f;
        float timer = 0f;
        int checkCount = 0;

        while (timer < timeout)
        {
            try
            {
                bool initialized = _gameManager.IsInitialized();
                checkCount++;

                if (initialized)
                {
                    if (_debugSettings?.LogMapBridgeLifecycle == true)
                        Debug.Log($"[MapBridge] GameManager is initialized! (checked {checkCount} times)");
                    break;
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[MapBridge] Exception calling IsInitialized(): {ex.Message}");
                PFE.UI.Loading.LoadingScreenController.NotifyMapBridgeReady();
                yield break;
            }

            timer += Time.deltaTime;
            yield return null;
        }

        if (timer >= timeout)
        {
            bool finalCheck = _gameManager.IsInitialized();
            Debug.LogError($"[MapBridge] TIMEOUT after {checkCount} checks! GameManager.IsInitialized()={finalCheck}, Instance={_gameManager.GetHashCode()}");
            PFE.UI.Loading.LoadingScreenController.NotifyMapBridgeReady();
            yield break;
        }

        // Continue with initialization
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log("[MapBridge] Proceeding with room rendering...");

        // Get the current room from logic
        var landMap = _gameManager.GetLandMap();

        if (landMap != null)
        {
            if (_debugSettings?.LogMapBridgeLifecycle == true)
                Debug.Log($"[MapBridge] LandMap has {landMap.GetRoomCount()} rooms");
            if (_roomOverrideActive)
            {
                TryApplyRoomOverride(landMap);
                PFE.Core.Profiling.PfeProfiler.Mark("map.roomOverride.applied");
            }

            var currentRoom = landMap.currentRoom;

            if (currentRoom != null)
            {
                if (_debugSettings?.LogMapBridgeLifecycle == true)
                {
                    Debug.Log($"[MapBridge] Current room: {currentRoom.id} at {currentRoom.landPosition}, type: {currentRoom.roomType}");
                    Debug.Log($"[MapBridge] Room dimensions: {currentRoom.width}x{currentRoom.height}, tiles array: {(currentRoom.tiles == null ? "NULL" : "initialized")}");
                }

                if (currentRoom.tiles != null)
                {
                    int nonAirTiles = 0;
                    for (int x = 0; x < currentRoom.width; x++)
                    {
                        for (int y = 0; y < currentRoom.height; y++)
                        {
                            if (currentRoom.tiles[x, y] != null && currentRoom.tiles[x, y].physicsType != TilePhysicsType.Air)
                                nonAirTiles++;
                        }
                    }
                    if (_debugSettings?.LogMapBridgeLifecycle == true)
                        Debug.Log($"[MapBridge] Room has {nonAirTiles} non-air tiles to render");
                }

                // Setup RoomTransitionManager BEFORE the visuals initialize — the order is load-bearing.
                //
                // RoomObjectVisualManager composes the `allact` dispatcher while it presents the room's
                // objects: its admission test asks the dispatcher whether a script has a handler, and
                // ApplyPresenterVisual then hands that same dispatcher to every DoorPropPresenter. But
                // DoorPropPresenter.CreateSceneDispatcher registers `comein` — the Z door's action — off
                // RoomTransitionManager.Instance, so if the manager does not exist yet the dispatcher is
                // built WITHOUT `comein` and cached for the room's whole lifetime. Every Z door then
                // dispatches `comein`, gets Unhandled, and falls back to ToggleOpen() — which a Z door
                // cannot do (IsDoorBox is false), so the door does nothing at all.
                //
                // Creating this block AFTER the room Initialize is exactly that bug; the boot
                // log read "[ObjectAction] No IRoomLayerTransition is available, so `comein` is not
                // registered". PerformLandTransition already had the manager alive before its own
                // Initialize, which is why only the boot land lost its Z doors.
                var transitionManager = RoomTransitionManager.Instance;
                if (transitionManager == null)
                {
                    var rtmGo = new GameObject("RoomTransitionManager");
                    transitionManager = rtmGo.AddComponent<RoomTransitionManager>();
                }
                transitionManager.SetLandMap(landMap);
                transitionManager.SetVisualController(_visualController);

                // Initialize the visual controller with the logical room data
                using (PFE.Core.Profiling.PfeProfiler.Region("room.init.visuals", "boot: MEASURED 4007ms (2026-09-25) — still the dominant phase: tiles.createAll 2518 + backdrop.createVisuals 1453"))
                {
                    _presentation.InitializeRoom(currentRoom);
                }

                // Spawn player at valid position
                using (PFE.Core.Profiling.PfeProfiler.Region("map.spawnPlayer", "boot: believed trivial"))
                {
                    SpawnPlayer(currentRoom);
                }

                // The streaming manager is only read when a transition actually runs, so it can be built
                // after the visuals and then handed to the transition manager.
                var streamingManager = FindFirstObjectByType<RoomStreamingManager>();
                if (streamingManager == null)
                {
                    var rsmGo = new GameObject("RoomStreamingManager");
                    streamingManager = rsmGo.AddComponent<RoomStreamingManager>();
                }
                transitionManager.SetStreamingManager(streamingManager);

                // Wire LowLevelPhysics2D room geometry lifecycle (Stage B).
                if (_physicsWorldService != null)
                {
                    _physicsWorldService.SubscribeToRoomEvents(streamingManager);

                    // ...and build the room the player is standing in, because nothing else will.
                    //
                    // `SubscribeToRoomEvents` only hooks the activation events; geometry is built
                    // when a room is ACTIVATED. The boot room is built by this method directly and
                    // never goes through `RoomStreamingManager.ActivateRoom` — that only happens on a
                    // door or a land transition (`PerformLandTransition` calls it explicitly at the
                    // end). So the world held no chain geometry at all until the player used a door,
                    // and every round fired in the starting room flew straight through every wall:
                    // reported as "loading sample scene, shooting walls, walls let bullets pass
                    // through", then "collision works" only after walking into another room and back.
                    //
                    // `BuildRoomGeometry` is idempotent (it destroys any existing geometry for the
                    // room first), so a later activation of this same room is a rebuild, not a
                    // duplicate.
                    _physicsWorldService.BuildRoomGeometry(currentRoom);

                    // A PhysicsWorld only advances when Simulate() is called, and this service is
                    // the only thing that calls it. Without this registration the world would be
                    // built and never stepped — a failure with no visible symptom, since Stage B
                    // has no consumers yet. SimLoop.Register de-duplicates, so re-running this
                    // path cannot double-register.
                    _simLoop?.Register(_physicsWorldService);
                }
            }
            else
            {
                Debug.LogError("[MapBridge] Logic generated no current room! Check WorldBuilder.SwitchRoom()");
            }
        }
        else
        {
            Debug.LogError("[MapBridge] LandMap is null!");
        }

        CampaignManager bootCampaign = _campaign ?? CampaignManager.Current;
        if (bootCampaign != null && bootCampaign.CurrentLandId != null)
        {
            CurrentLandId = bootCampaign.CurrentLandId.CurrentValue ?? string.Empty;
        }

        PFE.UI.Loading.LoadingScreenController.NotifyMapBridgeReady();
    }

    private bool TryApplyRoomOverride(LandMap landMap)
    {
        if (landMap == null || _roomGenerator == null)
        {
            Debug.LogWarning("[MapBridge] Cannot apply room override: LandMap or RoomGenerator is missing.");
            return false;
        }

        RoomTemplate template = ResolveOverrideTemplate();
        if (template == null)
        {
            Debug.LogWarning("[MapBridge] Room override enabled, but no matching template was found.");
            return false;
        }

        // If the override template belongs to a multi-room collection (e.g. "rooms_rbl"), build the full
        // collection so adjacent rooms (e.g. room_2_0) and door connections exist, starting the player in
        // the override room.
        var allLoaded = _gameManager?.GetLoadedRoomTemplates();
        var worldBuilder = _gameManager?.GetWorldBuilder();
        if (worldBuilder != null && allLoaded != null && !string.IsNullOrWhiteSpace(template.sourceCollectionId))
        {
            var collectionTemplates = new List<RoomTemplate>();
            for (int i = 0; i < allLoaded.Count; i++)
            {
                var t = allLoaded[i];
                if (t != null && string.Equals(t.sourceCollectionId, template.sourceCollectionId, System.StringComparison.OrdinalIgnoreCase))
                {
                    collectionTemplates.Add(t);
                }
            }

            if (collectionTemplates.Count > 1)
            {
                bool built = worldBuilder.BuildSpecificWorld(collectionTemplates, template.fixedPosition);
                if (built && landMap.currentRoom != null)
                {
                    if (_debugSettings?.LogMapBridgeLifecycle == true)
                    {
                        Debug.Log($"[MapBridge] Debug room override loaded full collection '{template.sourceCollectionId}' ({collectionTemplates.Count} rooms) starting at {landMap.currentRoom.id}.");
                    }
                    _session.ReportOverrideLand(_campaign ?? CampaignManager.Current, template.sourceCollectionId);
                    return true;
                }
            }
        }

        Vector3Int roomPosition = template.fixedPosition;
        landMap.Initialize(roomPosition, roomPosition + Vector3Int.one);

        RoomInstance room = _roomGenerator.GenerateRoom(template, roomPosition);
        if (room == null)
        {
            Debug.LogError($"[MapBridge] Failed to generate override room from template '{template.id}'.");
            return false;
        }

        FinalizeOverrideRoom(room, template);

        // The cell's z = 1 interior. Routed through the builder so this path cannot drift from the three
        // build paths again: it used `AddSpecialRoom("background", …, roomPosition)` here too, which
        // registered the room at the SAME cell in a different dictionary, leaving the Z door with nothing
        // to toggle to. See WorldBuilder.BuildBackgroundLayer.
        WorldBuilder overrideWorldBuilder = _gameManager?.GetWorldBuilder();
        if (overrideWorldBuilder != null)
        {
            overrideWorldBuilder.BuildBackgroundLayer(room, template, roomPosition, _debugSettings);
        }
        else if (!string.IsNullOrEmpty(template.backgroundRoomId))
        {
            Debug.LogWarning(
                $"[MapBridge] No WorldBuilder is available, so the background layer of override room " +
                $"'{template.id}' was not registered — its Z door will have nowhere to go.");
        }

        landMap.AddRoom(room, roomPosition);
        landMap.SwitchRoom(roomPosition);
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log($"[MapBridge] Debug room override loaded template '{template.id}' ({template.type}).");
        _session.ReportOverrideLand(_campaign ?? CampaignManager.Current, template.sourceCollectionId);
        return true;
    }

    private void FinalizeOverrideRoom(RoomInstance room, RoomTemplate template)
    {
        if (room == null || template == null)
        {
            return;
        }

        if (template.specificMapOnly)
        {
            if (_debugSettings?.LogMapIntegrityDiagnostics == true)
            {
                Debug.Log(
                    $"[MapBridge] Finalizing override room '{template.GetContentId()}' as specific/authored. " +
                    "Skipping random border and door carving.");
            }

            RoomSetup.FinalizeSpecificRoom(room, template, _debugSettings);
            return;
        }

        if (_debugSettings?.LogMapIntegrityDiagnostics == true)
        {
            Debug.Log($"[MapBridge] Finalizing override room '{template.GetContentId()}' as random/procedural.");
        }

        // Debug override inspects a single room, so the neighbour pass never runs and there is no drawn
        // door. Open the whole candidate mask so the tool still shows the room's doorways.
        RoomSetup.ActivateAllCandidateDoors(room);
        RoomSetup.FinalizeRoom(room, template, debugSettings: _debugSettings);
    }

    private RoomTemplate ResolveOverrideTemplate()
    {
        if (_overrideRoomTemplate != null)
        {
            return _overrideRoomTemplate;
        }

        if (!string.IsNullOrWhiteSpace(_overrideTemplateId))
        {
            RoomTemplate template = FindTemplateById(_overrideTemplateId);
            if (template != null)
            {
                return template;
            }
        }

        if (!string.IsNullOrWhiteSpace(_overrideRoomType))
        {
            var templates = _gameManager.GetLoadedRoomTemplates();
            for (int i = 0; i < templates.Count; i++)
            {
                RoomTemplate template = templates[i];
                if (template != null && string.Equals(template.type, _overrideRoomType, System.StringComparison.Ordinal))
                {
                    return template;
                }
            }
        }

        return null;
    }

    private RoomTemplate FindTemplateById(string templateId, RoomTemplate context = null)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            return null;
        }

        var templates = _gameManager.GetLoadedRoomTemplates();
        for (int i = 0; i < templates.Count; i++)
        {
            RoomTemplate template = templates[i];
            if (template != null && string.Equals(template.GetContentId(), templateId, System.StringComparison.Ordinal))
            {
                return template;
            }
        }

        if (context != null && !string.IsNullOrWhiteSpace(context.sourceCollectionId))
        {
            for (int i = 0; i < templates.Count; i++)
            {
                RoomTemplate template = templates[i];
                if (template != null &&
                    string.Equals(template.id, templateId, System.StringComparison.Ordinal) &&
                    string.Equals(template.sourceCollectionId, context.sourceCollectionId, System.StringComparison.Ordinal))
                {
                    return template;
                }
            }
        }

        for (int i = 0; i < templates.Count; i++)
        {
            RoomTemplate template = templates[i];
            if (template != null && string.Equals(template.id, templateId, System.StringComparison.Ordinal))
            {
                return template;
            }
        }

        return null;
    }

    /// <summary>
    /// Spawn player at a valid walkable position in the room.
    /// </summary>
    private void SpawnPlayer(RoomInstance room)
    {
        GameObject playerObj = GameObject.FindWithTag(_playerTag);
        if (playerObj == null)
        {
            var playerController = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            if (playerController != null)
                playerObj = playerController.gameObject;
        }

        if (playerObj == null)
        {
            Debug.LogWarning("[MapBridge] No player found in scene!");
            return;
        }

        _playerTransform = playerObj.transform;

        // NEW: Use RoomSetup for spawn position (pixel-accurate, finds air-above-ground)
        Vector3 spawnPosition = RoomSetup.FindPlayerSpawnUnity(room);
        _playerTransform.position = spawnPosition;
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log($"[MapBridge] Player spawned at {spawnPosition}");

        // NEW: Connect TilePhysicsController to current room
        var tilePhysics = playerObj.GetComponent<PFE.Systems.Physics.TilePhysicsController>();
        if (tilePhysics != null)
        {
            tilePhysics.SetRoom(room);
            tilePhysics.SetPixelPosition(
                spawnPosition.x * 100f,
                spawnPosition.y * 100f);
            if (_debugSettings?.LogMapBridgeLifecycle == true)
                Debug.Log("[MapBridge] TilePhysicsController connected to room");

            // P1: hand the motor to the fixed-step simulation. Opt-in — with the flag off the motor
            // stays on the legacy FixedUpdate path, byte-identical to the pre-P1 behaviour.
            if (_debugSettings != null && _debugSettings.SimTickMotor)
            {
                // AttachSimulation owns the null guard (it warns and stays legacy), so the clock is
                // only dereferenced here once we know it arrived.
                tilePhysics.AttachSimulation(_simClock, _simLoop);
                if (_simClock != null)
                {
                    // Deliberately not gated on LogMapBridgeLifecycle: this confirms an opt-in
                    // behaviour change, and silence would be ambiguous with "the flag did nothing".
                    Debug.Log(
                        "[MapBridge] Motor is sim-driven at " + _simClock.TicksPerSecond +
                        " Hz (tick fix ON; step scale " + _simClock.StepScale.ToString("0.###") + ")");
                }
            }
        }

        // The player's own per-frame blocks — the swim impulse, mana, radiation (the geiger), spells,
        // auto-pickup — belong on the sim clock, and deliberately NOT behind SimTickMotor: that flag
        // chooses which clock drives the *motor*, while these are AS3 frame counts and need the sim
        // tick to mean anything (the same argument the action interactor below makes).
        //
        // Nothing else calls this for the player. The player is a prefab instance, so
        // PlayerRigBuilder's attach — the only other caller — never runs for it, and every one of
        // those blocks silently fell back to Unity's FixedUpdate: 50 Hz against the oracle's 30, with
        // catch-up bursts of up to 16 steps in one frame when a frame ran long. That is what made the
        // geiger click in clumps (up to 25/s instead of 15) and bill radiation 1.67x too fast.
        // Gated on the sim actually dispatching as well as on the clock existing: with
        // SimTickEnabled off, SimLoop accumulates nothing, so a block registered here would simply
        // never run — and a silent never-run reads exactly like "radiation does nothing".
        bool simTicks = _debugSettings == null || _debugSettings.SimTickEnabled;
        var player = playerObj.GetComponent<PFE.Entities.Player.PlayerController>();
        if (player != null && simTicks && _simClock != null && _simLoop != null)
        {
            player.AttachSimulation(_simClock, _simLoop);
        }

        // Who this body is — the name and the appearance the main menu captured.
        //
        // Until this existed, `NewGameSettings.playerName` / `.appearance` stopped at the scene
        // boundary: PlayerCharacterVisual.Awake reads the boot hand-off directly, so a *new game*
        // looked right by luck, and every other entry — a load, a land change — had no seed at all.
        // Seeding through the controller instead makes one owner of identity, which is what gives the
        // save loader something to override and the PipBuck a live name to print.
        //
        // First writer wins (ApplyCharacter's default), so this runs on every land load without
        // resetting a character a save restore or a roster swap already established. A null hand-off
        // — every load, and any launch straight into a scene — is a no-op rather than a default pony,
        // because FromNewGameSettings returns null precisely so "nothing pending" cannot be mistaken
        // for "the player chose the defaults".
        if (player != null && !player.HasCharacter)
        {
            PFE.UI.MainMenu.NewGameSettings pending = GameBootData.PeekPendingNewGame();
            PFE.Character.CharacterProfile seeded =
                PFE.Character.CharacterProfile.FromNewGameSettings(pending);

            if (seeded != null)
            {
                player.ApplyCharacter(seeded);

                // AS3 `Pers.hardcore` is [Authoritative] Sim state, so only the host process may
                // originate it. A client that wrote it here threw HostWriteGuard out of the MIDDLE of
                // SpawnPlayer — everything below line 749 never ran, so the body never finished
                // spawning. Netcheck run 20261211_200658 read `localProj=0 ... baseline FAILED` on the
                // client and 16 assertions went red behind it.
                //
                // <b>The value comes from `RunRules`, not from the hand-off.</b> It used to read
                // `pending.HasFlag(WeLiveOnce)`, which meant a LOAD — where `pending` is null by design
                // — came back with permadeath switched off, and the first death resurrected a run the
                // player had chosen to be final. `RunRules` is seeded by `GameManager` from the same
                // hand-off and restored from the save, so it is the one value that survives both
                // entry points. The character itself stays local on purpose: nothing mirrors identity
                // down to a client yet, so skipping the whole block would leave a client with no name.
                if (SimAuthorityContext.PeerRole == SimPeerRole.Host)
                {
                    player.SetHardcoreRun(PFE.Systems.Campaign.RunRules.WeLiveOnce);
                }

                // AS3 `Pers.as:692-695`: a new game that skips the tutorial still receives the perk the
                // tutorial would have granted. `beginLevit`'s `<s act="perk" val="levitation"/>` is the
                // only other source of the double jump in the whole game, so without this the rule
                // would silently take a movement ability away instead of a cutscene.
                //
                // `pending != null` is the "this is a new game" test — a load clears the hand-off, and
                // the perk is already in the saved perk table by then.
                if (pending != null && PFE.Systems.Campaign.RunRules.SkipTraining)
                {
                    if (player.CharacterStats != null && player.CharacterStats.AddPerk("levitation"))
                    {
                        Debug.Log("[MapBridge] Skip training: granted the levitation perk " +
                                  "(the begin land's tutorial would have).");
                    }
                }
                if (_debugSettings?.LogMapBridgeLifecycle == true)
                {
                    Debug.Log(
                        "[MapBridge] Character seeded: " + seeded.DisplayNameOrFallback() +
                        " (hair " + seeded.Appearance.hairStyle +
                        ", eyes " + seeded.Appearance.eyeStyle +
                        ", preset '" + (pending?.characterId ?? string.Empty) + "')");
                }

                // The starting sheet and bag, exactly once per body.
                //
                // A preset is a character with a progression, not just a body: without this, choosing
                // Blackjack would spawn a level-1 pony carrying nothing while the menu advertised
                // level 17 and an anti-materiel rifle. The latch is per-body because this method runs
                // on every land load — see PlayerController.TryMarkCharacterSeeded.
                ApplyPresetSeed(player, pending);
            }
        }

        // Publish the local player so `LocalPlayerLevel` can answer from the live controller.
        //
        // The level is deliberately NOT copied into a field: a level gained while standing in a land
        // never returns here, so a copy would go stale the moment it mattered. The fallback is only
        // for the no-controller case (a harness rig, or a read before the first spawn).
        if (player != null)
        {
            _localPlayer = player;
            if (player.CharacterStats != null)
            {
                _localPlayerLevelFallback = player.CharacterStats.Level;
            }
        }

        // Hand the telekinesis controller the LandMap — not the room.
        //
        // The component is created by PlayerController.Awake via AddComponent, and VContainer's
        // ExistingComponentProvider injects only the component it was handed (PlayerController), so
        // PlayerTelekinesisController's own [Inject] Construct never runs. Without this call its
        // _landMap stays null, CurrentRoom resolves to null, and TryGrab returns false at its first
        // guard — the prop physics, the mass gate and the guards all work and none of them are ever
        // reached. Nothing logs, because a null room is a legal state for a fixture.
        //
        // The LandMap rather than the room, because this method runs once per land load: a door
        // inside the same land goes through RoomTransitionManager -> landMap.SetCurrentRoom and
        // never comes back here, so a room captured now would be the room the player left.
        var telekinesis = playerObj.GetComponent<PFE.Entities.Player.PlayerTelekinesisController>();
        if (telekinesis != null)
        {
            telekinesis.SetLandMap(_gameManager.GetLandMap());
            if (_debugSettings?.LogMapBridgeLifecycle == true)
                Debug.Log("[MapBridge] Telekinesis connected to LandMap");
        }
        else
        {
            // PlayerController.Awake always creates this component, and this coroutine runs after
            // Awake, so null here means the player object is not what we think it is. Warn rather
            // than skip: a silent skip is exactly how the missing wiring above stayed invisible.
            Debug.LogWarning(
                "[MapBridge] No PlayerTelekinesisController on the player — telekinesis will not " +
                "be able to resolve a room and nothing will be grabbable.");
        }

        // Hand the player's hold-to-act timers to the simulation as well — but deliberately NOT behind
        // SimTickMotor. That flag chooses which clock drives the *motor*; a hold duration is an AS3
        // frame count, so it needs the sim tick to mean anything at all. Left on the fallback driver it
        // would count at Unity's fixed rate (50 Hz) and every hold would finish 1.67x early, which for
        // the Z doors' time='10' is 0.2 s instead of 0.33 s. Attaching here is what makes the hold
        // independent of whether the motor has been switched over yet.
        var actionInteractor = playerObj.GetComponent<PFE.Entities.Player.PlayerActionInteractor>();
        if (actionInteractor != null)
        {
            actionInteractor.AttachSimulation(_simClock, _simLoop);
        }

        SetupCameraFollow();
    }

    /// <summary>
    /// Give a freshly spawned body the starting sheet and bag of the character chosen in the menu.
    ///
    /// <para><b>Only when a preset was chosen.</b> A free-form new game and every load have no
    /// <c>characterId</c>, so this is a no-op there — a load must be restored from its save, not
    /// re-seeded from a menu choice that no longer applies.</para>
    ///
    /// <para><b>Failure is loud.</b> A refused seed leaves a level-1 character with an empty bag while
    /// the menu said otherwise, and the only way that is discoverable is a log line naming the reason.
    /// The applier already counts unresolved item ids; this adds the character name so a grep for the
    /// name finds the whole story.</para>
    /// </summary>
    private void ApplyPresetSeed(
        PFE.Entities.Player.PlayerController player,
        PFE.UI.MainMenu.NewGameSettings pending)
    {
        PFE.Character.CharacterPreset preset =
            PFE.Character.CharacterRoster.TryGet(pending?.characterId);
        if (preset == null || preset.Seed == null)
        {
            return;
        }

        if (!player.TryMarkCharacterSeeded())
        {
            return;
        }

        var inventoryComponent = player.GetComponent<PFE.Systems.Inventory.PlayerInventory>();
        var loadout = player.GetComponent<PFE.Systems.Weapons.PlayerWeaponLoadout>();

        PFE.Character.CharacterSeedApplier.Report report = PFE.Character.CharacterSeedApplier.Apply(
            preset.ToSeed(),
            player.CharacterStats,
            inventoryComponent != null ? inventoryComponent.Inventory : null,
            loadout);

        if (!report.Applied)
        {
            Debug.LogError(
                "[PFE] character " + preset.DisplayName + " could not be seeded: " + report.Error +
                ". The body spawned at its default level with an empty bag.");
            return;
        }

        Debug.Log("[PFE] character " + preset.DisplayName + " seeded: " + report);
    }

    /// <summary>
    /// Set up the camera driver for the player.
    /// </summary>
    private void SetupCameraFollow()
    {
        Camera mainCamera = Camera.main;
        if (mainCamera == null)
        {
            Debug.LogWarning("[MapBridge] No main camera found!");
            return;
        }

        // Typed, not reflected. The old lookup was
        //   System.Type.GetType("PFE.Core.CameraFollow, Assembly-CSharp")
        // but CameraFollow.cs compiles into PFE.View (PFE.View.asmdef covers Core/), so that lookup
        // ALWAYS returned null and this method silently took the "position the camera once" fallback.
        // The follow camera worked only because SampleScene.unity happens to serialize a CameraFollow
        // with an Inspector-wired target — exactly the scene-only dependency a runtime toggle cannot
        // rely on. MapBridge and CameraFollow are in the same assembly, so a direct reference is
        // legal, checked by the compiler, and cannot fail silently at runtime.
        var follow = mainCamera.GetComponent<CameraFollow>();
        if (follow == null)
        {
            follow = mainCamera.gameObject.AddComponent<CameraFollow>();
        }

        follow.SetTarget(_playerTransform);
        follow.smoothSpeed = 5f;
        follow.offset = new Vector3(0, 0, -10);

        // CameraFollow.StaticRoomCamera is process-wide, so a driver added here joins whatever mode
        // the F2 tab selected without anyone having to push the flag into this component.
        if (_debugSettings?.LogMapBridgeLifecycle == true)
            Debug.Log("[MapBridge] Camera follow setup complete" +
                      (CameraFollow.StaticRoomCamera ? " (room-static mode)" : string.Empty));
    }

    private void OnDestroy()
    {
        DetachProceduralExpansion();

        if (_proceduralRegistry != null && ReferenceEquals(_proceduralRegistry.ModConsoleContext, _modConsoleContext))
        {
            _proceduralRegistry.ModConsoleContext = null;
        }
        _modConsoleContext = null;

        // Before the visual controller is torn down, and unconditionally: the broker is a container-owned
        // singleton that can outlive this scene, so an undisposed subscription would call into a
        // destroyed MonoBehaviour on the next publish.
        _landBuildSubscription?.Dispose();
        _landBuildSubscription = null;

        if (_visualController != null)
        {
            _visualController.OnGotoLand -= HandleGotoLand;
        }

        // The fon plane is parented to the camera, not to anything this bridge owns — see
        // RoomPresentationCoordinator.Dispose for why it is destroyed by hand.
        _presentation?.Dispose();
    }

    private void AttachProceduralExpansion(
        RoomTransitionManager rtm,
        PFE.ModAPI.IProceduralLandProvider provider,
        string landId)
    {
        DetachProceduralExpansion();
        if (rtm == null || provider == null || string.IsNullOrEmpty(landId)) return;

        _activeProceduralProvider = provider;
        _activeProceduralLandId = landId;
        _hookedTransitionManager = rtm;
        _hookedTransitionManager.OnRoomTransitionComplete += HandleProceduralRoomTransitionComplete;
    }

    private void DetachProceduralExpansion()
    {
        if (_hookedTransitionManager != null)
        {
            _hookedTransitionManager.OnRoomTransitionComplete -= HandleProceduralRoomTransitionComplete;
            _hookedTransitionManager = null;
        }

        _activeProceduralProvider = null;
        _activeProceduralLandId = null;
        _activeProceduralLookLand = null;
        _activeProceduralTemplates.Clear();
    }

    /// <summary>Multiplayer client gate: when true, unilateral local procedural expansion is skipped
    /// and the client applies expansions broadcast by the host in exact host order.</summary>
    public static System.Func<bool> IsClientMultiplayer { get; set; }

    /// <summary>
    /// How many players are in this session, the local one included — <c>null</c> means "just me",
    /// which is the single-player answer and the safe default.
    ///
    /// <para><b>Why a static function and not a session lookup.</b> The only reader is the player's own
    /// death path, which is an entity and has no reference to the net layer; and the count genuinely
    /// changes during a run (a peer joins, a peer drops), so it has to be asked at the moment of the
    /// death rather than stamped at spawn. Same shape and the same reason as
    /// <see cref="IsClientMultiplayer"/>.</para>
    ///
    /// <para><b>Only the host needs it.</b> A client never originates a death — <c>OnDeath</c> is
    /// behind <c>HostWriteGuard.Check(SimAuthority.Authoritative)</c> — so a client leaving this null
    /// is correct, not an oversight.</para>
    /// </summary>
    public static System.Func<int> CoopPartyTotal { get; set; }

    /// <summary>Host callback fired when the host player resurrects so dead/downed peer bodies come
    /// back with it (party respawn / checkpoint restore).</summary>
    public static System.Action HostPartyResurrect { get; set; }

    /// <summary>
    /// How many players <b>other than the local one</b> are currently downed or dead — the second half
    /// of the "everyone is out at once" test.
    ///
    /// <para><b>Why it excludes the local player.</b> The reader is the local player's own death, which
    /// has already decided that <i>it</i> is going down; asking "is everyone down" from inside that
    /// decision must not count the caller, or the answer would depend on whether the caller's own flag
    /// had been written yet. The caller adds itself.</para>
    /// </summary>
    public static System.Func<int> CoopOtherPlayersDownedOrDead { get; set; }

    /// <summary>
    /// How many players <b>other than the one in <c>slot</c></b> are downed or dead — the remote-body
    /// half of the same "everyone is out at once" test.
    ///
    /// <para><b>Why the slot is a parameter here.</b> <c>CoopOtherPlayersDownedOrDead</c> excludes the
    /// local host player, which is exactly right for the host player's own death and exactly wrong
    /// for a simulated peer's body: the peer has to count the host and the other peers, while never
    /// counting itself (its own liveness has already been decided by the time it asks). Passing the
    /// caller's slot makes that exclusion one rule instead of two ad-hoc counts.</para>
    /// </summary>
    public static System.Func<byte, int> CoopOtherPlayersDownedOrDeadForSlot { get; set; }

    /// <summary>
    /// Client-side probe for a downed remote body under the local player that offers a revive prompt.
    /// The session registers a provider that walks its display bodies; a display body has no
    /// <c>UnitController</c> or collider, so the normal cursor overlap probe cannot find it. Same
    /// static-seam shape as <see cref="IsClientMultiplayer"/> and <see cref="CoopPartyTotal"/>.
    /// </summary>
    public static System.Func<UnityEngine.GameObject, PFE.Systems.Interaction.IInteractable>
        RemoteReviveTargetProbe { get; set; }

    /// <summary>
    /// The local player's level, published so the host can resolve the run difficulty it announces.
    ///
    /// <para><b>Why a static.</b> The host's land-transition broadcast fires from the net layer, which
    /// has no player object to ask — and the value is genuinely process-wide: this process has exactly
    /// one local player.</para>
    ///
    /// <para><b>Why it is computed and not cached.</b> It used to be a stored field written once at
    /// the end of <see cref="SpawnPlayer"/>. That method runs on a land LOAD, so a level gained while
    /// standing in a land — the only time a level is ever gained — never reached it: the host then
    /// announced the difficulty of the character it had on arrival, not the one it had when it left.
    /// Reading the live controller makes the property the character's current level by construction,
    /// which is also what keeps the announcement and the build in agreement: both ask this one
    /// expression (see <see cref="LandSessionService.ResolveRunDifficulty"/>). The fallback covers the
    /// two states with no live controller — before the first spawn, and a harness rig — where the last
    /// known value is the only honest answer.</para>
    /// </summary>
    public static int LocalPlayerLevel
    {
        get
        {
            PFE.Entities.Player.PlayerController player = _localPlayer;
            if (player != null && player.CharacterStats != null)
            {
                return player.CharacterStats.Level;
            }

            return _localPlayerLevelFallback;
        }
    }

    /// <summary>The last level observed at a spawn. Only read when there is no live controller.</summary>
    private static int _localPlayerLevelFallback = 1;

    /// <summary>The local player, held for <see cref="LocalPlayerLevel"/>. A destroyed controller
    /// compares equal to null through Unity's operator, so a stale static degrades to the fallback
    /// rather than to an exception.</summary>
    private static PFE.Entities.Player.PlayerController _localPlayer;

    /// <summary>
    /// The local player, or <c>null</c> before the first spawn.
    ///
    /// <para><b>Who needs this.</b> The host-side revive sink: a peer's press names a <i>person</i>, and
    /// the only person this machine simulates as a full player is its own. A caller that had to search
    /// the scene for it would be one more place that has to know the player is not a room object.</para>
    /// </summary>
    public static PFE.Entities.Player.PlayerController LocalPlayer => _localPlayer;

    /// <summary>Host callback fired whenever a procedural land expands: (landId, triggerPos, minBounds, maxBounds).</summary>
    public static System.Action<string, Vector2Int, Vector2Int, Vector2Int> OnHostLandExpanded { get; set; }

    /// <summary>Host callback fired when a land transition starts: (targetLand, optionalEntryCoord).</summary>
    public static System.Action<string, Vector3Int?> OnHostLandTransitionStarted { get; set; }

    /// <summary>Fired after a land transition has finished building: (landId).</summary>
    public static System.Action<string> OnLandTransitionCompleted { get; set; }

    /// <summary>Whether a land transition coroutine is currently rebuilding the world.</summary>
    public bool IsLandTransitionInFlight => _transitionInFlight;

    /// <summary>The land id the live map was last built for, or empty before the boot build completes.</summary>
    public string CurrentLandId { get; private set; } = string.Empty;

    private void HandleProceduralRoomTransitionComplete(RoomInstance toRoom, RoomInstance fromRoom)
    {
        if (IsClientMultiplayer != null && IsClientMultiplayer())
        {
            // On a multiplayer client, the host owns procedural land expansion so both machines
            // expand frontier rooms in the exact same order regardless of who entered first.
            return;
        }

        TryExpandProceduralForRoom(toRoom);
    }

    /// <summary>
    /// Host (and single-player): expand the active procedural land if <paramref name="room"/> sits on
    /// the frontier. Called both on local transitions and when a remote peer enters a frontier room.
    /// </summary>
    public bool TryExpandProceduralForRoom(RoomInstance room)
    {
        if (_activeProceduralProvider == null || string.IsNullOrEmpty(_activeProceduralLandId) || room == null)
        {
            return false;
        }

        var landMap = _gameManager != null ? _gameManager.GetLandMap() : null;
        if (landMap == null) return false;

        Vector3Int minBounds = landMap.minBounds;
        Vector3Int maxBounds = landMap.maxBounds;
        PFE.ModAPI.ProceduralLandExpansionResult expansion = _activeProceduralProvider.TryExpandLand(
            _activeProceduralLandId,
            room.landPosition,
            minBounds,
            maxBounds);

        if (expansion != null && expansion.Expanded)
        {
            ProceduralLandBuilder.ApplyExpansion(
                landMap,
                expansion,
                _roomGenerator,
                _roomGenerator != null ? _roomGenerator.FormDatabase : null,
                _activeProceduralTemplates,
                lookLand: _activeProceduralLookLand);

            OnHostLandExpanded?.Invoke(
                _activeProceduralLandId,
                new Vector2Int(room.landPosition.x, room.landPosition.y),
                new Vector2Int(minBounds.x, minBounds.y),
                new Vector2Int(maxBounds.x, maxBounds.y));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Client: apply a host-broadcast procedural expansion using the exact trigger coordinates and
    /// bounds the host evaluated, keeping both room graphs identical.
    /// </summary>
    public bool ApplyReplicatedExpansion(string landId, Vector2Int triggerLandPos, Vector2Int minBounds, Vector2Int maxBounds)
    {
        if (_activeProceduralProvider == null
            || string.IsNullOrEmpty(_activeProceduralLandId)
            || !string.Equals(_activeProceduralLandId, landId, System.StringComparison.Ordinal))
        {
            return false;
        }

        var landMap = _gameManager != null ? _gameManager.GetLandMap() : null;
        if (landMap == null) return false;

        PFE.ModAPI.ProceduralLandExpansionResult expansion = _activeProceduralProvider.TryExpandLand(
            _activeProceduralLandId,
            new Vector3Int(triggerLandPos.x, triggerLandPos.y, 0),
            new Vector3Int(minBounds.x, minBounds.y, landMap.minBounds.z),
            new Vector3Int(maxBounds.x, maxBounds.y, landMap.maxBounds.z));

        if (expansion != null && expansion.Expanded)
        {
            ProceduralLandBuilder.ApplyExpansion(
                landMap,
                expansion,
                _roomGenerator,
                _roomGenerator != null ? _roomGenerator.FormDatabase : null,
                _activeProceduralTemplates,
                lookLand: _activeProceduralLookLand);
            return true;
        }

        return false;
    }

    private void HandleGotoLand(string targetLand)
    {
        if (IsClientMultiplayer != null && IsClientMultiplayer())
        {
            Debug.Log($"[MapBridge] Ignoring local GotoLand('{targetLand}') on multiplayer client; waiting for host transition.");
            return;
        }

        Debug.Log($"[MapBridge] HandleGotoLand triggered for: '{targetLand}'");
        StartCoroutine(PerformLandTransition(targetLand));
    }

    /// <summary>
    /// The <c>LandBuildRequestMessage</c> consumer — the campaign asking for a world.
    ///
    /// <para>Both entry points converge on <see cref="PerformLandTransition"/>: this one and the
    /// <c>gotoland</c> script action. That is deliberate, so a travel through the camp's wall map and a
    /// travel through a door script cannot drift apart.</para>
    ///
    /// <para><b>What <c>ForceRegenerate</c> does today: nothing.</b> <c>PerformLandTransition</c> rebuilds
    /// the layout on every call — the procedural branch re-plans from scratch and the authored branch
    /// re-reads the templates — so <c>crea = true</c> and <c>crea = false</c> already agree. The flag is
    /// carried and logged rather than silently dropped, so the day a layout cache is added it is already
    /// on the wire. <b>The message's flag is not threaded through yet:</b> both entry points pass
    /// <c>forceRegenerate: false</c> to <c>WorldBuilder.BuildLand</c>, which is honest while a rebuild is
    /// unconditional and would be a lie the moment one is not.</para>
    /// </summary>
    private void HandleLandBuildRequest(PFE.Core.Messages.LandBuildRequestMessage msg)
    {
        if (string.IsNullOrWhiteSpace(msg.LandId))
        {
            Debug.LogWarning("[MapBridge] Ignoring a land build request with an empty land id.");
            return;
        }

        Vector3Int? entry = EntryCoordinates.Parse(msg.EntryCoordinates);

        if (entry == null && !string.IsNullOrWhiteSpace(msg.EntryCoordinates))
        {
            // Reported, not swallowed: a coordinate the parser did not understand falls back to the
            // land's own entry cell, and silently landing somewhere other than the script asked for is
            // indistinguishable from the script having no coordinate at all.
            Debug.LogWarning(
                $"[MapBridge] Entry coordinates '{msg.EntryCoordinates}' are not a numeric \"x:y\"; " +
                "using the land's own entry cell instead.");
        }

        Debug.Log($"[MapBridge] Land build request: land='{msg.LandId}', " +
                  $"entry='{msg.EntryCoordinates ?? "-"}'{(entry.HasValue ? $" -> {entry.Value}" : string.Empty)}, " +
                  $"forceRegenerate={msg.ForceRegenerate}.");

        StartCoroutine(PerformLandTransition(msg.LandId, entry));
    }

    /// <summary>
    /// Whether a land transition coroutine is currently running. See
    /// <see cref="PerformLandTransition"/> for why one transition at a time is a correctness
    /// requirement and not just tidiness.
    /// </summary>
    private bool _transitionInFlight;

    /// <summary>
    /// The launch parameters the host froze for the land currently being entered, or null when the
    /// land is authored or no provider handles it.
    ///
    /// <para><b>Why this is a field and not a parameter.</b> <see cref="OnHostLandTransitionStarted"/>
    /// is a static hook whose signature is shared with the replication layer; threading a mod type
    /// through it would put <c>PFE.ModAPI</c> into a callback that authored lands also use. The hook
    /// is raised synchronously from <see cref="PerformLandTransition"/>, immediately after the freeze,
    /// so a reader can always ask for "what the build will use" without a second lookup.</para>
    /// </summary>
    private PFE.ModAPI.ProceduralLandLaunchRequest _frozenProceduralLaunch;

    /// <summary>
    /// Resolve every choice the build would otherwise make for itself — seed, biome, build settings —
    /// and store the result on the provider so the build and the announcement cannot disagree.
    ///
    /// <para><b>Why before the announcement.</b> The announcement is the only chance the host has to
    /// tell a client what it is about to build, and it fires before the build. Rolling the seed during
    /// <c>BuildInitialLand</c> therefore announced nothing: the client fell back to its own clock-seeded
    /// RNG and built a different dungeon in the same land. Freezing writes the resolved values back
    /// into the request the build reads, so "the number sent is the number built" — the same rule
    /// <see cref="PFE.Sim.Replication.SimLandTransition.RunDifficulty"/> already follows.</para>
    /// </summary>
    private PFE.ModAPI.ProceduralLandLaunchRequest FreezeProceduralLaunchRequest(string targetLand)
    {
        if (_proceduralRegistry == null || string.IsNullOrEmpty(targetLand)) return null;

        PFE.ModAPI.IProceduralLandProvider provider = _proceduralRegistry.GetProviderForLand(targetLand);
        if (provider == null) return null;

        PFE.ModAPI.ProceduralLandLaunchRequest request =
            provider.FreezeLaunchRequest(provider.GetPendingLaunchRequest(targetLand));
        if (request == null) return null;

        provider.SetPendingLaunchRequest(request);
        return request;
    }

    /// <summary>
    /// The frozen launch request for <paramref name="landId"/>, for the host's replication layer to
    /// put on the wire. Null for an authored land, which is the common case.
    /// </summary>
    public PFE.ModAPI.ProceduralLandLaunchRequest GetFrozenProceduralLaunchRequest(string landId)
    {
        if (_frozenProceduralLaunch == null || string.IsNullOrEmpty(landId)) return null;
        return string.Equals(_frozenProceduralLaunch.LandId, landId, StringComparison.OrdinalIgnoreCase)
            ? _frozenProceduralLaunch
            : null;
    }

    /// <summary>
    /// Client: stage the host's frozen launch request on the local provider so the transition that
    /// follows builds the host's land rather than a fresh one of its own.
    ///
    /// <para>Called before the transition coroutine starts. The provider keeps the request keyed by
    /// land id, so a later re-entry into the same land replays the same world instead of re-rolling
    /// it — which is also what the host does, and therefore what keeps the two in step.</para>
    /// </summary>
    public void ApplyRemoteProceduralLaunchRequest(PFE.ModAPI.ProceduralLandLaunchRequest request)
    {
        if (request == null || string.IsNullOrEmpty(request.LandId) || _proceduralRegistry == null) return;

        PFE.ModAPI.IProceduralLandProvider provider = _proceduralRegistry.GetProviderForLand(request.LandId);
        provider?.SetPendingLaunchRequest(request);
    }

    /// <summary>
    /// Entry point for every land change. Refuses to start a second transition while one is running.
    /// </summary>
    /// <remarks>
    /// <para><b>Why a guard rather than trusting the wiring.</b> Two concurrent transitions do not
    /// interleave safely: each calls <c>landMap.Clear()</c> and then builds, so the later one wipes the
    /// map the earlier one just populated, and each re-initializes the room visuals — whose first act on
    /// an initialized controller is <c>ClearVisuals()</c>. The survivor's
    /// <c>RoomStreamingManager.ActivateRoom</c> then early-returns because the room is already the
    /// active one, so the room ends up activated by one coroutine and drawn by the other.</para>
    ///
    /// <para><b>Observed symptom.</b> Entering <c>nio</c> through the plant exit corridor produced two
    /// transitions and a room with no props, no enemies and no boss; the same land entered from the F2
    /// Lands tab produced one transition and a fully populated room. The wiring that caused the pair is
    /// fixed at its source in <see cref="Start"/>; this guard is the second line of defence, because a
    /// script can also fire two <c>gotoland</c> actions in consecutive ticks.</para>
    ///
    /// <para><b>Ignore, not queue.</b> A queued transition would still build the world twice. The
    /// ignored request names the land the player is already being taken to; the honest response is to
    /// refuse it and say so.</para>
    /// </remarks>
    public IEnumerator PerformLandTransition(
        string targetLand,
        Vector3Int? targetPosition = null,
        int? hostRunDifficulty = null)
    {
        if (_transitionInFlight)
        {
            Debug.LogWarning(
                $"[MapBridge] Ignoring a second land transition to '{targetLand}': one is already in " +
                "flight. Two overlapping transitions each clear the land map and re-initialise the room " +
                "visuals, which leaves the room activated but unpopulated.");
            yield break;
        }

        _transitionInFlight = true;

        if (IsClientMultiplayer == null || !IsClientMultiplayer())
        {
            // Freeze BEFORE announcing: the announcement is what a client builds from, so it must
            // carry the values the host's own build is about to read.
            _frozenProceduralLaunch = FreezeProceduralLaunchRequest(targetLand);
            OnHostLandTransitionStarted?.Invoke(targetLand, targetPosition);
        }
        else
        {
            // A client never freezes: its request came from the host.
            _frozenProceduralLaunch = null;
        }

        // A nested coroutine that ends with `yield break` simply completes, so the flag is cleared on
        // every exit path without wrapping the body in try/finally (which cannot span a `yield` in an
        // iterator with a `catch`, and would need the whole body re-indented here).
        yield return RunLandTransition(targetLand, targetPosition, hostRunDifficulty);

        // If RunLandTransition exited early on a build error before EndLandTransitionCoroutine ran,
        // guarantee the overlay is dismissed and InterfacePauseGate is released.
        PFE.UI.Loading.LoadingScreenController.CancelLandTransitionImmediate();

        _transitionInFlight = false;
    }

    private IEnumerator RunLandTransition(
        string targetLand,
        Vector3Int? targetPosition,
        int? hostRunDifficulty = null)
    {
        Debug.Log($"[MapBridge] Starting land transition to '{targetLand}'...");

        // Disable player controller during transition
        GameObject playerObj = GameObject.FindWithTag(_playerTag);
        if (playerObj == null)
        {
            var pc = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            if (pc != null) playerObj = pc.gameObject;
        }

        var playerController = playerObj != null ? playerObj.GetComponent<PFE.Entities.Player.PlayerController>() : null;
        if (playerController != null)
        {
            playerController.enabled = false;
        }

        // Reset room streaming & ongoing room transitions
        var rtm = RoomTransitionManager.Instance;
        if (rtm != null)
        {
            rtm.StopAllCoroutines();
        }

        var rsm = FindFirstObjectByType<RoomStreamingManager>();
        if (rsm != null)
        {
            rsm.ResetStreaming();
        }

        // Yield a frame so physics callbacks finish cleanly
        yield return null;

        // Port of World.exitLand → setLoadScreen(-1): fade to black and show a random skill/perk icon
        // + localized "Loading..." before tearing down the old land and building the destination.
        yield return PFE.UI.Loading.LoadingScreenController.BeginLandTransitionCoroutine();

        // Clear visuals (including any host background-simulated rooms from the previous land)
        if (_visualController != null)
        {
            _visualController.ClearAllBackgroundRoomSimulations();
        }
        _presentation.ClearRoom();

        // A land transition tears down the entire previous land, so any script still in flight
        // (opening cutscene `beginBeg`, camp `rblStory`, NPC dialogue, or land item script) will never
        // reach its matching `control on` / `gui on` / `black 0`. Abort every remaining runner and
        // reset cutscene presentation BEFORE building or initializing the destination land so the
        // player is never stranded locked/invulnerable, while still allowing the new land's own entry
        // script to run cleanly afterwards.
        (_scriptSystem ?? PFE.Systems.Map.Scripting.ScriptSystem.Current)?.AbortAllRunners(resetOverlay: true);
        FindFirstObjectByType<PFE.UI.HUD.ImpMessView>()?.Dismiss();

        // The ending screen is a full-screen overlay too, and the authored `endgame` block finishes with
        // `gotoland rbl` — so without this the epilogue's own land load would leave the player standing
        // in `rbl` behind a black rectangle. AS3 does the same thing: `unshowScene()` clears
        // `catPause` and hides `vscene` on a land change (World.as:1600).
        FindFirstObjectByType<PFE.UI.Endgame.GameOverOverlay>()?.Dismiss();

        DetachProceduralExpansion();

        // Get LandMap and clear
        var landMap = _gameManager.GetLandMap();
        if (landMap != null)
        {
            landMap.Clear();
        }

        CampaignManager campaign = _campaign ?? CampaignManager.Current;
        var worldBuilder = _gameManager.GetWorldBuilder();
        ProbDoorContext probContext = null;
        worldBuilder.ProbContext = null;

        string collectionName;
        PFE.Data.Definitions.Campaign.LandDefinition resolvedLandDef;
        bool isRandomLand;
        bool firstVisit;
        bool built;

        PFE.ModAPI.IProceduralLandProvider modProvider = _proceduralRegistry != null
            ? _proceduralRegistry.GetProviderForLand(targetLand)
            : null;

        if (modProvider != null)
        {
            collectionName = $"mod:{targetLand}";
            resolvedLandDef = campaign?.Catalog?.GetLand(targetLand);
            isRandomLand = true;
            bool landVisited = campaign != null && campaign.LandStates.Get(targetLand).visited;
            firstVisit = PFE.Sim.Campaign.CheckpointRules.IsFirstVisit(isRandomLand, landVisited);

            campaign?.ClearCheckpointForRebuild();

            PFE.ModAPI.ProceduralLandDescriptor descriptor = modProvider.GetDescriptor(targetLand);
            PFE.ModAPI.ProceduralLandLaunchRequest launchRequest = modProvider.GetPendingLaunchRequest(targetLand);
            if (launchRequest == null)
            {
                string defaultBiome = !string.IsNullOrEmpty(descriptor?.DefaultBiome)
                    ? descriptor.DefaultBiome
                    : (descriptor?.Biomes != null && descriptor.Biomes.Length > 0 ? descriptor.Biomes[0] : string.Empty);

                launchRequest = new PFE.ModAPI.ProceduralLandLaunchRequest
                {
                    LandId = targetLand,
                    Biome = defaultBiome,
                    Seed = null
                };
            }

            // A mod land registers a synthetic LandDefinition stub (`isModProcedural == true`) with
            // default difficulty 0, biome 0, stage 1 and empty look fields so the Travel UI can list it.
            // Resolve the authored `random_<biome>` land whenever the catalogue returned null OR that
            // synthetic stub, so the mod land inherits the biome's true difficulty floor, stage, biomeId,
            // configId, fon backdrop and default backwall.
            if ((resolvedLandDef == null || resolvedLandDef.isModProcedural) && !string.IsNullOrEmpty(launchRequest.Biome))
            {
                PFE.Data.Definitions.Campaign.LandDefinition biomeLand = campaign?.Catalog?.GetBiomeLand(launchRequest.Biome);
                if (biomeLand != null)
                {
                    resolvedLandDef = biomeLand;
                    Debug.Log($"[MapBridge] Mod land '{targetLand}' takes its look & difficulty from " +
                              $"'{resolvedLandDef.landId}' (biome '{launchRequest.Biome}'): " +
                              $"baseDif {resolvedLandDef.baseDifficulty}, stage {resolvedLandDef.stage}, " +
                              $"fon '{resolvedLandDef.backdropId}', backwall '{resolvedLandDef.backwallTexture}'.");
                }
                else
                {
                    Debug.LogWarning(
                        $"[MapBridge] No 'random_{launchRequest.Biome}' land to take a look from, so " +
                        $"'{targetLand}' keeps the fon fallback and whatever backwall the mod sets.");
                }
            }

            _activeProceduralLookLand = resolvedLandDef;

            int playerLevel = playerController != null && playerController.CharacterStats != null
                ? playerController.CharacterStats.Level
                : 1;

            // Configure the land context BEFORE both BuildInitialLand and ApplyBuildResult so the mod
            // receives the floored LandDifficulty and RoomGenerator receives biome, config, and
            // landDifLevel before any room is constructed.
            LocationBuildContext modContext = LocationBuildContext.None;
            if (worldBuilder != null && _roomGenerator != null)
            {
                LandRuntimeState modLandState = campaign?.LandStates.Get(targetLand);
                bool firstRoomSeen = (campaign != null && campaign.GetTrigger("firstroom").IsGreaterThanZero()) || playerLevel > 1;
                // On a client this is the host's number, not ours — the same rule the authored branch
                // applies through BuildEntryPlan. Without it a mod land was the one place a client's own
                // level decided enemy levels and loot caps, so a level-1 client built every room of the
                // host's level-15 dungeon as a level-1 room.
                int runDifficulty = hostRunDifficulty ?? DifficultyRules.RunDifficulty(
                    firstRoomSeen: firstRoomSeen,
                    playerLevel: playerLevel);

                modContext = worldBuilder.BeginExternalLand(
                    resolvedLandDef, targetLand, modLandState?.landStage ?? 0, runDifficulty);

                Debug.Log($"[MapBridge] Mod land '{targetLand}' built with biome {modContext.Biome}, " +
                          $"config {modContext.LandConfig}, landDifLevel {modContext.LandDifLevel:0.#} " +
                          $"(run difficulty {runDifficulty}, playerLevel {playerLevel}, from " +
                          $"{(resolvedLandDef != null ? resolvedLandDef.landId : "no authored row")}).");
            }
            else
            {
                // Say it out loud rather than falling back to the previous land's context in silence:
                // that silence is what made "every enemy is level 0" look like a spawner bug.
                Debug.LogWarning(
                    $"[MapBridge] Mod land '{targetLand}' is being built without a land context " +
                    $"(worldBuilder {worldBuilder != null}, roomGenerator {_roomGenerator != null}). " +
                    "Its rooms will take whatever difficulty the previous land left on the shared " +
                    "RoomGenerator, or level 0 if none has been built.");
            }

            launchRequest.PlayerLevel = playerLevel;
            launchRequest.LandDifficulty = modContext.LandDifLevel;

            PFE.ModAPI.ProceduralLandBuildResult buildResult;
            using (PFE.Core.Profiling.PfeProfiler.Region("land.mod.buildInitial", "transition: modProvider.BuildInitialLand (procedural room synthesis + blueprint)"))
            {
                buildResult = modProvider.BuildInitialLand(launchRequest);
            }

            using (PFE.Core.Profiling.PfeProfiler.Region("land.mod.applyResult", "transition: ProceduralLandBuilder.ApplyBuildResult (TileDecoder + RoomPopulator)"))
            {
                built = ProceduralLandBuilder.ApplyBuildResult(
                    landMap,
                    buildResult,
                    _roomGenerator,
                    _roomGenerator != null ? _roomGenerator.FormDatabase : null,
                    _activeProceduralTemplates,
                    lookLand: resolvedLandDef);
            }

            if (built)
            {
                AttachProceduralExpansion(rtm, modProvider, targetLand);
            }
        }
        else
        {
            // Resolve collection name
            collectionName = _session.ResolveCollectionName(targetLand);
            var templates = _gameManager.GetTemplatesForCollection(collectionName);
            if (templates == null || templates.Count == 0)
            {
                Debug.LogError($"[MapBridge] No templates found for collection '{collectionName}' (targetLand: '{targetLand}')!");
                if (playerController != null) playerController.enabled = true;
                yield break;
            }

            // The whole entry decision — AS3's `rnd`/`visited` reads, the run difficulty, the checkpoint
            // resume, the entry cell — in the oracle's order, with no scene knowledge. See
            // LandSessionService.BuildEntryPlan for the rules and their AS3 citations.
            LandEntryPlan plan = _session.BuildEntryPlan(
                targetLand,
                templates,
                campaign,
                playerLevel: playerController != null && playerController.CharacterStats != null
                    ? playerController.CharacterStats.Level
                    : 1,
                targetPosition: targetPosition,
                // On a client this is the host's number, not ours. Null (host, single player, or a
                // local script transition) means "derive it from the local level", which is the same
                // rule the host applies before broadcasting.
                runDifficultyOverride: hostRunDifficulty);

            resolvedLandDef = plan.Land;
            isRandomLand = plan.LandIsRandom;
            firstVisit = plan.FirstVisit;

            if (plan.Land != null && plan.Land.isProcedural)
            {
                LandRuntimeState state = campaign.LandStates.Get(targetLand);
                bool mbaseVisited = campaign.GetTrigger("mbase_visited").IsGreaterThanZero();

                Debug.Log($"[MapBridge] Procedural land '{targetLand}' (conf {plan.Land.configId}, " +
                          $"stage {state.landStage}, visited {state.visited}).");

                probContext = ProbDoorContext.ForLand(
                    _gameManager.GetTemplatesForCollection(_session.ResolveCollectionName("prob")),
                    plan.Land.probRooms,
                    campaign);

                worldBuilder.ProbContext = probContext;
                campaign?.ClearCheckpointForRebuild();

                built = worldBuilder.BuildLand(plan.Land, templates, state.landStage, state.visited,
                    forceRegenerate: false, mbaseVisited: mbaseVisited, runDifficulty: plan.RunDifficulty);
            }
            else
            {
                if (plan.Land == null)
                {
                    Debug.LogWarning(
                        $"[MapBridge] No LandDefinition for '{targetLand}'; building it as an authored land. " +
                        $"[campaign={(campaign != null ? "ok" : "NULL")}, " +
                        $"catalog={(plan.Catalog != null ? "ok" : "NULL")}, " +
                        $"catalog.AllLands={(plan.Catalog != null ? plan.Catalog.AllLands.Count : -1)}]");

                    if (_session.TemplatesCollapseToASingleCell(templates))
                    {
                        Debug.LogError(
                            $"[MapBridge] Refusing to build '{targetLand}' as an authored land: all " +
                            $"{templates.Count} of its templates sit on one land coordinate, which would " +
                            "produce a single room with no exit. The land is procedural but was not resolved " +
                            "from the catalogue (see the warning above). Staying in the current land.");
                        if (playerController != null) playerController.enabled = true;
                        yield break;
                    }
                }

                built = worldBuilder.BuildSpecificWorld(templates, plan.StartPos,
                    worldBuilder.EnterLand(plan.Land, plan.RunDifficulty));
            }
        }

        // The transition manager reads the context only when a door is used, so it is handed the same
        // object after the build — the builder registered the prob rooms into it during the build, so the
        // door and the room it opens into can never disagree. (The builder's own copy was set before
        // BuildLand, not here.)
        RoomTransitionManager.Instance?.SetParticleEmitter(_particleEmitter);
        RoomTransitionManager.Instance?.SetProbContext(probContext);

        if (!built)
        {
            Debug.LogError($"[MapBridge] Failed to build world for collection '{collectionName}'!");
            if (playerController != null) playerController.enabled = true;
            yield break;
        }

        // The land's `fon` backdrop — AS3 `World.ativateLand` (`World.as:1058-1070`), which is the
        // only caller of `Grafon.drawFon` and the exact counterpart of this point in the transition.
        _presentation.RefreshLandFon(resolvedLandDef);

        yield return null;

        var currentRoom = landMap.currentRoom;
        if (currentRoom != null)
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("land.transition.initVisuals", "transition: InitializeRoom (terrain + backdrop + objects + units)"))
            {
                _presentation.InitializeRoom(currentRoom);
            }
            using (PFE.Core.Profiling.PfeProfiler.Region("land.transition.spawnPlayer", "transition: SpawnPlayer"))
            {
                SpawnPlayer(currentRoom);
            }

            // AS3 `Location.createCheck(true)` ends with `this.cp.activate(true)`
            // (Location.as:2105-2108) — the entry checkpoint is activated by the BUILD, not by the
            // player. AFTER SpawnPlayer so the save records the arrival rather than the departure.
            if (isRandomLand)
            {
                _session.ActivateEntryCheckpoint(campaign, targetLand, currentRoom);
            }

            if (rtm != null)
            {
                rtm.SetLandMap(landMap);
                rtm.SetVisualController(_visualController);
            }

            if (rsm != null)
            {
                // Drop the streaming manager's record of whatever was active BEFORE activating the new
                // room so activation is unconditional and idempotent.
                rsm.ResetStreaming();
                using (PFE.Core.Profiling.PfeProfiler.Region("land.transition.activateRoom", "transition: RoomStreamingManager.ActivateRoom (includes PhysicsWorldService.BuildRoomGeometry)"))
                {
                    rsm.ActivateRoom(currentRoom);
                }
            }
        }

        if (playerController != null)
        {
            playerController.enabled = true;
        }

        // The two campaign writes that end every land entry — `visited` and the `firstroom` trigger —
        // deliberately AFTER the build: both were READ to compute this entry's plan.
        _session.CompleteLandEntry(campaign, targetLand, firstVisit);

        CurrentLandId = targetLand;
        OnLandTransitionCompleted?.Invoke(targetLand);

        // Port of World.exitStep (t_exit == 16): offLoadScreen() + black fade-in (cam.dblack = -10).
        yield return PFE.UI.Loading.LoadingScreenController.EndLandTransitionCoroutine();

        Debug.Log($"[MapBridge] Successfully transitioned to land '{targetLand}' ({collectionName}), current room: {currentRoom?.id}");
    }

    /// <summary>
    /// AS3 <c>Land.gotoCheckPoint()</c> (<c>Land.as:1440-1479</c>), called at <c>t_die == 150</c>
    /// for a non-hardcore, non-alicorn <c>sost == 2</c> death.
    ///
    /// <para>Returns <c>true</c> when the player was moved to a checkpoint (or to the current land's
    /// entry cell when <c>CurrentCheckpoint</c> belongs to another land), and <c>false</c> when
    /// <c>CurrentCheckpoint</c> is null (in which case the player remains in place and still
    /// resurrects at <c>t_die == 100</c>).</para>
    /// </summary>
    public bool TryRespawnPlayerAtCheckpoint()
    {
        CampaignManager campaign = _campaign ?? CampaignManager.Current;
        LandMap landMap = _gameManager != null ? _gameManager.GetLandMap() : null;
        if (campaign == null || landMap == null) return false;

        CampaignManager.CheckpointRecord? record = campaign.CurrentCheckpoint;
        if (record == null) return false;

        string currentLandId = campaign.CurrentLandId?.CurrentValue ?? string.Empty;
        bool sameLand = string.Equals(record.Value.landId, currentLandId, System.StringComparison.OrdinalIgnoreCase);

        RoomInstance targetRoom;
        Vector3 spawn;

        if (sameLand)
        {
            Vector3Int cpRoomPos = new Vector3Int(record.Value.roomX, record.Value.roomY, record.Value.roomZ);
            targetRoom = landMap.GetRoom(cpRoomPos);
            if (targetRoom == null) return false;

            ObjectInstance cpObj = FindCheckpointObject(targetRoom, record.Value.code);
            if (cpObj != null)
            {
                Vector2 pixelPos = cpObj.position + WorldCoordinates.RoomOriginPixel(targetRoom);
                spawn = WorldCoordinates.PixelToUnity(pixelPos);
            }
            else
            {
                spawn = RoomSetup.FindPlayerSpawnUnity(targetRoom);
            }
        }
        else
        {
            // AS3 Land.as:1454-1465: active checkpoint is in a different land → respawn at the
            // current land's entry room (`begLocX`, `begLocY`, 0).
            var landDef = campaign.CurrentLand?.CurrentValue;
            Vector3Int entryPos = landDef != null
                ? new Vector3Int(landDef.entryCoordinates.x, landDef.entryCoordinates.y, 0)
                : Vector3Int.zero;

            targetRoom = landMap.GetRoom(entryPos) ?? landMap.GetRoom(Vector3Int.zero) ?? landMap.currentRoom;
            if (targetRoom == null) return false;

            spawn = RoomSetup.FindPlayerSpawnUnity(targetRoom);
        }

        Vector3Int targetPos = targetRoom.landPosition;
        landMap.SwitchRoom(targetPos, (Vector2)spawn);

        var transitionManager = RoomTransitionManager.Instance ?? FindFirstObjectByType<RoomTransitionManager>();
        transitionManager?.ApplyRestoredRoom(targetRoom);

        GameObject playerObj = GameObject.FindWithTag(_playerTag);
        if (playerObj == null)
        {
            var playerController = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            if (playerController != null) playerObj = playerController.gameObject;
        }

        if (playerObj != null)
        {
            var motor = playerObj.GetComponent<PFE.Systems.Physics.IMovementMotor>();
            if (motor != null) motor.RepositionForRoom(targetRoom, spawn);
            else playerObj.transform.position = spawn;
        }

        return true;
    }

    private static ObjectInstance FindCheckpointObject(RoomInstance room, string code)
    {
        if (room?.objects == null) return null;

        ObjectInstance firstCheckpoint = null;
        for (int i = 0; i < room.objects.Count; i++)
        {
            ObjectInstance obj = room.objects[i];
            if (obj == null) continue;
            if (!string.Equals(obj.objectType, "checkpoint", System.StringComparison.OrdinalIgnoreCase)) continue;

            if (firstCheckpoint == null) firstCheckpoint = obj;

            if (!string.IsNullOrEmpty(code) &&
                string.Equals(obj.code, code, System.StringComparison.Ordinal))
            {
                return obj;
            }
        }

        return firstCheckpoint;
    }

    /// <summary>
    /// Host-owned <see cref="PFE.ModAPI.IModConsoleContext"/> handed to mod console command
    /// handlers. Reads live bridge state lazily, so it stays correct across land rebuilds;
    /// registered on the <see cref="PFE.Data.ProceduralLandRegistry"/> for the console to route with.
    /// </summary>
    private sealed class ModConsoleContext : PFE.ModAPI.IModConsoleContext
    {
        private readonly MapBridge _bridge;

        public ModConsoleContext(MapBridge bridge)
        {
            _bridge = bridge;
        }

        public string CurrentLandId
        {
            get
            {
                CampaignManager campaign = _bridge._campaign ?? CampaignManager.Current;
                return campaign?.CurrentLandId?.CurrentValue ?? string.Empty;
            }
        }

        public Vector3Int CurrentRoomPosition => Map()?.GetCurrentPosition() ?? Vector3Int.zero;
        public Vector3Int BoundsMin => Map()?.minBounds ?? Vector3Int.zero;
        public Vector3Int BoundsMax => Map()?.maxBounds ?? Vector3Int.zero;
        public int RoomCount => Map()?.GetRoomCount() ?? 0;

        public void RequestTravelToLand(string landId, bool forceRegenerate = true)
        {
            CampaignManager campaign = _bridge._campaign ?? CampaignManager.Current;
            campaign?.TransitionToLand(landId, null, forceRegenerate);
        }

        public bool RequestTeleportToRoom(Vector3Int roomPosition)
        {
            LandMap landMap = Map();
            RoomInstance room = landMap?.GetRoom(roomPosition);
            if (room == null) return false;

            Vector3 spawn = RoomSetup.FindPlayerSpawnUnity(room);
            landMap.SwitchRoom(roomPosition, (Vector2)spawn);

            // Same activation path as the console's `room` command: streaming/re-render via the
            // transition manager, then the motor, so the next tick does not undo the move.
            var transitionManager = UnityEngine.Object.FindFirstObjectByType<RoomTransitionManager>();
            transitionManager?.ApplyRestoredRoom(room);

            GameObject playerObj = GameObject.FindWithTag(_bridge._playerTag);
            if (playerObj == null)
            {
                var playerController = UnityEngine.Object.FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
                if (playerController != null) playerObj = playerController.gameObject;
            }

            if (playerObj != null)
            {
                var motor = playerObj.GetComponent<PFE.Systems.Physics.IMovementMotor>();
                if (motor != null) motor.RepositionForRoom(room, spawn);
                else playerObj.transform.position = spawn;
            }

            return true;
        }

        public string DescribeCurrentRoom()
        {
            RoomInstance room = Map()?.currentRoom;
            if (room == null) return "No active room.";

            int activeDoors = 0;
            if (room.doors != null)
            {
                for (int i = 0; i < room.doors.Count; i++)
                {
                    if (room.doors[i] != null && room.doors[i].isActive) activeDoors++;
                }
            }

            return $"Room: {room.id} (template {room.templateId})\n" +
                   $"Position: {room.landPosition}\n" +
                   $"Size: {room.width}x{room.height}\n" +
                   $"Active doors: {activeDoors}\n" +
                   $"Units: {room.units?.Count ?? 0}\n" +
                   $"Objects: {room.objects?.Count ?? 0}\n" +
                   $"Backgrounds: {room.backgroundDecorations?.Count ?? 0}";
        }

        private LandMap Map()
        {
            return _bridge._gameManager != null ? _bridge._gameManager.GetLandMap() : null;
        }
    }
}
