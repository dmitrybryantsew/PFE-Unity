using System;
using System.Collections.Generic;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Managing.Object;
using FishNet.Transporting;
using PFE.Character;
using PFE.Character.Animation;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Scripting;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Streaming;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Replication;
using PFE.UI.HUD;
using UnityEngine;
using VContainer;
// Unity 6000 declares its own UnityEngine.EntityId; the Sim one is the identity on the wire.
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Net
{
    /// <summary>
    /// Runtime session bootstrap: the first executable FishNet wiring in the project.
    ///
    /// <para><b>Why runtime-created.</b> Scene, prefab and asset edits are owner-only. This class is
    /// created by <c>[RuntimeInitializeOnLoadMethod]</c> on a bare GameObject, following the existing
    /// <c>PfeScenarioTest</c> command-line convention. No scene has a NetworkManager, no prefab has a
    /// NetworkObject, and no asmdef was changed: the file sits in a folder with no asmdef, so Unity
    /// compiles it into <c>Assembly-CSharp</c>, which already references FishNet.Runtime, PFE.Sim,
    /// PFE.View, PFE.Data and VContainer.</para>
    ///
    /// <para><b>Why an empty SpawnablePrefabs.</b> FishNet's <c>ValidateSpawnablePrefabs</c> refuses to
    /// initialise in play mode when the field is null (its automatic asset lookup is editor-only and
    /// explicitly gated on <c>!ApplicationState.IsPlaying()</c>). Assigning a runtime
    /// <c>SinglePrefabObjects</c> — not <c>DefaultPrefabObjects</c> — satisfies the check without
    /// writing an asset, and avoids FishNet's editor branch that regenerates the prefab collection.
    /// This adapter never spawns a NetworkObject: every message is a broadcast of opaque bytes.</para>
    ///
    /// <para><b>Why <c>TickOrder == ViewAligned</c> exactly.</b> The projector also reports
    /// <c>ViewAligned</c> and is registered first, so this session runs last and sees the snapshot the
    /// projector just built. A value above 100 would be skipped whenever the world is paused by the
    /// SimLoop pause gate, silently freezing the network during a UI pause.</para>
    /// </summary>
    public sealed class PfeReplicationSession : MonoBehaviour, ISimTickable, ISimRoomTransitionSink, ISimLootSink
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            PfeNetConfig cli;
            string cliReason;
            bool hasCli = PfeNetLaunchResolver.TryResolveCommandLine(
                Environment.GetCommandLineArgs(), out cli, out cliReason);

            // Bootstrap runs ONCE, on the MainMenuScene, which has no GameLifetimeScope. The session
            // is DontDestroyOnLoad, so it survives the scene change and EnsureInitialized() finds
            // the container once SampleScene is up. A menu-driven launch therefore needs a live
            // watcher from process start: RuntimeInitializeOnLoadMethod will NOT fire again when the
            // menu loads the game scene, and a bridge value written after this method returned would
            // otherwise never be read by anything.
            var go = new GameObject("[PfeReplicationSession]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            PfeReplicationSession session = go.AddComponent<PfeReplicationSession>();

            if (hasCli)
            {
                // An explicit switch is an operator override. Discard any menu request so it cannot
                // open a second session later in this process.
                PfeNetLaunchData.ClearPending();
                session._launchSource = "command line";
                session.Configure(cli);
                return;
            }

            if (cliReason != PfeNetLaunchResolver.NoSwitchReason)
            {
                Debug.LogError("[PfeNet] " + cliReason + "; command-line network session disabled.");
            }

            session._awaitMenu = true;
        }

        private PfeNetConfig _config;
        private NetworkManager _manager;
        private PfeReplicationRouter _router;
        private PfeFishNetWire _wire;
        private PfeRemoteCommandSink _sink;
        private PfeReplicationWorldApplier _applier;
        private PfeBaselineViewAssembler _baselineView;
        private PfeInteractSink _interactSink;
        private PfeRemoteProjectileDisplay _projectiles;
        private PfeUnitMirror _unitMirror;
        private SimReplicationHost _host;
        private SimReplicationClient _client;

        /// <summary>
        /// The nonce this client process presents on join. Minted once at configure time and bumped
        /// on every reconnect: the host keys its duplicate-join guard on the nonce, so a rejoin that
        /// reused the old one would be refused as a duplicate connection for the rest of the session.
        /// </summary>
        private ulong _clientNonce;
        private SimLoop _loop;
        private MapBridge _mapBridge;
        private RoomVisualController _visualController;
        private PFE.Core.Rng.IWorldSeed _worldSeed;

        private readonly List<PfeRemoteBody> _bodies = new List<PfeRemoteBody>(4);
        private readonly Dictionary<byte, PfeRemoteBody> _bodyBySlot = new Dictionary<byte, PfeRemoteBody>();
        private readonly Dictionary<byte, uint> _peerIdBySlot = new Dictionary<byte, uint>();
        private readonly HashSet<RoomInstance> _hostBackgroundRooms = new HashSet<RoomInstance>();
        private readonly List<RoomInstance> _hostBackgroundDropScratch = new List<RoomInstance>(4);
        private readonly List<uint> _timedOutPeerScratch = new List<uint>(4);

        /// <summary>Reused room-presence set for <see cref="ApplyHostRoomPresence"/>, which runs every
        /// host tick and used to allocate a fresh dictionary each time.</summary>
        private readonly Dictionary<RoomInstance, int> _presenceScratch = new Dictionary<RoomInstance, int>(8);

        /// <summary>True while the multiplayer presence pass owns room streaming. It is cleared on the
        /// first tick with no peers, together with one final presence write, so a session that has
        /// gone back to single-player stops overriding <c>ActivateRoom</c>.</summary>
        private bool _multiplayerPresenceApplied;

        // ── Interest management ──────────────────────────────────────────────────────────────
        // The declared interest is a room GRAPH, not a room list: a peer needs its own room plus the
        // rooms one step away, not every room in the land. The graph is rebuilt only when the world
        // changes shape (a land rebuild, a room streaming in), because rebuilding it per query would
        // be O(rooms × doors) on every doorway.
        private SimRoomInterestGraph _interestGraph;
        private LandMap _interestGraphMap;
        private int _interestGraphRooms;
        private int _interestGraphDoors;
        private readonly List<ulong> _interestScratch = new List<ulong>(16);
        private int _interestBuilds;
        private int _interestRoomsDeclared;
        private int _interestRetries;

        // ── Local player reconciliation & WAN prediction history ─────────────────────────────
        // The client's own player is simulated locally and simulated again on the host. Recording
        // predicted positions per command tick lets reconciliation compare host truth at
        // AckedCommandTick against the client's historical state instead of RTT-offset present state.
        private readonly SimPredictionHistory _predictionHistory = new SimPredictionHistory();
        private int _reconcileSamples;
        private int _reconcileSmooth;
        private int _reconcileSnaps;
        private int _reconcileIgnored;
        private float _reconcileErrorPixels;

        // ── WAN adaptive interpolation & session health ──────────────────────────────────────
        private float _baseInterpolationWindow = PfeRemoteInterpolationRules.DefaultWindowSeconds;
        private float _lastSnapshotArrivalTime = -1f;
        private float _emaSnapshotInterval;
        private float _emaSnapshotJitter;
        private const long HostPeerTimeoutSnapshots = 225; // ~15s at 15 Hz snapshot ticks
        private const int ClientHeartbeatIntervalTicks = 30; // 1 Hz at 30 Hz sim ticks
        private const float MaxTakeDropReachPixels = 250f;
        private int _lootGrantsSent;
        private int _lootTakeRefused;
        private int _lootDropsSpawned;
        private int _lootGrantsApplied;

        /// <summary>Grants this machine could not accept (full inventory) and asked the host to
        /// re-drop. Non-zero means the "item vanished on pickup" symptom is being repaired rather
        /// than silently deleting loot.</summary>
        private int _lootGrantsRefused;

        // Each peer's own room declaration (SimReplicationMessageKind.PeerRoomTransition), kept as
        // the room ID string and re-resolved against the live map at every use: a land rebuild
        // replaces every RoomInstance, and a cached instance would pin streaming to a dead room.
        // The declared world-pixel position seeds a body that is built before any transition
        // arrived — otherwise a peer spawns at the HOST player's position in the HOST's room.
        private readonly Dictionary<byte, string> _peerRoomIds = new Dictionary<byte, string>();
        private readonly Dictionary<byte, Vector2> _peerRoomWorldPx = new Dictionary<byte, Vector2>();
        private string _lastTransitionError = "none";
        private int _roomTransitionsApplied;
        private int _roomRelocations;
        private int _roomTransitionUnknownRooms;
        private int _roomTransitionRefused;
        private int _roomTransitionsSent;
        private string _declaredTransitionRoomId;

        private byte _localSlot;
        private int _bodiesBuilt;
        private int _bodyFailures;
        private int _bodiesRemoved;
        private string _lastBodyError = "none";

        // Which room lookup actually supplied the current room, and the id it supplied. Two play-tests
        // were spent guessing which of the four candidates was live at boot; the overlay prints both
        // so a null room says WHERE the chain broke rather than just "no current room".
        private string _lastRoomSource = "none";
        private string _lastRoomId = "none";

        // F-12: the local player is a prefab instance. Nothing in the shipped rig stamps the two
        // values SimProjectileSnapshotProjector.CollectUnits() needs (a valid EntityId) and the
        // room attribution needs (a live tile query). Both are stamped HERE, on the network path
        // only, so single-player keeps its rig byte-for-byte unchanged.
        private SimProjectileSnapshotProjector _projector;
        private RoomStreamingManager _streaming;
        private PlayerController _boundPlayer;
        private string _boundRoomId;
        private ulong _boundPlayerHash;
        private int _identityStamps;
        private int _roomRebinds;
        private int _bootRoomActivations;
        private bool _bootRoomActivated;
        private int _skippedForeignRooms;
        private int _projectedLocalPlayers;

        // The client's fire-animation routing: a round's LauncherHash is the only evidence a client
        // has that the host's trigger is down, and these two numbers say whether that evidence
        // resolved to a gun. `unknown` climbing means rounds are being fired by something this
        // machine does not draw as a peer — an NPC, or a hash divergence.
        private int _roundsRoutedToGun;
        private int _roundsFromUnknownLauncher;

        // The container is scene-scoped while this session is DontDestroyOnLoad. A return-to-title
        // followed by a new game destroys the scope but leaves every cached reference alive as a
        // managed object, so the session reports "initialized" while nothing ticks it any more.
        private GameLifetimeScope _scope;
        private int _staleScopeFrames;

        // ── The debug panel ─────────────────────────────────────────────────────────────
        // The panel is NOT a floating box any more. Its rows are published to
        // PFE.Core.Scripting.NetReplicationDebugPanel at 4 Hz, and the character debug overlay
        // renders them as its own "Net" tab — with a button that turns this box back on for anyone
        // who wants it beside the game. Two reasons the box is no longer the primary surface:
        // IMGUI runs OnGUI at least twice per frame (Layout then Repaint), so a panel nobody was
        // reading cost a box, a layout area and ~40 string concatenations per pass; and F2 was
        // already the character editor's key, so a hotkey here meant arbitrating a key two overlays
        // wanted. The tab needs no key.
        private float _overlayNextRebuild;
        private readonly List<string> _overlayLines = new List<string>(40);

        /// <summary>
        /// The height of the floating box, in pixels, for the rows currently published.
        ///
        /// <para><b>Computed with the rows, not with the drawing.</b> It is derived from
        /// <c>_bodies.Count</c>, so it has to change exactly when the row set changes; computing it
        /// at rebuild cadence means the box can never be sized for rows it is not showing, and it
        /// keeps the sizing next to the list it measures.</para>
        /// </summary>
        private float _overlayHeight;

        /// <summary>Whether this session has registered with <c>NetReplicationDebugPanel</c>. Guarded
        /// on the registration rather than on <c>_initialized</c>, so a session destroyed twice cannot
        /// drive the publisher count negative and make the tab claim a session with no owner.</summary>
        private bool _panelRegistered;

        /// <summary>The world verdict last written to the forensics ring, as an int, or -1 before the
        /// first one. Only a change is recorded: the verdict is retried every few ticks while the
        /// local world is still building, and one event per retry would evict the rest of the dump.</summary>
        private int _recordedWorldVerdict = -1;

        /// <summary>How often the panel's text is rebuilt. Reading a counter at 4 Hz is generous;
        /// at 60 Hz it was the only thing the panel did.</summary>
        private const float OverlayRebuildSeconds = 0.25f;

        // The first transient record this machine saw, printed once. It is the cheapest possible
        // answer to "are the client's rounds at the origin because the host sent the origin, or
        // because the client misplaced them": one line with the wire values and the room.
        private bool _firstProjectileLogged;
        private ulong _firstProjectileRoom;
        private float _firstProjectilePx;
        private float _firstProjectilePy;

        // ── Host world/campaign contract (P2) ───────────────────────────────────────────
        // The client builds a world of its own before the first packet arrives. Until the host names
        // its room set, every RoomHash-addressable delta is being applied to an unverified map.
        private PfeWorldContract _localContract;
        private PfeWorldContract _hostContract;
        private PfeWorldVerdict _worldVerdict = PfeWorldVerdict.Unknown;
        private string _worldReason = "none";
        private int _worldContractsSent;
        private int _worldContractsReceived;
        private int _worldContractErrors;
        private int _worldAppliesSkipped;
        private readonly List<NetworkConnection> _pendingContractPeers = new List<NetworkConnection>(4);
        private readonly HashSet<int> _contractSentConnectionIds = new HashSet<int>();

        private bool _initialized;
        private bool _started;
        private bool _transportStarted;
        private bool _joinSent;
        // True only while no config owns the process yet and the menu may still supply one.
        private bool _awaitMenu;
        private string _launchSource = "waiting for menu";
        private ulong _declaredLocalHash;
        private int _tickCount;
        private int _decodeFailures;
        private int _receiveFailures;
        private int _receiveRefusals;
        private int _boundPeers;
        private string _lastError = "none";

        public int TickOrder => SimTickOrder.ViewAligned;

        /// <summary>
        /// One exception, reduced to what a dump can carry: type, message, and the innermost frame.
        ///
        /// <para><b>Why the frame.</b> A counted refusal with only the message is not a diagnosis. The
        /// last play-test's dump said <c>ArgumentOutOfRangeException: Index was out of range</c> with
        /// <c>recvFail=1</c> and nothing else — a real bug in a per-snapshot path that nobody could
        /// locate, because "a list index was out of range" is true of every list in the applier. The
        /// first stack line names the method, which is the difference between a bug that gets fixed
        /// and a counter that gets ignored.</para>
        /// </summary>
        private static string DescribeException(Exception ex)
        {
            string innermost = "unknown frame";
            string ours = null;
            string stack = ex.StackTrace;

            if (!string.IsNullOrEmpty(stack))
            {
                string[] lines = stack.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    if (innermost == "unknown frame")
                    {
                        innermost = line;
                    }

                    // The first frame that is NOT framework code. An exception thrown by a BCL
                    // accessor names the accessor and nothing else — the shipped report read
                    // `ArgumentOutOfRangeException ... @ at System.Collections.Generic.List`1[T]
                    // .get_Item`, which says a list index was out of range and not one word about
                    // which list. The frame that matters is the first one this project wrote, so it
                    // is carried alongside rather than instead: the innermost frame still tells the
                    // reader what failed, this one tells them where.
                    if (ours == null && !IsFrameworkFrame(line))
                    {
                        ours = line;
                    }
                }
            }

            string described = ex.GetType().Name + ": " + ex.Message + " @ " + innermost;
            return ours == null || ours == innermost ? described : described + " | ours: " + ours;
        }

        /// <summary>True for a stack frame inside the runtime, the BCL or the engine — the frames that
        /// can name a failure but never the code that caused it.</summary>
        private static bool IsFrameworkFrame(string frame)
        {
            return frame.StartsWith("at System.", StringComparison.Ordinal)
                || frame.StartsWith("at Microsoft.", StringComparison.Ordinal)
                || frame.StartsWith("at UnityEngine.", StringComparison.Ordinal)
                || frame.StartsWith("at Unity.", StringComparison.Ordinal)
                || frame.StartsWith("at Mono.", StringComparison.Ordinal);
        }

        private void Configure(PfeNetConfig config)
        {
            _config = config;
            PfeReplicationBroadcastSerializers.Register();
            // Both ends need this one too: a missing custom writer drops the world contract silently,
            // leaving the client at "host contract pending" with an otherwise healthy transport.
            PfeWorldContractBroadcastSerializers.Register();

            // AddComponent on an inactive GameObject defers Awake, so SpawnablePrefabs can be set
            // before FishNet validates it. Activating then runs the full manager initialisation.
            var netGo = new GameObject("[PfeNet NetworkManager]");
            netGo.SetActive(false);
            _manager = netGo.AddComponent<NetworkManager>();
            _manager.SpawnablePrefabs = ScriptableObject.CreateInstance<SinglePrefabObjects>();
            netGo.SetActive(true);

            if (_manager.ServerManager == null || _manager.ClientManager == null
                || _manager.TransportManager == null || _manager.TransportManager.Transport == null)
            {
                _lastError = "FishNet NetworkManager did not initialise (SpawnablePrefabs?)";
                Debug.LogError("[PfeNet] " + _lastError);
            }
        }

        private void Update()
        {
            // With no config this is a dormant watcher, not a session. In a built player with no
            // launch arguments the main-menu bridge is the only way to start one.
            if (_config == null)
            {
                PollMenuLaunch();
                return;
            }

            if (!_initialized)
            {
                EnsureInitialized();
                return;
            }

            // Before the interpolation and transport work, and deliberately not inside OnGUI: this is
            // the only per-frame callback that runs under -batchmode -nographics, and a headless run
            // that published no rows would make every harness readback read as "absent".
            PumpOverlayRows();

            // Display-only bodies ease toward the newest replicated sample at render-frame rate.
            // Runs before the dead-scope check on purpose: interpolation is a view concern, and
            // parking a body exactly on its last target is harmless even past a dead game scope.
            TickDisplayBodyVisuals();

            // _scope is a LifetimeScope (MonoBehaviour), so Unity's overloaded == null reports a
            // destroyed one. Count frames rather than latching a flag: a flag cleared at the end of
            // its producer's tick is unreadable on the next one, and a reset flag needs an explicit
            // release on every path. A monotonic counter has neither problem.
            if (_scope != null) return;
            _staleScopeFrames++;
            if (_staleScopeFrames == 1)
            {
                _lastError = "game scene replaced: cached SimLoop/container are dead, "
                    + "the session stopped ticking";
            }
        }

        /// <summary>
        /// Consume the menu's one-shot bridge value and turn it into a real session. On a refusal the
        /// watcher STAYS ARMED: the user can correct the field and start again, and <c>_lastError</c>
        /// names the seam on the overlay instead of the button silently doing nothing.
        /// </summary>
        private void PollMenuLaunch()
        {
            if (!_awaitMenu) return;

            PfeNetLaunchRequest request = PfeNetLaunchData.ConsumePending();
            if (request == null) return;

            PfeNetConfig config;
            string reason;
            if (!PfeNetLaunchResolver.TryResolveMenu(request, out config, out reason))
            {
                _lastError = "menu launch refused: " + reason;
                Debug.LogError("[PfeNet] " + _lastError);
                return;
            }

            _awaitMenu = false;
            _launchSource = "menu";
            Configure(config);
        }

        private void EnsureInitialized()
        {
            if (_config == null || _manager == null) return;
            if (_manager.ServerManager == null || _manager.ClientManager == null
                || _manager.TransportManager == null || _manager.TransportManager.Transport == null) return;

            GameLifetimeScope scope = UnityEngine.Object.FindFirstObjectByType<GameLifetimeScope>();
            if (scope == null || scope.Container == null) return;

            SimLoop loop;
            SimProjectileSnapshotProjector projector;
            PFE.Core.Rng.IWorldSeed worldSeed;
            // TryResolve is an EXTENSION method on IObjectResolver; letting the out-parameter infer T
            // is the idiom this project already uses (PfeScenarioTest.cs:921).
            if (!scope.Container.TryResolve(out loop) || !scope.Container.TryResolve(out projector)) return;
            if (loop == null || projector == null) return;

            // The world seed is what the contract compares and what both sides generate from. Resolved
            // here rather than injected because the session is created before the game scene exists
            // (see Bootstrap). A missing seed is not fatal — the contract then reports 0 and a peer
            // with a real seed reads as a mismatch, which is the safe direction.
            if (!scope.Container.TryResolve(out worldSeed)) worldSeed = null;
            _worldSeed = worldSeed;

            _loop = loop;
            _scope = scope;

            // The display views ease between samples over ONE SNAPSHOT INTERVAL, not over one sim
            // tick. A window shorter than the cadence makes every remote body reach its sample early
            // and then stand still for the rest of the interval, which reads as a stutter at exactly
            // the snapshot rate — the artefact interpolation exists to remove. Derived from the
            // configured cadence so the two cannot drift apart when it is tuned.
            _baseInterpolationWindow = loop.Clock != null
                ? loop.Clock.SimDt * Mathf.Max(1, _config.TicksPerSnapshot)
                : PfeRemoteInterpolationRules.DefaultWindowSeconds;
            PfeRemoteInterpolationRules.Configure(_baseInterpolationWindow);

            // Keep the projector: its last snapshot is the only offline-visible readback that says
            // whether the local PLAYER (as opposed to an NPC) reached the wire this tick.
            _projector = projector;
            _router = new PfeReplicationRouter();
            _wire = new PfeFishNetWire(_manager, _config.IsHost, _router);
            _sink = new PfeRemoteCommandSink();
            _applier = new PfeReplicationWorldApplier();
            _baselineView = new PfeBaselineViewAssembler();
            // Slice 3: the client-side display spawner for the transient set the projector already
            // emits (rounds, throws, mines). Pure reconcile state — the views themselves are built
            // per record inside OnClientBroadcast, never on the host path.
            _projectiles = new PfeRemoteProjectileDisplay();
            // A round appearing is the only fire signal a client gets: the host's trigger reaches
            // this machine as `LauncherHash` on the round it produced, never as a command. Routing it
            // to the body of that hash is what makes the host's gun animate on the client — the
            // missing half of "animation does not play when firing for each other".
            _projectiles.RoundSpawned = OnRemoteRoundSpawned;

            if (!_config.IsHost)
            {
                // Enemy replication, client side. The registry is the only O(1) source of "the live
                // units on this machine" that is not a scene walk, and it is exactly the set the
                // snapshot projector reads — so the mirror and the producer agree about what a live
                // unit is. A missing registry leaves the mirror inert rather than throwing: a client
                // that cannot mirror still has a working world, and the overlay says why.
                UnitViewRegistry unitViews;
                if (!scope.Container.TryResolve(out unitViews)) unitViews = null;
                _unitMirror = new PfeUnitMirror(unitViews);
                _applier.Units = _unitMirror;
            }

            if (_config.IsHost)
            {
                ulong sessionId = unchecked((ulong)DateTime.UtcNow.Ticks) | 1UL;
                // `this` is both the room-transition sink and the loot sink (host-authoritative
                // pickup/drop with independent per-player inventories).
                _interactSink = new PfeInteractSink(FindRoomByHash, LookupBodyBySlot);
                _host = new SimReplicationHost(sessionId, projector, _wire, _config.ChunkSize,
                    _config.CommandWindow, _sink, this, _interactSink, this);
                // WAN MTU hygiene: always send players and changed NPCs immediately while staggering
                // unchanged idle NPCs every 6 snapshots (well below PfeUnitMirror's 30-snapshot window).
                _host.UnitHeartbeatInterval = 6;

                MapBridge.IsClientMultiplayer = null;
                MapBridge.OnHostLandExpanded = HandleHostLandExpanded;
                MapBridge.OnHostLandTransitionStarted = HandleHostLandTransitionStarted;

                // requireAuthentication MUST be false: there is no authenticator in this bootstrap.
                // FishNet's default true drops every client-to-server broadcast and kicks the sender.
                _manager.ServerManager.RegisterBroadcast<PfeReplicationBroadcast>(
                    OnServerBroadcast, requireAuthentication: false);
                _manager.ServerManager.OnRemoteConnectionState += OnRemoteConnectionState;
                _manager.ServerManager.OnServerConnectionState += OnServerConnectionState;

                _started = _manager.ServerManager.StartConnection(_config.Port);
            }
            else
            {
                // A joined peer never originates authoritative Sim state; it mirrors host truth. This
                // is the push GameLifetimeScope's comment reserved for a future client — it makes the
                // ambient write context ClientPrediction for every non-tick path (the suppression
                // latch in ContainerPropPresenter reads PeerRole too), and HostWriteGuard's debug
                // tripwires become live on this process.
                SimAuthorityContext.SetPeerRole(SimPeerRole.Client);

                _clientNonce = _config.ClientNonce != 0UL
                    ? _config.ClientNonce
                    : (ulong)System.Diagnostics.Process.GetCurrentProcess().Id + 1UL;
                _client = new SimReplicationClient(_clientNonce, _wire);

                // Wire client-side loot pickup/drop & host-driven world expansion hooks.
                WorldItemPickup.OnReplicatedPickupRequested = HandleClientReplicatedPickupRequested;
                PlayerInventory.ReplicatedDropHandler = HandleClientReplicatedDropRequested;
                MapBridge.IsClientMultiplayer = () => _client != null;

                _manager.ClientManager.RegisterBroadcast<PfeReplicationBroadcast>(OnClientBroadcast);
                _manager.ClientManager.RegisterBroadcast<PfeWorldContractBroadcast>(OnClientWorldContract);
                _manager.ClientManager.OnClientConnectionState += OnClientConnectionState;

                _started = _manager.ClientManager.StartConnection(_config.Address, _config.Port);
            }

            _declaredLocalHash = CurrentRoomHash();
            // The host owns slot 0; a client is assigned a peer slot, and the only body it builds is
            // the host's (slot 0), so its own slot only has to differ from 0.
            _localSlot = _config.IsHost ? PfeRemoteBodyRules.HostSlot : (byte)1;
            loop.Register(this);
            _initialized = true;

            // The panel lives on the character overlay's "Net" tab (see NetReplicationDebugPanel).
            // Registered here and released in OnDestroy, so a session that never initialises is
            // never counted as a live publisher.
            PFE.Core.Scripting.NetReplicationDebugPanel.Acquire();
            _panelRegistered = true;

            // First event in any dump: which side this process is. A report without it is a list of
            // numbers with no subject — and the same numbers mean opposite things on the two sides.
            NetForensics.SetRole(_config.IsHost ? NetForensicsRole.Host : NetForensicsRole.Client);
            NetForensics.Mark(NetForensicsLink.SessionStart, Time.unscaledTime, 0UL, 0UL,
                _config.IsHost ? 1 : 0,
                (_config.IsHost ? "HOST port " : "CLIENT " + _config.Address + ":") + _config.Port);

            Debug.Log("[PfeNet] session started (" + (_config.IsHost ? "host" : "client") +
                "); replication readbacks are on the debug overlay's Net tab (F2 opens the overlay).");
        }

        // ── Sim loop ───────────────────────────────────────────────────────────────────────

        public void SimTick(int tickIndex)
        {
            if (!_initialized || _config == null) return;
            _tickCount++;

            // The host-assigned peer id decides the local slot; commands arrive stamped with the
            // same number, so the local player's identity and its command slot cannot diverge.
            if (!_config.IsHost && _client != null && _client.IsJoined)
            {
                byte resolvedSlot;
                if (PfeRemoteBodyRules.TryLocalPlayerSlot(false, _client.PeerId, out resolvedSlot))
                    _localSlot = resolvedSlot;
            }

            EnsureBootRoomActive();
            EnsureLocalPlayerNetworkIdentity();
            _projectedLocalPlayers = CountProjectedLocalPlayers();

            // The mirror must never adopt this machine's own player: the host projects a copy of it,
            // and that copy has exactly the hash the local player owns. Cheap enough to re-derive per
            // tick (a string hash of "player:N") and it has to follow the join accept, which can land
            // after the first ticks.
            if (_unitMirror != null) _unitMirror.LocalPlayerHash = PfeRemoteBodyRules.LocalPlayerHash(_localSlot);

            if (_config.IsHost)
            {
                // A peer can be admitted before the host's world build has produced a room. The bind
                // callback tries once; retry here until every joined slot has a body.
                BuildPendingBodies();
                // Drain queued commands per peer body in FIFO order so no jump/dash edges are dropped.
                DriveBodies();
                // Rooms follow PLAYERS, not the local transition driver alone: a peer in another
                // room keeps that room simulated (including background enemies/containers/doors)
                // and projected.
                ApplyHostRoomPresence();
                // The world build is asynchronous and may still be empty when a peer joins. Publishing
                // from the tick (not from the join callback) is what lets a zero-room world be retried
                // until it exists, instead of sending a contract the client can never match.
                PublishPendingWorldContracts();
                if (_host != null && _tickCount % _config.TicksPerSnapshot == 0)
                {
                    _host.Tick();
                    // The despawn baseline advances only for frames actually published. The projector
                    // ticks at the sim rate and the host publishes every TicksPerSnapshot ticks, so
                    // advancing it per projection dropped half of all despawns.
                    _projector?.ConsumeFrame();
                    // Evict WAN peers that dropped silently without a clean disconnect callback.
                    EvictTimedOutPeers();
                    // The producing half of the same one-shot sample: what this host actually put on
                    // the wire, in the same space the client will draw it.
                    if (_projector != null) LogFirstProjectile(_projector.Current, "host");
                }
                return;
            }

            if (_client == null)
            {
                // OnClientConnectionState destroys the endpoint when the transport drops, because a
                // reused one still believes it is joined and refuses the next JoinAccept forever.
                // Rebuild it lazily, and only once the transport is up again.
                if (!_transportStarted) return;
                EnsureClient();
            }

            // The contract can arrive before the local world build finishes. Re-capture periodically
            // while the last comparison said "no local world", so the verdict does not stay stale.
            if (_hostContract != null
                && PfeWorldContractRules.ShouldRetryLocalCapture(_worldVerdict, _tickCount))
            {
                RefreshWorldVerdict();
            }

            if (!_joinSent && _transportStarted)
            {
                _client.Join(BuildInterest(_declaredLocalHash));
                _joinSent = true;
            }
            if (!_client.IsJoined) return;

            // Drain reliable host events (item grants, procedural expansions, land transitions, peer departures).
            DrainClientReliableEvents();

            ulong localHash = CurrentRoomHash();
            if (localHash != _declaredLocalHash
                || (_interestGraph == null && _interestRetries < InterestRetryLimit))
            {
                _client.UpdateInterest(BuildInterest(localHash));
                _declaredLocalHash = localHash;
                if (_interestGraph == null) _interestRetries++;
            }

            // The room I stand in is mine alone on this machine — the host simulates my body and
            // cannot see my local LandMap flip. Declare the room (once after join, then on every
            // change) or the host body stays in the first room and our positions diverge.
            PublishLocalRoomTransition();

            // Record local predicted position keyed by the newest command tick for tick-aligned WAN reconciliation.
            var player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player != null && localHash != 0UL && player.CommandBuffer != null
                && player.CommandBuffer.TryGetLatest(out PlayerCommand latestCmd))
            {
                Vector2 predictedPx = WorldCoordinates.UnityToPixel(player.transform.localPosition);
                _predictionHistory.Record(latestCmd.TickIndex, localHash, predictedPx.x, predictedPx.y);
            }

            // Periodic 1 Hz heartbeat so idle/paused clients never trigger the host WAN timeout.
            if (_tickCount % ClientHeartbeatIntervalTicks == 0)
            {
                _client.SendHeartbeat();
            }

            // Commands ride their own cadence, deliberately faster than snapshots. The uplink is a
            // few bytes of held levels and edges; the downlink is every unit, drop and door in three
            // rooms. Halving the snapshot rate is the single cheapest bandwidth saving available and
            // costs nothing perceptually (the client interpolates between samples), but halving the
            // command rate would double input latency — so the two cadences are separate knobs.
            if (_tickCount % _config.TicksPerCommand != 0) return;
            if (player != null) _client.SendCommands(player.CommandBuffer, _config.CommandWindow);
        }

        // ── Remote bodies (F-12) ──────────────────────────────────────────────────────────

        /// <summary>
        /// Build a body for <paramref name="slot"/> once. Everything it needs is copied from the
        /// local player's own rig rather than looked up by id: the definition and the sprite are the
        /// only two values that must be right for the body to exist on screen, and inventing a
        /// resource id would fail silently at runtime with a body that ticks but never draws.
        ///
        /// <para><b>Why the visual is an assembler, not a sprite.</b> The pony is a multi-part
        /// <c>CharacterQuadAssembler</c> rig on the player root; the prefab's only static
        /// <c>SpriteRenderer</c> is the rifle under the Weapon child, and
        /// <c>GetComponentInChildren&lt;SpriteRenderer&gt;</c> finds depth-first — so the first build
        /// copied the GUN and drew it as the remote player's whole body (the "I see only a weapon"
        /// report). The assembler is handed over whole: definition, style, appearance and sorting
        /// layer, so the body draws the same pony this player's rig draws.</para>
        ///
        /// <para><b>Why the room does NOT come from <c>local.Room</c>.</b> That property is
        /// <c>_tileQuery?.Room</c> on <c>UnitController</c>, and the shipped player is a prefab
        /// instance: <c>PlayerRigBuilder</c> — the only production caller of <c>SetTileQuery</c> —
        /// never runs for it (see <c>MapBridge.cs:776</c>). Its <c>_tileQuery</c> stays null for the
        /// whole session, so <c>local.Room</c> is null too. Reading it here made every body fail on
        /// BOTH machines while transport, snapshots, commands and the world contract all stayed
        /// healthy. The same null also makes the snapshot projector skip the local player entirely
        /// (<c>SimProjectileSnapshotProjector.cs:304</c>) — see the F-12 note in the daily log.</para>
        ///
        /// <para><b>Why not <c>RoomStreamingManager.CurrentRoom</c> alone.</b> It is only written by
        /// <c>ActivateRoom</c>, which on the normal boot path first runs on a DOOR transition. Using
        /// it deferred every body until the player changed room: 1055 host ticks / 135 client
        /// snapshots of failures, then a body the instant the transition ran.
        /// <c>CurrentRoomInstance()</c> now resolves the live <c>LandMap.currentRoom</c> first.</para>
        /// </summary>
        private void BuildBody(byte slot, bool simulated)
        {
            if (_bodyBySlot.ContainsKey(slot)) return;
            if (!PfeRemoteBodyRules.ShouldCreateBody(slot, _localSlot)) return;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            // PlayerController derives from UnitController: the rig IS the unit. Searching the
            // children for a separate UnitController found nothing on the shipped player prefab.
            UnitController local = player;
            RoomInstance room = ResolveBodyRoom(slot, simulated);

            if (local == null || room == null)
            {
                // Two distinct causes, two distinct messages: a combined "unit/room" error hid which
                // half was missing for an entire play-test.
                string reason = local == null
                    ? "no local player unit to copy from"
                    : "no current room to build in";
                _bodyFailures++;
                _lastBodyError = "slot " + slot + ": " + reason;
                _lastError = "body slot " + slot + ": " + reason;
                return;
            }

            // The visual source is the rig itself, never a searched renderer: the prefab's only static
            // SpriteRenderer is the rifle under the Weapon child, and a GetComponentInChildren search
            // finds it first — the first build drew a floating gun as the remote player's whole body.
            var visualSource = player.GetComponent<CharacterQuadAssembler>();
            // The player's ability sheet (levitation/double-jump/teleport gates). The simulated body
            // wears a mana-free wrapper around it — see RemoteBodyAbilities.
            var abilitySource = player.GetComponent<ILocomotionAbilities>();
            // The animation driver's serialized frame mappings (stay-aim sub-range, jump velocity
            // mapping) are copied onto the simulated body so the host captures the same poses the
            // local rig draws; the rig's weapon renderer is the template for the remote body's
            // weapon child (hold point + sorting).
            var animationSource = player.GetComponent<CharacterAnimationDriver>();
            SpriteRenderer weaponVisualSource = FindWeaponRenderer(player.transform);
            SimUnitState localState = local.CaptureSimState();

            // A simulated peer spawns where the PEER declared itself, not at the local player's
            // position: CaptureSimState reads this machine's own rig, which is the host player —
            // the only other guess is wrong whenever the peer stands in another room.
            Vector2 spawnPixel = new Vector2(localState.Px, localState.Py);
            Vector2 declaredSpawn;
            if (simulated && _peerRoomWorldPx.TryGetValue(slot, out declaredSpawn)) spawnPixel = declaredSpawn;

            var context = new PfeRemoteBodyContext
            {
                Slot = slot,
                Simulated = simulated,
                Room = room,
                Definition = simulated ? local.Stats : null,
                Clock = _loop != null ? _loop.Clock : null,
                Loop = _loop,
                VisualSource = visualSource,
                OwnerDefinition = local.Stats,
                AbilitySource = abilitySource,
                AnimationSource = animationSource,
                WeaponVisualSource = weaponVisualSource,
                SpawnPixel = spawnPixel,
            };

            // The weapon mount's services, resolved from the same container the rest of the body
            // copies from. Each TryResolve failure leaves the field null; the mount degrades per
            // service (an unarmed body is a visible overlay fact, not a throw inside a spawn).
            if (_scope != null && _scope.Container != null)
            {
                PFE.Systems.Combat.IProjectileFactory factory;
                if (_scope.Container.TryResolve(out factory)) context.ProjectileFactory = factory;
                PFE.Systems.Audio.ISoundService sound;
                if (_scope.Container.TryResolve(out sound)) context.Sound = sound;
                PFE.Core.Rng.IRngService rng;
                if (_scope.Container.TryResolve(out rng)) context.Rng = rng;
                PfeDebugSettings debug;
                if (_scope.Container.TryResolve(out debug)) context.Debug = debug;
                context.Resolver = _scope.Container;
            }

            string error;
            PfeRemoteBody body = PfeRemoteBody.TryCreate(context, out error);
            if (body == null)
            {
                _bodyFailures++;
                _lastBodyError = "slot " + slot + ": " + error;
                _lastError = "body slot " + slot + ": " + error;
                NetForensics.Mark(NetForensicsLink.Note, Time.unscaledTime, 0UL, 0UL, slot,
                    "body build FAILED slot " + slot + ": " + error);
                return;
            }

            _bodies.Add(body);
            _bodyBySlot[slot] = body;
            _bodiesBuilt++;
            NetForensics.Mark(NetForensicsLink.BodyBuilt, Time.unscaledTime, body.BodyHash, 0UL, slot);

            // The overlay reports the LAST failure, not the current state. Without this, a body that
            // finally builds after a room transition still shows the stale "no current room" error —
            // which is exactly what the second play-test showed with bodies built=1 live=1.
            _lastBodyError = "none";
            if (_lastError != null && _lastError.StartsWith("body slot ")) _lastError = "none";
        }

        /// <summary>The local rig's held-weapon renderer — the template for a remote body's weapon
        /// child. Searched by NAME ("Weapon" is the rig-builder convention): a component search would
        /// find the muzzle's or the body's own renderer first, and the remote gun would inherit the
        /// wrong position and sorting.</summary>
        private static SpriteRenderer FindWeaponRenderer(Transform playerRoot)
        {
            if (playerRoot == null) return null;
            Transform weapon = playerRoot.Find("Weapon");
            return weapon != null ? weapon.GetComponentInChildren<SpriteRenderer>() : null;
        }

        /// <summary>The room a new body is built in. A simulated peer body prefers the room the peer
        /// itself declared — the fallback (<see cref="CurrentRoomInstance"/>) is the HOST player's
        /// room, which is the wrong answer whenever the peer stands elsewhere. Display bodies and
        /// peers that have not declared yet keep the fallback.</summary>
        private RoomInstance ResolveBodyRoom(byte slot, bool simulated)
        {
            if (simulated)
            {
                string declaredRoomId;
                if (_peerRoomIds.TryGetValue(slot, out declaredRoomId)
                    && !string.IsNullOrEmpty(declaredRoomId))
                {
                    RoomInstance declared = FindRoomById(declaredRoomId);
                    if (declared != null) return declared;

                    _roomTransitionUnknownRooms++;
                    _lastTransitionError = "slot " + slot + ": no room '" + declaredRoomId + "' in the host map";
                }
            }
            return CurrentRoomInstance();
        }

        /// <summary>Host only: rebuild any peer body that the one-shot bind callback could not build.
        /// A join can arrive before <c>RoomStreamingManager.CurrentRoom</c> exists; without this the
        /// host reports <c>failed=1</c> forever and never simulates that peer. Once every joined slot
        /// has a body the cheap count check skips the whole loop.</summary>
        private void BuildPendingBodies()
        {
            if (_host == null || _bodyBySlot.Count >= _host.JoinedPeerCount) return;

            uint[] peers = _host.JoinedPeerIds();
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i] > byte.MaxValue) continue;
                byte slot = (byte)peers[i];
                if (_bodyBySlot.ContainsKey(slot)) continue;
                _peerIdBySlot[slot] = peers[i];
                BuildBody(slot, simulated: true);
            }
        }

        /// <summary>Host only: hand each peer body its newest admitted command. The body itself
        /// refuses a repeat, which is what keeps jump and dash from re-firing every tick. Weapon
        /// mounts advance EVERY tick (after the drive attempt), not only on a fresh command: a held
        /// trigger and a cooling barrel do not freeze between deliveries.
        ///
        /// <para><b>Exactly one command per tick.</b> The body's motor steps on Unity's fixed clock,
        /// not here, so driving two commands back to back inside one host tick applied the first
        /// one's levels for zero steps and then overwrote them with the second's — the first
        /// command's movement, aim and held trigger were discarded while its tick index was still
        /// acked to the peer, which reads on the client as "my input was ignored and the server
        /// agreed it was not". A backlog is now bounded by coalescing instead: see
        /// <see cref="PfeRemoteCommandSink.TryDequeueNextBounded"/>.</para>
        /// </summary>
        private void DriveBodies()
        {
            if (_bodies.Count == 0 || _sink == null) return;

            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || !body.IsSimulated) continue;

                PlayerCommand command;
                if (_sink.TryDequeueNextBounded(
                        body.Slot, PfeRemoteCommandSink.MaxDrainBacklog, out command))
                {
                    body.Drive(command);

                    uint peerId;
                    if (_host != null && _peerIdBySlot.TryGetValue(body.Slot, out peerId))
                    {
                        _host.SetPeerAckedCommandTick(peerId, command.TickIndex);
                    }
                }
                body.TickWeapons();
            }
        }

        // ── Peer room transitions (the client → host "I changed rooms" declaration) ─────────

        /// <summary>ISimRoomTransitionSink, host side. Every declaration — not just the well-formed
        /// ones — passes <see cref="SimHostRoomTransitionRules.Admit"/>: the named room must exist
        /// and the arrival position must lie inside that room's world-pixel bounds (plus the doorway
        /// margin). A refused packet leaves the peer's recorded room and body untouched — before
        /// this gate, a bug or an out-of-order packet could teleport the peer across the entire map
        /// or park its body outside the room it claims to stand in.
        ///
        /// <para>One admitted declaration does two things: records the peer's room (the per-tick
        /// presence pass and later body builds read it) and, when the peer's body already exists,
        /// relocates it — motor room, authoritative position and tile query in one call, so the
        /// projector keeps attributing the body to the room it actually stands in.</para></summary>
        public void Apply(uint peerId, byte slot, string roomId, float worldPixelX, float worldPixelY)
        {
            if (!_config.IsHost) return;

            RoomInstance room = FindRoomById(roomId);
            Vector2 roomMinPx = Vector2.zero;
            Vector2 roomMaxPx = Vector2.zero;
            if (room != null)
            {
                // RoomOriginPixel is the room's bottom-left world-pixel corner — the land-Y flip
                // makes lower rows more negative, so adding height * TILE_SIZE reaches the top
                // edge. width/height are the room's own tile dims, not the 48x25 default a fixed
                // rect would silently bake in for every prob room.
                roomMinPx = WorldCoordinates.RoomOriginPixel(room);
                roomMaxPx = roomMinPx + new Vector2(
                    room.width * WorldConstants.TILE_SIZE,
                    room.height * WorldConstants.TILE_SIZE);
            }

            SimHostRoomTransitionVerdict verdict = SimHostRoomTransitionRules.Admit(
                room != null, worldPixelX, worldPixelY,
                roomMinPx.x, roomMinPx.y, roomMaxPx.x, roomMaxPx.y);
            if (verdict != SimHostRoomTransitionVerdict.Admit)
            {
                _roomTransitionRefused++;
                _lastTransitionError = "slot " + slot + ": " + SimHostRoomTransitionRules.Describe(verdict) +
                    " (room '" + roomId + "' @ " + worldPixelX + ", " + worldPixelY + ")";
                return;
            }

            _roomTransitionsApplied++;
            _peerRoomIds[slot] = roomId;
            _peerRoomWorldPx[slot] = new Vector2(worldPixelX, worldPixelY);
            RelocatePeerBody(slot, roomId, worldPixelX, worldPixelY);

            // If this peer stepped onto a procedural frontier room before the host did, run the
            // authoritative expansion here so both machines expand in the same deterministic order.
            if (room != null)
            {
                CurrentMap();
                _mapBridge?.TryExpandProceduralForRoom(room);
            }
        }

        private void RelocatePeerBody(byte slot, string roomId, float worldPixelX, float worldPixelY)
        {
            PfeRemoteBody body;
            if (!_bodyBySlot.TryGetValue(slot, out body) || body == null)
            {
                // BuildPendingBodies()/BuildBody() consume the recorded declaration instead; a
                // body that was never built is relocated at build time, not here.
                return;
            }

            RoomInstance room = FindRoomById(roomId);
            if (room == null)
            {
                _roomTransitionUnknownRooms++;
                _lastTransitionError = "slot " + slot + ": no room '" + roomId + "' in the host map";
                return;
            }

            // World pixels are the wire space; RepositionForRoom speaks Unity world space. The
            // same conversion seeds the body at build, so the two hand-offs cannot drift apart.
            Vector3 worldPos = WorldCoordinates.PixelToUnity(new Vector2(worldPixelX, worldPixelY));
            body.Relocate(room, worldPos);
            _roomRelocations++;
            if (_lastTransitionError.StartsWith("slot " + slot + ":")) _lastTransitionError = "none";
        }

        /// <summary>Resolve a room id against the LIVE world. Never cached: a land rebuild replaces
        /// every RoomInstance, and a stale instance would silently bind the body to the old world.
        /// Prob rooms are registered in the prob context rather than the land map, so the lookup
        /// covers both registries.</summary>
        private RoomInstance FindRoomById(string roomId)
        {
            LandMap map = CurrentMap();
            if (!string.IsNullOrEmpty(roomId) && map != null)
            {
                foreach (RoomInstance room in map.GetAllRooms())
                {
                    if (room != null && string.Equals(room.id, roomId, StringComparison.Ordinal)) return room;
                }
            }

            PFE.Systems.Map.Generation.ProbRoomSessions sessions = ProbSessions();
            if (sessions != null)
            {
                for (int i = 0; i < sessions.All.Count; i++)
                {
                    RoomInstance room = sessions.All[i].Room;
                    if (room != null && string.Equals(room.id, roomId, StringComparison.Ordinal)) return room;
                }
            }
            return null;
        }

        /// <summary>The hash half of <see cref="FindRoomById"/>: the interact sink's requests (and the
        /// client's command targets) name a room by <c>SimSnapshotProjectionRules.RoomKey</c>, the same
        /// key the projector stamps into every delta. Resolved per request — container opens are rare,
        /// and the live-world rule is the same one the id lookup follows.</summary>
        private RoomInstance FindRoomByHash(ulong roomHash)
        {
            if (roomHash == 0UL) return null;

            LandMap map = CurrentMap();
            if (map != null)
            {
                foreach (RoomInstance room in map.GetAllRooms())
                {
                    if (room != null && !string.IsNullOrEmpty(room.id)
                        && SimSnapshotProjectionRules.RoomKey(room.id) == roomHash)
                    {
                        return room;
                    }
                }
            }

            PFE.Systems.Map.Generation.ProbRoomSessions sessions = ProbSessions();
            if (sessions != null)
            {
                for (int i = 0; i < sessions.All.Count; i++)
                {
                    RoomInstance room = sessions.All[i].Room;
                    if (room != null && !string.IsNullOrEmpty(room.id)
                        && SimSnapshotProjectionRules.RoomKey(room.id) == roomHash)
                    {
                        return room;
                    }
                }
            }
            return null;
        }

        /// <summary>The interact sink's body lookup: the simulated host body for a slot, or null when
        /// none exists (the peer has not joined or its body was never built).</summary>
        private PfeRemoteBody LookupBodyBySlot(byte slot)
        {
            PfeRemoteBody body;
            return _bodyBySlot.TryGetValue(slot, out body) ? body : null;
        }

        private static PFE.Systems.Map.Generation.ProbRoomSessions ProbSessions()
        {
            RoomTransitionManager manager = RoomTransitionManager.Instance;
            return manager != null ? manager.ProbSessions : null;
        }

        /// <summary>Whether <paramref name="room"/> still belongs to the live world — the land map
        /// or the prob registry. A body can outlive the world that built it (land rebuild); keeping
        /// or relocating into a dead room would pin streaming open against nothing.</summary>
        private static bool IsRegisteredRoom(LandMap map, RoomInstance room)
        {
            if (room == null) return false;
            if (map != null && MapContainsRoom(map, room)) return true;

            PFE.Systems.Map.Generation.ProbRoomSessions sessions = ProbSessions();
            if (sessions != null)
            {
                for (int i = 0; i < sessions.All.Count; i++)
                {
                    if (ReferenceEquals(sessions.All[i].Room, room)) return true;
                }
            }
            return false;
        }

        private static bool MapContainsRoom(LandMap map, RoomInstance room)
        {
            foreach (RoomInstance candidate in map.GetAllRooms())
            {
                if (ReferenceEquals(candidate, room)) return true;
            }
            return false;
        }

        /// <summary>Host only: reconcile the streaming set with who is actually where — the local
        /// (host) player plus every simulated peer body. Also ensures every non-presentation room
        /// occupied by a peer runs live background simulation (enemies, doors, containers) so the
        /// client gets live entities even when alone in a room, and releases them when vacated.</summary>
        private void ApplyHostRoomPresence()
        {
            if (_host == null) return;

            RoomStreamingManager streaming = ResolveStreaming();
            if (streaming == null) return;

            LandMap map = CurrentMap();

            // Reused rather than allocated: this pass runs every host tick, and a fresh
            // Dictionary per tick was a steady source of garbage for a set that holds at most a
            // handful of rooms.
            Dictionary<RoomInstance, int> presence = _presenceScratch;
            presence.Clear();

            // The presentation room is anchored to the HOST's own player, not resolved fresh from
            // the LandMap-global currentRoom: that global names "the local player's room", and the
            // overlay and this pass both trust it. See HostPresentationRoom for the play-test #7
            // blue void this prevents.
            RoomInstance localRoom = HostPresentationRoom();
            if (localRoom != null) presence[localRoom] = 1;

            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || !body.IsSimulated) continue;

                RoomInstance room = body.Room;
                if (room == null) continue;
                // A body can outlive the world that built it (land rebuild): a room that is no
                // longer registered anywhere must not pin streaming open.
                if (!IsRegisteredRoom(map, room)) continue;

                int count;
                presence.TryGetValue(room, out count);
                presence[room] = count + 1;
            }

            // No peer is left to see a background room. The old early-return at zero peers meant the
            // release branch below never ran after the last peer left, so that peer's room kept
            // simulating (enemies, doors, containers) for the rest of the session.
            if (_host.JoinedPeerCount == 0)
            {
                ReleaseAllBackgroundRooms(localRoom);

                // Clear the stale presence exactly ONCE, on the tick the last peer leaves. Repeating
                // it every tick would make this pass the owner of streaming in a session where
                // nobody is connected — and there the single-player ActivateRoom path owns it, with
                // a wider active set than "the presentation room".
                if (_multiplayerPresenceApplied)
                {
                    _multiplayerPresenceApplied = false;
                    streaming.ApplyRoomPresence(presence, localRoom);
                }
                return;
            }

            _multiplayerPresenceApplied = true;
            streaming.ApplyRoomPresence(presence, localRoom);

            // Sync background host simulation (enemies, containers, doors) for every active room
            // that is not currently the host's presentation room.
            RoomVisualController visual = ResolveVisualController();
            if (visual != null)
            {
                visual.ShouldKeepRoomSimulatingInBackground = r =>
                    IsRoomActiveInStreaming(streaming, r);

                foreach (KeyValuePair<RoomInstance, int> entry in presence)
                {
                    RoomInstance room = entry.Key;
                    if (room == null || ReferenceEquals(room, localRoom)) continue;
                    visual.EnsureBackgroundRoomSimulation(room);
                    _hostBackgroundRooms.Add(room);
                }

                if (_hostBackgroundRooms.Count > 0)
                {
                    _hostBackgroundDropScratch.Clear();
                    foreach (RoomInstance tracked in _hostBackgroundRooms)
                    {
                        if (tracked == null || ReferenceEquals(tracked, localRoom) || !presence.ContainsKey(tracked))
                        {
                            _hostBackgroundDropScratch.Add(tracked);
                        }
                    }
                    for (int i = 0; i < _hostBackgroundDropScratch.Count; i++)
                    {
                        RoomInstance drop = _hostBackgroundDropScratch[i];
                        _hostBackgroundRooms.Remove(drop);
                        if (drop != null && !ReferenceEquals(drop, localRoom))
                        {
                            visual.ReleaseBackgroundRoomSimulation(drop);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Release every background room this session opened. Used when the last peer leaves: the
        /// rooms existed to feed that peer, and nothing else will ever run the per-tick drop loop
        /// once <c>JoinedPeerCount</c> is zero.
        /// </summary>
        private void ReleaseAllBackgroundRooms(RoomInstance localRoom)
        {
            if (_hostBackgroundRooms.Count == 0) return;

            RoomVisualController visual = ResolveVisualController();
            _hostBackgroundDropScratch.Clear();
            foreach (RoomInstance tracked in _hostBackgroundRooms) _hostBackgroundDropScratch.Add(tracked);

            for (int i = 0; i < _hostBackgroundDropScratch.Count; i++)
            {
                RoomInstance drop = _hostBackgroundDropScratch[i];
                if (drop == null) continue;
                _hostBackgroundRooms.Remove(drop);
                if (!ReferenceEquals(drop, localRoom) && visual != null)
                {
                    visual.ReleaseBackgroundRoomSimulation(drop);
                }
            }
            _hostBackgroundDropScratch.Clear();
        }

        private static bool IsRoomActiveInStreaming(RoomStreamingManager streaming, RoomInstance room)
        {
            if (streaming == null || room == null) return false;
            foreach (RoomInstance active in streaming.ActiveRooms)
            {
                if (ReferenceEquals(active, room)) return true;
            }
            return false;
        }

        private RoomVisualController ResolveVisualController()
        {
            if (_visualController == null)
            {
                _visualController = UnityEngine.Object.FindFirstObjectByType<RoomVisualController>();
            }
            return _visualController;
        }

        /// <summary>
        /// The room that may own THIS machine's presentation layer — the room the local player
        /// stands in, resolved from the bound player rather than the LandMap-global
        /// <c>currentRoom</c>. The bind stamps the player's tile query and re-stamps it on every
        /// local transition (<see cref="EnsureLocalPlayerNetworkIdentity"/> runs earlier in the
        /// same tick, LandMap-led, so the query follows a door on the very next tick), and nothing
        /// in the remote relocation chain writes it: <c>PfeRemoteBody.Relocate</c> moves only the
        /// peer body's motor. Play-test #7's blue void was the host's own room being evicted the
        /// tick the presence pass named the client's room as local, so the value handed to
        /// <c>ApplyRoomPresence</c> is anchored to the one identity a remote packet cannot move.
        /// Falls back to <see cref="CurrentRoomInstance"/> until the player binds at boot.
        /// </summary>
        private RoomInstance HostPresentationRoom()
        {
            if (_boundPlayer != null && _boundPlayer.Room != null)
                return _boundPlayer.Room;
            return CurrentRoomInstance();
        }

        /// <summary>Client only: declare the local player's room to the host — once right after
        /// join (the host builds the peer's body from this declaration) and again on every room
        /// change. The check is id-change based, not transition-event based: every path that
        /// flips <c>LandMap.currentRoom</c> (door, edge, Z layer, prob entry, restore) is covered
        /// without subscribing to a scene singleton that dies on scene load.</summary>
        private void PublishLocalRoomTransition()
        {
            RoomInstance room = CurrentRoomInstance();
            string roomId = room != null && !string.IsNullOrEmpty(room.id) ? room.id : null;
            if (roomId == null
                || string.Equals(roomId, _declaredTransitionRoomId, StringComparison.Ordinal))
            {
                return;
            }

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            Vector2 worldPixels = WorldCoordinates.UnityToPixel(player.transform.position);
            if (!_client.SendRoomTransition(roomId, worldPixels.x, worldPixels.y)) return;

            _declaredTransitionRoomId = roomId;
            _roomTransitionsSent++;
        }

        /// <summary>
        /// Client: ease every display-only body toward its newest replicated sample once per render
        /// frame. Snapshots arrive on the network's clock (ApplyState re-aims each body's buffer);
        /// these transform writes happen on the display's clock — that separation is the whole
        /// point of F-12's interpolation buffer. Simulated host bodies are skipped: they are
        /// authority and their motor owns the transform every sim tick.
        /// </summary>
        private void TickDisplayBodyVisuals()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body != null && !body.IsSimulated) body.TickVisual(Time.deltaTime);
            }

            // The mirrored NPCs ease on the same clock, for the same reason: their records arrive at
            // snapshot rate, and a direct write made every enemy step at 15 Hz. One call per frame
            // for the whole index — the units themselves carry no Update.
            if (_unitMirror != null) _unitMirror.TickVisual(Time.deltaTime);
        }

        /// <summary>
        /// Client only: place each display body at the host's replicated position.
        ///
        /// <para><b>Why the delta's room hash is a gate, not decoration.</b> <c>SimUnitState.Px/Py</c>
        /// are ROOM-LOCAL pixels. Before this gate the receiver walked every room in the snapshot and
        /// offered every unit to every body, so a host avatar standing in another room was drawn at
        /// its own room-local coordinates inside the room the camera happened to follow. On the third
        /// play-test that read as "players in different rooms don't see each other" even though the
        /// command and snapshot paths were both healthy.</para>
        ///
        /// <para><b>Hide first, show on match.</b> A display body starts every snapshot hidden and is
        /// turned back on only by <c>PfeRemoteBody.ApplyState</c> finding its own hash in this room.
        /// A peer who leaves the room therefore leaves no statue behind.</para>
        /// </summary>
        private void ApplyBodyStates(in SimSnapshot snapshot)
        {
            if (_bodies.Count == 0 || snapshot.Rooms == null) return;

            for (int b = 0; b < _bodies.Count; b++)
            {
                if (_bodies[b] != null) _bodies[b].SetRemoteVisible(false);
            }

            ulong localRoomHash = CurrentRoomHash();

            for (int r = 0; r < snapshot.Rooms.Length; r++)
            {
                ulong roomHash = snapshot.Rooms[r].RoomHash;
                SimUnitState[] units = snapshot.Rooms[r].Units;
                if (units == null) continue;

                if (!PfeRemoteBodyRules.CanPlaceBodyInRoom(roomHash, localRoomHash))
                {
                    _skippedForeignRooms += units.Length;
                    continue;
                }

                for (int u = 0; u < units.Length; u++)
                {
                    for (int b = 0; b < _bodies.Count; b++)
                    {
                        PfeRemoteBody body = _bodies[b];
                        if (body != null && !body.IsSimulated) body.ApplyState(units[u]);
                    }
                }
            }
        }

        /// <summary>
        /// A round this machine has never seen just appeared, and <paramref name="launcherHash"/>
        /// says who fired it. Play that body's weapon fire clip.
        ///
        /// <para><b>Why the round and not the record.</b> A client's copy of the host's body is fed
        /// by snapshots, and <c>SimUnitState</c> carries no trigger: the unit record has a pose, an
        /// aim and a weapon hash, but nothing that says "the trigger is down this tick". The round
        /// does — <c>SimProjectileState.LauncherHash</c> is the shooter's own entity hash, the same
        /// value the body is keyed on — so a newly spawned round is both proof that a gun fired and
        /// the identity of the gun. Using the reserved flag bit instead would have meant a wire
        /// change to say something the wire already says.</para>
        ///
        /// <para><b>Counted, not assumed.</b> A hash that matches no body is a round fired by
        /// something this machine does not draw as a peer — an NPC on the host, or a divergence —
        /// and it must be visible as a number rather than silently swallowed.</para>
        /// </summary>
        private void OnRemoteRoundSpawned(ulong launcherHash)
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || body.EntityHash != launcherHash) continue;

                _roundsRoutedToGun++;
                if (body.WeaponView != null) body.WeaponView.TriggerFire();
                return;
            }

            _roundsFromUnknownLauncher++;
        }

        /// <summary>
        /// Client only: correct the local player against the host's copy of it, and mirror its health.
        ///
        /// <para><b>Why this exists.</b> A client drives its own player locally so input has no
        /// round-trip latency, and the host simulates the same body from the commands it receives.
        /// Those are two copies of one entity. Without a correction step they drift apart
        /// permanently, and the other player shoots at the host's copy — so "I was behind the wall on
        /// my screen" is true on one machine and false on the other. This is the correction step:
        /// <c>SimPlayerReconcileRules</c> decides how hard, this method applies it.</para>
        ///
        /// <para><b>Why the record has to come from the local room.</b> <c>SimUnitState.Px/Py</c> are
        /// positions in the space the projector read them from, and a record from another room is a
        /// different coordinate frame. Applying one would move the player to a plausible-looking but
        /// wrong place, which is worse than not correcting at all.</para>
        ///
        /// <para><b>Why health is mirrored and position is not.</b> Health has no client prediction
        /// worth keeping: the host owns every damage event, and a client that predicted its own death
        /// would either die early or survive a killing blow. Position is the opposite — the whole
        /// point of local prediction is that the local answer is the responsive one, so it is
        /// corrected with an error budget rather than replaced.</para>
        /// </summary>
        private void ReconcileLocalPlayer(in SimSnapshot snapshot)
        {
            if (_config == null || _config.IsHost || _client == null || !_client.IsJoined) return;
            if (snapshot.Rooms == null || snapshot.Rooms.Length == 0) return;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            ulong playerHash = PfeRemoteBodyRules.LocalPlayerHash(_localSlot);
            ulong localRoomHash = CurrentRoomHash();
            if (playerHash == 0UL || localRoomHash == 0UL) return;

            SimUnitState record = default;
            bool found = false;
            for (int r = 0; r < snapshot.Rooms.Length && !found; r++)
            {
                if (snapshot.Rooms[r].RoomHash != localRoomHash) continue;
                SimUnitState[] units = snapshot.Rooms[r].Units;
                if (units == null) break;

                for (int u = 0; u < units.Length; u++)
                {
                    if (units[u].EntityHash != playerHash) continue;
                    record = units[u];
                    found = true;
                    break;
                }
            }

            if (!found) return;

            if (!SimPlayerReconcileRules.CanCorrect(
                    record.IsDead, record.Generation, player.UnitState.Generation))
            {
                return;
            }

            player.ApplyMirroredVitals(record);

            // The same space the producer reads (UnitController.SyncUnitRecordForProjection:
            // localPosition -> UnityToPixel), so a round trip through this method is an identity when
            // the two copies already agree.
            Vector2 localPixels = WorldCoordinates.UnityToPixel(player.transform.localPosition);
            float dt = _loop != null && _loop.Clock != null ? _loop.Clock.SimDt : 1f / 30f;
            float fraction = SimPlayerReconcileRules.FractionFor(dt);

            // Tick-aligned WAN reconciliation: when the host reports AckedCommandTick and we have
            // our recorded prediction at that tick, compare host truth against our historical
            // position rather than our RTT-advanced current position, eliminating rubberbanding.
            SimReconcileCorrection correction;
            float appliedDx = 0f;
            float appliedDy = 0f;
            bool usedHistory = false;
            float histPx, histPy;
            if (snapshot.AckedCommandTick > 0
                && _predictionHistory.TryGet(snapshot.AckedCommandTick, localRoomHash, out histPx, out histPy))
            {
                usedHistory = true;
                correction = SimPlayerReconcileRules.EvaluateHistorical(
                    localPixels.x, localPixels.y, histPx, histPy, record.Px, record.Py, fraction,
                    out appliedDx, out appliedDy);
            }
            else
            {
                correction = SimPlayerReconcileRules.Evaluate(
                    localPixels.x, localPixels.y, record.Px, record.Py, fraction);
            }

            _reconcileSamples++;
            _reconcileErrorPixels = correction.ErrorPixels;

            switch (correction.Action)
            {
                case SimReconcileAction.Ignore:
                    _reconcileIgnored++;
                    return;
                case SimReconcileAction.None:
                    return;
                case SimReconcileAction.Snap:
                    _reconcileSnaps++;
                    break;
                default:
                    _reconcileSmooth++;
                    break;
            }

            // Write through IMovementMotor (TilePhysicsController) so authoritative MotorData.Px/Py
            // moves with the transform instead of slamming the avatar back on the next 30 Hz SimTick.
            Vector3 correctedLocal = WorldCoordinates.PixelToUnity(new Vector2(correction.Px, correction.Py));
            Vector3 correctedWorld = player.transform.parent != null
                ? player.transform.parent.TransformPoint(correctedLocal)
                : correctedLocal;

            IMovementMotor motor = player.GetComponent<IMovementMotor>();
            if (motor != null)
            {
                motor.SetUnityPosition(correctedWorld);
            }
            else
            {
                player.transform.localPosition = correctedLocal;
            }

            if (usedHistory)
            {
                _predictionHistory.ApplyDeltaFrom(snapshot.AckedCommandTick, localRoomHash, appliedDx, appliedDy);
            }
        }

        /// <summary>Destroy exactly the body owned by a peer that stopped, and drop it from BOTH
        /// indexes. A body left in <c>_bodies</c> keeps receiving <c>Drive</c>/<c>ApplyState</c>
        /// calls; a body left in <c>_bodyBySlot</c> blocks any later rejoin with that slot from
        /// ever rebuilding it. <c>PfeRemoteBody.Destroy</c> alone fixes neither.</summary>
        private void RemoveBody(byte slot)
        {
            _peerIdBySlot.Remove(slot);
            _sink?.ClearSlot(slot);

            PfeRemoteBody body;
            if (!_bodyBySlot.TryGetValue(slot, out body)) return;

            _bodyBySlot.Remove(slot);
            // The peer's room declaration dies with the peer: a rejoin must not inherit a room
            // from a previous session, and presence must drop the room on the next tick.
            _peerRoomIds.Remove(slot);
            _peerRoomWorldPx.Remove(slot);
            for (int i = _bodies.Count - 1; i >= 0; i--)
            {
                if (_bodies[i] == body) _bodies.RemoveAt(i);
            }
            if (body != null) body.Destroy();
            _bodiesRemoved++;
            _lastError = "removed body slot " + slot + " after disconnect";
        }

        /// <summary>Client side: a stopped connection leaves every display body a statue and every
        /// display round a frozen tracer. Destroy them all and clear both indexes so the next accepted
        /// snapshot can rebuild. Also used by <c>OnDestroy</c> so views never outlive their session.</summary>
        private void RemoveAllBodies()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body != null) body.Destroy();
            }
            _bodiesRemoved += _bodies.Count;
            _bodies.Clear();
            _bodyBySlot.Clear();
            _peerIdBySlot.Clear();
            _peerRoomIds.Clear();
            _peerRoomWorldPx.Clear();
            if (_projectiles != null) _projectiles.Clear();
        }

        // ── Host-authoritative loot (TakeDrop / DropItem / GrantItem) ───────────────────

        public void OnTakeDrop(uint peerId, byte slot, in SimTakeDropRequest request)
        {
            if (_config == null || !_config.IsHost || _host == null) return;

            RoomInstance room = FindRoomByHash(request.RoomHash);
            PfeRemoteBody body = LookupBodyBySlot(slot);
            if (room == null || body == null || !body.IsSimulated || !ReferenceEquals(body.Room, room))
            {
                _lootTakeRefused++;
                return;
            }

            List<DroppedItemInstance> drops = room.droppedItems;
            if (drops == null || drops.Count == 0)
            {
                _lootTakeRefused++;
                return;
            }

            DroppedItemInstance target = null;
            for (int i = 0; i < drops.Count; i++)
            {
                DroppedItemInstance candidate = drops[i];
                if (candidate != null && candidate.entityHash == request.DropEntityHash)
                {
                    target = candidate;
                    break;
                }
            }

            if (target == null)
            {
                // Already taken by another player — atomic first-come-first-served prevents duplication.
                _lootTakeRefused++;
                return;
            }

            // Reach check in room-local pixels (generous margin for auto-pickup magnet & RTT lag).
            if (body.Unit != null)
            {
                Vector2 bodyLocalPx = WorldCoordinates.UnityToPixel(body.Unit.transform.position)
                    - WorldCoordinates.RoomOriginPixel(room);
                float dx = bodyLocalPx.x - target.position.x;
                float dy = bodyLocalPx.y - target.position.y;
                if (dx * dx + dy * dy > MaxTakeDropReachPixels * MaxTakeDropReachPixels)
                {
                    _lootTakeRefused++;
                    return;
                }
            }

            var grant = new SimGrantItem
            {
                RoomHash = request.RoomHash,
                DropEntityHash = target.entityHash,
                ItemId = target.itemId,
                IsWeapon = target.isWeapon,
                Quantity = Math.Max(1, target.quantity),
                Variant = target.variant,
                Condition = target.condition,
            };

            // Atomically remove on host before sending grant so no second peer can also claim it.
            WorldItemPickup liveView;
            if (WorldItemPickup.TryGetLiveView(target, out liveView) && liveView != null)
            {
                liveView.Despawn();
            }
            else
            {
                room.RemoveDroppedItem(target);
            }

            if (_host.SendGrantItem(peerId, in grant))
            {
                _lootGrantsSent++;
            }
        }

        public void OnDropItem(uint peerId, byte slot, in SimDropItemRequest request)
        {
            if (_config == null || !_config.IsHost) return;

            RoomInstance room = FindRoomByHash(request.RoomHash);
            PfeRemoteBody body = LookupBodyBySlot(slot);
            if (room == null || body == null || !body.IsSimulated || !ReferenceEquals(body.Room, room))
            {
                _lootTakeRefused++;
                return;
            }

            // Reach check, mirroring the pickup path. Without it a peer could name any world pixel
            // in a room it stands in and spawn loot at the far wall — the same authority hole the
            // pickup side already closes. The item's identity and quantity are still the client's
            // word; host-side inventories are the real fix and are recorded as owed.
            if (body.Unit != null)
            {
                Vector2 bodyLocalPx = WorldCoordinates.UnityToPixel(body.Unit.transform.position)
                    - WorldCoordinates.RoomOriginPixel(room);
                Vector2 dropLocalPx = new Vector2(request.WorldPixelX, request.WorldPixelY)
                    - WorldCoordinates.RoomOriginPixel(room);
                float ddx = bodyLocalPx.x - dropLocalPx.x;
                float ddy = bodyLocalPx.y - dropLocalPx.y;
                if (ddx * ddx + ddy * ddy > MaxTakeDropReachPixels * MaxTakeDropReachPixels)
                {
                    _lootTakeRefused++;
                    return;
                }
            }

            Vector3 worldPos = WorldCoordinates.PixelToUnity(new Vector2(request.WorldPixelX, request.WorldPixelY));
            RoomInstance hostPresentation = HostPresentationRoom();
            bool spawnVisual = ReferenceEquals(room, hostPresentation);

            if (spawnVisual)
            {
                if (request.IsWeapon)
                {
                    WeaponDefinition wdef = WorldItemPickup.WeaponDefinitionResolver?.Invoke(request.ItemId);
                    if (wdef != null)
                    {
                        WorldItemPickup.Spawn(wdef, Math.Max(1, request.Quantity), worldPos,
                            autoCollect: false, variant: request.Variant, condition: request.Condition,
                            jump: true, room: room);
                        _lootDropsSpawned++;
                        return;
                    }
                }
                else
                {
                    ItemDefinition idef = WorldItemPickup.ItemDefinitionResolver?.Invoke(request.ItemId);
                    if (idef != null)
                    {
                        WorldItemPickup.Spawn(idef, request.Quantity, worldPos,
                            autoCollect: false, jump: true, room: room);
                        _lootDropsSpawned++;
                        return;
                    }
                }
            }

            // Peer is in a non-presentation room (or definition lacked a visual): add directly to
            // room.droppedItems so AddDroppedItem mints the entityHash and the next snapshot replicates it.
            Vector2 localPx = new Vector2(request.WorldPixelX, request.WorldPixelY)
                - WorldCoordinates.RoomOriginPixel(room);
            room.AddDroppedItem(new DroppedItemInstance
            {
                itemId = request.ItemId,
                isWeapon = request.IsWeapon,
                quantity = request.Quantity,
                variant = request.Variant,
                condition = request.Condition,
                autoCollect = false,
                position = localPx,
            });
            _lootDropsSpawned++;
        }

        // ── Client loot & world coordination handlers ───────────────────────────────────

        private void HandleClientReplicatedPickupRequested(RoomInstance room, DroppedItemInstance record)
        {
            if (_config == null || _config.IsHost || _client == null || !_client.IsJoined) return;
            if (room == null || string.IsNullOrEmpty(room.id) || record == null || record.entityHash == 0UL) return;

            ulong roomHash = SimSnapshotProjectionRules.RoomKey(room.id);
            _client.SendTakeDropRequest(roomHash, record.entityHash);
        }

        private bool HandleClientReplicatedDropRequested(
            string itemId, bool isWeapon, int quantity, int variant, float condition, Vector3 worldPos)
        {
            if (_config == null || _config.IsHost || _client == null || !_client.IsJoined) return false;
            ulong roomHash = CurrentRoomHash();
            if (roomHash == 0UL) return false;

            Vector2 worldPx = WorldCoordinates.UnityToPixel(worldPos);
            return _client.SendDropItemRequest(
                roomHash, itemId, isWeapon, quantity, variant, condition, worldPx.x, worldPx.y);
        }

        /// <summary>
        /// Build a fresh client endpoint after a transport drop.
        ///
        /// <para><b>Why a new one and not a reset.</b> <c>SimReplicationClient.IsJoined</c> is
        /// private and only ever set by a <c>JoinAccept</c>; there is no public reset, and a
        /// reconnect that kept the old endpoint left <c>IsJoined == true</c>, so the client never
        /// re-sent a join and every subsequent <c>JoinAccept</c> was refused as a duplicate. The
        /// peer then sat in a session that did not exist. A new endpoint plus a new nonce is the
        /// honest state: this process is a new peer to the host, because the host forgot the old
        /// one.</para>
        /// </summary>
        private void EnsureClient()
        {
            // Bump the nonce on every rebuild so the host's duplicate-join guard (keyed on the
            // nonce) does not reject the rejoin of a peer it evicted a moment ago.
            _clientNonce = unchecked(_clientNonce + 1UL);
            if (_clientNonce == 0UL) _clientNonce = 1UL;

            _client = new SimReplicationClient(_clientNonce, _wire);
            _baselineView = new PfeBaselineViewAssembler();
            _joinSent = false;
        }

        private void DrainClientReliableEvents()
        {
            if (_client == null) return;

            SimGrantItem grant;
            while (_client.TryDequeueGrantItem(out grant))
            {
                ApplyGrantedItem(in grant);
            }

            SimLandExpansion expansion;
            while (_client.TryDequeueLandExpansion(out expansion))
            {
                CurrentMap();
                if (_mapBridge != null)
                {
                    _mapBridge.ApplyReplicatedExpansion(
                        expansion.LandId,
                        new Vector2Int(expansion.TriggerX, expansion.TriggerY),
                        new Vector2Int(expansion.MinX, expansion.MinY),
                        new Vector2Int(expansion.MaxX, expansion.MaxY));
                    // Force interest graph rebuild so newly expanded adjacent rooms enter interest.
                    _interestGraph = null;
                    _interestRetries = 0;
                    _declaredLocalHash = 0UL;
                }
            }

            SimLandTransition landTx;
            while (_client.TryDequeueLandTransition(out landTx))
            {
                ApplyHostLandTransition(in landTx);
            }

            SimPeerLeft peerLeft;
            while (_client.TryDequeuePeerLeft(out peerLeft))
            {
                if (peerLeft.LeftSlot != _localSlot)
                {
                    RemoveBody(peerLeft.LeftSlot);
                }
            }
        }

        /// <summary>
        /// Ask the host to put a grant this machine could not accept back on the floor.
        ///
        /// <para><b>The bug this repairs.</b> A pickup is atomic on the host: the floor drop is
        /// despawned before the grant is sent, so a second peer can never claim it. That is right for
        /// duplication and wrong for a full inventory — the client's inventory refuses the grant,
        /// and the item existed in neither place. Re-issuing it as a DROP request is the cheapest
        /// correct repair: it reuses the path that already knows how to spawn loot in a peer's room,
        /// and the host validates the room and the reach exactly as it does for a voluntary drop.</para>
        /// </summary>
        private void RequestReplacementDrop(in SimGrantItem grant)
        {
            if (_client == null || !_client.IsJoined || string.IsNullOrEmpty(grant.ItemId)) return;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            ulong roomHash = CurrentRoomHash();
            if (roomHash == 0UL) return;

            Vector2 worldPx = WorldCoordinates.UnityToPixel(player.transform.localPosition);
            _client.SendDropItemRequest(roomHash, grant.ItemId, grant.IsWeapon,
                Math.Max(1, grant.Quantity), grant.Variant, grant.Condition, worldPx.x, worldPx.y);
        }

        private void ApplyGrantedItem(in SimGrantItem grant)
        {
            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            PlayerInventory inventory = player.GetComponent<PlayerInventory>();
            if (inventory == null) return;

            InventoryCommandResult result = grant.IsWeapon
                ? inventory.Submit(InventoryCommand.AddWeapon(grant.ItemId, grant.Variant, grant.Condition))
                : inventory.Submit(InventoryCommand.AddItem(grant.ItemId, grant.Quantity));

            if (!result.Applied)
            {
                // The host already despawned the floor drop, so refusing the grant here used to
                // DELETE the item: gone from the world, never in an inventory. Ask the host to put
                // it back at this player's feet instead. The request is the same one a voluntary
                // drop uses, so the host's room/reach validation applies unchanged.
                Debug.LogWarning($"[PfeNet] Failed to apply granted '{grant.ItemId}' x{grant.Quantity}: {result.Reason}");
                _lootGrantsRefused++;
                RequestReplacementDrop(in grant);
                return;
            }

            _lootGrantsApplied++;

            // Play the same pickup feedback (corner log + rising label) as a local pickup.
            ItemDefinition itemDef = grant.IsWeapon ? null : WorldItemPickup.ItemDefinitionResolver?.Invoke(grant.ItemId);
            WeaponDefinition weaponDef = grant.IsWeapon ? WorldItemPickup.WeaponDefinitionResolver?.Invoke(grant.ItemId) : null;
            string displayName = grant.IsWeapon
                ? (weaponDef != null ? WorldItemPickup.WeaponName(PFE.UI.Common.PfeTextTableProvider.Shared, weaponDef, grant.Variant) : grant.ItemId)
                : (itemDef != null ? WorldItemPickup.ItemName(PFE.UI.Common.PfeTextTableProvider.Shared, itemDef) : grant.ItemId);

            ItemPickedUpMessage message = ItemPickupFeedback.Build(
                grant.ItemId,
                displayName,
                grant.IsWeapon ? "weapon" : itemDef?.legacyTip,
                hasSkillRows: itemDef != null && !string.IsNullOrEmpty(itemDef.skillRowsSource),
                isMoney: string.Equals(grant.ItemId, "money", StringComparison.Ordinal),
                quantity: grant.Quantity,
                conditionPercent: grant.IsWeapon ? Mathf.RoundToInt(grant.Condition * 100f) : 100,
                forcedColour: -1,
                playerPosition: player.transform.position);
            ItemPickupFeedback.Publish(message);
        }

        private void ApplyHostLandTransition(in SimLandTransition tx)
        {
            CurrentMap();
            if (_mapBridge == null || string.IsNullOrEmpty(tx.LandId)) return;

            CampaignManager campaign = CampaignManager.Current;
            if (campaign != null)
            {
                LandRuntimeState state = campaign.LandStates.Get(tx.LandId);
                state.landStage = tx.LandStage;
                state.visited = tx.LandVisited;
            }

            _predictionHistory.Clear();
            _declaredTransitionRoomId = null;
            _interestGraph = null;
            _interestRetries = 0;

            Vector3Int? entry = tx.HasEntryCoord
                ? new Vector3Int(tx.EntryX, tx.EntryY, tx.EntryZ)
                : (Vector3Int?)null;
            _mapBridge.StartCoroutine(_mapBridge.PerformLandTransition(tx.LandId, entry));
        }

        private void HandleHostLandExpanded(string landId, Vector2Int triggerPos, Vector2Int minBounds, Vector2Int maxBounds)
        {
            if (_config == null || !_config.IsHost || _host == null) return;
            _host.BroadcastLandExpansion(new SimLandExpansion
            {
                LandId = landId,
                TriggerX = triggerPos.x,
                TriggerY = triggerPos.y,
                MinX = minBounds.x,
                MinY = minBounds.y,
                MaxX = maxBounds.x,
                MaxY = maxBounds.y,
            });
        }

        private void HandleHostLandTransitionStarted(string targetLand, Vector3Int? entry)
        {
            if (_config == null || !_config.IsHost || _host == null || string.IsNullOrEmpty(targetLand)) return;

            CampaignManager campaign = CampaignManager.Current;
            int landStage = 0;
            bool landVisited = false;
            bool landMbaseVisited = false;
            if (campaign != null)
            {
                LandRuntimeState state = campaign.LandStates.Get(targetLand);
                landStage = state.landStage;
                landVisited = state.visited;
                landMbaseVisited = campaign.GetTrigger("mbase_visited").IsGreaterThanZero();
            }

            _hostBackgroundRooms.Clear();
            _host.BroadcastLandTransition(new SimLandTransition
            {
                LandId = targetLand,
                WorldSeed = _worldSeed != null ? _worldSeed.Value : 0UL,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
                HasEntryCoord = entry.HasValue,
                EntryX = entry.HasValue ? entry.Value.x : 0,
                EntryY = entry.HasValue ? entry.Value.y : 0,
                EntryZ = entry.HasValue ? entry.Value.z : 0,
            });
        }

        /// <summary>
        /// Drop peers that stopped sending. Removing the endpoint alone was not enough: the peer's
        /// router binding and its FishNet connection both survived, so the transport kept a half-open
        /// socket alive (the client kept waiting for snapshots that would never come) and that
        /// connection could never rejoin — its binding still claimed the peer id. Both are released
        /// here, which is what makes "the WAN peer came back" a reconnect rather than a restart.
        /// </summary>
        private void EvictTimedOutPeers()
        {
            if (_host == null || _host.JoinedPeerCount == 0) return;

            _timedOutPeerScratch.Clear();
            int removed = _host.RemoveTimedOutPeers(HostPeerTimeoutSnapshots, _timedOutPeerScratch);
            if (removed <= 0) return;

            for (int i = 0; i < _timedOutPeerScratch.Count; i++)
            {
                uint peerId = _timedOutPeerScratch[i];
                byte slot;
                if (PfeRemoteBodyRules.TryRemovalSlot(peerId, _localSlot, out slot))
                {
                    RemoveBody(slot);
                }

                ReleasePeerTransport(peerId);
            }
        }

        /// <summary>Unbind a departed peer from the router and close its FishNet connection, so the
        /// same client can reconnect instead of being refused as a duplicate binding.</summary>
        private void ReleasePeerTransport(uint peerId)
        {
            if (_router == null) return;

            int connectionId;
            if (!_router.TryGetConnection(peerId, out connectionId)) return;

            _router.Unbind(connectionId);

            if (_manager == null || _manager.ServerManager == null) return;
            NetworkConnection connection;
            if (_manager.ServerManager.Clients.TryGetValue(connectionId, out connection)
                && connection != null)
            {
                connection.Disconnect(true);
            }
        }

        private void BuildDynamicRemoteBodies(in SimSnapshot snapshot)
        {
            if (snapshot.Rooms == null) return;
            for (int r = 0; r < snapshot.Rooms.Length; r++)
            {
                SimUnitState[] units = snapshot.Rooms[r].Units;
                if (units == null) continue;
                for (int u = 0; u < units.Length; u++)
                {
                    int slot = units[u].ControllerSlot;
                    if (slot < 0 || slot > byte.MaxValue) continue;
                    byte bSlot = (byte)slot;
                    if (PfeRemoteBodyRules.ShouldCreateBody(bSlot, _localSlot) && !_bodyBySlot.ContainsKey(bSlot))
                    {
                        BuildBody(bSlot, simulated: false);
                    }
                }
            }
        }

        private void UpdateAdaptiveInterpolation()
        {
            float now = Time.unscaledTime;
            if (_lastSnapshotArrivalTime > 0f)
            {
                float dt = now - _lastSnapshotArrivalTime;
                if (dt > 0.001f && dt < 0.5f)
                {
                    if (_emaSnapshotInterval <= 0f)
                    {
                        _emaSnapshotInterval = dt;
                    }
                    else
                    {
                        float diff = Mathf.Abs(dt - _emaSnapshotInterval);
                        _emaSnapshotInterval = Mathf.Lerp(_emaSnapshotInterval, dt, 0.1f);
                        _emaSnapshotJitter = Mathf.Lerp(_emaSnapshotJitter, diff, 0.15f);
                    }

                    PfeRemoteInterpolationRules.Configure(
                        PfeRemoteInterpolationRules.ComputeAdaptiveWindow(
                            _emaSnapshotInterval, _emaSnapshotJitter, _baseInterpolationWindow));
                }
            }
            _lastSnapshotArrivalTime = now;
        }

        // ── Host world/campaign contract (P2) ───────────────────────────────────────────

        /// <summary>
        /// Read this process's generated world and campaign identity. Null means "not built yet", which
        /// is a legitimate state: the world build is asynchronous and a client can receive its first
        /// contract before it has a single room.
        ///
        /// <para>Room keys come from the SAME helper the projector and the tile journal use to name a
        /// room in every delta. Inventing a second key would produce a contract that matches nothing
        /// even on two identical maps — and the symptom looks exactly like a lost packet.</para>
        /// </summary>
        private PfeWorldContract CaptureLocalContract()
        {
            LandMap map = CurrentMap();
            if (map == null) return null;

            var keys = new List<ulong>(64);
            foreach (RoomInstance room in map.GetAllRooms())
            {
                if (room == null || string.IsNullOrEmpty(room.id)) continue;
                keys.Add(SimSnapshotProjectionRules.RoomKey(room.id));
            }
            if (keys.Count == 0) return null;

            CampaignManager campaign = CampaignManager.Current;
            string landId = campaign != null
                ? campaign.CurrentLandId.CurrentValue ?? string.Empty : string.Empty;
            string missionId = campaign != null
                ? campaign.MissionId ?? string.Empty : string.Empty;
            bool hasCheckpoint = campaign != null && campaign.CurrentCheckpoint.HasValue;
            string checkpointCode = hasCheckpoint
                ? campaign.CurrentCheckpoint.Value.code ?? string.Empty : string.Empty;

            // Land layout inputs — exactly what the procedural build read (MapBridge →
            // WorldBuilder.BuildLand: state.landStage, state.visited, mbase_visited). Authored
            // layouts ignore all three, so they publish the (0,false,false) sentinel and can never
            // mismatch on a flag that did not shape their map.
            int landStage = 0;
            bool landVisited = false;
            bool landMbaseVisited = false;
            LandDefinition landDef = campaign != null && campaign.Catalog != null
                ? campaign.Catalog.GetLand(landId) : null;
            if (landDef != null && landDef.isProcedural)
            {
                LandRuntimeState landState = campaign.LandStates.Get(landId);
                landStage = landState.landStage;
                landVisited = landState.visited;
                landMbaseVisited = campaign.GetTrigger("mbase_visited").IsGreaterThanZero();
            }

            // Protocol v2 does not ship the set. Both sides derive it from (world seed, landId,
            // landStage), so the contract carries the seed — the CAUSE of any difference — and the
            // fold of the set — the EFFECT. The fold still goes through NormalizeRoomKeys, so a
            // re-ordered enumeration cannot move it and a duplicated key cannot cancel itself out.
            ulong[] normalized = PfeWorldContractRules.NormalizeRoomKeys(keys.ToArray());

            return new PfeWorldContract
            {
                Version = PfeWorldContractCodec.CurrentVersion,
                WorldSeed = _worldSeed != null ? _worldSeed.Value : 0UL,
                RoomCount = normalized.Length,
                RoomSetHash = PfeWorldContractRules.RoomSetSignature(normalized),
                LandId = landId,
                MissionId = missionId,
                HasCheckpoint = hasCheckpoint,
                CheckpointCode = checkpointCode,
                Difficulty = GlobalDifficulty.Value,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
            };
        }

        /// <summary>Send one contract per newly bound peer, on the reliable channel. The peer is queued
        /// at join and served on a later tick so a half-built world cannot be published.</summary>
        private void PublishPendingWorldContracts()
        {
            if (_pendingContractPeers.Count == 0) return;

            _localContract = CaptureLocalContract();
            if (!PfeWorldContractRules.IsWorldReady(_localContract)) return;

            byte[] bytes;
            string reason;
            if (!PfeWorldContractCodec.TrySerialize(_localContract, out bytes, out reason))
            {
                _worldContractErrors++;
                _lastError = "world contract refused: " + reason;
                return;
            }

            for (int i = _pendingContractPeers.Count - 1; i >= 0; i--)
            {
                NetworkConnection peer = _pendingContractPeers[i];
                if (peer == null)
                {
                    _pendingContractPeers.RemoveAt(i);
                    continue;
                }

                int connectionId = peer.ClientId;
                bool published = _contractSentConnectionIds.Contains(connectionId);
                if (!PfeWorldContractRules.ShouldPublish(_config.IsHost, published, _localContract))
                {
                    _pendingContractPeers.RemoveAt(i);
                    continue;
                }

                // requireAuthenticated (FishNet's spellings DIFFER: RegisterBroadcast takes
                // requireAuthentication) MUST be false: this bootstrap installs no authenticator, so
                // the default true would drop the packet and the client would wait forever.
                _manager.ServerManager.Broadcast(peer,
                    new PfeWorldContractBroadcast { Bytes = bytes },
                    requireAuthenticated: false, channel: Channel.Reliable);
                _contractSentConnectionIds.Add(connectionId);
                _worldContractsSent++;
                _pendingContractPeers.RemoveAt(i);
            }
        }

        private void OnClientWorldContract(PfeWorldContractBroadcast message, Channel channel)
        {
            if (_config == null || _config.IsHost) return;
            _worldContractsReceived++;

            PfeWorldContract contract;
            string reason;
            if (!PfeWorldContractCodec.TryDeserialize(message.Bytes, out contract, out reason))
            {
                // Network input never throws out of FishNet's receive loop.
                _worldContractErrors++;
                _lastError = "world contract refused: " + reason;
                return;
            }

            _hostContract = contract;
            RefreshWorldVerdict();
        }

        private void RefreshWorldVerdict()
        {
            _localContract = CaptureLocalContract();
            _worldVerdict = PfeWorldContractRules.Compare(_hostContract, _localContract, out _worldReason);

            // The first line of any dump: two processes in different worlds explain almost every
            // other symptom at once, and no counter on the panel says so as plainly as this event.
            // Only on a CHANGE: this method is retried while the local world is still building, and
            // one event per retry would fill the ring with the same verdict.
            int verdict = (int)_worldVerdict;
            if (verdict != _recordedWorldVerdict)
            {
                _recordedWorldVerdict = verdict;
                NetForensics.Mark(NetForensicsLink.WorldVerdict, Time.unscaledTime, 0UL, 0UL,
                    verdict, PfeWorldContractRules.Describe(_worldVerdict));
            }

            if (_worldVerdict == PfeWorldVerdict.WorldMismatch)
            {
                _lastError = "host world mismatch: " + _worldReason + "; host state not applied";
            }
        }

        private static int RoomCount(PfeWorldContract contract)
        {
            return contract != null ? contract.RoomCount : 0;
        }

        // ── FishNet callbacks ─────────────────────────────────────────────────────────────

        private void OnServerBroadcast(NetworkConnection connection, PfeReplicationBroadcast message, Channel channel)
        {
            if (_host == null || _wire == null) return;

            SimReplicationEnvelope envelope;
            if (!_wire.TryReceive(message.Bytes, out envelope))
            {
                _decodeFailures++;
                return;
            }

            int connectionId = connection != null ? connection.ClientId : -1;
            uint[] before = _host.JoinedPeerIds();
            if (!_router.BeginReceive(connectionId))
            {
                _receiveRefusals++;
                return;
            }

            try
            {
                // A well-framed envelope can still carry a truncated payload. Network input must
                // never unwind FishNet's receive loop, so a payload failure becomes a counted refusal.
                _host.Receive(envelope);
            }
            catch (Exception ex)
            {
                _receiveFailures++;
                _lastError = DescribeException(ex);
            }
            finally
            {
                _router.EndReceive();
            }

            // The join accept is emitted inside Receive, before any peer id is known to the wire.
            // Bind the newly admitted peer to the connection its request arrived on afterwards.
            uint[] after = _host.JoinedPeerIds();
            for (int i = 0; i < after.Length; i++)
            {
                if (Contains(before, after[i])) continue;
                if (_router.Bind(after[i], connectionId)) _boundPeers++;
                // Phase 5 binds slot = peerId for 1..255, so the body's identity is decided by the
                // same number the commands arrive stamped with.
                if (after[i] <= byte.MaxValue)
                {
                    _peerIdBySlot[(byte)after[i]] = after[i];
                    BuildBody((byte)after[i], simulated: true);
                }

                // The contract must be sent BEFORE the first snapshot can apply tile mutations to a
                // map nobody has compared. Queue the connection; the tick publishes once the host's
                // own world build has produced rooms.
                if (connection != null && !_pendingContractPeers.Contains(connection))
                    _pendingContractPeers.Add(connection);
            }
        }

        private void OnClientBroadcast(PfeReplicationBroadcast message, Channel channel)
        {
            if (_client == null || _wire == null) return;

            SimReplicationEnvelope envelope;
            if (!_wire.TryReceive(message.Bytes, out envelope))
            {
                _decodeFailures++;
                return;
            }

            int before = _client.Receiver.AcceptedSnapshotCount;
            try
            {
                _client.Receive(envelope);
                bool accepted = _client.Receiver.AcceptedSnapshotCount > before;

                // The view keeps its own copy of the baseline bytes: SimReplicationClient.Receive
                // returns void, so there is no snapshot to hand to the renderer otherwise.
                if (envelope.Kind == SimReplicationMessageKind.BaselineChunk)
                {
                    SimBaselineChunk chunk =
                        SimReplicationPayloadSerializer.ReadBaselineChunk(envelope.Payload);
                    _baselineView.Add(chunk);
                }

                if (!accepted)
                {
                    // The view's assembly completed but the receiver refused it: do not let stale
                    // bytes from a rejected lifetime be applied by the next accepted snapshot.
                    byte[] discarded;
                    _baselineView.TryTakeAssembly(out discarded);
                    return;
                }

                SimSnapshot snapshot;
                if (envelope.Kind == SimReplicationMessageKind.Snapshot)
                {
                    snapshot = SimSnapshotSerializer.Deserialize(envelope.Payload);
                }
                else
                {
                    byte[] assembled;
                    if (!_baselineView.TryTakeAssembly(out assembled)) return;
                    snapshot = SimSnapshotSerializer.Deserialize(assembled);
                }

                LandMap map = CurrentMap();
                // Host repeats unacknowledged journal events in the next snapshot, so a missing map
                // costs one frame of visibility, not the geometry itself.
                if (map == null) return;

                // A proven foreign map is the one case where applying host state is wrong: every
                // RoomHash addresses a room this client may not have. Every other verdict (no contract
                // yet, local world still building, campaign diverged) must still apply, or a healthy
                // session would freeze at startup.
                if (!PfeWorldContractRules.CanApplyHostState(_worldVerdict))
                {
                    _worldAppliesSkipped++;
                    // Counter only: this fires every snapshot while the verdict is bad, and the
                    // event ring is reserved for things that happen once (see NetForensics.Bump).
                    NetForensics.Bump(NetForensicsLink.SnapshotRefused);
                    return;
                }

                NetForensics.Bump(NetForensicsLink.SnapshotReceived);
                UpdateAdaptiveInterpolation();

                // Applying host state is a SnapshotApplication write, not client prediction: the guard
                // tripwires (HostWriteGuard.CheckRestore) and any authority-derived reads have to see
                // the mirrored context, or a client that mirrors host truth looks exactly like a client
                // that originates it.
                using (SimAuthorityContext.EnterSnapshotApplication())
                {
                    _applier.RefreshRooms(map);
                    _applier.Apply(snapshot);
                }

                // The host's own player plus any other connected remote peers in the snapshot.
                BuildBody(PfeRemoteBodyRules.HostSlot, simulated: false);
                BuildDynamicRemoteBodies(snapshot);
                ApplyBodyStates(snapshot);

                // The local player is a predicted body, not a mirrored one: its position stays its
                // own and is corrected toward host truth, and its health is host truth outright.
                // Runs inside this scope because it is snapshot-driven state, even though it writes
                // no guarded surface today.
                ReconcileLocalPlayer(snapshot);

                // Rounds, thrown objects and mines ride the same room deltas. The room gate inside
                // is the same hash comparison the body pass uses: positions are host pixels, only
                // meaningful in the room the record arrived in.
                _projectiles.Apply(snapshot, CurrentRoomHash());

                // One verbatim sample, once per process. "The peer's rounds draw at the origin" has
                // two completely different causes — a producer that sends the origin, or a consumer
                // that places the record wrongly — and no counter separates them.
                LogFirstProjectile(snapshot, "client");
            }
            catch (Exception ex)
            {
                // A payload that the envelope frame accepted can still be truncated inside its own
                // reader. FishNet invokes handlers from its receive loop; an uncaught throw there
                // aborts the remaining packets on that connection.
                _receiveFailures++;
                _lastError = DescribeException(ex);
            }
        }

        private void OnRemoteConnectionState(NetworkConnection connection, RemoteConnectionStateArgs args)
        {
            if (args.ConnectionState != RemoteConnectionState.Stopped) return;
            if (connection == null) return;

            if (_router == null) return;
            int connectionId = connection.ClientId;
            uint peerId;
            // Resolve BEFORE Unbind: it erases _peerByConnection, so a lookup afterwards always
            // fails and the peer's body survives its own disconnect forever.
            bool bound = _router.TryGetPeer(connectionId, out peerId);
            _router.Unbind(connectionId);

            // A rejoin must receive a fresh contract. Without this the sent-id set remembers the dead
            // connection and the new peer never learns which world it joined.
            _contractSentConnectionIds.Remove(connectionId);
            for (int i = _pendingContractPeers.Count - 1; i >= 0; i--)
            {
                NetworkConnection pending = _pendingContractPeers[i];
                if (pending == null || pending.ClientId == connectionId)
                    _pendingContractPeers.RemoveAt(i);
            }

            if (!bound) return;

            // Remove peer from SimReplicationHost BEFORE destroying the body so BuildPendingBodies
            // does not resurrect the dead peer on the next tick and SimTileJournal trimming resumes.
            _host?.RemovePeer(peerId);

            byte slot;
            if (!PfeRemoteBodyRules.TryRemovalSlot(peerId, _localSlot, out slot)) return;
            RemoveBody(slot);
        }

        private void OnServerConnectionState(ServerConnectionStateArgs args)
        {
            _transportStarted = args.ConnectionState == LocalConnectionState.Started;
        }

        private void OnClientConnectionState(ClientConnectionStateArgs args)
        {
            _transportStarted = args.ConnectionState == LocalConnectionState.Started;
            if (_transportStarted) return;

            _joinSent = false;
            _predictionHistory.Clear();
            _lastSnapshotArrivalTime = -1f;
            _emaSnapshotInterval = 0f;
            _emaSnapshotJitter = 0f;

            // The endpoint goes with the transport. Its IsJoined latch and its host sequence marks
            // describe a session the host has already forgotten; keeping them made a reconnect
            // impossible (see EnsureClient). The baseline assembler goes too — its half-built
            // lifetime belongs to the dead host.
            _client = null;
            _baselineView = new PfeBaselineViewAssembler();

            // A stopped client has no host to replicate from: every display body would stand still
            // forever. Clearing both indexes lets the next accepted snapshot rebuild it lazily.
            RemoveAllBodies();

            // Enemy mirrors outlive a connection only as frozen statues. Handing the units back to
            // their own brains makes the world live again for a single player who kept playing after
            // the host went away, and it is the only state a later rejoin can rebuild from cleanly.
            if (_unitMirror != null) _unitMirror.Reset();

            // The next host we connect to must receive our room again: it never saw the declaration.
            _declaredTransitionRoomId = null;

            // The verdict belongs to the DEAD host. Keeping a WorldMismatch from it would block every
            // snapshot from the next host we connect to.
            _hostContract = null;
            _localContract = null;
            _worldVerdict = PfeWorldVerdict.Unknown;
            _worldReason = "no host yet";
        }

        // ── World lookups ─────────────────────────────────────────────────────────────────

        private LandMap CurrentMap()
        {
            if (_mapBridge == null) _mapBridge = UnityEngine.Object.FindFirstObjectByType<MapBridge>();
            return _mapBridge != null ? _mapBridge.CurrentLandMap : null;
        }

        /// <summary>The room the local player is standing in, resolved from the LIVE world state.
        ///
        /// <para><b>Why <c>LandMap.currentRoom</c> is first.</b> The second two-process play-test
        /// proved that <c>RoomStreamingManager.CurrentRoom</c> is null for the whole initial room:
        /// <c>MapBridge</c> creates the manager at boot (<c>MapBridge.cs:466-472</c>) but only
        /// <c>ActivateRoom</c> writes <c>_presentationRoom</c>, and on the normal boot path the first
        /// writer is a DOOR transition (<c>RoomTransitionManager.cs:828</c>). Both peers reported
        /// <c>no current room to build in</c> for 1055 / 135 attempts, then built their body the
        /// instant the player walked through a door. Sharing that dead lookup with the interest
        /// declaration was the mistake: it had already been silently returning room hash 0.</para>
        ///
        /// <para><c>LandMap.currentRoom</c> is AS3's <c>gg.loc</c>: <c>GameManager.GetCurrentRoom()</c>
        /// returns it, <c>MapBridge</c> spawns the player into it, and <c>CaptureLocalContract()</c>
        /// reads the same map that reported 4 rooms on both machines. It is live from boot and
        /// follows in-land door transitions.</para>
        ///
        /// <para>The later fallbacks are ordered cheapest-and-most-authoritative first and only run
        /// when the map has no room yet. Each records its source so the overlay can name it.</para>
        /// </summary>
        private RoomInstance CurrentRoomInstance()
        {
            LandMap map = CurrentMap();
            if (map != null && map.currentRoom != null)
                return RememberRoom("landMap", map.currentRoom);

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player != null)
            {
                if (player.CurrentRoom != null)
                    return RememberRoom("player.map", player.CurrentRoom);
                if (player.Room != null)
                    return RememberRoom("player.tileQuery", player.Room);
            }

            RoomStreamingManager streaming = UnityEngine.Object.FindFirstObjectByType<RoomStreamingManager>();
            if (streaming != null && streaming.CurrentRoom != null)
                return RememberRoom("streaming", streaming.CurrentRoom);

            _lastRoomSource = "none";
            _lastRoomId = "none";
            return null;
        }

        private RoomInstance RememberRoom(string source, RoomInstance room)
        {
            _lastRoomSource = source;
            _lastRoomId = string.IsNullOrEmpty(room.id) ? "<no id>" : room.id;
            return room;
        }

        private ulong CurrentRoomHash()
        {
            RoomInstance room = CurrentRoomInstance();
            return room != null && !string.IsNullOrEmpty(room.id)
                ? SimSnapshotProjectionRules.RoomKey(room.id)
                : 0UL;
        }

        /// <summary>
        /// Resolve the scene's streaming manager, retrying until it exists. <c>MapBridge</c> creates
        /// it at the END of its boot coroutine, after a multi-second visual build; a one-shot lookup
        /// from <c>EnsureInitialized()</c> would cache null for the whole session. Unity's overloaded
        /// <c>== null</c> also re-arms the lookup after a scene unload destroys the cached object.
        /// </summary>
        private RoomStreamingManager ResolveStreaming()
        {
            if (_streaming == null)
                _streaming = UnityEngine.Object.FindFirstObjectByType<RoomStreamingManager>();
            return _streaming;
        }

        private static bool ActiveRoomsContain(RoomStreamingManager streaming, RoomInstance room)
        {
            foreach (RoomInstance active in streaming.ActiveRooms)
            {
                if (ReferenceEquals(active, room)) return true;
            }
            return false;
        }

        /// <summary>
        /// Put the authoritative boot room into the projector's active-room set.
        ///
        /// <para><b>The third boot-time gap.</b> <c>SimProjectileSnapshotProjector.SimTick()</c>
        /// builds its <c>_rooms</c> list exclusively from <c>RoomStreamingManager.ActiveRooms</c>.
        /// <c>MapBridge.WaitForInitialization</c> CREATES the streaming manager
        /// (<c>MapBridge.cs:466-472</c>) but never calls <c>ActivateRoom</c>; the first writer on the
        /// normal boot path is a DOOR transition. Until then the projector emits a snapshot with
        /// <b>zero room deltas</b> — no units, no projectiles, no loot — while every wire counter
        /// stays perfectly healthy. That is why the second play-test needed a door transition before
        /// anything at all appeared, and why "commands are flowing" and "nobody is visible" were
        /// both true at once.</para>
        ///
        /// <para><b>Why <c>ActivateRoom</c> and not a second room source in the projector.</b> It is
        /// the manager's own designed entry point — the land-transition path already calls exactly
        /// this (<c>MapBridge.cs:1352-1353</c>). It sets <c>isActive</c>, raises OnRoomActivated so
        /// <c>PhysicsWorldService</c> builds the (idempotent) chain geometry, and gives the room a
        /// real lifecycle sequence for <c>SimRoomDelta.LifecycleSequence</c>. A projector that
        /// guessed its own fallback room would emit a delta with lifecycle 0 from a different source
        /// than the tile journal, which is a divergence no offline harness can see.</para>
        ///
        /// <para>Once-only: after boot, <c>RoomTransitionManager</c> owns activation. The guard also
        /// skips the call when something else already activated the room, so this never fights a
        /// transition that won the race.</para>
        /// </summary>
        private void EnsureBootRoomActive()
        {
            if (_bootRoomActivated) return;

            RoomInstance room = CurrentRoomInstance();
            RoomStreamingManager streaming = ResolveStreaming();
            if (room == null || streaming == null) return;

            if (ActiveRoomsContain(streaming, room))
            {
                _bootRoomActivated = true;
                return;
            }

            streaming.ActivateRoom(room);
            _bootRoomActivations++;
            _bootRoomActivated = true;
        }

        /// <summary>
        /// Stamp the local player with the two values the projector needs, and keep them current
        /// across door transitions.
        ///
        /// <para><b>Why the ID matters.</b> <c>CollectUnits()</c> skips every controller without
        /// <c>HasEntityId</c>, and <c>PfeRemoteBodyRules.IsBodyRecord</c> refuses a zero hash. The
        /// shipped player prefab never passes through <c>RoomUnitSpawner.Spawn</c>, so it has
        /// neither, and the host never projects its own avatar. The client's body for slot 0 then
        /// reports <c>state=0 foreign=28</c> forever: 28 real NPC records, none of them the host
        /// player. That was the exact third play-test symptom.</para>
        ///
        /// <para><b>Why the tile query matters.</b> The projector attributes a unit by
        /// <c>ReferenceEquals(controller.Room, room)</c>, and <c>Room</c> is
        /// <c>_tileQuery?.Room</c>. Without a query the player is filtered out of every room even
        /// after it has an id. Rebinding on room-id change keeps it in the delta after a door
        /// transition instead of leaving it attributed to the room that was just deactivated.</para>
        ///
        /// <para><b>Why identity is stamped from the peer id, not from slot 0.</b> A client stamping
        /// <c>player:0</c> would duplicate the host's hash. <see cref="PfeRemoteBodyRules.TryLocalPlayerSlot"/>
        /// returns false until the join accept supplies a real peer id, so an unjoined client stamps
        /// nothing at all rather than the wrong thing.</para>
        /// </summary>
        private void EnsureLocalPlayerNetworkIdentity()
        {
            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            RoomInstance room = CurrentRoomInstance();
            if (player == null || room == null) return;

            byte slot;
            uint peerId = _client != null ? _client.PeerId : 0u;
            if (!PfeRemoteBodyRules.TryLocalPlayerSlot(_config.IsHost, peerId, out slot)) return;

            ulong hash = PfeRemoteBodyRules.LocalPlayerHash(slot);
            if (!player.HasEntityId || _boundPlayerHash != hash)
            {
                player.AssignEntityId(EntityId.CreateForPlayer(slot),
                    new PFE.Core.Ids.EntityLifetime(PfeRemoteBodyRules.BodyGeneration, slot));
                _boundPlayerHash = hash;
                _identityStamps++;
            }

            string roomId = string.IsNullOrEmpty(room.id) ? null : room.id;
            // A scene reload replaces the player object. The new one has no tile query even when the
            // room id did not change, so the rebind must also key on the instance, not only the id.
            if (!ReferenceEquals(_boundPlayer, player)
                || PfeRemoteBodyRules.NeedsRoomRebind(_boundRoomId, roomId))
            {
                player.SetTileQuery(new UnifiedTileQueryService(room));
                _boundPlayer = player;
                _boundRoomId = roomId;
                _roomRebinds++;
            }
        }

        /// <summary>
        /// Readback for "the local PLAYER reached the wire", not just "units reached the wire".
        /// The projector's own <c>ProjectedUnitCount</c> counts NPCs too, so a healthy-looking number
        /// there says nothing about the avatar the peer is waiting for. This counts records carrying
        /// exactly the local player's hash in the projector's last snapshot.
        /// </summary>
        private int CountProjectedLocalPlayers()
        {
            if (_projector == null) return 0;

            SimSnapshot snapshot = _projector.Current;
            if (snapshot.Rooms == null) return 0;

            ulong hash = PfeRemoteBodyRules.LocalPlayerHash(_localSlot);
            int count = 0;
            for (int r = 0; r < snapshot.Rooms.Length; r++)
            {
                SimUnitState[] units = snapshot.Rooms[r].Units;
                if (units == null) continue;

                for (int u = 0; u < units.Length; u++)
                {
                    if (units[u].EntityHash == hash) count++;
                }
            }
            return count;
        }

        /// <summary>
        /// One line, once per process, naming the first transient record this machine saw — its
        /// hash, its position and the room delta it travelled in.
        ///
        /// <para><b>Why a log and not a counter.</b> "The peer's rounds all draw at the origin" has
        /// exactly two causes: the producer puts the origin on the wire, or the consumer places a
        /// correct record wrongly. Every counter on the panel is identical in both cases —
        /// <c>spawned</c> climbs, <c>skipRec</c> stays 0, <c>live</c> looks sane. One verbatim
        /// sample from each end distinguishes them on the first shot of the next run.</para>
        ///
        /// <para><b>Why the room hash is printed with it.</b> The client only draws a record whose
        /// delta names its own room, so a sample from a room the client is not standing in is
        /// expected to be skipped — the pair of numbers says whether that gate is the reason.</para>
        /// </summary>
        private void LogFirstProjectile(SimSnapshot snapshot, string side)
        {
            if (_firstProjectileLogged || snapshot.Rooms == null) return;

            for (int r = 0; r < snapshot.Rooms.Length; r++)
            {
                SimProjectileState[] records = snapshot.Rooms[r].Projectiles;
                if (records == null || records.Length == 0) continue;

                SimProjectileState first = records[0];
                _firstProjectileLogged = true;
                _firstProjectileRoom = snapshot.Rooms[r].RoomHash;
                _firstProjectilePx = first.Px;
                _firstProjectilePy = first.Py;

                NetForensics.Mark(NetForensicsLink.ProjectileCaptured, Time.unscaledTime,
                    first.EntityHash, snapshot.Rooms[r].RoomHash, 0, side);

                Debug.Log("[PfeNet] " + side + " first transient " + first +
                    " room=0x" + snapshot.Rooms[r].RoomHash.ToString("X16") +
                    " (record px are world pixels; the display draws at px/100 Unity units)");
                return;
            }
        }

        /// <summary>
        /// Name the FIRST broken link in the projection chain. A panel full of zeroes is unreadable in
        /// a play-test; one word says whether to look at <c>SimTickRegistrar</c>, the streaming
        /// manager's boot timing, the player's entity id, or the room attribution.
        /// </summary>
        private PfeRemoteBodyRules.ProjectionFault CurrentProjectionFault()
        {
            if (_projector == null)
                return PfeRemoteBodyRules.ProjectionFault.NoStreamingManager;

            return PfeRemoteBodyRules.ClassifyProjection(
                _projector.HasStreaming,
                _projector.ActiveRoomCount,
                _projector.IdentifiedUnitCount,
                _projector.ProjectedUnitCount);
        }

        /// <summary>How many graph steps count as "adjacent". One: a peer needs the room it is in and
        /// the rooms it can step into. Two would pull in every room the player could reach in two
        /// doorways, which is most of a land and defeats the point.</summary>
        private const int InterestHops = 1;

        /// <summary>How many ticks the client keeps retrying a graph-backed interest declaration
        /// before it settles for what it has. 300 ticks is ten seconds at 30 Hz — far longer than the
        /// world build takes, and short enough that a genuinely roomless scene stops re-sending.</summary>
        private const int InterestRetryLimit = 300;

        /// <summary>
        /// The set of rooms this peer needs, as a graph expansion from the room it stands in.
        ///
        /// <para><b>Why this is not "every room in the land".</b> That is what it used to be, and it
        /// meant the per-peer interest filter never filtered anything: every snapshot carried a delta
        /// for every active room, including all of their units, projectiles, drops and door states.
        /// The cost is not the filter, it is the bandwidth — a 30-unit room is roughly 4.4 KB of
        /// records per snapshot, and a land with three active rooms therefore cost about 13 KB per
        /// snapshot per peer, i.e. 200 KB/s at 15 Hz. Narrowing the declared set to the rooms a peer
        /// can actually see is the single largest bandwidth win available without touching the wire
        /// format.</para>
        ///
        /// <para><b>Why a zero local hash still declares nothing.</b> Zero means "between rooms" — a
        /// state the protocol treats as legal. Declaring the whole land for it would undo the
        /// narrowing exactly when the player is in a doorway; declaring nothing is also wrong,
        /// because the peer would receive no deltas at all. So the caller keeps its previous
        /// declaration until the player lands in a room, which is what
        /// <see cref="PublishLocalRoomTransition"/> and the interest update already do.</para>
        /// </summary>
        private SimPeerInterest BuildInterest(ulong localHash)
        {
            SimRoomInterestGraph graph = InterestGraph();
            _interestScratch.Clear();

            if (graph == null || localHash == 0UL)
            {
                return new SimPeerInterest(localHash, null);
            }

            int declared = graph.ExpandInto(localHash, InterestHops, _interestScratch);
            if (declared == 0)
            {
                // The local room is not in the graph: a prob room (registered outside the land map),
                // or a room the land lookup has not produced yet. Falling back to the local room
                // alone keeps the one room the player is actually standing in; declaring nothing
                // would freeze the peer's whole world.
                _interestScratch.Add(localHash);
                declared = 1;
            }

            _interestRoomsDeclared = declared;
            return new SimPeerInterest(localHash, _interestScratch);
        }

        /// <summary>
        /// The room-adjacency graph for the live land, cached against the map's identity and shape.
        ///
        /// <para><b>Where the edges come from.</b> Two sources, deliberately. Authored doors are the
        /// real connectivity (<c>DoorInstance.targetRoomPosition</c> names the room the door leads
        /// to), and they are added in BOTH directions because a door is authored on one side of a
        /// pair. Land-grid neighbours are added on top: a room can also be entered through a land
        /// edge or a Z-layer transition, neither of which authors a door, and a peer that arrives
        /// that way must already be receiving the room's deltas or its first frames there are
        /// empty.</para>
        ///
        /// <para><b>Why the cache key is (map, rooms, doors).</b> The same dirty-check the world
        /// applier uses: a room streaming in changes the room count, a door being carved changes the
        /// door count, and a land rebuild changes the map instance. Nothing else can change the
        /// graph, so the steady-state cost is three comparisons.</para>
        /// </summary>
        private SimRoomInterestGraph InterestGraph()
        {
            LandMap map = CurrentMap();
            if (map == null) return null;

            int roomCount = 0;
            int doorCount = 0;
            foreach (RoomInstance room in map.GetAllRooms())
            {
                if (room == null || string.IsNullOrEmpty(room.id)) continue;
                roomCount++;
                doorCount += room.doors != null ? room.doors.Count : 0;
            }

            if (roomCount == 0) return null;

            if (_interestGraph != null
                && ReferenceEquals(map, _interestGraphMap)
                && roomCount == _interestGraphRooms
                && doorCount == _interestGraphDoors)
            {
                return _interestGraph;
            }

            var rooms = new List<RoomInstance>(roomCount);
            var indexByLandPosition = new Dictionary<Vector3Int, int>(roomCount);
            foreach (RoomInstance room in map.GetAllRooms())
            {
                if (room == null || string.IsNullOrEmpty(room.id)) continue;
                int index = rooms.Count;
                rooms.Add(room);
                // First wins. Two rooms claiming one land position is a broken land, which the world
                // contract reports; this table must stay total regardless.
                if (!indexByLandPosition.ContainsKey(room.landPosition))
                {
                    indexByLandPosition.Add(room.landPosition, index);
                }
            }

            var hashes = new ulong[rooms.Count];
            for (int i = 0; i < rooms.Count; i++)
            {
                hashes[i] = SimSnapshotProjectionRules.RoomKey(rooms[i].id);
            }

            var edgeFrom = new List<int>(doorCount * 2 + rooms.Count * 4);
            var edgeTo = new List<int>(doorCount * 2 + rooms.Count * 4);

            for (int i = 0; i < rooms.Count; i++)
            {
                List<DoorInstance> doors = rooms[i].doors;
                if (doors != null)
                {
                    for (int d = 0; d < doors.Count; d++)
                    {
                        DoorInstance door = doors[d];
                        if (door == null) continue;
                        int target;
                        if (!indexByLandPosition.TryGetValue(door.targetRoomPosition, out target)) continue;
                        AddEdge(edgeFrom, edgeTo, i, target);
                    }
                }

                Vector3Int position = rooms[i].landPosition;
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x + 1, position.y, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x - 1, position.y, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x, position.y + 1, position.z);
                AddGridEdge(indexByLandPosition, edgeFrom, edgeTo, i, position.x, position.y - 1, position.z);
            }

            _interestGraph = SimRoomInterestGraph.Build(
                hashes, edgeFrom.ToArray(), edgeTo.ToArray());
            _interestGraphMap = map;
            _interestGraphRooms = roomCount;
            _interestGraphDoors = doorCount;
            _interestBuilds++;

            return _interestGraph;
        }

        /// <summary>Add both directions of one doorway. A door is authored on one side of a pair, so
        /// a one-way edge would let a peer see into the room it is about to enter but not the room it
        /// just left — which is exactly the frame the transition lands on.</summary>
        private static void AddEdge(List<int> from, List<int> to, int a, int b)
        {
            if (a == b) return;
            from.Add(a);
            to.Add(b);
            from.Add(b);
            to.Add(a);
        }

        private static void AddGridEdge(
            Dictionary<Vector3Int, int> indexByLandPosition,
            List<int> from, List<int> to, int source, int x, int y, int z)
        {
            int target;
            if (!indexByLandPosition.TryGetValue(new Vector3Int(x, y, z), out target)) return;
            AddEdge(from, to, source, target);
        }

        private static bool Contains(uint[] values, uint value)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == value) return true;
            }
            return false;
        }

        private void OnDestroy()
        {
            // Deregister from the debug panel. Guarded on the registration rather than on
            // `_initialized`, so a session that is destroyed twice cannot drive the counter negative
            // and leave the tab claiming a live session with no owner.
            if (_panelRegistered)
            {
                _panelRegistered = false;
                PFE.Core.Scripting.NetReplicationDebugPanel.Release();
                NetForensics.Mark(NetForensicsLink.SessionEnd, Time.unscaledTime);
            }

            if (_loop != null) _loop.Unregister(this);
            RemoveAllBodies();
            if (_unitMirror != null) _unitMirror.Reset();
            SimInteractCommandLatch.Reset();

            WorldItemPickup.OnReplicatedPickupRequested = null;
            PlayerInventory.ReplicatedDropHandler = null;
            MapBridge.IsClientMultiplayer = null;
            MapBridge.OnHostLandExpanded = null;
            MapBridge.OnHostLandTransitionStarted = null;
            if (_visualController != null)
            {
                _visualController.ShouldKeepRoomSimulatingInBackground = null;
                _visualController.ClearAllBackgroundRoomSimulations();
            }
            _hostBackgroundRooms.Clear();
            _predictionHistory.Clear();
            // A client session that dies (return to title, process exit) leaves the process in the
            // single-player default; the next game's GameLifetimeScope re-pushes Host at build, and
            // this covers the gap before it.
            if (_config != null && !_config.IsHost)
            {
                SimAuthorityContext.SetPeerRole(SimPeerRole.Host);
            }
            if (_manager == null) return;
            if (_manager.ServerManager != null)
            {
                _manager.ServerManager.OnRemoteConnectionState -= OnRemoteConnectionState;
                _manager.ServerManager.OnServerConnectionState -= OnServerConnectionState;
                // The broadcast registration is a delegate held by the NetworkManager, which lives on
                // a DontDestroyOnLoad object and therefore OUTLIVES this session. Leaving it bound
                // kept a destroyed session receiving packets — and, worse, kept the port in use so the
                // next game's host could not bind it.
                _manager.ServerManager.UnregisterBroadcast<PfeReplicationBroadcast>(OnServerBroadcast);
                if (_config != null && _config.IsHost)
                {
                    _manager.ServerManager.StopConnection(true);
                }
            }
            if (_manager.ClientManager != null)
            {
                _manager.ClientManager.UnregisterBroadcast<PfeReplicationBroadcast>(OnClientBroadcast);
                _manager.ClientManager.UnregisterBroadcast<PfeWorldContractBroadcast>(OnClientWorldContract);
                _manager.ClientManager.OnClientConnectionState -= OnClientConnectionState;
                if (_config != null && !_config.IsHost)
                {
                    _manager.ClientManager.StopConnection();
                }
            }
        }

        // ── Owner play-test panel ────────────────────────────────────────────────────────

        /// <summary>
        /// Publish the panel's rows, and draw the floating box only if the debug overlay's Net tab
        /// has asked for it.
        ///
        /// <para><b>Why the rows are rebuilt on a timer rather than per pass.</b> IMGUI runs
        /// <c>OnGUI</c> at least twice per frame — once for Layout, once for Repaint — and the panel
        /// is ~40 rows of concatenated counters. Rebuilding that text on every pass allocated a few
        /// thousand strings a second for a panel nobody reads at 60 Hz, so the text is rebuilt at
        /// <see cref="OverlayRebuildSeconds"/> and handed to the tab from the cache in between. The
        /// strings are the only cached state: every value is re-read on each rebuild, so a counter
        /// that moves still shows up within a quarter second.</para>
        /// </summary>
        private void OnGUI()
        {
            if (_config == null || _config.Role == PfeNetRole.Off) return;

            // Rows are pumped here AND from Update, because OnGUI does not run under
            // -nographics. A headless player that only pumped here would publish nothing, and
            // every netcheck phase would time out against a perfectly healthy session.
            PumpOverlayRows();

            // The box is opt-in from the Net tab. Without it, nothing is drawn here at all — the
            // tab is the surface, and a permanent box in the corner of a play-test is noise that
            // also hides whatever is under it.
            if (!PFE.Core.Scripting.NetReplicationDebugPanel.DrawOverlay) return;

            GUI.Box(new Rect(8f, 8f, 460f, _overlayHeight), GUIContent.none);
            GUILayout.BeginArea(new Rect(18f, 14f, 440f, _overlayHeight - 14f));
            for (int i = 0; i < _overlayLines.Count; i++) GUILayout.Label(_overlayLines[i]);
            GUILayout.EndArea();
        }

        /// <summary>
        /// Rebuild the rows published to the Net tab, if the rebuild interval has elapsed.
        ///
        /// <para><b>Called from both <c>Update</c> and <c>OnGUI</c>, and that is the fix for a
        /// real fault.</b> The rebuild used to live inside <c>OnGUI</c>, which Unity does not
        /// call under <c>-batchmode -nographics</c> - so a headless player published zero rows,
        /// and every harness phase that waits on a readback timed out against a session that was
        /// working. <c>Update</c> runs in both modes; the rebuild timer makes the second caller
        /// free rather than double work.</para>
        /// </summary>
        void PumpOverlayRows()
        {
            if (_config == null || _config.Role == PfeNetRole.Off) return;

            float now = Time.unscaledTime;
            if (now < _overlayNextRebuild) return;

            _overlayNextRebuild = now + OverlayRebuildSeconds;
            _overlayLines.Clear();

            // Summary rows + three world-contract rows + three projection rows + two transition
            // rows + one projectile row + one row per live body. A fixed box would clip the last
            // body exactly when there are several peers.
            _overlayHeight = 286f + 54f + 54f + 60f + 36f + 18f + 36f + 18f + 54f + _bodies.Count * 18f;
            _overlayLines.Add("<b>PFE replication</b>  ·  protocol v" +
                SimReplicationProtocolRules.CurrentProtocolVersion);
            _overlayLines.Add(_config.IsHost
                ? "HOST  port " + _config.Port + "  ·  start=" + _started
                : "CLIENT " + _config.Address + ":" + _config.Port + "  ·  start=" + _started);
            _overlayLines.Add("initialized=" + _initialized + "  transport=" + _transportStarted +
                "  ticks=" + _tickCount + "  deadScope=" + _staleScopeFrames);
            _overlayLines.Add("source=" + _launchSource + "  menuPending=" +
                (PfeNetLaunchData.HasPending ? "yes" : "no"));
            // Which of the four room lookups is live on THIS machine. "room=none source=none" is
            // the single line that would have made both failed play-tests diagnosable in one glance.
            _overlayLines.Add("room=" + _lastRoomId + "  source=" + _lastRoomSource);
            // The F-12 readbacks: a wire that is green while projUnits=0 or localProj=0 is exactly
            // the boot-room / identity failure that three play-tests could not localise from the
            // transport counters alone.
            _overlayLines.Add("localPlayer=" + _localSlot + "  stamps=" + _identityStamps +
                "  rebinds=" + _roomRebinds + "  bootAct=" + _bootRoomActivations);
            _overlayLines.Add("projUnits=" + (_projector != null ? _projector.ProjectedUnitCount : 0) +
                "  projPlayers=" + (_projector != null ? _projector.ProjectedPlayerUnitCount : 0) +
                "  localProj=" + _projectedLocalPlayers + "  roomSkip=" + _skippedForeignRooms +
                "  projRemoved=" + (_projector != null ? _projector.RemovedUnitCount : 0));
            // Zero in every projection counter is not a diagnosis. These six readbacks separate
            // "producer never ticked", "producer cached a null streaming manager", "no active room",
            // "no unit carried an id" and "units could not be attributed to a room".
            _overlayLines.Add("projTick=" + (_projector != null ? _projector.ProjectionCount : 0) +
                "  rooms=" + (_projector != null ? _projector.ActiveRoomCount : 0) +
                "  stream=" + (_projector != null && _projector.HasStreaming ? "yes" : "no") +
                "  live=" + (_projector != null ? _projector.LiveUnitViewCount : 0) +
                "  sync=" + (_projector != null ? _projector.SyncedUnitCount : 0) +
                "  noId=" + (_projector != null ? _projector.SkippedUnitCount : 0) +
                // `worldSlots` is the count of SIM RECORDS, not of units: a motored unit holds a
                // controller slot AND a motor slot, so the number runs at roughly twice the unit
                // count and `worldSlots > id` is the ordinary state — NOT a stamping fault. Read
                // as one, it cost a whole review round: `slots=16 id=8` was called "half the units
                // unstamped" while `live=7 sync=7 noId=0` on the same line said every live unit had
                // been stamped. The sound stamping test is `noId` beside `sync`, because
                // `live = sync + noId` — a unit the sync pass could not stamp is counted there and
                // nowhere else. `worldSlots` is kept only as context for the other question, "is
                // the shared world holding my units at all".
                "  worldSlots=" + (_projector != null ? _projector.WorldSlotCount : 0) +
                "  id=" + (_projector != null ? _projector.IdentifiedUnitCount : 0) +
                "  unattr=" + (_projector != null ? _projector.UnattributedUnitCount : 0) +
                // A count cannot answer "is the missing unit the peer body?" — and that question
                // decides whether the host ever sends a peer its own record back. Named only when
                // non-zero so a healthy projection adds nothing to the line.
                (_projector != null && _projector.UnattributedUnitCount > 0
                    ? "(0x" + _projector.UnattributedUnitHash.ToString("X16") +
                      " slot=" + _projector.UnattributedUnitSlot +
                      " room=" + _projector.UnattributedUnitRoomKey + ")"
                    : "") +
                "  fault=" + CurrentProjectionFault());

            // The identity-allocation readbacks. `live=7 id=2` says five units are anonymous; these
            // four numbers say WHY: `collisions` is an id already held by another record (the
            // deterministic room-spawn ids collide on a re-populated room, and the second occupant
            // is refused), `derived` is an id minted at runtime because the placement carried none,
            // `tracked` is how many records hold an id at all. None of them were on the panel, so a
            // session where five units silently never got an identity looked like a projector bug.
            _overlayLines.Add("ids tracked=" + RuntimeEntityIdContext.TrackedIdCount +
                "  registered=" + RuntimeEntityIdContext.RegisteredCount +
                "  derived=" + RuntimeEntityIdContext.DerivedIdCount +
                "  collisions=" + RuntimeEntityIdContext.CollisionCount +
                "  recycled=" + RuntimeEntityIdContext.RecycledIdCount);
            // The projectile readbacks, one row: play-test #7's missing client rounds. captured names
            // what left the host; skippedNoId names rounds the registry walk dropped as anonymous (a
            // hash-0 record is malformed on arrival, so one is a round no client can ever draw);
            // skippedNoRoom names rounds no active room claimed. Without these, "host says shots=3,
            // client sees nothing" is undiagnosable from the panel.
            _overlayLines.Add("projCaptured=" + (_projector != null ? _projector.ProjectedProjectileCount : 0) +
                "  projSkippedNoId=" + (_projector != null ? _projector.SkippedNoIdProjectileCount : 0) +
                "  projSkippedNoRoom=" + (_projector != null ? _projector.UnattributedProjectileCount : 0));

            if (_wire != null)
                _overlayLines.Add("wire sent=" + _wire.SentCount + "  undelivered=" + _wire.UndeliveredCount +
                    "  last=" + (_wire.LastUndeliveredKind ?? "-"));

            if (_config.IsHost && _host != null)
            {
                _overlayLines.Add("peers=" + _host.JoinedPeerCount + "  bound=" + _boundPeers +
                    "  snapshots=" + _host.SentSnapshotCount +
                    "  chunks=" + _host.SentBaselineChunkCount);
                _overlayLines.Add("acks=" + _host.AppliedAckCount + "  journal=" + _host.JournalCount +
                    "  refused=" + _host.RejectedEnvelopeCount);
                _overlayLines.Add("commands accepted=" + _host.AcceptedCommandBatchCount +
                    "  refused=" + _host.RejectedCommandBatchCount);
                _overlayLines.Add("sink batches=" + _sink.AppliedBatches +
                    "  commands=" + _sink.AppliedCommands +
                    "  slots=" + _sink.KnownSlotCount);
                // The loot-sync readbacks: a peer press the host declined is visible HERE, with the
                // first broken link named, instead of reading as "the client pressed and nothing
                // happened".
                _overlayLines.Add("interacts applied=" + (_interactSink != null ? _interactSink.AppliedOpens : 0) +
                    "  refused=" + (_interactSink != null ? _interactSink.RefusedOpens : 0));
                // The door-sync readbacks: a peer's door press the host declined is visible HERE, with
                // the first broken link named, instead of reading as "the client pressed E and the
                // door ignored her".
                _overlayLines.Add("doors applied=" + (_interactSink != null ? _interactSink.AppliedDoorToggles : 0) +
                    "  refused=" + (_interactSink != null ? _interactSink.RefusedDoorToggles : 0));
                _overlayLines.Add("interactRefusal: " +
                    (_interactSink != null ? _interactSink.LastRefusal : "no sink"));
            }
            else if (_client != null)
            {
                _overlayLines.Add("joined=" + _client.IsJoined + "  peer=" + _client.PeerId +
                    "  session=" + _client.SessionId);
                _overlayLines.Add("snapshots=" + _client.Receiver.AcceptedSnapshotCount +
                    "  acks=" + _client.AcksSent + "  chunks=" + _client.BaselineChunksReceived +
                    "  baselines=" + _client.AssembledBaselineCount);
                _overlayLines.Add("command batches=" + _client.CommandBatchesSent +
                    "  commands=" + _client.CommandsSent +
                    "  refused=" + _client.RejectedCommandSendCount);
                _overlayLines.Add("tiles=" + _applier.AppliedCells +
                    "  rebuilds=" + _applier.RebuildCount +
                    "  unknownRoom=" + _applier.SkippedUnknownRoom +
                    "  rooms=" + _applier.KnownRoomCount +
                    "  badHash=0x" + _applier.LastUnknownRoomHash.ToString("X16"));
                // The loot-sync readbacks: the client's half of "containers drop loot for both".
                // spawned stays 0 after a host-opened chest means the drop set never landed here;
                // unknownContent > 0 means the two builds carry different item tables.
                _overlayLines.Add("drops spawned=" + _applier.SpawnedReplicatedDrops +
                    "  removed=" + _applier.RemovedReplicatedDrops +
                    "  updated=" + _applier.UpdatedReplicatedDrops +
                    "  unknownContent=" + _applier.SkippedUnknownDropContent +
                    "  badSet=" + _applier.RefusedMalformedDropSets);
                // The door-sync readbacks: a host-toggled door must move applied on every peer in the
                // room; noPresenter>0 means the state landed on the record but the visuals were not
                // built here (a presentation lag the next rebuild clears).
                _overlayLines.Add("doorStates applied=" + _applier.AppliedDoorStates +
                    "  noPresenter=" + _applier.SkippedDoorNoPresenter +
                    "  unknownObject=" + _applier.SkippedUnknownObject);
                // The enemy-replication readbacks. `mirroring` climbing to the room's population is
                // the whole feature working; `noUnit` staying high means the host reports hashes this
                // machine never spawned (a world or content divergence, not packet loss); `stale` and
                // `deadReg` are the guards turning away out-of-order records and are expected to move
                // under lossy delivery. `rebuilds` climbing in a quiet room means units are churning.
                if (_unitMirror != null)
                {
                    _overlayLines.Add("units applied=" + _unitMirror.Applied +
                        "  mirroring=" + _unitMirror.MirroringCount +
                        // Beside `mirroring` because it is the same story and must be read as a
                        // pair: `mirroring=N motor=N` means every mirrored unit's motor stood
                        // down, while `motor=0` beside a non-zero `mirroring` is the flicker —
                        // the motor is still integrating the body the snapshot owns.
                        "  motor=" + _unitMirror.MotorStopped +
                        "  noUnit=" + _unitMirror.SkippedNoUnit +
                        "  stale=" + _unitMirror.SkippedStale +
                        "  deadReg=" + _unitMirror.SkippedDeadRegression +
                        "  self=" + _unitMirror.SkippedLocalPlayer +
                        // A peer's player record is the body channel's, not the mirror's. Printed
                        // next to `noUnit` so the two can never again be confused: `noUnit` is a
                        // unit this machine should have had; `peerPlayer` is one it never should.
                        "  peerPlayer=" + _unitMirror.SkippedRemotePlayer +
                        // `hides` is CUMULATIVE — one per unit that ever went hidden — so
                        // `hides=26` beside `mirroring=32` is room churn, not 26 units stuck
                        // invisible, and reading it as a current count sent a review looking for a
                        // stuck visibility flag that was never there. `hiddenNow` is the count
                        // that answers "why can I not see the enemies".
                        "  hides=" + _unitMirror.Hidden +
                        "  hiddenNow=" + _unitMirror.HiddenNow +
                        "  removed=" + _unitMirror.Removed +
                        // The two diagnoses a flipping sprite cannot tell apart: a non-zero
                        // `facingContest` is a LOCAL writer undoing the snapshot (a wiring fault),
                        // a zero one with a visibly flipping sprite is the host oscillating the
                        // facing (a producer fault). See PfeUnitMirror.FacingContested.
                        "  facingContest=" + _unitMirror.FacingContested +
                        "  remUnknown=" + _unitMirror.RemovedUnknown +
                        "  rebuilds=" + _unitMirror.IndexRebuilds +
                        // `views=-1` is the mirror having no live-view registry at all — every host
                        // record is then unresolvable and no NPC can ever be mirrored, which is a
                        // completely different fault from a hash mismatch (`noUnit` climbing with
                        // `views` healthy). `known` is the index the mirror actually built.
                        "  views=" + (_unitMirror.HasViewRegistry ? _unitMirror.ViewCount : -1) +
                        "  known=" + _unitMirror.KnownUnitCount);
                }
                // The local-player correction. `samples` must climb every snapshot the player is in
                // the room the host put it in; `snaps` should be ~0 in steady play and 1 per room
                // transition; `err` is the distance the correction is working on.
                _overlayLines.Add("reconcile samples=" + _reconcileSamples +
                    "  smooth=" + _reconcileSmooth +
                    "  snaps=" + _reconcileSnaps +
                    "  ignored=" + _reconcileIgnored +
                    "  err=" + _reconcileErrorPixels.ToString("F1") + "px");
                _overlayLines.Add("interest rooms=" + _interestRoomsDeclared +
                    "  builds=" + _interestBuilds +
                    "  retries=" + _interestRetries);
                _overlayLines.Add("rejects env=" + _client.RejectedEnvelopeCount +
                    "  snap=" + _client.RejectedSnapshotCount +
                    "  join=" + _client.LastJoinRejectReason);
            }

            // A body that was never built, never driven, or never placed must be visible here.
            // Wire/host/client counters alone say "nothing wrong" for all three.
            _overlayLines.Add("bodies built=" + _bodiesBuilt + "  failed=" + _bodyFailures +
                "  removed=" + _bodiesRemoved + "  live=" + _bodies.Count +
                "  indexed=" + _bodyBySlot.Count);
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null) continue;
                _overlayLines.Add("  slot " + body.Slot + (body.IsSimulated ? " sim" : " view") +
                    " cmd=" + body.AppliedCommands + " state=" + body.AppliedStates +
                    " anim=" + body.AnimStatesApplied +
                    // `frames` is the animation's own proof of life: `anim` counts poses that
                    // took, which a single frozen frame also does. Zero here beside a healthy
                    // `anim` is a still image, and it names the producer as the owner.
                    " frames=" + body.AnimFrameChanges +
                    // `samples` is counted on ENTRY to ApplyState, so unlike the three above it is
                    // meaningful for a simulated body too — those return before their counters are
                    // reachable and therefore always read 0 on the host. `face` is drawn/recorded
                    // facing: equal and wrong means the rule is wrong, drawn 1 beside recorded -1
                    // means the mirror never ran, and `(no unit)` means there is no record to read —
                    // a VIEW body has none, and printing its absent 0 as a facing was a lie.
                    " samples=" + body.StateSamples +
                    " face=" + body.RootFacing + "/" + body.RecordFacing +
                    (body.HasUnit ? "" : "(no unit)") +
                    (body.WeaponView != null
                        ? " wpn=" + body.WeaponView.CurrentHash.ToString("X4") +
                          " sprites=" + body.WeaponView.SpriteChanges +
                          // The fire clip. `fire` is clips this gun has been told to play and
                          // `shoot` is frames of clip still to draw: a trigger held on the other
                          // machine with `fire=0` here is the signal never arriving, and
                          // `fire>0` with a motionless gun is the clip not being drawn.
                          " fire=" + body.WeaponView.FireTriggers +
                          " shoot=" + body.WeaponView.ShootFramesRemaining
                        : "") +
                    (body.IsSimulated
                        ? " mount=" + (body.IsWeaponArmed ? "armed" : "none") +
                          " trig=" + (body.WeaponTriggerHeld ? "1" : "0") +
                          " shots=" + body.WeaponShotsFired +
                          // The aim pair. `aimCmd` is what the peer's newest command carried,
                          // `aimUse` is what the mount was pointed with; a `aimUse` pinned at 0
                          // while `aimCmd` swings is the "my rounds always fly right" fault.
                          " aimCmd=" + body.LastCommandAimDegrees.ToString("F0") +
                          " aimUse=" + body.LastMountedAimDegrees.ToString("F0")
                        : "") +
                    " stale=" + body.SkippedStaleCommands +
                    " foreign=" + body.SkippedForeignStates);
            }
            _overlayLines.Add("bodyError: " + _lastBodyError);

            // The slice-3 readbacks: a firefight in view must move spawned/updated on the client,
            // and a round that impacted on the host must move destroyed. stale>0 is expected under
            // lossy delivery (out-of-order snapshots); live>0 long after the fight ended is a ghost.
            if (_projectiles != null)
            {
                _overlayLines.Add("projView spawned=" + _projectiles.Spawned +
                    "  updated=" + _projectiles.Updated +
                    "  destroyed=" + _projectiles.Destroyed +
                    // `held` is the control for `destroyed`: a view that missed a snapshot but
                    // survived the grace budget. If rounds still vanish while `held` stays 0, the
                    // sweep is not what kills them and the budget is not the fix.
                    "  held=" + _projectiles.GraceHeld +
                    "  live=" + _projectiles.LiveCount +
                    // The client's fire-animation routing, read as a pair with the gun's own
                    // `fire=` on the body line: `routed` climbing means rounds are resolving to a
                    // peer body and its gun is being told to fire. `unowned` is a round with no
                    // launcher (a producer with no damage context); `unknown` is one whose
                    // launcher names no body here (an NPC, or a hash divergence). Both look like
                    // "the gun does not animate" on screen and are different faults.
                    "  routed=" + _roundsRoutedToGun +
                    "  unowned=" + _projectiles.RoundSpawnedAnonymous +
                    "  unknown=" + _roundsFromUnknownLauncher +
                    "  stale=" + _projectiles.RejectedStale +
                    "  skipRoom=" + _projectiles.SkippedForeignRoom +
                    "  skipRec=" + _projectiles.SkippedUndisplayable +
                    "  noDef=" + _projectiles.UnresolvedDefinitions +
                    // The first transient record this machine accepted, verbatim: the wire pixel
                    // and the room it arrived in. A round drawn at the origin is either a producer
                    // sending the origin or a consumer placing it wrong, and this one sample
                    // separates the two without a debugger. `catalog` is the weapon index the
                    // projectile art and the peer's gun both resolve through — 0 on a machine that
                    // should hold a few hundred means the Resources scan ran before the folder was
                    // available.
                    "  first=" + (_firstProjectileLogged
                        ? "(" + _firstProjectilePx.ToString("F0") + "," + _firstProjectilePy.ToString("F0") +
                          ")@0x" + _firstProjectileRoom.ToString("X4")
                        : "none") +
                    "  catalog=" + PfeRemoteWeaponCatalog.Count);
            }

            // The room-transition readbacks: sent>0 with applied=0 on the host names the broken
            // link (receive, admission or room lookup) instead of "the peer moved and nothing
            // followed". refused>0 means the Wave 2B bounds gate turned a declaration away — the
            // named room was unknown or the arrival position sat outside that room's bounds, which
            // is a world mismatch or a corrupted packet, not a lost one. transitionError names the
            // exact reason and the offending coordinates.
            _overlayLines.Add("roomTx sent=" + _roomTransitionsSent +
                "  applied=" + _roomTransitionsApplied +
                "  relocated=" + _roomRelocations +
                "  refused=" + _roomTransitionRefused +
                "  unknownRoom=" + _roomTransitionUnknownRooms);
            _overlayLines.Add("transitionError: " + _lastTransitionError);

            // The content-id readbacks. Both sides print these, so one dump comparison says which
            // side's interned tables are wrong instead of leaving it ambiguous: `wpn=0000` on the
            // host and `noDef` on the client are BOTH explainable by either side's table being
            // empty, and the counts are the only thing that separates them. `retries` is how often
            // a table was built before the content load and rejected — a non-zero value beside a
            // non-zero count is the race that used to poison the session silently.
            _overlayLines.Add("intern weapons=" + PFE.Core.ContentInternContext.Weapons.Count +
                "  units=" + PFE.Core.ContentInternContext.Units.Count +
                "  retries=" + PFE.Core.ContentInternContext.EmptyBuilds +
                "  loot=" + PFE.Sim.State.SimLootHashContext.Count +
                "  lootRetries=" + PFE.Sim.State.SimLootHashContext.EmptyBuilds +
                "  catalog=" + PfeRemoteWeaponCatalog.Count);

            // The contract is the only thing that can say "these two processes are in different
            // worlds". Wire and host counters stay healthy in exactly that case.
            _overlayLines.Add("world=" + PfeWorldContractRules.Describe(_worldVerdict) +
                "  localRooms=" + RoomCount(_localContract) +
                "  hostRooms=" + RoomCount(_hostContract));
            _overlayLines.Add("world contract rx=" + _worldContractsReceived +
                "  tx=" + _worldContractsSent + "  bad=" + _worldContractErrors +
                "  blocked=" + _worldAppliesSkipped);
            _overlayLines.Add("worldReason: " + _worldReason);

            _overlayLines.Add("decodeFail=" + _decodeFailures + "  recvFail=" + _receiveFailures +
                "  recvRefused=" + _receiveRefusals);
            _overlayLines.Add("error: " + _lastError);
            _overlayLines.Add("args: -pfe-net-host | -pfe-net-client [-pfe-net-address A] " +
                "[-pfe-net-port P] [-pfe-net-nonce N]");

            // Hand the fresh rows to the debug overlay's Net tab. Copied once per rebuild
            // (4 Hz), not per OnGUI pass: the tab is an IMGUI surface too, and reading a
            // shared list from two OnGUI callbacks would need a lock to be safe.
            PFE.Core.Scripting.NetReplicationDebugPanel.Publish(_overlayLines);
        }
    }
}
