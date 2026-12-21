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

        internal PfeNetConfig _config;
        internal NetworkManager _manager;
        internal PfeReplicationRouter _router;
        internal PfeFishNetWire _wire;
        /// <summary>
        /// The simulated WAN, or <c>null</c> when the run asked for none. Kept beside the transport
        /// rather than replacing it: the transport owns the counters, the decode and the channel
        /// routing, and the injector is only a stand-in network in front of them.
        /// </summary>
        internal PfeFaultInjectingWire _wireFault;
        internal PfeRemoteCommandSink _sink;
        internal PfeReplicationWorldApplier _applier;
        internal PfeInteractSink _interactSink;
        internal PfeRemoteProjectileDisplay _projectiles;
        internal PfeUnitMirror _unitMirror;
        private UnitViewRegistry _unitViews;
        internal SimReplicationHost _host;
        internal SimReplicationClient _client;

        /// <summary>
        /// The nonce this client process presents on join. Minted once at configure time and bumped
        /// on every reconnect: the host keys its duplicate-join guard on the nonce, so a rejoin that
        /// reused the old one would be refused as a duplicate connection for the rest of the session.
        /// </summary>
        private ulong _clientNonce;
        internal SimLoop _loop;
        internal MapBridge _mapBridge;
        private RoomVisualController _visualController;
        internal PFE.Core.Rng.IWorldSeed _worldSeed;

        internal readonly List<PfeRemoteBody> _bodies = new List<PfeRemoteBody>(4);
        internal readonly Dictionary<byte, PfeRemoteBody> _bodyBySlot = new Dictionary<byte, PfeRemoteBody>();
        private readonly Dictionary<byte, uint> _peerIdBySlot = new Dictionary<byte, uint>();
        internal readonly HashSet<RoomInstance> _hostBackgroundRooms = new HashSet<RoomInstance>();
        private readonly List<RoomInstance> _hostBackgroundDropScratch = new List<RoomInstance>(4);
        private readonly List<uint> _timedOutPeerScratch = new List<uint>(4);

        /// <summary>The joined peer set before and after one inbound message, reused so the receive
        /// callback does not allocate and sort two arrays per packet.</summary>
        private readonly List<uint> _peersBeforeScratch = new List<uint>(8);
        private readonly List<uint> _peersAfterScratch = new List<uint>(8);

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
        internal readonly PfeRoomInterestGraphBuilder _interest = new PfeRoomInterestGraphBuilder();
        internal int _interestRetries;

        // ── Local player reconciliation & WAN prediction history ─────────────────────────────
        // The client's own player is simulated locally and simulated again on the host. Recording
        // predicted positions per command tick lets reconciliation compare host truth at
        // AckedCommandTick against the client's historical state instead of RTT-offset present state.
        internal readonly SimPredictionHistory _predictionHistory = new SimPredictionHistory();
        /// <summary>Created on first use: a field initialiser cannot name <c>this</c>, and this
        /// class has no constructor to put it in.</summary>
        private PfeLocalPlayerReconciler _reconciler;

        private PfeLocalPlayerReconciler Reconciler =>
            _reconciler ?? (_reconciler = new PfeLocalPlayerReconciler(this));

        internal int _reconcileSamples;
        internal int _reconcileSmooth;
        internal int _reconcileSnaps;
        internal int _reconcileIgnored;
        internal float _reconcileErrorPixels;

        // ── WAN adaptive interpolation & session health ──────────────────────────────────────
        internal float _baseInterpolationWindow = PfeRemoteInterpolationRules.DefaultWindowSeconds;
        internal float _lastSnapshotArrivalTime = -1f;
        internal float _emaSnapshotInterval;
        internal float _emaSnapshotJitter;
        private const long HostPeerTimeoutSnapshots = 225; // ~15s at 15 Hz snapshot ticks
        private const int ClientHeartbeatIntervalTicks = 30; // 1 Hz at 30 Hz sim ticks
        internal const float MaxTakeDropReachPixels = 250f;
        internal int _lootGrantsSent;
        /// <summary>Created on first use: a field initialiser cannot name <c>this</c>.</summary>
        private PfeLootAndLandReplicationHandler _loot;

        private PfeLootAndLandReplicationHandler Loot =>
            _loot ?? (_loot = new PfeLootAndLandReplicationHandler(this));

        /// <summary>
        /// Build the host's land on this client — the same path a host-driven land transition takes.
        ///
        /// <para><b>Used by the contract's start-land repair.</b> A client picks its own start land
        /// before the host has ever been heard from, so a <c>SkipTraining</c> difference means the two
        /// machines built different rooms and every snapshot is refused as a world mismatch. The
        /// contract carries the host's land, and this is the one call that can move the client onto
        /// it.</para>
        /// </summary>
        internal void ApplyHostLandTransition(in SimLandTransition tx) => Loot.ApplyHostLandTransition(in tx);

        internal int _lootTakeRefused;
        internal int _lootDropsSpawned;
        internal int _lootGrantsApplied;

        /// <summary>Drops refused because the peer's announced inventory did not contain the item.
        /// Each one is a duplication the host used to spawn on the client's word alone.</summary>
        internal int _lootDropsRefused;

        /// <summary>Drops the host could not validate because that peer has never announced a
        /// loadout. Counted separately from refusals so "unvalidated" never reads as "checked and
        /// allowed".</summary>
        internal int _lootDropsUnvalidated;

        /// <summary>Host-side consumer of announced peer loadouts. Null on a client.</summary>
        internal PfePeerLoadoutApplier _loadoutApplier;

        /// <summary>Grants this machine could not accept (full inventory) and asked the host to
        /// re-drop. Non-zero means the "item vanished on pickup" symptom is being repaired rather
        /// than silently deleting loot.</summary>
        internal int _lootGrantsRefused;

        // Each peer's own room declaration (SimReplicationMessageKind.PeerRoomTransition), kept as
        // the room ID string and re-resolved against the live map at every use: a land rebuild
        // replaces every RoomInstance, and a cached instance would pin streaming to a dead room.
        // The declared world-pixel position seeds a body that is built before any transition
        // arrived — otherwise a peer spawns at the HOST player's position in the HOST's room.
        private readonly Dictionary<byte, string> _peerRoomIds = new Dictionary<byte, string>();
        private readonly Dictionary<byte, Vector2> _peerRoomWorldPx = new Dictionary<byte, Vector2>();
        internal string _lastTransitionError = "none";
        internal int _roomTransitionsApplied;
        internal int _roomRelocations;
        internal int _roomTransitionUnknownRooms;
        internal int _roomTransitionRefused;
        internal int _roomTransitionsSent;
        internal string _declaredTransitionRoomId;

        internal byte _localSlot;
        internal int _bodiesBuilt;
        internal int _bodyFailures;
        internal int _bodiesRemoved;
        internal string _lastBodyError = "none";

        // Which room lookup actually supplied the current room, and the id it supplied. Two play-tests
        // were spent guessing which of the four candidates was live at boot; the overlay prints both
        // so a null room says WHERE the chain broke rather than just "no current room".
        internal string _lastRoomSource = "none";
        internal string _lastRoomId = "none";

        // F-12: the local player is a prefab instance. Nothing in the shipped rig stamps the two
        // values SimProjectileSnapshotProjector.CollectUnits() needs (a valid EntityId) and the
        // room attribution needs (a live tile query). Both are stamped HERE, on the network path
        // only, so single-player keeps its rig byte-for-byte unchanged.
        internal SimProjectileSnapshotProjector _projector;
        private RoomStreamingManager _streaming;
        private PlayerController _boundPlayer;
        private string _boundRoomId;
        private ulong _boundPlayerHash;
        internal int _identityStamps;
        internal int _roomRebinds;
        internal int _bootRoomActivations;
        private bool _bootRoomActivated;
        internal int _skippedForeignRooms;
        internal int _projectedLocalPlayers;

        // The client's fire-animation routing: a round's LauncherHash is the only evidence a client
        // has that the host's trigger is down, and these two numbers say whether that evidence
        // resolved to a gun. `unknown` climbing means rounds are being fired by something this
        // machine does not draw as a peer — an NPC, or a hash divergence.
        internal int _roundsRoutedToGun;
        internal int _roundsFromUnknownLauncher;

        // The container is scene-scoped while this session is DontDestroyOnLoad. A return-to-title
        // followed by a new game destroys the scope but leaves every cached reference alive as a
        // managed object, so the session reports "initialized" while nothing ticks it any more.
        private GameLifetimeScope _scope;
        internal int _staleScopeFrames;

        /// <summary>
        /// The ammo-id → ballistics lookup handed to every peer body's weapon mount, built once from
        /// the container's <c>ContentRegistry</c>.
        ///
        /// <para><b>Why the body cannot build its own.</b> <c>PlayerWeaponLoadout.Construct</c> gets
        /// this by injection because it is a scene component; a peer body is assembled from code, so
        /// the only place that has both the container and the body context is here. Without it the
        /// mount was handed a literal <c>null</c> and every round the host fired for a peer skipped its
        /// ammo row — precision, damage, armour-piercing AND the round's <c>extraDurabilityCost</c>,
        /// which is the wear term the spread multiplier is computed from.</para>
        /// </summary>
        private PFE.Systems.Weapons.IAmmoResolver _ammoResolver;

        // ── The debug panel ─────────────────────────────────────────────────────────────
        // The panel is NOT a floating box any more. Its rows are published to
        // PFE.Core.Scripting.NetReplicationDebugPanel at 4 Hz, and the character debug overlay
        // renders them as its own "Net" tab — with a button that turns this box back on for anyone
        // who wants it beside the game. Two reasons the box is no longer the primary surface:
        // IMGUI runs OnGUI at least twice per frame (Layout then Repaint), so a panel nobody was
        // reading cost a box, a layout area and ~40 string concatenations per pass; and F2 was
        // already the character editor's key, so a hotkey here meant arbitrating a key two overlays
        // wanted. The tab needs no key.

        /// <summary>The panel's rows and its optional box. It reads this session's counters, so
        /// it is created on first use rather than in an Awake this class does not have.</summary>
        private PfeNetDebugOverlayRenderer _overlay;

        /// <summary>The opt-in in-world expected-vs-actual overlay, or null when the run did not ask
        /// for one. Null is the normal case and the reason it costs nothing.</summary>
        private PfeNetSyncDebugOverlay _syncDebugOverlay;

        private PfeNetDebugOverlayRenderer Overlay =>
            _overlay ?? (_overlay = new PfeNetDebugOverlayRenderer(this));

        /// <summary>Whether this session has registered with <c>NetReplicationDebugPanel</c>. Guarded
        /// on the registration rather than on <c>_initialized</c>, so a session destroyed twice cannot
        /// drive the publisher count negative and make the tab claim a session with no owner.</summary>
        private bool _panelRegistered;

        /// <summary>The world verdict last written to the forensics ring, as an int, or -1 before the
        /// first one. Only a change is recorded: the verdict is retried every few ticks while the
        /// local world is still building, and one event per retry would evict the rest of the dump.</summary>
        private int _recordedWorldVerdict = -1;

        // The first transient record this machine saw, printed once. It is the cheapest possible
        // answer to "are the client's rounds at the origin because the host sent the origin, or
        // because the client misplaced them": one line with the wire values and the room.
        internal bool _firstProjectileLogged;
        internal ulong _firstProjectileRoom;
        internal float _firstProjectilePx;
        internal float _firstProjectilePy;
        // Where the SHOOTER stood when that first round was accepted, in the same world pixels.
        // Without it "the round spawned at (0,0)" cannot be told from "the round spawned where the
        // shooter was standing, in a room whose origin is (0,0)" — and those are a producer fault
        // and a correct frame respectively. False when no body existed to attribute the round to.
        internal bool _firstProjectileShooterValid;
        internal float _firstProjectileShooterPx;
        internal float _firstProjectileShooterPy;

        // ── Host world/campaign contract (P2) ───────────────────────────────────────────
        // The client builds a world of its own before the first packet arrives. Until the host names
        // its room set, every RoomHash-addressable delta is being applied to an unverified map.
        /// <summary>The contract objects, the verdict and its counters. Created on first use: a
        /// field initialiser cannot name <c>this</c>, and this class has no constructor to put it
        /// in.</summary>
        private PfeWorldContractCoordinator _worldState;

        internal PfeWorldContractCoordinator World =>
            _worldState ?? (_worldState = new PfeWorldContractCoordinator(this));
        internal readonly List<NetworkConnection> _pendingContractPeers = new List<NetworkConnection>(4);
        internal readonly HashSet<int> _contractSentConnectionIds = new HashSet<int>();

        internal bool _initialized;
        internal bool _started;
        internal bool _transportStarted;
        private bool _joinSent;

        /// <summary>
        /// Whether <see cref="InstallScriptPresentationSink"/> has bound the host's presentation relay.
        /// Retried from the host tick until the DI container has built <c>ScriptSystem</c>.
        /// </summary>
        private bool _scriptSinkInstalled;

        /// <summary>One-shot guard for the "the presentation host is not a relay" warning.</summary>
        private bool _scriptSinkWarned;
        // True only while no config owns the process yet and the menu may still supply one.
        private bool _awaitMenu;
        internal string _launchSource = "waiting for menu";
        private ulong _declaredLocalHash;
        internal int _tickCount;
        internal int _decodeFailures;
        internal int _receiveFailures;
        internal int _receiveRefusals;
        internal int _boundPeers;
        internal string _lastError = "none";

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
            // One process runs one session, but a return-to-title followed by a new game builds a
            // second one in the same process. Zeroing here means the second session's bandwidth
            // readout starts at zero instead of inheriting the first one's bytes.
            PfeWireTelemetry.Reset();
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

        /// <summary>
        /// The wire the replication loops talk to: the transport itself, or the simulated WAN in front
        /// of it. One expression, so a new loop cannot be constructed against the transport directly
        /// and silently bypass the fault the run asked for.
        /// </summary>
        private ISimReplicationWire Wire =>
            _wireFault != null ? (ISimReplicationWire)_wireFault : _wire;

        // ── The local character's announcement ───────────────────────────────────────────────
        //
        // How often the sheet is re-described to the host. Half a second is well inside the time a
        // player takes to notice their own numbers, and cheap enough to be a poll: the payload is a
        // few hundred bytes and the builder walks one inventory.
        private const float LoadoutPollSeconds = 0.5f;
        private float _nextLoadoutPoll;
        private byte[] _lastLoadoutBytes;
        private uint _loadoutRevision;

        /// <summary>Sheets this machine refused to build (no player, no stats, impossible values).
        /// Non-zero means the host is simulating a stale character because the client could not
        /// describe the current one.</summary>
        internal int _loadoutsRefused;

        /// <summary>
        /// Announce the local character to the host whenever it differs from the last announcement.
        ///
        /// <para><b>Why a poll and not subscriptions.</b> The sheet changes through the inventory's
        /// seven events, but also through paths that raise none of them — a perk spent, a level gained,
        /// an equipped weapon swapped by the loadout. Subscribing to the events would cover the easy
        /// half and miss the half that actually changes combat numbers, and the failure mode is silent:
        /// the host keeps simulating the previous character.
        /// </para>
        /// </summary>
        private void PumpLocalLoadout()
        {
            if (_config == null || _config.IsHost || _client == null || !_client.IsJoined) return;

            float now = Time.unscaledTime;
            if (now < _nextLoadoutPoll) return;
            _nextLoadoutPoll = now + LoadoutPollSeconds;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            // Build with revision 0 for the comparison, and stamp the real one only once the content
            // is known to have changed.
            //
            // `Revision` is the FIRST field the encoder writes, so building with `_loadoutRevision + 1`
            // made every poll's bytes differ by construction: the "unchanged" branch below could never
            // be taken and the whole sheet went out twice a second for the life of the session. That
            // is not just bandwidth — each accepted announcement replaces the host's mirror
            // (`PfePeerInventoryMirror`) and re-loads the peer's RPG sheet, so it wiped the host-side
            // ammo/drop deductions and overwrote head/torso/leg/blood/mana HP with the client's
            // notion of them, every half second, mid-fight.
            //
            // Comparing on a fixed revision makes the comparison about CONTENT, which is what the
            // docstring on this method promises. The bytes stored for the next compare carry the same
            // zero revision, so the two sides of the comparison stay in the same frame of reference.
            if (!PfePeerLoadoutBuilder.TryBuild(player, 0u, out SimPeerLoadout loadout))
            {
                _loadoutsRefused++;
                return;
            }

            byte[] bytes = SimReplicationPayloadSerializer.Serialize(loadout);

            // Compare the ENCODED bytes, not the struct. The loadout owns arrays, so a field-by-field
            // compare would need a hand-written equality that silently stops covering any field added
            // later; the bytes are exactly what would be sent, so "unchanged" means "sending it again
            // would be the same message".
            if (_lastLoadoutBytes != null && SameBytes(_lastLoadoutBytes, bytes)) return;

            // The revision is a monotonic counter the host logs and uses to spot reordering; it is
            // advanced only for an announcement that is actually sent, so a refusal or a dropped send
            // leaves it alone and the next successful one still names the next revision.
            uint revision = _loadoutRevision + 1U;
            loadout.Revision = revision;

            if (!_client.SendPeerLoadout(in loadout)) return;

            _loadoutRevision = revision;
            _lastLoadoutBytes = bytes;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null) return ReferenceEquals(a, b);
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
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

            // Deliver what the simulated network owes. This is also what advances the clock the
            // queue is measured against, so it runs before the tick that produces new envelopes:
            // flushing afterwards would hold every packet for one extra frame, which at 60 Hz is a
            // 16 ms latency nobody asked for.
            if (_wireFault != null) _wireFault.Flush(Time.unscaledTime);

            if (!_initialized)
            {
                EnsureInitialized();
                return;
            }

            // Before the interpolation and transport work, and deliberately not inside OnGUI: this is
            // the only per-frame callback that runs under -batchmode -nographics, and a headless run
            // that published no rows would make every harness readback read as "absent".
            Overlay.PumpOverlayRows();

            // Display-only bodies ease toward the newest replicated sample at render-frame rate.
            // Runs before the dead-scope check on purpose: interpolation is a view concern, and
            // parking a body exactly on its last target is harmless even past a dead game scope.
            TickDisplayBodyVisuals();

            // Tell the host who we are, when that has changed. Deliberately a poll rather than
            // subscriptions to the inventory's seven change events: the sheet also changes through
            // paths that raise none of them (a perk spent, a level gained, an equipped weapon swapped),
            // and a missed notification would leave the host simulating an older character with no
            // symptom except numbers that quietly disagree.
            PumpLocalLoadout();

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
        /// Consume the menu's one-shot bridge value and turn it into a real session. On a refusal the        /// watcher STAYS ARMED: the user can correct the field and start again, and <c>_lastError</c>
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

            // The opt-in expected-vs-actual overlay. Created HERE and not in Update, so a run that
            // did not ask for it has no component at all: no OnGUI callback, no allocation, and
            // nothing for a perf baseline to accidentally include.
            if (PFE.Core.Profiling.PfeNetHarnessFlags.VisualDebug && _syncDebugOverlay == null)
            {
                _syncDebugOverlay = gameObject.AddComponent<PfeNetSyncDebugOverlay>();
                _syncDebugOverlay.Init(this);
                Debug.Log("[PfeNet] expected-vs-actual overlay enabled (-pfe-scenario-visual-debug)");
            }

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
            // Attach the consumer. The projector is a scene walker registered as an
            // IAutoRegisteredSimTickable, so it ticks in every game mode; with nobody reading it it
            // does no work at all (see SimProjectileSnapshotProjector.SetConsumerAttached). BOTH
            // roles attach, not just the host: the debug overlay reads `localProj` from the
            // projector on a client too, and a client's `localProj=0` would read as "my body never
            // reached the wire" when the honest answer is "this machine is not the one that puts
            // it there". The solo case — the one this gate exists for — never starts a session.
            projector.SetConsumerAttached(true);
            _router = new PfeReplicationRouter();
            _wire = new PfeFishNetWire(_manager, _config.IsHost, _router);
            // Simulated WAN, opt-in per run. Built from the process command line rather than from
            // PfeNetConfig because it is a property of the RUN, not of the session: the same build
            // serves a LAN check and a 120 ms / 1% loss check, and the flag must not have to travel
            // through every config constructor to get here.
            //
            // `Create` returns null when no fault is requested, so an ordinary run installs nothing
            // and pays nothing per packet. That is the whole reason it is a factory and not a
            // constructor call with three zeroes.
            _wireFault = PfeFaultInjectingWire.Create(_wire, System.Environment.GetCommandLineArgs());
            _sink = new PfeRemoteCommandSink();
            _applier = new PfeReplicationWorldApplier();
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
                _unitViews = unitViews;
                _unitMirror = new PfeUnitMirror(unitViews);
                _unitMirror.RoomLookup = FindRoomByHash;
                _applier.Units = _unitMirror;
            }

            if (_config.IsHost)
            {
                ulong sessionId = unchecked((ulong)DateTime.UtcNow.Ticks) | 1UL;
                // `this` is both the room-transition sink and the loot sink (host-authoritative
                // pickup/drop with independent per-player inventories).
                UnitViewRegistry hostUnitViews;
                if (!scope.Container.TryResolve(out hostUnitViews)) hostUnitViews = null;
                _unitViews = hostUnitViews;

                _interactSink = new PfeInteractSink(FindRoomByHash, LookupBodyBySlot, () => _bodyBySlot.Values);
                _interactSink.UnitLookup = LookupUnitByHash;
                // Host-side mirror of each peer's character. Created before the host so the host's
                // ctor can take it: a loadout that arrives during the join handshake must not be
                // dropped for want of a sink.
                _loadoutApplier = new PfePeerLoadoutApplier(LookupBodyBySlot);
                _host = new SimReplicationHost(sessionId, projector, Wire, _config.ChunkSize,
                    _config.CommandWindow, _sink, this, _interactSink, this, _loadoutApplier, World);
                // WAN MTU hygiene: always send players and changed NPCs immediately while staggering
                // unchanged idle NPCs every 6 snapshots (well below PfeUnitMirror's 30-snapshot window).
                _host.UnitHeartbeatInterval = 6;

                // Scripts run only on the host now (campaign authority), which also took the cutscene's
                // dialogue, control lock and blackout away from the client. The relay puts them back on
                // the wire. Installed here and retried from the tick: the DI container may not have
                // constructed ScriptSystem yet at session start.
                InstallScriptPresentationSink();

                MapBridge.IsClientMultiplayer = null;
                MapBridge.OnHostLandExpanded = HandleHostLandExpanded;
                MapBridge.OnHostLandTransitionStarted = HandleHostLandTransitionStarted;

                // The co-op death model asks these two questions at the moment a player reaches zero,
                // so they are live reads rather than stamps: peers join and drop mid-run, and a body
                // that went down five seconds ago may already be back on its feet.
                MapBridge.CoopPartyTotal = () => 1 + (_host != null ? _host.JoinedPeerCount : 0);
                MapBridge.CoopOtherPlayersDownedOrDead = CountOtherPlayersOut;
                MapBridge.CoopOtherPlayersDownedOrDeadForSlot = CountOtherPlayersOutForSlot;
                MapBridge.HostPartyResurrect = ResurrectHostPeerBodies;
                MapBridge.RemoteReviveTargetProbe = null;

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
                _client = new SimReplicationClient(_clientNonce, Wire);

                // Wire client-side loot pickup/drop & host-driven world expansion hooks.
                WorldItemPickup.OnReplicatedPickupRequested = HandleClientReplicatedPickupRequested;
                PlayerInventory.ReplicatedDropHandler = HandleClientReplicatedDropRequested;
                MapBridge.IsClientMultiplayer = () => _client != null;

                // A client never originates a death, so these stay null: the reader falls back to
                // "one player", which keeps the single-player death paths in force on this process.
                MapBridge.CoopPartyTotal = null;
                MapBridge.CoopOtherPlayersDownedOrDead = null;
                MapBridge.CoopOtherPlayersDownedOrDeadForSlot = null;
                MapBridge.HostPartyResurrect = null;
                MapBridge.RemoteReviveTargetProbe = FindRemoteReviveTarget;

                _manager.ClientManager.RegisterBroadcast<PfeReplicationBroadcast>(OnClientBroadcast);
                _manager.ClientManager.RegisterBroadcast<PfeWorldContractBroadcast>(OnClientWorldContract);
                _manager.ClientManager.OnClientConnectionState += OnClientConnectionState;

                _started = _manager.ClientManager.StartConnection(_config.Address, _config.Port);
            }

            _declaredLocalHash = CurrentRoomHash();
            MapBridge.OnLandTransitionCompleted = HandleLandTransitionCompleted;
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
                // Cheap no-op once installed: the container may finish constructing ScriptSystem after
                // the session starts, so the install is retried until the relay is reachable.
                if (!_scriptSinkInstalled) InstallScriptPresentationSink();

                // A peer can be admitted before the host's world build has produced a room. The bind
                // callback tries once; retry here until every joined slot has a body.
                BuildPendingBodies();
                // Drain queued commands per peer body in FIFO order so no jump/dash edges are dropped.
                DriveBodies();
                // The bleedout counts sim ticks for every simulated peer body, the same way the
                // local player's PlayerCoopDeathTicker drives the host player's window.
                TickCoopDownedBodies();
                // Rooms follow PLAYERS, not the local transition driver alone: a peer in another
                // room keeps that room simulated (including background enemies/containers/doors)
                // and projected.
                ApplyHostRoomPresence();
                // The world build is asynchronous and may still be empty when a peer joins. Publishing
                // from the tick (not from the join callback) is what lets a zero-room world be retried
                // until it exists, instead of sending a contract the client can never match.
                PublishPendingWorldContracts();
                // Live campaign/identity changes: full state to peers and a refreshed contract.
                World.TickHost();
                if (_host != null && _tickCount % _config.TicksPerSnapshot == 0)
                {
                    // The producing half of the frame: build the snapshot and serialise it onto the
                    // wire. Scoped at the CALL, not inside SimReplicationHost, because PFE.Sim is
                    // transport-free and this is the only place a host tick is driven per frame.
                    using (PFE.Core.Profiling.PfeNetMarkers.SnapshotBuild.Auto())
                    {
                        _host.Tick();
                    }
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

            // The contract can arrive before the local world build finishes, and the client's own
            // content tables can finish loading AFTER a successful comparison. Re-capture while the
            // last comparison said "no local world", or while the host carries a content digest the
            // client has not read yet — either way the verdict must not stay stale.
            if (PfeWorldContractRules.ShouldRetryLocalCapture(World.Verdict, _tickCount)
                || PfeWorldContractRules.ShouldRetryContentHash(
                    World.HostContract, World.LocalContract, World.Verdict, _tickCount)
                || (World.RepairPending && World.HostContract != null
                    && _tickCount % PfeWorldContractRules.LocalWorldRetryTicks == 0))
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
            World.TickClient();

            ulong localHash = CurrentRoomHash();
            if (localHash != _declaredLocalHash
                || (!_interest.IsBuilt && _interestRetries < InterestRetryLimit))
            {
                _client.UpdateInterest(BuildInterest(localHash));
                _declaredLocalHash = localHash;
                if (!_interest.IsBuilt) _interestRetries++;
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
                LandMap = CurrentMap(),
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

                // The round's own ballistics. Resolved from the same registry the player's loadout
                // builds its resolver from (`ContentRegistryAmmoResolver`), and cached on the session
                // so a body built per slot does not allocate one each: the resolver holds a registry
                // reference and one "empty table" warning latch, both of which are per-registry facts.
                // The same registry lets the peer's spell book resolve its SpellData rows.
                PFE.Data.ContentRegistry registry;
                if (_scope.Container.TryResolve(out registry) && registry != null)
                {
                    context.ContentRegistry = registry;
                    if (_ammoResolver == null)
                        _ammoResolver = new PFE.Systems.Weapons.ContentRegistryAmmoResolver(registry);
                }

                context.AmmoResolver = _ammoResolver;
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

            // A loadout that arrived before this body did is still the truth about this peer. Without
            // this, the late body ran on `new UnitStats()` and drew the local rig's colours: the
            // announcement had been accepted, counted and then dropped on the floor, and the only
            // symptom was a peer with 100 hp and the host's coat.
            if (_loadoutApplier != null)
            {
                _loadoutApplier.ReapplyForSlot(slot);
            }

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
        internal RoomInstance FindRoomByHash(ulong roomHash)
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
        internal PfeRemoteBody LookupBodyBySlot(byte slot)
        {
            PfeRemoteBody body;
            return _bodyBySlot.TryGetValue(slot, out body) ? body : null;
        }

        /// <summary>The unit-interact sink's lookup: the live host unit whose entity hash matches the
        /// wire target (a trader/npc), or null when this host has no such unit.</summary>
        internal UnitController LookupUnitByHash(ulong entityHash)
        {
            if (entityHash == 0UL) return null;

            UnitViewRegistry views = _unitViews;
            if (views == null && _scope != null && _scope.Container != null)
            {
                _scope.Container.TryResolve(out views);
                _unitViews = views;
            }
            if (views == null) return null;

            IReadOnlyList<UnitController> live = views.Live;
            for (int i = 0; i < live.Count; i++)
            {
                UnitController unit = live[i];
                if (unit == null || !unit.HasEntityId) continue;
                if (unit.EntityId.Hash == entityHash) return unit;
            }
            return null;
        }

        /// <summary>
        /// How many <b>other</b> players are out of the fight — downed or dead — for the "everyone is
        /// down at once" arm of the co-op death model.
        ///
        /// <para><b>Reads the live sim record, not a bookkeeping counter.</b> A peer's downed state is
        /// host truth written into its <c>SimUnitState.IsDown</c> and mirrored to every client; a second
        /// copy kept here would be the thing that goes stale. A body with no unit yet (joined, body not
        /// built) counts as <i>not</i> out, because treating an unfinished join as a corpse would end a
        /// run the moment a friend connected.</para>
        /// </summary>
        private int CountOtherPlayersOut()
        {
            return CountPlayersOut(excludedSlot: -1, includeLocalPlayer: false);
        }

        /// <summary>
        /// How many players other than <paramref name="excludedSlot"/> are downed or dead, counting
        /// the local host player — the symmetric readback a simulated peer body asks at its own zero.
        /// </summary>
        private int CountOtherPlayersOutForSlot(byte excludedSlot)
        {
            return CountPlayersOut(excludedSlot, includeLocalPlayer: true);
        }

        private int CountPlayersOut(int excludedSlot, bool includeLocalPlayer)
        {
            int outCount = 0;
            foreach (KeyValuePair<byte, PfeRemoteBody> entry in _bodyBySlot)
            {
                if (entry.Key == excludedSlot) continue;

                PfeRemoteBody body = entry.Value;
                if (body == null || !body.HasUnit) continue;
                PFE.Entities.Units.UnitController unit = body.Unit;
                if (unit == null) continue;

                PFE.Sim.State.SimUnitState state = unit.UnitState;
                if (state.IsDown || state.IsDead || !unit.IsAlive) outCount++;
            }

            if (includeLocalPlayer)
            {
                PlayerController host = SinglePlayerSlotContext.Current.GetPlayer(0);
                if (host != null)
                {
                    PFE.Sim.State.SimUnitState state = host.UnitState;
                    if (state.IsDown || state.IsDead || !host.IsAlive) outCount++;
                }
            }

            return outCount;
        }

        /// <summary>Host only: count every simulated peer body's bleedout down one authoritative tick.</summary>
        private void TickCoopDownedBodies()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || !body.IsSimulated) continue;
                body.TickCoopDowned();
            }
        }

        private void ResurrectHostPeerBodies()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || !body.IsSimulated) continue;
                body.ResurrectForParty();
            }
        }

        /// <summary>
        /// Client only: the downed remote display body the local player can pick up, or null.
        ///
        /// <para><b>Why a probe rather than a collider on the ghost.</b> A display body is deliberately
        /// physics-free: a collider on it would be a second hit surface for the local player's bullets
        /// and tile probes. The prompt is still a real <see cref="PfeRemoteReviveInteractable"/>; this
        /// only answers which one is within <c>ACTION_REACH</c>, using the same pure selection rule
        /// the host's sink applies when the press arrives.</para>
        /// </summary>
        private PFE.Systems.Interaction.IInteractable FindRemoteReviveTarget(GameObject user)
        {
            if (_config == null || _config.IsHost || user == null) return null;

            Vector3 from = user.transform.position;
            var candidates = new List<SimReviveCandidate>(_bodies.Count);
            var targets = new List<PfeRemoteBody>(_bodies.Count);

            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || body.IsSimulated) continue;
                if (!body.IsClientVisible) continue;
                if (!body.ClientDowned || body.ClientHasDebt) continue;
                if (body.ReviveInteractable == null) continue;

                Vector3 p = body.WorldPosition;
                candidates.Add(new SimReviveCandidate(p.x, p.y, true));
                targets.Add(body);
            }

            int index = SimReviveTargetRules.FindNearest(
                from.x, from.y, candidates.ToArray(), WorldConstants.ACTION_REACH);
            if (index < 0) return null;
            return targets[index].ReviveInteractable;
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
        internal RoomInstance HostPresentationRoom()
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
        ///
        /// <para>A simulated body is not skipped entirely — it is sampled. Its rig animates under its
        /// own driver, on a path no snapshot counter can see, so this loop is the one place per frame
        /// that can report whether that picture is moving. See
        /// <see cref="PfeRemoteBody.SampleDrawnAnimation"/>.</para>
        /// </summary>
        private void TickDisplayBodyVisuals()
        {
            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null) continue;

                if (body.IsSimulated)
                {
                    // Authority bodies ease nothing, but their rig still has to be OBSERVED: the
                    // host's peer animation is driven by its own CharacterAnimationDriver, and the
                    // `frames=` readback was only ever written on the display path, so it read 0 on
                    // the host for a body that was animating normally. One sample per render frame
                    // here is what makes the same token mean the same thing on both machines.
                    body.SampleDrawnAnimation();
                    continue;
                }

                body.TickVisual(Time.deltaTime);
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

            // One scope for the whole pass: the per-body cost is a few microseconds and a scope per
            // body would make the instrument the larger number.
            using (PFE.Core.Profiling.PfeNetMarkers.RemoteBody.Auto())
            {
                ApplyBodyStatesCore(snapshot);
            }
        }

        private void ApplyBodyStatesCore(in SimSnapshot snapshot)
        {
            int bodyCount = _bodies.Count;
            Span<int> appliedBefore = bodyCount <= 16
                ? stackalloc int[bodyCount]
                : new int[bodyCount];
            for (int b = 0; b < bodyCount; b++)
            {
                appliedBefore[b] = _bodies[b] != null ? _bodies[b].AppliedStates : 0;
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
                    for (int b = 0; b < bodyCount; b++)
                    {
                        PfeRemoteBody body = _bodies[b];
                        if (body != null && !body.IsSimulated) body.ApplyState(units[u]);
                    }
                }
            }

            for (int b = 0; b < bodyCount; b++)
            {
                if (_bodies[b] != null && !_bodies[b].IsSimulated && _bodies[b].AppliedStates == appliedBefore[b])
                {
                    _bodies[b].SetRemoteVisible(false);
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

        /// <summary>Client only: correct the local player against the host's copy of it, and mirror
        /// its health. The correction itself lives in
        /// <see cref="PfeLocalPlayerReconciler"/>.</summary>
        private void ReconcileLocalPlayer(in SimSnapshot snapshot)
        {
            // Its own scope, not folded into SnapshotApply: reconciliation is the one client cost
            // that grows with prediction error, so a perf run has to be able to see it separate
            // from the applier. It is also where a rubber-band would show up as time.
            using (PFE.Core.Profiling.PfeNetMarkers.Reconcile.Auto())
            {
                Reconciler.Reconcile(snapshot);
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

        /// <summary>The loot and land handlers live in
        /// <see cref="PfeLootAndLandReplicationHandler"/>. These delegations stay because four of
        /// them are wired as method groups from <c>EnsureInitialized</c>, two implement
        /// <see cref="ISimLootSink"/>, and two are called from the reliable-event pump below —
        /// <c>ApplyGrantedItem</c> here, and <c>ApplyHostLandTransition</c>, which is defined at the
        /// top of the class because the contract's start-land repair calls it as session API.</summary>
        public void OnTakeDrop(uint peerId, byte slot, in SimTakeDropRequest request) =>
            Loot.OnTakeDrop(peerId, slot, request);

        public void OnDropItem(uint peerId, byte slot, in SimDropItemRequest request) =>
            Loot.OnDropItem(peerId, slot, request);

        private void HandleClientReplicatedPickupRequested(RoomInstance room, DroppedItemInstance record) =>
            Loot.HandleClientReplicatedPickupRequested(room, record);

        private bool HandleClientReplicatedDropRequested(
            string itemId, bool isWeapon, int quantity, int variant, float condition, Vector3 worldPos) =>
            Loot.HandleClientReplicatedDropRequested(itemId, isWeapon, quantity, variant, condition, worldPos);

        private void ApplyGrantedItem(in SimGrantItem grant) => Loot.ApplyGrantedItem(grant);

        // ApplyHostLandTransition is not declared here: it sits near the top of the class (the
        // contract's start-land repair entry point) and the pump below calls that one method.

        private void HandleHostLandExpanded(string landId, Vector2Int triggerPos, Vector2Int minBounds, Vector2Int maxBounds) =>
            Loot.HandleHostLandExpanded(landId, triggerPos, minBounds, maxBounds);

        private void HandleHostLandTransitionStarted(string targetLand, Vector3Int? entry) =>
            Loot.HandleHostLandTransitionStarted(targetLand, entry);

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

            _client = new SimReplicationClient(_clientNonce, Wire);
            _joinSent = false;

            // The new session knows nothing about this character, so the "unchanged since last send"
            // cache must be dropped or the rejoin would stay silent: the pump would compare against a
            // sheet the OLD session received and conclude there is nothing to say. The revision keeps
            // climbing, so the host's staleness guard still accepts it.
            _lastLoadoutBytes = null;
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
                    _interest.Invalidate();
                    _interestRetries = 0;
                    _declaredLocalHash = 0UL;
                }
            }

            SimLandTransition landTx;
            while (_client.TryDequeueLandTransition(out landTx))
            {
                ApplyHostLandTransition(in landTx);
            }

            // Applied in arrival order: a full campaign state is followed by flag and quest deltas
            // that belong to it, so the queue order is part of the contract.
            SimCampaignEvent campaignEvent;
            while (_client.TryDequeueCampaignEvent(out campaignEvent))
            {
                switch (campaignEvent.Kind)
                {
                    case SimCampaignEventKind.State:
                        World.OnClientCampaignState(campaignEvent.State);
                        break;
                    case SimCampaignEventKind.Flag:
                        World.OnClientCampaignFlag(campaignEvent.Flag);
                        break;
                    case SimCampaignEventKind.Quest:
                        World.OnClientCampaignQuest(campaignEvent.Quest);
                        break;
                }
            }

            SimPeerLeft peerLeft;
            while (_client.TryDequeuePeerLeft(out peerLeft))
            {
                if (peerLeft.LeftSlot != _localSlot)
                {
                    RemoveBody(peerLeft.LeftSlot);
                }
            }

            // Replayed in arrival order: a cutscene is a sequence (lock, then lines, then blackout), and
            // the queue preserves the host's order across envelope boundaries.
            SimScriptPresentation presentation;
            while (_client.TryDequeuePresentation(out presentation))
            {
                ApplyScriptPresentation(in presentation);
            }
        }

        /// <summary>
        /// Installs the sink that turns the host's script presentation into
        /// <see cref="SimReplicationMessageKind.ScriptPresentation"/> envelopes.
        ///
        /// <para>Idempotent, and safe to call before the container has built <c>ScriptSystem</c>: it
        /// simply reports "not installed" and the host tick retries.</para>
        /// </summary>
        private void InstallScriptPresentationSink()
        {
            PFE.Systems.Map.Scripting.ScriptSystem system =
                PFE.Systems.Map.Scripting.ScriptSystem.Current;
            if (system == null) return;

            var relay = system.Presentation as PFE.Systems.Map.Scripting.ScriptPresentationRelay;
            if (relay == null)
            {
                // The presentation host was registered without the relay. Not fatal — the host's own
                // cutscene still plays — but no peer will see it, which is exactly the bug the relay
                // exists to prevent, so say so once.
                if (!_scriptSinkWarned)
                {
                    _scriptSinkWarned = true;
                    Debug.LogWarning(
                        "[PfeReplicationSession] the script presentation host is not a " +
                        "ScriptPresentationRelay, so cutscene dialogue, the control lock and blackouts " +
                        "will not reach connected peers. Check CampaignAndScriptingInstaller.");
                }
                return;
            }

            relay.Sink = new HostScriptPresentationSink(this);
            _scriptSinkInstalled = true;
        }

        /// <summary>
        /// Shows one replayed host presentation on this client.
        ///
        /// <para><b>Targets the relay's inner host, not the relay.</b> The relay's own publish is gated on
        /// campaign authority, so a replay would not echo even through it — but routing around the gate
        /// entirely means there is only one thing to keep true instead of two.</para>
        /// </summary>
        private void ApplyScriptPresentation(in SimScriptPresentation presentation)
        {
            PFE.Systems.Map.Scripting.ScriptSystem system =
                PFE.Systems.Map.Scripting.ScriptSystem.Current;
            if (system == null) return;

            var relay = system.Presentation as PFE.Systems.Map.Scripting.ScriptPresentationRelay;
            PFE.Systems.Map.Scripting.IScriptPresentationHost host =
                relay != null ? relay.Inner : system.Presentation;

            PFE.Systems.Map.Scripting.ScriptPresentationReplay.Apply(host, in presentation);
        }

        /// <summary>The host's end of <see cref="PFE.Systems.Map.Scripting.IScriptPresentationSink"/>.</summary>
        private sealed class HostScriptPresentationSink
            : PFE.Systems.Map.Scripting.IScriptPresentationSink
        {
            private readonly PfeReplicationSession _session;

            public HostScriptPresentationSink(PfeReplicationSession session)
            {
                _session = session;
            }

            public void Publish(in SimScriptPresentation presentation)
            {
                _session._host?.BroadcastScriptPresentation(in presentation);
            }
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

        private void UpdateAdaptiveInterpolation() => Reconciler.UpdateAdaptiveInterpolation();

        // ── Host world/campaign contract (P2) ───────────────────────────────────────────

        /// <summary>Read this process's generated world and campaign identity. The handshake lives
        /// in <see cref="PfeWorldContractCoordinator"/>; this session supplies the live map and
        /// campaign, which only it can see.</summary>
        private PfeWorldContract CaptureLocalContract() => World.Capture();

        private void PublishPendingWorldContracts() => World.PublishPending();

        private void OnClientWorldContract(PfeWorldContractBroadcast message, Channel channel) =>
            World.OnClientContract(message, channel);

        private void RefreshWorldVerdict() => World.Refresh();

        private void HandleLandTransitionCompleted(string landId)
        {
            if (_config == null) return;
            if (_config.IsHost)
            {
                RelocateSimulatedBodiesToCurrentRoom();
                World.NotifyHostWorldDirty();
            }
            else
            {
                World.OnLocalLandRebuilt();
            }
        }

        private void RelocateSimulatedBodiesToCurrentRoom()
        {
            RoomStreamingManager streaming = ResolveStreaming();
            RoomInstance targetRoom = streaming != null ? streaming.PresentationRoom : null;
            if (targetRoom == null) return;

            PlayerController host = SinglePlayerSlotContext.Current.GetPlayer(0);
            Vector3 spawnPos = host != null
                ? host.transform.position
                : WorldCoordinates.PixelToUnity(WorldCoordinates.RoomOriginPixel(targetRoom)
                    + new Vector2(targetRoom.width * WorldConstants.TILE_SIZE * 0.5f,
                                  targetRoom.height * WorldConstants.TILE_SIZE * 0.5f));
            Vector2 spawnPx = WorldCoordinates.UnityToPixel(spawnPos);

            for (int i = 0; i < _bodies.Count; i++)
            {
                PfeRemoteBody body = _bodies[i];
                if (body == null || !body.IsSimulated) continue;
                body.Relocate(targetRoom, spawnPos);
                _peerRoomIds[body.Slot] = targetRoom.id;
                _peerRoomWorldPx[body.Slot] = spawnPx;
            }
        }

        /// <summary>Kept as a forwarder so the panel's call site reads the same as before.</summary>
        internal static int RoomCount(PfeWorldContract contract) =>
            PfeWorldContractCoordinator.RoomCount(contract);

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
            _host.CopyJoinedPeerIds(_peersBeforeScratch);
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
            _host.CopyJoinedPeerIds(_peersAfterScratch);
            for (int i = 0; i < _peersAfterScratch.Count; i++)
            {
                uint peerId = _peersAfterScratch[i];
                if (Contains(_peersBeforeScratch, peerId)) continue;
                if (_router.Bind(peerId, connectionId)) _boundPeers++;
                // Phase 5 binds slot = peerId for 1..255, so the body's identity is decided by the
                // same number the commands arrive stamped with.
                if (peerId <= byte.MaxValue)
                {
                    _peerIdBySlot[(byte)peerId] = peerId;
                    BuildBody((byte)peerId, simulated: true);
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
                if (!accepted) return;

                // Admission already decoded this packet. Re-decoding it here was the second parse of
                // the same bytes on every snapshot and every baseline, at 15 Hz per peer.
                SimSnapshot? admitted = _client.LastAdmittedSnapshot;
                if (!admitted.HasValue) return;
                SimSnapshot snapshot = admitted.Value;

                LandMap map = CurrentMap();
                // Host repeats unacknowledged journal events in the next snapshot, so a missing map
                // costs one frame of visibility, not the geometry itself.
                if (map == null) return;

                // A proven foreign map, and a proven content/mod divergence, are the cases where
                // applying host state is wrong: every RoomHash addresses a room this client may not
                // have, and every interned WeaponKey/DefinitionId may name a different definition.
                // Every other verdict (no contract yet, local world still building, campaign diverged)
                // must still apply, or a healthy session would freeze at startup.
                if (!PfeWorldContractRules.CanApplyHostState(World.Verdict))
                {
                    World.NoteApplySkipped();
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
                    // Decode already happened in admission; this scope is the APPLY half, which is
                    // what a client pays per snapshot on the main thread. It is the number a perf
                    // run needs when "the client is slower than the host" has to name an owner.
                    using (PFE.Core.Profiling.PfeNetMarkers.SnapshotApply.Auto())
                    {
                        _applier.RefreshRooms(map);
                        _applier.Apply(snapshot);
                    }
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
                // meaningful in the room the record arrived in. The room instance is the target
                // for a replicated wall mark — its Decals layer is the one being drawn here.
                _projectiles.LocalRoom = CurrentRoomInstance();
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

            // The endpoint goes with the transport. Its IsJoined latch, its host sequence marks and
            // its half-built baseline all describe a session the host has already forgotten; keeping
            // them made a reconnect impossible (see EnsureClient).
            _client = null;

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
            World.ResetForNewHost();
        }

        // ── World lookups ─────────────────────────────────────────────────────────────────

        internal LandMap CurrentMap()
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

        internal ulong CurrentRoomHash()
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
                player.SetObjectPhysicsLayer(room.ObjectPhysicsLayer);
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

                // The shooter's own position at the same instant. On the client the peer body is the
                // only body a stream round can come from, and a host with no body yet (the round beat
                // the join) leaves this absent rather than reporting the origin as truth.
                for (int b = 0; b < _bodies.Count; b++)
                {
                    PfeRemoteBody body = _bodies[b];
                    if (body == null) continue;
                    Vector2 shooterPx = WorldCoordinates.UnityToPixel(body.WorldPosition);
                    _firstProjectileShooterPx = shooterPx.x;
                    _firstProjectileShooterPy = shooterPx.y;
                    _firstProjectileShooterValid = true;
                    break;
                }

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
        internal PfeRemoteBodyRules.ProjectionFault CurrentProjectionFault()
        {
            if (_projector == null)
                return PfeRemoteBodyRules.ProjectionFault.NoStreamingManager;

            return PfeRemoteBodyRules.ClassifyProjection(
                _projector.HasStreaming,
                _projector.ActiveRoomCount,
                _projector.IdentifiedUnitCount,
                _projector.ProjectedUnitCount);
        }

        /// <summary>How many ticks the client keeps retrying a graph-backed interest declaration
        /// before it settles for what it has. 300 ticks is ten seconds at 30 Hz — far longer than the
        /// world build takes, and short enough that a genuinely roomless scene stops re-sending.</summary>
        private const int InterestRetryLimit = 300;

        /// <summary>The rooms this peer needs, expanded from the room it stands in. The graph and
        /// its cache live in <see cref="PfeRoomInterestGraphBuilder"/>; the map comes from this
        /// session because only it knows which land is live.</summary>
        private SimPeerInterest BuildInterest(ulong localHash)
        {
            return _interest.BuildInterest(localHash, CurrentMap());
        }

        private static bool Contains(List<uint> values, uint value)
        {
            for (int i = 0; i < values.Count; i++)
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

            // The projector is a container singleton and outlives this session. Withdraw the
            // consumer so a session that returns to the title screen stops paying for a snapshot
            // nobody reads (0.37 ms/tick of a 2.48 ms tick); the next session re-attaches, which
            // re-baselines it — a new receiver has never seen this producer's frames.
            if (_projector != null) _projector.SetConsumerAttached(false);

            WorldItemPickup.OnReplicatedPickupRequested = null;
            PlayerInventory.ReplicatedDropHandler = null;
            MapBridge.IsClientMultiplayer = null;
            MapBridge.CoopPartyTotal = null;
            MapBridge.CoopOtherPlayersDownedOrDead = null;
            MapBridge.CoopOtherPlayersDownedOrDeadForSlot = null;
            MapBridge.HostPartyResurrect = null;
            MapBridge.RemoteReviveTargetProbe = null;
            MapBridge.OnHostLandExpanded = null;
            MapBridge.OnHostLandTransitionStarted = null;
            MapBridge.OnLandTransitionCompleted = null;
            World.DisposeHostHooks();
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

        /// <summary>Draw the box, and pump the rows on the way past. Both live in
        /// <see cref="PfeNetDebugOverlayRenderer"/>; this pair stays because Unity only calls
        /// <c>OnGUI</c> on the <c>MonoBehaviour</c>, and because <c>Update</c> must be able to pump
        /// the rows without drawing anything.</summary>
        private void OnGUI()
        {
            Overlay.OnGUI();
        }

        private void PumpOverlayRows()
        {
            Overlay.PumpOverlayRows();
        }
    }
}
