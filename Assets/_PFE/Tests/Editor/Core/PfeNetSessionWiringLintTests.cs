﻿using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Core.Ids;
using PFE.Core.Scripting;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Wiring lints for the FishNet view-layer adapter.
    ///
    /// <para><b>Why lints and not runtime tests.</b> The adapter is a <c>MonoBehaviour</c> created by
    /// <c>[RuntimeInitializeOnLoadMethod]</c> on a runtime <c>NetworkManager</c>. Offline, any
    /// <c>AddComponent</c> throws <c>SecurityException: ECall methods must be packaged into a system
    /// module</c> before the first assertion. The defects that matter most here are <b>wiring</b>
    /// defects — a missing compile entry, an authentication default left on, an unreliable channel,
    /// a snapshot never handed to the renderer — and every one of them compiles cleanly. A
    /// stripped-source lint is the only guard that can actually fail in this harness.</para>
    ///
    /// <para><b>Why compilation registration is asserted here.</b> The generated csprojs use
    /// <c>EnableDefaultItems=false</c>. A new <c>.cs</c> file that is not listed compiles zero errors
    /// and silently does not exist in the offline assembly — exactly the false-green that started
    /// this fixture. Unity regenerates csprojs on import, but the offline type-check used to verify
    /// the adapter does not.</para>
    /// </summary>
    [TestFixture]
    public class PfeNetSessionWiringLintTests
    {
        private const string CodecFile = "PfeReplicationCodec.cs";
        private const string BroadcastFile = "PfeReplicationBroadcast.cs";
        private const string WireFile = "PfeFishNetWire.cs";
        private const string SinkFile = "PfeRemoteCommandSink.cs";
        private const string ApplierFile = "PfeReplicationWorldApplier.cs";
        private const string SessionFile = "PfeReplicationSession.cs";
        private const string OverlayFile = "PfeNetDebugOverlayRenderer.cs";
        private const string InterestGraphFile = "PfeRoomInterestGraphBuilder.cs";
        private const string WorldCoordinatorFile = "PfeWorldContractCoordinator.cs";
        private const string ReconcilerFile = "PfeLocalPlayerReconciler.cs";
        private const string LootHandlerFile = "PfeLootAndLandReplicationHandler.cs";
        private const string InteractSinkFile = "PfeInteractSink.cs";
        private const string BodyRulesFile = "PfeRemoteBodyRules.cs";
        private const string BodyFile = "PfeRemoteBody.cs";
        private const string InterpolationRulesFile = "PfeRemoteInterpolationRules.cs";
        private const string ResolverFile = "PfeNetLaunchResolver.cs";
        private const string WorldContractFile = "PfeWorldContract.cs";
        private const string WorldBroadcastFile = "PfeWorldContractBroadcast.cs";
        private const string WeaponCatalogFile = "PfeRemoteWeaponCatalog.cs";
        private const string WeaponViewFile = "PfeRemoteWeaponView.cs";
        private const string ProjectileRulesFile = "PfeRemoteProjectileRules.cs";
        private const string ProjectileViewFile = "PfeRemoteProjectileView.cs";
        private const string ProjectileDisplayFile = "PfeRemoteProjectileDisplay.cs";
        private const string MirrorFile = "PfeUnitMirror.cs";
        private const string LoadoutBuilderFile = "PfePeerLoadoutBuilder.cs";
        private const string LoadoutApplierFile = "PfePeerLoadoutApplier.cs";
        private const string PeerInventoryMirrorFile = "PfePeerInventoryMirror.cs";

        private const string CoreBridgeFile = "PfeNetLaunchData.cs";
        private const string MenuManagerFile = "MainMenuManager.cs";
        private const string MenuBootstrapperFile = "MainMenuSceneBootstrapper.cs";

        /// <summary>
        /// The files that stayed in <c>PFE.Net.FishNet</c> — everything that names FishNet or a
        /// <c>MonoBehaviour</c>. The seven pure files are in <see cref="CoreFiles"/> and
        /// <c>Assets/PfeNet/Core/</c>.
        /// </summary>
        private static readonly string[] AdapterFiles =
        {
            BroadcastFile, WireFile, ApplierFile, SessionFile, OverlayFile,
            InterestGraphFile, WorldCoordinatorFile, ReconcilerFile, LootHandlerFile,
            InteractSinkFile,
            BodyFile,
            "PfeRemotePlayerUnit.cs",
            "PfeRemoteReviveInteractable.cs",
            "PfeNetSyncDebugOverlay.cs",
            "PfePeerAppearanceCodec.cs",
            "PfeWireTelemetry.cs",
            WorldBroadcastFile,
            WeaponCatalogFile, WeaponViewFile,
            ProjectileViewFile, ProjectileDisplayFile,
            MirrorFile,
            LoadoutBuilderFile, LoadoutApplierFile,
        };

        private static string Root => SourceLint.ProjectRoot();

        private static string AdapterDir => Path.Combine(Root, "Assets", "PfeNet");

        /// <summary>
        /// The FishNet-free half of the adapter: its own assembly, so <c>PFE.Tests</c> can reference it
        /// and the codec/rules/sink/contract have executable tests instead of source lints.
        /// </summary>
        private static string NetCoreDir => Path.Combine(AdapterDir, "Core");

        /// <summary>The files that moved into <c>PFE.Net.Core</c>. Kept as a list because
        /// <c>EnableDefaultItems=false</c> means an unlisted file compiles into nothing.</summary>
        private static readonly string[] CoreFiles =
        {
            CodecFile, SinkFile, BodyRulesFile, InterpolationRulesFile, ResolverFile, WorldContractFile,
            ProjectileRulesFile,
            // Added 2026-12-06. Both were in the folder and in the csproj but not in this list, so
            // EveryAdapterSourceIsRegisteredInItsAssemblyCsproj was comparing 10 files against 7 and
            // had been red since the fault-injector round — a permanently-red guard is worse than no
            // guard, because it makes every mutant aimed at it look killed.
            "PfeReplicationDeliveryRules.cs",
            "PfeFaultInjectingWire.cs",
            PeerInventoryMirrorFile,
        };

        private static string ReadAdapter(string file)
        {
            string full = Path.Combine(AdapterDir, file);
            if (!File.Exists(full)) full = Path.Combine(NetCoreDir, file);
            Assert.IsTrue(File.Exists(full), "Adapter source missing: " + file);
            string stripped = SourceLint.StripCommentsAndStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; every assertion below could be satisfied by a comment.");
            return stripped;
        }

        /// <summary>Task 2.3 moved the owner play-test panel out of the session. Every assertion
        /// about a row now reads the renderer, and <see cref="SourceLint.MethodBody"/> fails loudly
        /// on a signature it cannot find, so a stale target cannot pass as coverage.</summary>
        private static string ReadOverlay()
        {
            return ReadAdapter(OverlayFile);
        }

        /// <summary>The world/campaign handshake, which task 2.3 moved out of the session. Reads
        /// with literals kept because its assertions pin expressions and campaign lookups.</summary>
        private static string ReadWorld()
        {
            string full = Path.Combine(AdapterDir, WorldCoordinatorFile);
            Assert.IsTrue(File.Exists(full), "Coordinator source missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        /// <summary>The renderer with its string literals kept, for the rows that print a label: an
        /// identifier-only needle is satisfied by a line that mentions the field and prints nothing.</summary>
        private static string ReadOverlayWithStrings()
        {
            string full = Path.Combine(AdapterDir, OverlayFile);
            Assert.IsTrue(File.Exists(full), "Renderer source missing: " + full);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        private static void AssertContains(string source, string needle, string why)
        {
            Assert.That(source, Does.Contain(needle), why);
        }

        private static void AssertAbsent(string source, string needle, string why)
        {
            Assert.That(source, Does.Not.Contain(needle), why);
        }

        private static string MenuDir => Path.Combine(Root, "Assets", "_PFE", "UI", "MainMenu");

        private static string CoreDir => Path.Combine(Root, "Assets", "_PFE", "Core");

        private static string ProjectorDir =>
            Path.Combine(Root, "Assets", "_PFE", "Systems", "Replication");

        private const string MotorFile = "TilePhysicsController.cs";

        private static string MotorDir => Path.Combine(Root, "Assets", "_PFE", "Systems", "Physics");

        /// <summary>The motor lives outside Assets/PfeNet, so ReadAdapter cannot reach it. It is the
        /// third writer of a mirrored unit's transform and the only one that was still running.</summary>
        private static string ReadMotor()
        {
            return ReadSource(Path.Combine(MotorDir, MotorFile));
        }

        /// <summary>The producer lives outside Assets/PfeNet, so ReadAdapter cannot reach it. A
        /// cached-null lookup inside this file is the one defect that leaves every PfeNet counter
        /// green while emitting no units at all.</summary>
        private static string ReadProjector()
        {
            return ReadSource(Path.Combine(ProjectorDir, "SimProjectileSnapshotProjector.cs"));
        }

        /// <summary>Reads a project source with comments removed but literals preserved, so lints can
        /// pin an exact expression (a bare identifier survived M40 while printing nothing).</summary>
        private static string ReadSource(string fullPath)
        {
            Assert.IsTrue(File.Exists(fullPath), "Source missing: " + fullPath);
            string stripped = SourceLint.StripCommentsKeepStrings(File.ReadAllText(fullPath));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The stripper did not strip; a comment could satisfy every assertion below.");
            return stripped;
        }

        private static string ReadMenu(string file)
        {
            return ReadSource(Path.Combine(MenuDir, file));
        }

        [Test]
        public void Control_TheLintCanActuallyFail()
        {
            string source = ReadAdapter(SessionFile);
            Assert.Throws<AssertionException>(
                () => AssertContains(source, "__NO_SUCH_SYMBOL_IN_THE_ADAPTER__", "control"),
                "A lint that cannot report a missing symbol is not a guard.");
            AssertContains(source, "public sealed class PfeReplicationSession",
                "Positive control: the stripped file still contains real code.");
        }

        [Test]
        public void EveryAdapterSourceIsRegisteredInItsAssemblyCsproj()
        {
            // EnableDefaultItems=false: an unlisted file is a 0-error build that compiled nothing. The
            // two halves now live in two assemblies, so each is checked against its own csproj.
            AssertFolderIsCompiled(AdapterDir, AdapterFiles, "PFE.Net.FishNet.csproj");
            AssertFolderIsCompiled(NetCoreDir, CoreFiles, "PFE.Net.Core.csproj");
        }

        private static void AssertFolderIsCompiled(string dir, string[] expected, string csprojName)
        {
            string csprojPath = Path.Combine(Root, csprojName);
            Assert.IsTrue(File.Exists(csprojPath),
                "Missing generated project " + csprojName + ". Unity must re-import the asmdefs before " +
                "this lint can read them; a stale tree is not evidence that the file is compiled.");
            string csproj = File.ReadAllText(csprojPath);

            string[] actual = Directory.GetFiles(dir, "*.cs", SearchOption.TopDirectoryOnly);
            var names = new List<string>();
            for (int i = 0; i < actual.Length; i++) names.Add(Path.GetFileName(actual[i]));

            names.Sort(StringComparer.Ordinal);
            Assert.That(names.Count, Is.EqualTo(expected.Length),
                "The file set under " + dir + " changed; this lint must be updated rather than left to pass.");

            for (int i = 0; i < expected.Length; i++)
            {
                string include = "Assets\\PfeNet\\" +
                    (dir == NetCoreDir ? "Core\\" : string.Empty) + expected[i];
                Assert.That(csproj, Does.Contain("<Compile Include=\"" + include + "\" />"),
                    "Missing compile item — a build without this file reports 0 errors: " + include);
            }
        }

        [Test]
        public void EveryAdapterSourceHasItsOwnMetaAndTheFolderHasOneToo()
        {
            AssertFolderHasOneMetaPerFile(AdapterDir, AdapterFiles);
            AssertFolderHasOneMetaPerFile(NetCoreDir, CoreFiles);
        }

        private static void AssertFolderHasOneMetaPerFile(string dir, string[] files)
        {
            string folderMeta = dir + ".meta";
            Assert.IsTrue(File.Exists(folderMeta), folderMeta + " is missing.");
            Assert.That(File.ReadAllText(folderMeta), Does.Contain("folderAsset: yes"));

            var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var guid = new Regex(@"^guid:\s*([0-9a-f]{32})\s*$", RegexOptions.Multiline);
            for (int i = 0; i < files.Length; i++)
            {
                string metaPath = Path.Combine(dir, files[i] + ".meta");
                Assert.IsTrue(File.Exists(metaPath), "Missing .meta: " + metaPath);
                Match match = guid.Match(File.ReadAllText(metaPath));
                Assert.That(match.Success, Is.True, "No 32-hex guid in " + metaPath);
                Assert.That(guids.Add(match.Groups[1].Value), Is.True,
                    "Duplicate adapter guid: " + match.Groups[1].Value);
            }
            Assert.That(guids.Count, Is.EqualTo(files.Length));
        }

        /// <summary>
        /// Task 2.2, pinned. The pure half must be its own assembly with <b>no</b> FishNet reference —
        /// that is the whole point: <c>PFE.Tests</c> can reference it, so the codec and the wire rules
        /// are executed by fixtures instead of described by regexes. The FishNet half then depends on it
        /// and declares the constraint that keeps a FishNet-less clone compiling.
        ///
        /// <para><b>This replaces a lint that asserted the opposite.</b> The old fixture pinned "no asmdef
        /// here, because asmdef edits are owner-only" — a workaround that kept the adapter out of every
        /// offline build, which is exactly how the v11 admissibility bug shipped.</para>
        /// </summary>
        [Test]
        public void ThePureHalfHasItsOwnFishNetFreeAssembly()
        {
            string corePath = Path.Combine(NetCoreDir, "PFE.Net.Core.asmdef");
            Assert.IsTrue(File.Exists(corePath), "PFE.Net.Core.asmdef is missing from Assets/PfeNet/Core.");
            string core = File.ReadAllText(corePath);
            Assert.That(core, Does.Contain("\"name\": \"PFE.Net.Core\""));
            Assert.That(core, Does.Not.Contain("FishNet"),
                "The FishNet-free assembly references FishNet; the split would buy nothing.");

            string adapterPath = Path.Combine(AdapterDir, "PFE.Net.FishNet.asmdef");
            Assert.IsTrue(File.Exists(adapterPath), "PFE.Net.FishNet.asmdef is missing from Assets/PfeNet.");
            string adapter = File.ReadAllText(adapterPath);
            Assert.That(adapter, Does.Contain("\"name\": \"PFE.Net.FishNet\""));
            Assert.That(adapter, Does.Contain("\"PFE.Net.Core\""),
                "The adapter half must reference the pure half rather than compile a second copy of it.");
            Assert.That(adapter, Does.Contain("\"FISHNET\""),
                "Without the constraint a clone with no Assets/FishNet fails to resolve FishNet.Runtime.");

            Assert.That(File.Exists(Path.Combine(NetCoreDir, "PFE.Net.Core.asmdef.meta")), Is.True,
                "An asmdef without a .meta gets a new guid on import and breaks the reference.");
        }

        [Test]
        public void SessionIsCreatedAtRuntimeAndTicksAtViewAligned()
        {
            string source = ReadAdapter(SessionFile);
            AssertContains(source,
                "[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]",
                "Without a runtime bootstrap no player build ever starts a network session.");
            AssertContains(source, "public int TickOrder => SimTickOrder.ViewAligned;",
                "A higher TickOrder is skipped by the SimLoop pause gate; the network would freeze.");
            AssertContains(source, "loop.Register(this);",
                "The session must actually be registered or SimTick is never called.");
            AssertContains(source, "UnityEngine.Object.DontDestroyOnLoad(go);",
                "The bootstrap GameObject must survive a room/scene transition.");
        }

        [Test]
        public void NetworkManagerIsCreatedInactiveWithAnEmptyPrefabCollection()
        {
            string source = ReadAdapter(SessionFile);
            string body = SourceLint.MethodBody(source, "private void Configure(PfeNetConfig config)");
            AssertContains(body, "ScriptableObject.CreateInstance<SinglePrefabObjects>()",
                "FishNet's ValidateSpawnablePrefabs fails in play mode on a null field.");
            AssertContains(body, "_manager = netGo.AddComponent<NetworkManager>();",
                "The NetworkManager must be runtime-created; no scene owns one.");
            int deactivate = body.IndexOf("netGo.SetActive(false)", StringComparison.Ordinal);
            int add = body.IndexOf("AddComponent<NetworkManager>()", StringComparison.Ordinal);
            int activate = body.IndexOf("netGo.SetActive(true)", StringComparison.Ordinal);
            Assert.That(deactivate, Is.GreaterThanOrEqualTo(0));
            Assert.That(add, Is.GreaterThan(deactivate),
                "AddComponent on an ACTIVE object runs Awake before SpawnablePrefabs is assigned.");
            Assert.That(activate, Is.GreaterThan(add),
                "Activation must run FishNet's full initialisation after the assignment.");
        }

        [Test]
        public void BothFishNetBroadcastEndpointsAreRegisteredWithoutAuthentication()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session,
                "_manager.ServerManager.RegisterBroadcast<PfeReplicationBroadcast>(",
                "The host must listen for join requests, acks and command batches.");
            AssertContains(session, "requireAuthentication: false",
                "FishNet defaults to true; with no authenticator every client broadcast is kicked.");
            AssertContains(session,
                "_manager.ClientManager.RegisterBroadcast<PfeReplicationBroadcast>(OnClientBroadcast)",
                "The client must listen for accept, baseline chunks and snapshots.");
            AssertContains(session, "OnServerBroadcast", "Host receive handler is missing.");
            AssertContains(session, "OnClientBroadcast", "Client receive handler is missing.");
        }

        [Test]
        public void WireRoutesUnreliableOnlyForTheLossTolerantKinds()
        {
            string wire = ReadAdapter(WireFile);
            AssertContains(wire, "requireAuthenticated: false",
                "Server-side Broadcast defaults to requiring authentication too.");

            // Exactly the loss-tolerant kinds are repaired at the app layer when lost — host →
            // client snapshots (the tile journal repeats unacked events, loot is full-replace),
            // client → host command batches (the redundant N-command window repeats missed
            // commands), and the liveness heartbeat (a ping that waits behind a retransmit has
            // already failed at its job). Everything that must arrive (join, baseline, acks,
            // interest, room transitions, grants, land events) stays on Channel.Reliable.
            //
            // The list is ONE table, `RidesUnreliable`, and both send branches read it. The previous
            // shape inlined a ternary per branch, which is how the heartbeat came to ride Reliable
            // while advancing its own counter — the sender believed it was unreliable and the wire
            // disagreed.
            string send = SourceLint.MethodBody(wire, "private void SendCore(SimReplicationEnvelope envelope)");
            Assert.That(Regex.Matches(send, Regex.Escape("RidesUnreliable(envelope.Kind)")).Count,
                Is.EqualTo(2),
                "Both directions must route through the single unreliable-kind table.");

            Assert.That(Regex.Matches(send, Regex.Escape("Channel.Unreliable")).Count, Is.EqualTo(2),
                "Exactly two legs may ride the unreliable channel: the host snapshot and the client " +
                "command batch. Any third unreliable leg drops a must-arrive packet silently.");
            Assert.That(Regex.Matches(send, Regex.Escape("Channel.Reliable")).Count, Is.EqualTo(2),
                "Each direction keeps exactly one reliable fallthrough for its must-arrive kinds.");
            AssertContains(send, "_manager.ClientManager.Broadcast(message, channel)",
                "The client send must use the routed channel variable, not a bare Channel.Reliable.");

            string routing = SourceLint.MethodBody(wire,
                "private static bool RidesUnreliable(SimReplicationMessageKind kind)");
            AssertContains(routing, "SimReplicationMessageKind.Snapshot",
                "Snapshots are repaired by the next one and the tile journal; they must not block.");
            AssertContains(routing, "SimReplicationMessageKind.PlayerCommandBatch",
                "A lost input batch is repaired by the redundant window; it must not block.");
            AssertContains(routing, "SimReplicationMessageKind.Heartbeat",
                "A liveness ping that waits behind a retransmit arrives exactly when it is useless.");
            Assert.That(Regex.Matches(routing, Regex.Escape("SimReplicationMessageKind.")).Count,
                Is.EqualTo(3),
                "The unreliable set is closed: adding a kind here must be a deliberate edit, not a "
                + "widening that silently makes a must-arrive message lossy.");

            string broadcast = ReadAdapter(BroadcastFile);
            AssertContains(broadcast, "public struct PfeReplicationBroadcast : IBroadcast",
                "One message type keeps all envelope kinds in a single registered broadcast.");
            AssertContains(broadcast, "GenericWriter<PfeReplicationBroadcast>.SetWrite(WriteBroadcast);",
                "Without an explicit writer a player build that skipped ILPP drops every packet.");
            AssertContains(broadcast, "GenericReader<PfeReplicationBroadcast>.SetRead(ReadBroadcast);",
                "Without an explicit reader the receive side cannot decode the broadcast.");
        }

        [Test]
        public void WireAdmissionOwnsNoSecondCopyOfTheKindRange()
        {
            // The v11 regression: the adapter's IsKnownKind kept a literal upper bound of
            // PeerRoomTransition, so all seven new kinds were admitted by the pure endpoint and then
            // dropped at the transport boundary — a grant, a land expansion, a peer-left and a
            // heartbeat all vanished with only a refused-envelope counter to show for it. The range
            // must have exactly one home, in the protocol rules, and the adapter must read it.
            string codec = ReadAdapter(CodecFile);
            AssertContains(codec, "return SimReplicationProtocolRules.IsKnownKind(kind);",
                "The adapter must delegate the kind range. A local literal is how every v11 kind "
                + "was silently dropped.");
            AssertAbsent(codec, "PeerRoomTransition",
                "A local upper bound is the exact bug this pins; the highest kind lives in "
                + "SimReplicationProtocolRules.HighestKnownKind.");
            AssertContains(codec, "SimReplicationProtocolRules.AllowsEmptyPayload(envelope.Kind)",
                "A blanket Payload.Length > 0 makes the empty heartbeat inadmissible, so an idle "
                + "peer times out while its heartbeats are sent and refused.");

            string rules = SourceLint.ReadStripped("Sim/Replication/SimReplicationEnvelope.cs");
            AssertContains(rules, "HighestKnownKind = SimReplicationMessageKind.CampaignQuest",
                "The highest kind must be the enum's last member, or the two drift again.");
            AssertContains(rules, "kind <= HighestKnownKind",
                "The range must be expressed against the constant, never a literal.");
        }

        [Test]
        public void SessionWiresTheWholeV5LoopIncludingTheCommandUplink()
        {
            string source = ReadAdapter(SessionFile);
            AssertContains(source, "new SimReplicationHost(sessionId, projector, Wire, _config.ChunkSize,",
                "The host must publish snapshots from the projector.");
            AssertContains(source, "new SimReplicationClient(_clientNonce, Wire)",
                "The client endpoint must share the same wire.");
            AssertContains(source, "_client.Join(BuildInterest(_declaredLocalHash));",
                "Without a join the host never admits the peer.");
            AssertContains(source, "_client.SendCommands(player.CommandBuffer, _config.CommandWindow);",
                "A v5 handshake that never sends intent is not two players.");
            AssertContains(source, "PfeRemoteCommandSink",
                "Admitted remote commands need a host-side consumer.");
        }

        [Test]
        public void HostBindsEachAdmittedPeerToTheConnectionItsJoinCameFrom()
        {
            string source = ReadAdapter(SessionFile);
            string body = SourceLint.MethodBody(source,
                "private void OnServerBroadcast(NetworkConnection connection, PfeReplicationBroadcast message, Channel channel)");
            AssertContains(body, "_router.BeginReceive(connectionId)",
                "Join accept and baseline chunks are emitted inside Receive, before a peer binding exists.");
            AssertContains(body, "_router.EndReceive();",
                "A leaked receive scope would route every later snapshot to the last sender.");
            AssertContains(body, "_router.Bind(peerId, connectionId)",
                "Outside Receive the wire has only PeerId to route with.");
            AssertContains(body, "_host.Receive(envelope);",
                "The host endpoint must actually consume the envelope.");
        }

        [Test]
        public void ClientAppliesTheBaselineAndTheTileJournalToTheView()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session, "_client.LastAdmittedSnapshot",
                "Admission already decoded the packet; the view must apply that snapshot, not re-read the bytes.");
            AssertAbsent(session, "SimSnapshotSerializer.Deserialize(",
                "A second decode of the same bytes was the 15 Hz double parse this seam removed.");
            AssertContains(session, "_applier.Apply(snapshot);",
                "Accepted state must reach the visible rooms.");
            AssertContains(session, "_applier.RefreshRooms(map);",
                "Rooms stream in and out; a stale hash table would silently skip geometry.");

            string applier = ReadAdapter(ApplierFile);
            AssertContains(applier, "query.ApplyMutations(",
                "The tile write must go through the room's own query service.");
            AssertContains(applier, "room.NotifyTilesMutated(entry.Value.ToRect());",
                "Without the notification the renderer and collider chain never rebuild.");
            AssertContains(applier, "_appliedSequences.Contains(mutation.EventSequence)",
                "Repeated unacknowledged events must not rebuild the same room every tick.");
        }

        [Test]
        public void ClientReceiveCallbackCatchesPayloadFailures()
        {
            string source = ReadAdapter(SessionFile);
            string body = SourceLint.MethodBody(source,
                "private void OnClientBroadcast(PfeReplicationBroadcast message, Channel channel)");
            AssertContains(body, "catch (Exception ex)",
                "An uncaught throw unwinds FishNet's receive loop and aborts the remaining packets.");
            AssertContains(body, "_receiveFailures++",
                "A refused payload must be counted, not silently swallowed.");
            AssertAbsent(body, "ReadBaselineChunk",
                "The client endpoint already parsed the chunk; parsing it again in the callback is the double read.");
        }

        [Test]
        public void PureSimReplicationSourcesNeverNameFishNet()
        {
            // The transport seam is ISimReplicationWire. A FishNet type in PFE.Sim would make the
            // whole pure layer unbuildable offline and untestable without the plugin.
            string dir = Path.Combine(Root, "Assets", "_PFE", "Sim", "Replication");
            string[] files = Directory.GetFiles(dir, "*.cs", SearchOption.TopDirectoryOnly);
            Assert.That(files.Length, Is.GreaterThan(0));
            for (int i = 0; i < files.Length; i++)
            {
                string stripped = SourceLint.StripCommentsAndStrings(File.ReadAllText(files[i]));
                AssertAbsent(stripped, "FishNet",
                    "PFE.Sim must stay transport-neutral: " + Path.GetFileName(files[i]));
                AssertAbsent(stripped, "NetworkManager",
                    "PFE.Sim must stay transport-neutral: " + Path.GetFileName(files[i]));
            }
        }

        // ── Remote body (F-12) ──────────────────────────────────────────────────────────

        [Test]
        public void RemoteBodyIsBuiltDisabledThenActivated()
        {
            // Every Awake in this repo resolves siblings with one non-retrying GetComponent. A
            // component added after its dependency on an ACTIVE object holds null forever, so the
            // body must be assembled while inactive and activated once at the end.
            string body = ReadAdapter(BodyFile);
            int deactivate = body.IndexOf("go.SetActive(false)", StringComparison.Ordinal);
            int firstAdd = body.IndexOf("AddComponent<", StringComparison.Ordinal);
            int activate = body.IndexOf("go.SetActive(true)", StringComparison.Ordinal);

            Assert.That(deactivate, Is.GreaterThanOrEqualTo(0), "The body must be created inactive.");
            Assert.That(firstAdd, Is.GreaterThan(deactivate),
                "The first AddComponent must happen while the object is inactive.");
            Assert.That(activate, Is.GreaterThan(firstAdd),
                "Activation must be last, so every Awake runs against a fully built object.");
            AssertContains(body, "AttachVisual(go, ctx);",
                "A body with no SpriteRenderer exists, ticks and is invisible.");
        }

        [Test]
        public void RemoteBodyIsDrivenOnlyByANewCommand()
        {
            // SetIntent consumes the command's one-shot edges. Re-applying a held command every tick
            // would re-fire jump and dash for as long as the peer stands still.
            string body = ReadAdapter(BodyFile);
            AssertContains(body, "PfeRemoteBodyRules.IsNewerCommand(command.Sequence, _lastCommandSequence)",
                "The body must refuse a command it already applied.");
            AssertContains(body, "Locomotion.SetIntent(",
                "The admitted intent must actually reach the locomotion.");
            AssertContains(body, "_lastCommandSequence = command.Sequence;",
                "The applied sequence must be recorded, or every tick looks new.");
        }

        [Test]
        public void HostBodyIsSimulatedAndClientBodyIsDisplayOnly()
        {
            string body = ReadAdapter(BodyFile);
            AssertContains(body, "if (ctx.Simulated)",
                "Only the host builds a motor and a locomotion; a client-side step would fight the "
                + "position the host just replicated.");
            AssertContains(body, "if (!_simulated || Locomotion == null) return;",
                "Drive must be a no-op on a display body.");
            AssertContains(body, "if (_simulated) return;",
                "ApplyState must be a no-op on a simulated body.");

            string session = ReadAdapter(SessionFile);
            AssertContains(session, "BuildBody((byte)peerId, simulated: true);",
                "The host must build a body for each newly admitted peer.");
            AssertContains(session, "BuildBody(PfeRemoteBodyRules.HostSlot, simulated: false);",
                "On a client the host's player is the remote avatar.");
        }

        [Test]
        public void SessionDrivesHostBodiesAndPlacesClientBodies()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session, "DriveBodies();",
                "A host body with no driver is a statue.");
            AssertContains(session, "_sink.TryDequeueNextBounded(",
                "The driver must drain queued commands in FIFO order so one-shot edges are not overwritten.");
            // The body's motor steps on Unity's fixed clock, so two commands driven inside one host
            // tick apply the first one's levels for zero steps and then overwrite them — while still
            // acking that tick to the peer. One command per tick, with the backlog coalesced instead.
            AssertAbsent(session, "steps = pending > 3 ? 2 : 1",
                "Draining two commands in one tick silently discards the first command's intent.");
            AssertContains(session, "PfeRemoteCommandSink.MaxDrainBacklog",
                "The backlog must be bounded by the sink, or jitter becomes permanent latency.");
            AssertContains(session, "ApplyBodyStates(snapshot);",
                "A client body that never receives state never moves.");
            AssertContains(session, "local.CaptureSimState()",
                "The spawn position must come from the real rig, not an invented constant.");
        }

        [Test]
        public void RemoteBodyIdentityIsTheSharedPlayerScheme()
        {
            // Both processes must derive the same hash, or the client applies every unit to "not
            // mine" and the avatar silently never moves.
            string rules = ReadAdapter(BodyRulesFile);
            AssertContains(rules, "EntityId.CreateForPlayer(slot)",
                "The body id must be the deterministic per-slot player id.");
            AssertAbsent(rules, "CreateRuntime(",
                "A tick/counter id differs per process, so the two sides could never agree.");
            AssertAbsent(rules, "UnityEngine",
                "The rules must stay pure: the offline wall executes this file, and a UnityEngine "
                + "type would drag the whole scene into a headless fixture.");
            AssertContains(rules, "return bodySlot != localSlot;",
                "A body for the local slot duplicates the local player's hash.");
        }

        // ── Scene lifetime, diagnostics and disconnect teardown (P0) ────────────────────

        [Test]
        public void FishNetPersistsTheRuntimeManagerAndTheSessionReportsADeadGameScope()
        {
            // CORRECTION to an earlier diagnosis: the runtime NetworkManager does NOT die when
            // MainMenuScene is replaced by SampleScene. FishNet's own Awake calls
            // SetDontDestroyOnLoad() and the serialized flag defaults to true. Adding a second
            // DontDestroyOnLoad(netGo) would be a guard that cannot fail. Pin the real mechanism
            // instead, so a plugin upgrade that flips the default is caught.
            string pluginPath = Path.Combine(Root, "Assets", "FishNet", "Runtime", "Managing",
                "NetworkManager.cs");
            Assert.IsTrue(File.Exists(pluginPath), "FishNet NetworkManager.cs moved; this lint must be updated.");
            string plugin = SourceLint.StripCommentsAndStrings(File.ReadAllText(pluginPath));
            AssertContains(plugin, "class NetworkManager",
                "Positive control: the stripped file still contains real plugin code.");
            AssertContains(plugin, "private bool _dontDestroyOnLoad = true;",
                "If this default flips, the runtime-created manager dies at the first scene load.");
            AssertAbsent(plugin, "private bool _dontDestroyOnLoad = false;",
                "Absent control: the false default must not be present.");
            AssertContains(SourceLint.MethodBody(plugin, "private void SetDontDestroyOnLoad()"),
                "DontDestroyOnLoad(this);", "The persistence flag must actually be acted on.");
            AssertContains(SourceLint.MethodBody(plugin, "private void Awake()"),
                "SetDontDestroyOnLoad();", "Awake must invoke persistence during manager initialisation.");

            // The reachable defect is the OTHER side of the lifetime: this session is persistent but
            // the GameLifetimeScope that owns its SimLoop is scene-scoped. Return-to-title then New
            // Game leaves the session reporting initialized while nothing ticks it.
            string session = ReadAdapter(SessionFile);
            string update = SourceLint.MethodBody(session, "private void Update()");
            AssertContains(update, "if (_scope != null) return;",
                "Without the live-scope check the dead-scope counter would run every frame.");
            AssertContains(update, "_staleScopeFrames++;",
                "A dead game scope must be counted, not silently swallowed.");
            AssertContains(SourceLint.MethodBody(session,
                "private void EnsureInitialized()"), "_scope = scope;",
                "The scope must be cached or it can never be checked after the scene load.");
            AssertContains(SourceLint.MethodBody(ReadOverlay(), "internal void PumpOverlayRows()"),
                "_staleScopeFrames", "The counter is useless if the overlay never prints it.");
        }

        [Test]
        public void OverlayReportsEveryRemoteBodyCounterAndError()
        {
            // Wire/host/client counters alone say "nothing wrong" for a body that was never built,
            // never driven, or never placed. Each of those has a distinct counter on PfeRemoteBody.
            string session = ReadAdapter(SessionFile);
            string gui = SourceLint.MethodBody(ReadOverlay(), "internal void PumpOverlayRows()");
            AssertContains(gui, "_bodiesBuilt", "A body that was never built is otherwise invisible.");
            AssertContains(gui, "_bodyFailures", "A failed TryCreate must be counted on the panel.");
            AssertContains(gui, "_bodiesRemoved", "Teardown must be visible on the panel.");
            AssertContains(gui, "_bodyBySlot.Count",
                "The two indexes must be shown separately: a divergence is a real defect.");
            AssertContains(gui, "_lastBodyError", "The named body failure must be printed.");
            AssertContains(gui, "for (int i = 0; i < _session._bodies.Count; i++)",
                "Per-body rows are the only way to tell which peer is stuck.");
            AssertContains(gui, "body.AppliedCommands", "Host-side drive count is missing.");
            AssertContains(gui, "body.AppliedStates", "Client-side placement count is missing.");
            AssertContains(gui, "body.SkippedStaleCommands", "The command gate must be observable.");
            AssertContains(gui, "body.SkippedForeignStates", "The identity filter must be observable.");
            AssertContains(gui, "body.Slot", "A row without a slot cannot be matched to a peer.");

            // Pin the EXPRESSION, not just the identifier. A line that merely mentions the field
            // (`_ = _lastBodyError;`) keeps the identifier present while printing nothing, so an
            // identifier-only needle is a guard that cannot fail. Keeping string literals is the
            // other direction of the stripper and is exactly what a printed label needs.
            string guiWithStrings = SourceLint.MethodBody(ReadOverlayWithStrings(), "internal void OnGUI()");
            AssertContains(guiWithStrings, "GUILayout.Label(",
                "Positive control: the keep-strings stripper left real OnGUI code behind.");

            // The rows moved out of OnGUI into PumpOverlayRows (Update calls it, because OnGUI does
            // not run under -nographics), so the row assertion reads that method and the drawing
            // assertion above keeps reading OnGUI. Both are needed: this test spans the split.
            string rowsWithStrings = SourceLint.MethodBody(ReadOverlayWithStrings(), "internal void PumpOverlayRows()");
            AssertContains(rowsWithStrings, "\"bodyError: \" + _session._lastBodyError",
                "The named body error must actually be rendered, not just referenced.");

            string build = SourceLint.MethodBody(session,
                "private void BuildBody(byte slot, bool simulated)");
            AssertContains(build, "_lastBodyError =",
                "If no failure path records the error, the panel prints a permanent 'none'.");
        }

        [Test]
        public void BodyRoomComesFromTheLandMapNotFromTheLocalUnitTileQuery()
        {
            // Two two-process LAN play-tests, two different dead room sources:
            //   1. local.Room => _tileQuery?.Room; the shipped player prefab never gets a tile query,
            //      so it is null forever ("no local unit/room to copy from" on BOTH peers).
            //   2. RoomStreamingManager.CurrentRoom => _presentationRoom, written only by
            //      ActivateRoom, whose first call on the normal boot path is a DOOR transition.
            //      Bodies appeared only after walking through a door, with failed=1055 / 135.
            // LandMap.currentRoom is live from boot: MapBridge spawns the player into it and
            // CaptureLocalContract() reads the same map that reported 4 rooms on both machines.
            string session = ReadAdapter(SessionFile);
            // ReadAdapter strips string literals (so a brace inside one cannot break MethodBody).
            // The overlay pin needs the literals, so use the keep-strings variant for that one line.
            string raw = ReadOverlayWithStrings();
            string build = SourceLint.MethodBody(session,
                "private void BuildBody(byte slot, bool simulated)");

            AssertContains(build, "RoomInstance room = ResolveBodyRoom(slot, simulated);",
                "The body room must come from the shared resolution path (the peer's own declared "
                + "room when there is one, else the resolver) — not a per-call lookup that can "
                + "silently differ from the room the interest declaration names.");

            string resolveBody = SourceLint.MethodBody(session,
                "private RoomInstance ResolveBodyRoom(byte slot, bool simulated)");
            AssertContains(resolveBody, "return CurrentRoomInstance();",
                "The fallback must still be the shared resolver: a peer that never declared a room "
                + "is built where the host player stands, exactly as before.");
            Assert.That(build.IndexOf("RoomInstance room = local != null ? local.Room : null;",
                    StringComparison.Ordinal), Is.LessThan(0),
                "Absent control: reading local.Room as the room source is the exact runtime defect "
                + "found by the first play-test.");
            AssertContains(build, "UnitController local = player;",
                "PlayerController derives from UnitController; a child lookup finds nothing on "
                + "the shipped rig and leaves the body unbuilt.");
            AssertContains(build, "_lastError.StartsWith(",
                "A body that finally builds after a room transition must clear the sticky error: "
                + "the second play-test showed bodies built=1 live=1 next to a stale bodyError. "
                + "Pin the success-block expression; `_lastBodyError =` alone also occurs on the "
                + "failure path and would pass with the clearing deleted.");

            string resolve = SourceLint.MethodBody(session,
                "private RoomInstance CurrentRoomInstance()");
            AssertContains(resolve, "LandMap map = CurrentMap();",
                "The live LandMap is the only room source proven non-null at boot on BOTH peers.");
            AssertContains(resolve, "map.currentRoom",
                "Pin the expression, not the identifier: a resolver that merely reads a map but "
                + "returns the streaming room would still leave bodies unbuildable until a door.");

            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"room=\" + _session._lastRoomId + \"  source=\" + _session._lastRoomSource",
                "Without a room/source readout the overlay cannot say WHICH lookup was dead; "
                + "two play-tests were spent inferring it from error text alone.");

            string tick = SourceLint.MethodBody(session, "public void SimTick(int tickIndex)");
            AssertContains(tick, "BuildPendingBodies();",
                "A peer can join before the world build produces a room; the one-shot bind "
                + "callback would otherwise leave that peer without a body forever.");
            string pending = SourceLint.MethodBody(session, "private void BuildPendingBodies()");
            AssertContains(pending, "_host.JoinedPeerIds()",
                "The retry must enumerate the peers the host actually admitted.");
        }

        [Test]
        public void DisconnectResolvesThePeerBeforeUnbindAndDestroysTheBody()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session,
                "_manager.ServerManager.OnRemoteConnectionState += OnRemoteConnectionState;",
                "A teardown handler that is never subscribed cannot tear anything down.");

            string callback = SourceLint.MethodBody(session,
                "private void OnRemoteConnectionState(NetworkConnection connection, RemoteConnectionStateArgs args)");
            AssertContains(callback, "_router.TryGetPeer(connectionId, out peerId)",
                "A stopped connection names only a connection id; the body is indexed by peer slot.");
            AssertContains(callback, "_router.Unbind(connectionId);",
                "The router binding for a stopped connection must be released.");
            AssertContains(callback,
                "PfeRemoteBodyRules.TryRemovalSlot(peerId, _localSlot, out slot)",
                "A raw (byte)peerId cast would delete the wrong body for peer 0 or peer > 255.");
            AssertContains(callback, "RemoveBody(slot);",
                "PfeRemoteBody.Destroy() has no caller unless the callback removes the body.");

            int resolve = callback.IndexOf("_router.TryGetPeer", StringComparison.Ordinal);
            int unbind = callback.IndexOf("_router.Unbind", StringComparison.Ordinal);
            Assert.That(resolve, Is.GreaterThanOrEqualTo(0));
            Assert.That(unbind, Is.GreaterThan(resolve),
                "Unbind erases _peerByConnection: resolving afterwards always fails and the body "
                + "survives its own disconnect forever.");
        }

        [Test]
        public void BodyRemovalClearsBothIndexesAndClientStopTearsDownAllBodies()
        {
            string session = ReadAdapter(SessionFile);
            string remove = SourceLint.MethodBody(session, "private void RemoveBody(byte slot)");
            AssertContains(remove, "_bodyBySlot.Remove(slot);",
                "A stale index entry blocks any rejoin with the same slot.");
            AssertContains(remove, "_bodies.RemoveAt(i);",
                "A body left in the list keeps receiving Drive/ApplyState calls.");
            AssertContains(remove, "body.Destroy();",
                "Destruction must actually reach the GameObject.");
            AssertContains(remove, "_bodiesRemoved++;", "Removal must be counted.");

            string removeAll = SourceLint.MethodBody(session, "private void RemoveAllBodies()");
            AssertContains(removeAll, "body.Destroy();", "Every display body must be destroyed.");
            AssertContains(removeAll, "_bodies.Clear();", "The list must be cleared.");
            AssertContains(removeAll, "_bodyBySlot.Clear();", "The slot index must be cleared.");

            AssertContains(SourceLint.MethodBody(session,
                "private void OnClientConnectionState(ClientConnectionStateArgs args)"),
                "RemoveAllBodies();",
                "A client whose host vanished would otherwise keep a statue forever.");
            AssertContains(SourceLint.MethodBody(session, "private void OnDestroy()"),
                "RemoveAllBodies();", "Bodies must not outlive the session that owns them.");
        }

        // ── P1: menu-driven LAN launch ────────────────────────────────────────────────────

        [Test]
        public void ConnectIsAppendedToTheScreenEnumAndHasAShowMethod()
        {
            string manager = ReadMenu(MenuManagerFile);
            Match block = Regex.Match(manager, @"enum MainMenuScreen\s*\{[^}]*\}");
            Assert.That(block.Success, Is.True, "The MainMenuScreen enum disappeared.");
            int about = block.Value.IndexOf("About", StringComparison.Ordinal);
            int connect = block.Value.IndexOf("Connect", StringComparison.Ordinal);
            Assert.That(about, Is.GreaterThanOrEqualTo(0));
            Assert.That(connect, Is.GreaterThan(about),
                "Connect must be APPENDED: these values are serialized on inspector fields, so "
                + "inserting it earlier silently renumbers Options/Mods/About.");

            AssertContains(manager, "public void ShowConnect()",
                "A screen with no show method cannot be reached from the navigation buttons.");
            AssertContains(SourceLint.MethodBody(manager, "public void ShowConnect()"),
                "OpenScreen(MainMenuScreen.Connect);", "The show method must open the new screen.");
        }

        [Test]
        public void ConnectScreenIsRegisteredInTheRuntimeGeneratedMenu()
        {
            string menu = ReadMenu(MenuBootstrapperFile);
            AssertContains(menu, "CanvasGroup connectPanel = BuildConnectPanel(overlayRoot);",
                "The Connect panel must be built with every other runtime screen.");
            AssertContains(menu, "{ MainMenuScreen.Connect, connectPanel }",
                "An unregistered screen falls back to Title with a warning.");
            AssertContains(menu, "\"Connect (LAN)\"", "The navigation item itself is missing.");
            AssertContains(menu, "_menuManager.ShowConnect()",
                "The Connect button must open the Connect screen.");

            string panel = SourceLint.MethodBody(menu,
                "CanvasGroup BuildConnectPanel(RectTransform parent)");
            AssertContains(panel, "PfeNetLaunchRole.Host",
                "A panel with no Host choice cannot start a host session.");
            AssertContains(panel, "PfeNetLaunchRole.Client",
                "A panel with no Join choice cannot start a client session.");
            AssertContains(panel, "_connectAddressInput = MakeInput(",
                "Join needs an address field; falling back to loopback hides a LAN misconfiguration.");
            AssertContains(panel, "_connectPortInput = MakeInput(",
                "The port must be editable, or both machines cannot be told to agree.");
            AssertContains(panel, "PfeNetLaunchRules.DefaultPort",
                "The default port must come from the shared rule, not a second literal.");
            AssertContains(panel, "OnConnectStartPressed",
                "A panel whose Start button is not wired does nothing.");
            AssertContains(panel, "PfeNetLaunchData.ClearPending()",
                "Cancel must discard a request whose scene load never happened.");
        }

        [Test]
        public void ConnectStartWritesTheBridgeBeforeItLoadsTheGameScene()
        {
            string menu = ReadMenu(MenuBootstrapperFile);
            string start = SourceLint.MethodBody(menu, "void OnConnectStartPressed()");
            AssertContains(start, "PfeNetLaunchData.TryRequest(_connectRole, _connectAddressInput?.text, port)",
                "The static bridge is the ONLY seam from PFE.View to the Assembly-CSharp adapter.");
            AssertContains(start, "_connectStatusText.text = \"Cannot start: \" + PfeNetLaunchData.LastError",
                "A refused request must be visible in the panel, not a button that does nothing.");
            AssertContains(start, "return;", "A refused request must not load the game scene.");
            AssertContains(start, "GameBootData.SetPendingNewGame(pending);",
                "A LAN start is still a new-game boot; the game scene needs its settings.");
            AssertContains(start, "SceneLoader.LoadSceneAsync(SampleSceneName",
                "The session watcher only sees the request once the game scene is loading.");

            int request = start.IndexOf("PfeNetLaunchData.TryRequest", StringComparison.Ordinal);
            int scene = start.IndexOf("SceneLoader.LoadSceneAsync", StringComparison.Ordinal);
            Assert.That(request, Is.GreaterThanOrEqualTo(0));
            Assert.That(scene, Is.GreaterThan(request),
                "The bridge must be written BEFORE the scene transition starts.");
            int refusal = start.IndexOf("Cannot start: ", StringComparison.Ordinal);
            Assert.That(refusal, Is.GreaterThan(request),
                "The refusal must be checked after validating, not before.");
        }

        [Test]
        public void NormalNewGameClearsAnyPendingLanLaunch()
        {
            string menu = ReadMenu(MenuBootstrapperFile);
            AssertContains(SourceLint.MethodBody(menu, "void OnStartPressed()"),
                "PfeNetLaunchData.ClearPending();",
                "An ordinary single-player start must not inherit a LAN request whose scene load failed.");
        }

        [Test]
        public void BootstrapCreatesAMenuWatcherAndCommandLineWins()
        {
            string session = ReadAdapter(SessionFile);
            string bootstrap = SourceLint.MethodBody(session, "private static void Bootstrap()");
            AssertContains(bootstrap, "PfeNetLaunchResolver.TryResolveCommandLine(",
                "The command-line play-test path must still be resolved first.");
            AssertContains(bootstrap, "UnityEngine.Object.DontDestroyOnLoad(go);",
                "The watcher must survive the MainMenuScene -> SampleScene transition.");
            AssertContains(bootstrap, "go.AddComponent<PfeReplicationSession>()",
                "Without a live component there is no Update() to poll the bridge.");
            AssertContains(bootstrap, "PfeNetLaunchData.ClearPending();",
                "An explicit switch is an operator override; a stale menu request must be discarded.");
            AssertContains(bootstrap, "session.Configure(cli);", "The CLI path must still configure.");
            AssertContains(bootstrap, "session._awaitMenu = true;",
                "A built player with no switch needs a watcher, not an early return.");

            int clear = bootstrap.IndexOf("PfeNetLaunchData.ClearPending()", StringComparison.Ordinal);
            int configure = bootstrap.IndexOf("session.Configure(cli)", StringComparison.Ordinal);
            Assert.That(clear, Is.GreaterThanOrEqualTo(0));
            Assert.That(configure, Is.GreaterThan(clear),
                "Clearing after Configure would let a stale request start a second session.");

            string poll = SourceLint.MethodBody(session, "private void PollMenuLaunch()");
            AssertContains(poll, "if (!_awaitMenu) return;",
                "Once a config owns the process, a second menu request must be ignored.");
            AssertContains(poll, "PfeNetLaunchData.ConsumePending()",
                "Peek would leave the request pending and start the session again on the next frame.");
            AssertContains(poll, "PfeNetLaunchResolver.TryResolveMenu(request, out config, out reason)",
                "A raw request must be validated before its port is cast to ushort.");
            AssertContains(poll, "_awaitMenu = false;", "The watcher must disarm after one launch.");
            AssertContains(poll, "Configure(config);",
                "Resolving a request without configuring starts no transport at all.");

            string update = SourceLint.MethodBody(session, "private void Update()");
            AssertContains(update, "if (_config == null)",
                "A dormant session must not try to initialise against a menu scene with no container.");
            AssertContains(update, "PollMenuLaunch();", "The watcher has no caller.");
        }

        [Test]
        public void OverlayNamesTheLaunchSourceAndThePendingBridgeValue()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"source=\" + _session._launchSource",
                "Pin the expression, not the identifier: `_ = _launchSource;` would keep the name "
                + "while printing nothing.");
            AssertContains(gui, "PfeNetLaunchData.HasPending",
                "The overlay must be able to say whether a menu request was left unconsumed.");
        }

        [Test]
        public void LaunchBridgeIsRegisteredOnBothSidesOfTheAssemblyBoundary()
        {
            string view = File.ReadAllText(Path.Combine(Root, "PFE.View.csproj"));
            AssertContains(view, "<Compile Include=\"Assets\\_PFE\\Core\\PfeNetLaunchData.cs\" />",
                "EnableDefaultItems=false: an unlisted file is a 0-error build that compiled nothing.");
            string core = File.ReadAllText(Path.Combine(Root, "PFE.Net.Core.csproj"));
            AssertContains(core, "<Compile Include=\"Assets\\PfeNet\\Core\\PfeNetLaunchResolver.cs\" />",
                "The resolver must be part of the pure assembly.");
            string assembly = File.ReadAllText(Path.Combine(Root, "Assembly-CSharp.csproj"));
            AssertAbsent(assembly, "Assets\\PfeNet\\PfeNetLaunchResolver.cs",
                "Absent control: a second copy in the adapter half would be a duplicate type.");
            string wall = File.ReadAllText(Path.Combine(Root, "AgentVerifyWall.csproj"));
            AssertContains(wall, "<ProjectReference Include=\"PFE.Net.Core.csproj\" />",
                "An uncompiled resolver would leave its behaviour tests unexecutable.");

            string bridge = ReadSource(Path.Combine(CoreDir, CoreBridgeFile));
            AssertAbsent(bridge, "FishNet",
                "PFE.View.asmdef does not reference FishNet.Runtime; the bridge must stay plain data.");
            AssertAbsent(bridge, "PfeReplicationSession",
                "PFE.View cannot reference the predefined Assembly-CSharp.");

            var guid = new Regex(@"^guid:\s*([0-9a-f]{32})\s*$", RegexOptions.Multiline);
            Match coreMeta = guid.Match(File.ReadAllText(Path.Combine(CoreDir, CoreBridgeFile + ".meta")));
            Match resolverMeta = guid.Match(File.ReadAllText(Path.Combine(NetCoreDir, ResolverFile + ".meta")));
            Assert.That(coreMeta.Success, Is.True, "The bridge .meta has no guid.");
            Assert.That(resolverMeta.Success, Is.True, "The resolver .meta has no guid.");
            Assert.That(coreMeta.Groups[1].Value, Is.Not.EqualTo(resolverMeta.Groups[1].Value),
                "Two assets sharing a guid makes Unity silently drop one of them.");
        }

        // ── P2: host world / campaign contract wiring ──────────────────────────────────

        [Test]
        public void WorldContractIsPureAndCompiledIntoTheWallButNotItsFishNetBroadcast()
        {
            string pure = ReadAdapter(WorldContractFile);
            AssertAbsent(pure, "FishNet",
                "The pure contract must be executable in an offline harness with no FishNet reference.");
            AssertAbsent(pure, "UnityEngine",
                "A Unity dependency here would make every comparison rule untestable offline.");
            AssertAbsent(pure, "ComputeFnv1a64",
                "A second room hash would never agree with the projector's RoomKey.");
            AssertContains(pure, "SimSnapshotProjectionRules.FoldRoomSetSignature",
                "Reuse the project's canonical order-independent fold, do not invent a digest.");

            string core = File.ReadAllText(Path.Combine(Root, "PFE.Net.Core.csproj"));
            AssertContains(core, "<Compile Include=\"Assets\\PfeNet\\Core\\PfeWorldContract.cs\" />",
                "EnableDefaultItems=false: an unlisted file is a 0-error build that compiled nothing.");

            string adapter = File.ReadAllText(Path.Combine(Root, "PFE.Net.FishNet.csproj"));
            AssertContains(adapter, "<Compile Include=\"Assets\\PfeNet\\PfeWorldContractBroadcast.cs\" />",
                "The FishNet broadcast must be in the adapter assembly.");
            AssertAbsent(adapter, "Assets\\PfeNet\\Core\\PfeWorldContract.cs",
                "Absent control: the pure contract must not be compiled a second time in the adapter.");

            string wall = File.ReadAllText(Path.Combine(Root, "AgentVerifyWall.csproj"));
            AssertContains(wall, "<ProjectReference Include=\"PFE.Net.Core.csproj\" />",
                "Without this reference the world fixtures would execute nothing.");
            AssertAbsent(wall, "Assets\\PfeNet\\PfeWorldContractBroadcast.cs",
                "Absent control: the FishNet-dependent broadcast must stay OUT of the offline wall.");
        }

        [Test]
        public void WorldContractBroadcastHasAnExplicitSerializerAndAnUnauthenticatedSend()
        {
            string broadcast = ReadSource(Path.Combine(AdapterDir, WorldBroadcastFile));
            AssertContains(broadcast, "public struct PfeWorldContractBroadcast : IBroadcast",
                "A separate broadcast keeps world metadata out of the versioned Sim envelope stream.");
            AssertContains(broadcast, "GenericWriter<PfeWorldContractBroadcast>.SetWrite(WriteBroadcast)",
                "Without a custom writer FishNet drops the packet with only a log line.");
            AssertContains(broadcast, "writer.WriteUInt8ArrayAndSize(value.Bytes)",
                "Pin the writer expression, not just the class name.");
            AssertContains(broadcast, "reader.ReadUInt8ArrayAndSizeAllocated()",
                "The reader must mirror the writer's framing.");

            string session = ReadSource(Path.Combine(AdapterDir, SessionFile));
            AssertContains(SourceLint.MethodBody(session, "private void Configure(PfeNetConfig config)"),
                "PfeWorldContractBroadcastSerializers.Register();",
                "Configuring only the envelope serializer leaves the world contract undeliverable.");

            string publish = SourceLint.MethodBody(ReadWorld(), "internal void PublishPending()");
            AssertContains(publish, "requireAuthenticated: false",
                "FishNet's Broadcast is requireAuthenticated (RegisterBroadcast is requireAuthentication). "
                + "The default true drops the packet when there is no authenticator.");
            AssertContains(publish, "_session._manager.ServerManager.Broadcast(peer,",
                "The contract must be addressed to the peer that just joined.");
            AssertContains(publish, "PfeWorldContractRules.ShouldPublish(_session._config.IsHost, published, _local)",
                "Pin the expression: a host-only, once-per-peer gate is the whole publication rule.");
            AssertContains(publish, "_session._contractSentConnectionIds.Add(connectionId)",
                "Without remembering the peer, every tick would re-send the same contract.");
        }

        [Test]
        public void HostCapturesItsLiveWorldFromTheCanonicalRoomKeyAndCampaignState()
        {
            string session = ReadSource(Path.Combine(AdapterDir, SessionFile));
            string capture = SourceLint.MethodBody(ReadWorld(), "internal PfeWorldContract Capture()");
            AssertContains(capture, "SimSnapshotProjectionRules.RoomKey(room.id)",
                "Pin the expression: the contract must name rooms exactly as every SimRoomDelta does.");
            AssertContains(capture, "CampaignManager.Current",
                "The host's campaign state is the state the client must follow.");
            AssertContains(capture, "campaign.CurrentLandId.CurrentValue",
                "A missing land id makes every campaign comparison silently agree.");
            AssertContains(capture, "campaign.MissionId", "Mission identity is part of the contract.");
            AssertContains(capture, "campaign.CurrentCheckpoint", "Checkpoint identity is part of the contract.");
            AssertContains(capture, "GlobalDifficulty.Value", "Difficulty is part of the contract.");
            AssertContains(capture, "PfeWorldContractRules.NormalizeRoomKeys(keys.ToArray())",
                "An unsorted room set would compare unequal on two identical maps.");
            AssertContains(capture, "PfeWorldContractRules.RoomSetSignature(normalized)",
                "Protocol v2 ships the fold, not the set: without this the contract would carry a "
                + "room count and no way to tell two different maps apart.");
            AssertContains(capture, "_session._worldSeed != null ? _session._worldSeed.Value : 0UL",
                "The seed is the CAUSE of any map difference and the first thing the gate names; a "
                + "contract that always reports 0 would make every peer look like a mismatch.");
            AssertContains(capture, "campaign.Catalog.GetLand(landId)",
                "The layout inputs apply only to a procedural land; an authored layout ignores stage "
                + "and both visited gates, so capturing them for it would report a mismatch two "
                + "identical maps can trigger.");
            AssertContains(capture, "landDef.isProcedural",
                "Pin the gate, not just the lookup: a capture that always read the flags would make "
                + "two authored peers mismatch on campaign state that did not shape their map.");
            AssertContains(capture, "campaign.LandStates.Get(landId)",
                "The stage and the per-land visited flag come from the same per-land state the "
                + "world build read (MapBridge -> WorldBuilder.BuildLand).");
            AssertContains(capture, "campaign.GetTrigger(\"mbase_visited\").IsGreaterThanZero()",
                "The conf-4 gate is the campaign trigger, read exactly as MapBridge reads it at "
                + "build time; a differently-spelled lookup would always read zero.");
            AssertContains(capture, "if (keys.Count == 0) return null;",
                "A zero-room capture must read as 'not built yet', never as an empty world.");

            string join = SourceLint.MethodBody(session,
                "private void OnServerBroadcast(NetworkConnection connection, PfeReplicationBroadcast message, Channel channel)");
            AssertContains(join, "_pendingContractPeers.Add(connection)",
                "A peer that never gets queued never receives a contract.");
            AssertContains(SourceLint.MethodBody(session, "public void SimTick(int tickIndex)"),
                "PublishPendingWorldContracts();",
                "Publishing only at join would freeze a half-built host world forever.");
        }

        [Test]
        public void ClientComparesBeforeItAppliesAndDisconnectResetsTheVerdict()
        {
            string session = ReadSource(Path.Combine(AdapterDir, SessionFile));
            string recv = SourceLint.MethodBody(ReadWorld(),
                "internal void OnClientContract(PfeWorldContractBroadcast message, Channel channel)");
            AssertContains(recv, "PfeWorldContractCodec.TryDeserialize(message.Bytes, out contract, out reason)",
                "A raw byte[] must be bounds-checked before it is trusted.");
            AssertContains(recv, "_host = contract;", "The received contract must be retained.");
            AssertContains(recv, "Refresh();", "Receiving without comparing verifies nothing.");

            string compare = SourceLint.MethodBody(ReadWorld(), "internal void Refresh()");
            AssertContains(compare, "PfeWorldContractRules.Compare(_host, _local, out _reason)",
                "Pin the expression, not the identifier: `_ = _hostContract;` would keep the name.");

            string apply = SourceLint.MethodBody(session,
                "private void OnClientBroadcast(PfeReplicationBroadcast message, Channel channel)");
            AssertContains(apply, "PfeWorldContractRules.CanApplyHostState(World.Verdict)",
                "A foreign map must never receive RoomHash-addressed tile/loot/unit state.");
            AssertContains(apply, "World.NoteApplySkipped();",
                "A silent block is indistinguishable from 'no snapshots arrived'.");
            int gate = apply.IndexOf("CanApplyHostState", StringComparison.Ordinal);
            int applier = apply.IndexOf("_applier.Apply(snapshot)", StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThanOrEqualTo(0));
            Assert.That(applier, Is.GreaterThan(gate),
                "The gate must run BEFORE the applier, not after it.");

            AssertContains(SourceLint.MethodBody(session, "public void SimTick(int tickIndex)"),
                "PfeWorldContractRules.ShouldRetryLocalCapture(World.Verdict, _tickCount)",
                "A contract arriving before the local world build must not stay 'no local world' forever.");

            string stopped = SourceLint.MethodBody(session,
                "private void OnClientConnectionState(ClientConnectionStateArgs args)");
            AssertContains(stopped, "World.ResetForNewHost();",
                "The verdict belongs to the dead host.");
            AssertContains(stopped, "World.ResetForNewHost();",
                "A WorldMismatch from a dead host would block every snapshot from the next one.");

            string disconnect = SourceLint.MethodBody(session,
                "private void OnRemoteConnectionState(NetworkConnection connection, RemoteConnectionStateArgs args)");
            AssertContains(disconnect, "_contractSentConnectionIds.Remove(connectionId);",
                "A rejoin must receive a fresh contract.");

            string init = SourceLint.MethodBody(session, "private void EnsureInitialized()");
            AssertContains(init, "RegisterBroadcast<PfeWorldContractBroadcast>(OnClientWorldContract)",
                "An unregistered handler means FishNet discards the contract on arrival.");
            AssertContains(SourceLint.MethodBody(session, "private void OnDestroy()"),
                "UnregisterBroadcast<PfeWorldContractBroadcast>(OnClientWorldContract)",
                "A surviving handler would keep receiving after the session is destroyed.");
        }

        [Test]
        public void OverlayNamesTheWorldVerdictAndTheBlockedApplyCount()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"world=\" + PfeWorldContractRules.Describe(_session.World.Verdict)",
                "Pin the expression: `_ = _worldVerdict;` would keep the identifier while printing nothing.");
            AssertContains(gui, "\"world contract rx=\" + _session.World.ContractsReceived",
                "A contract that never arrived must be visible on the panel.");
            AssertContains(gui, "\"worldReason: \" + _session.World.Reason",
                "The named reason is the only thing that says WHICH room or campaign field diverged.");
            AssertContains(gui, "RoomCount(_session.World.HostContract)",
                "Room counts distinguish 'no contract' from 'empty world'.");
            AssertContains(gui, "54f + 54f",
                "Three extra rows need their own height or the last body/row is clipped.");
        }

        // ── P3 / F-12 proper: local-player projection ────────────────────────────────────

        [Test]
        public void LocalPlayerIsStampedWithTheSharedIdentityAndALiveRoomQuery()
        {
            // The third two-process play-test: transport, commands and world contract all green,
            // client body state=0 foreign=28. A unit without an id never reaches the projection
            // (the sync pass skips it), and the sync attributes a unit by the room key it stamps
            // from controller.Room; the shipped player prefab has neither. NPCs were the 28 foreign
            // records. No compile or offline behaviour test can see a MonoBehaviour's missing
            // SetTileQuery call — only this lint.
            string session = ReadAdapter(SessionFile);
            string tick = SourceLint.MethodBody(session, "public void SimTick(int tickIndex)");
            AssertContains(tick, "EnsureBootRoomActive();",
                "Without a boot activation the projector has zero rooms and emits zero unit deltas.");
            AssertContains(tick, "EnsureLocalPlayerNetworkIdentity();",
                "The id/room stamp must be retried every tick: player and room are both built late.");
            AssertContains(tick, "PfeRemoteBodyRules.TryLocalPlayerSlot(false, _client.PeerId, out resolvedSlot)",
                "A client's local slot is the host-assigned peer id, not a hardcoded 1.");
            AssertContains(tick, "_projectedLocalPlayers = CountProjectedLocalPlayers();",
                "A green ProjectedUnitCount full of NPCs must not stand in for the avatar readback.");

            string init = SourceLint.MethodBody(session, "private void EnsureInitialized()");
            AssertContains(init, "_projector = projector;",
                "The container already resolved the projector; dropping it loses the only readback.");

            string stamp = SourceLint.MethodBody(session,
                "private void EnsureLocalPlayerNetworkIdentity()");
            AssertContains(stamp, "player.AssignEntityId(EntityId.CreateForPlayer(slot),",
                "The id must come from the SAME per-slot scheme the peer body uses, or the hashes differ.");
            Assert.That(session.IndexOf("EntityId.CreateRuntime(", StringComparison.Ordinal),
                Is.LessThan(0),
                "Absent control: a runtime/minted id differs per process and can never match a body.");
            AssertContains(stamp, "player.SetTileQuery(new UnifiedTileQueryService(room));",
                "UnitController.Room is _tileQuery?.Room; without a query the player is attributed to no room.");
            AssertContains(stamp, "PfeRemoteBodyRules.NeedsRoomRebind(_boundRoomId, roomId)",
                "A door transition must rebind the query or the player stays in the deactivated room.");
            AssertContains(stamp, "ReferenceEquals(_boundPlayer, player)",
                "A scene reload replaces the player: an unchanged room id still needs a fresh query.");
            AssertContains(stamp, "PfeRemoteBodyRules.TryLocalPlayerSlot(_config.IsHost, peerId, out slot)",
                "An unjoined client must refuse to stamp rather than claim the host's identity.");

            string boot = SourceLint.MethodBody(session, "private void EnsureBootRoomActive()");
            AssertContains(boot, "streaming.ActivateRoom(room);",
                "MapBridge creates the streaming manager at boot but never activates it; ActiveRooms "
                + "stays empty until a door transition, so the projector emits no room deltas at all.");
            AssertContains(boot, "ActiveRoomsContain(streaming, room)",
                "Activation must be a no-op when a transition already won the race.");
            AssertContains(boot, "_bootRoomActivated) return;",
                "Once-only: RoomTransitionManager owns activation after boot.");
            string resolve = SourceLint.MethodBody(session, "private RoomStreamingManager ResolveStreaming()");
            AssertContains(resolve, "if (_streaming == null)",
                "A one-shot lookup from EnsureInitialized caches null: MapBridge builds the manager "
                + "at the END of a multi-second boot coroutine.");
            AssertContains(resolve, "FindFirstObjectByType<RoomStreamingManager>()",
                "Pin the expression, not just the cached field.");
        }

        [Test]
        public void ClientBodiesOnlyAcceptUnitsFromTheRoomTheCameraFollows()
        {
            // SimUnitState.Px/Py are room-local pixels. The old receiver offered EVERY unit in
            // EVERY room delta to EVERY display body, so a peer in another room was drawn at its
            // own local coordinates inside the room the camera happened to follow.
            string session = ReadAdapter(SessionFile);
            string raw = SourceLint.StripCommentsKeepStrings(
                File.ReadAllText(Path.Combine(AdapterDir, SessionFile)));
            string apply = SourceLint.MethodBody(session,
                "private void ApplyBodyStatesCore(in SimSnapshot snapshot)");
            AssertContains(apply, "ulong localRoomHash = CurrentRoomHash();",
                "The receiver must name its own room with the same RoomKey the delta carries.");
            AssertContains(apply, "ulong roomHash = snapshot.Rooms[r].RoomHash;",
                "Without reading the delta's room hash there is nothing to compare against.");
            AssertContains(SourceLint.MethodBody(raw,
                    "private void ApplyBodyStatesCore(in SimSnapshot snapshot)"),
                "if (!PfeRemoteBodyRules.CanPlaceBodyInRoom(roomHash, localRoomHash))",
                "Pin the NEGATED gate: mentioning the rule without branching on it is not a guard.");
            AssertContains(apply, "continue;",
                "Foreign-room records must be skipped, not merely counted.");
            AssertContains(apply, "_skippedForeignRooms += units.Length;",
                "A silently skipped room is indistinguishable from a lost packet.");
            AssertContains(apply, "_bodies[b].SetRemoteVisible(false);",
                "Hide before show: a peer that leaves the room must not leave a statue behind.");
            AssertContains(apply, "body.ApplyState(units[u]);",
                "The matching record must still reach the body.");

            string body = ReadAdapter(BodyFile);
            string place = SourceLint.MethodBody(body, "public void ApplyState(in SimUnitState state)");
            AssertContains(place, "SetRemoteVisible(true);",
                "Only a successful identity+position match may turn the display body back on.");
            string visible = SourceLint.MethodBody(body, "public void SetRemoteVisible(bool visible)");
            AssertContains(visible, "if (_simulated || _root == null) return;",
                "A simulated host body is authority, not a projection; deactivating it stops locomotion.");
            AssertContains(visible, "root.SetActive(visible);",
                "Pin the expression: a method that only reads activeSelf changes nothing.");
        }

        [Test]
        public void OverlayReportsProjectionIdentityAndForeignRoomReadbacks()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"localPlayer=\" + _session._localSlot + \"  stamps=\" + _session._identityStamps",
                "stamps=0 with a live player is the identity failure from the third play-test.");
            AssertContains(gui, "\"  localProj=\" + _session._projectedLocalPlayers + \"  roomSkip=\" + _session._skippedForeignRooms",
                "localProj is the only row that says the LOCAL PLAYER reached the wire.");
            AssertContains(gui, "_projector.ProjectedUnitCount",
                "A projector that emits only NPCs still looks healthy on every transport counter.");
            AssertContains(gui, "_projector.ProjectedPlayerUnitCount",
                "The projector's own ownership readback belongs next to the local-hash readback.");
            AssertContains(gui, "54f + 60f",
                "Three projection rows need their own height or the last body row is clipped.");
            AssertContains(gui, "\"projTick=\" + (_session._projector != null ? _session._projector.ProjectionCount : 0)",
                "projTick separates 'producer never ticked' from 'producer ticked and found nothing'.");
            AssertContains(gui, "\"  stream=\" + (_session._projector != null && _session._projector.HasStreaming ? \"yes\" : \"no\")",
                "stream=no is the cached-null streaming manager from the fourth play-test.");
            AssertContains(gui, "\"  fault=\" + _session.CurrentProjectionFault()",
                "Pin the expression: printing a constant would keep the label while saying nothing.");
            AssertContains(gui, "\"  badHash=0x\" + _session._applier.LastUnknownRoomHash.ToString(\"X16\")",
                "unknownRoom=36923 must name WHICH room the host is addressing.");
        }

        [Test]
        public void ProjectorRetriesTheStreamingManagerInsteadOfCachingNull()
        {
            // Fourth play-test: bootAct=1 (the SESSION's retrying resolver found the manager and
            // activated the boot room) next to projUnits=0 projPlayers=0 localProj=0. The projector
            // is an IAutoRegisteredSimTickable attached by SimTickRegistrar at container build, so its
            // first tick runs while MapBridge is still building the world; MapBridge creates the
            // RoomStreamingManager at the END of that coroutine. A `_streamingResolved` flag pins the
            // first null lookup for the whole session and every snapshot has zero room deltas.
            string projector = ReadProjector();
            string resolve = SourceLint.MethodBody(projector,
                "private RoomStreamingManager ResolveStreaming()");
            AssertContains(resolve, "if (_streaming == null)",
                "Unity's overloaded == null re-arms the lookup after a scene unload destroys the cache.");
            AssertContains(resolve, "UnityEngine.Object.FindFirstObjectByType<RoomStreamingManager>()",
                "Pin the expression: a field that is never assigned is not a lookup.");
            AssertAbsent(resolve, "_streamingResolved",
                "A one-shot resolved flag is the exact defect: it caches the boot-time null forever.");

            string rawProjector = SourceLint.StripCommentsAndStrings(
                File.ReadAllText(Path.Combine(ProjectorDir, "SimProjectileSnapshotProjector.cs")));
            AssertAbsent(rawProjector, "_streamingResolved",
                "Absent control: no other method may reintroduce the one-shot cache.");
            AssertContains(rawProjector, "public bool HasStreaming => _streaming != null;",
                "The overlay needs a liveness readback that a zero counter cannot counterfeit.");
            AssertContains(rawProjector, "public int ActiveRoomCount => _rooms.Count;",
                "Zero rooms with a live manager is a different failure from a dead manager.");
            AssertContains(rawProjector, "public int IdentifiedUnitCount => _unitScratch.Count;",
                "Separates 'the registry is empty' from 'units could not be attributed to a room'. " +
                "(Thread J Phase 3: the counter names the collected world-slot scratch, not the " +
                "retired controller list.)");

            string session = ReadAdapter(SessionFile);
            string fault = SourceLint.MethodBody(session,
                "internal PfeRemoteBodyRules.ProjectionFault CurrentProjectionFault()");
            AssertContains(fault, "PfeRemoteBodyRules.ClassifyProjection(",
                "Classify in one pure rule so the ORDER of the checks is testable offline.");
            AssertContains(fault, "_projector.HasStreaming",
                "The FIRST chain input must be the manager's liveness, not a unit counter.");
            AssertContains(fault, "_projector.ActiveRoomCount",
                "A live manager with no active room is a different fix.");
            AssertContains(fault, "_projector.IdentifiedUnitCount",
                "Missing entity ids are a player/NPC stamp defect, not a streaming defect.");
            AssertContains(fault, "_projector.ProjectedUnitCount",
                "Units that existed but reached no delta must be named.");
        }

        // ── Peer room transitions (v6): the client → host "I changed rooms" declaration ────

        [Test]
        public void HostConsumesRoomTransitionsAndReconcilesRoomPresence()
        {
            // The defect class this pins: the client crosses a door locally, but the host simulates
            // the peer's body — which keeps walking against the room the peer already left, and the
            // two positions diverge. Every seam of the fix is a wiring fact a compile cannot check.
            string session = ReadAdapter(SessionFile);

            AssertContains(session, "ISimRoomTransitionSink",
                "The session is the host-side consumer of admitted room transitions.");
            AssertContains(session, "_config.CommandWindow, _sink, this, _interactSink, this, _loadoutApplier, World);",
                "The host endpoint must receive the transition sink, or it refuses the kind — the " +
                "interact sink, or a peer's container open is admitted and dropped — and the loot " +
                "sink, or a take/drop request is parsed and then thrown away with no grant.");

            string tick = SourceLint.MethodBody(session, "public void SimTick(int tickIndex)");
            AssertContains(tick, "ApplyHostRoomPresence();",
                "The host must keep peer rooms simulated: the legacy ActivateRoom driver only "
                + "knows the local player.");
            AssertContains(tick, "PublishLocalRoomTransition();",
                "The client must declare its room once after join and on every change.");

            string sink = SourceLint.MethodBody(session,
                "public void Apply(uint peerId, byte slot, string roomId, float worldPixelX, float worldPixelY)");
            AssertContains(sink, "_peerRoomIds[slot] = roomId;",
                "The declaration must be recorded: body builds and presence read it.");
            AssertContains(sink, "RelocatePeerBody(slot, roomId, worldPixelX, worldPixelY);",
                "An existing body must be moved, not only booked for the next build.");

            string relocate = SourceLint.MethodBody(session, "private void RelocatePeerBody(byte slot, string roomId, float worldPixelX, float worldPixelY)");
            AssertContains(relocate, "FindRoomById(roomId)",
                "The room id must resolve against the live map — a stale instance would bind "
                + "the body to a dead world.");
            AssertContains(relocate, "body.Relocate(room, worldPos);",
                "The relocation must actually reach the body.");

            string presence = SourceLint.MethodBody(session, "private void ApplyHostRoomPresence()");
            AssertContains(presence, "streaming.ApplyRoomPresence(presence, localRoom);",
                "Presence must reach the streaming manager's multiplayer entry point.");
            AssertContains(presence, "IsRegisteredRoom(map, room)",
                "A body can outlive the world that built it; a dead room must not pin streaming open.");

            string find = SourceLint.MethodBody(session, "private RoomInstance FindRoomById(string roomId)");
            AssertContains(find, "ProbSessions()",
                "The land-map lookup must be extended by the prob registry, not stand alone.");
            string prob = SourceLint.MethodBody(session,
                "private static PFE.Systems.Map.Generation.ProbRoomSessions ProbSessions()");
            AssertContains(prob, "manager.ProbSessions",
                "Prob rooms are registered in the prob context, not the land map; without this fallback " +
                "a peer stepping into a sealed room can never be relocated.");

            string build = SourceLint.MethodBody(session, "private void BuildBody(byte slot, bool simulated)");
            AssertContains(build, "ResolveBodyRoom(slot, simulated)",
                "A peer body must be built in the room the PEER declared, not the host player's room.");
            AssertContains(build, "_peerRoomWorldPx.TryGetValue(slot, out declaredSpawn)",
                "The spawn point must come from the peer's declaration, not the host rig's position.");

            string publish = SourceLint.MethodBody(session, "private void PublishLocalRoomTransition()");
            AssertContains(publish, "SendRoomTransition(roomId, worldPixels.x, worldPixels.y)",
                "The declaration must actually be sent on the v6 kind.");
            AssertContains(publish, "_declaredTransitionRoomId = roomId;",
                "Only a successful send may mark the room declared, or a retry is silently skipped.");

            string stopped = SourceLint.MethodBody(session,
                "private void OnClientConnectionState(ClientConnectionStateArgs args)");
            AssertContains(stopped, "_declaredTransitionRoomId = null;",
                "The next host never saw the declaration; without the reset it never will.");

            string remove = SourceLint.MethodBody(session, "private void RemoveBody(byte slot)");
            AssertContains(remove, "_peerRoomIds.Remove(slot);",
                "A rejoin must not inherit the dead peer's room.");
        }

        [Test]
        public void RemoteBodyRelocatesItsMotorAndTileQueryTogether()
        {
            // The single-player hand-off this mirrors (RoomTransitionManager -> motor
            // RepositionForRoom + tile query rebind) must happen on the host body as ONE call, or
            // the next tick collides against the old room's grid at the new coordinates.
            string body = ReadAdapter(BodyFile);
            string relocate = SourceLint.MethodBody(body,
                "public void Relocate(RoomInstance room, Vector3 worldPos)");
            AssertContains(relocate, "if (!_simulated || room == null || _motor == null || Unit == null) return;",
                "A display body has no authority; relocating it would fight the replicated state.");
            AssertContains(relocate, "_motor.RepositionForRoom(room, worldPos);",
                "The motor's room and authoritative pixels must move together.");
            AssertContains(relocate, "Unit.SetTileQuery(new UnifiedTileQueryService(room));",
                "Without the query rebind the projector keeps attributing the body to the old room.");
            AssertContains(body, "public RoomInstance Room => _simulated && _motor != null ? _motor.CurrentRoom : null;",
                "The presence pass reads the body's room from the motor, not a second field.");
        }

        [Test]
        public void OverlayReportsTheRoomTransitionCounters()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"roomTx sent=\" + _session._roomTransitionsSent",
                "sent>0 with applied=0 on the host names the broken link; a missing row hides it.");
            AssertContains(gui, "\"  unknownRoom=\" + _session._roomTransitionUnknownRooms",
                "unknownRoom>0 means the declaration named a room the host map does not have.");
            AssertContains(gui, "\"transitionError: \" + _session._lastTransitionError",
                "The named room-resolution failure must be printable, not just counted.");
        }

        [Test]
        public void OverlayReportsTheProjectileDropReadbacks()
        {
            // Play-test #7 bug 2: the host overlay said the client's fire executed (shots=3) and
            // the client saw nothing. Without these three counters the panel cannot separate
            // "the projector captured the round" from "the walk dropped it as anonymous" from
            // "no active room claimed it" — three different fixes.
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");

            AssertContains(gui,
                "\"projCaptured=\" + (_session._projector != null ? _session._projector.ProjectedProjectileCount : 0)",
                "captured is the existing ProjectedProjectileCount readback; the round row names it.");
            AssertContains(gui,
                "\"  projSkippedNoId=\" + (_session._projector != null ? _session._projector.SkippedNoIdProjectileCount : 0)",
                "skippedNoId>0 next to a fired weapon names the spawn-stamping seam, not the wire.");
            AssertContains(gui,
                "\"  projSkippedNoRoom=\" + (_session._projector != null ? _session._projector.UnattributedProjectileCount : 0)",
                "skippedNoRoom>0 names the attribution seam: a round no active room claimed.");
            AssertContains(gui, "286f + 54f + 54f + 60f + 36f + 18f + 36f + 18f + 54f",
                "One more row needs its own height term or the last body row is clipped off. The " +
                "trailing + 54f is the three Phase-8 rows (units / reconcile / interest); pinning " +
                "only the prefix let a dropped row height pass.");
        }

        // ── Play-test #7 bug 3: the client's room transition evicted the host's room ───────

        /// <summary>The wiring fact this pins: <c>ApplyHostRoomPresence</c> hands the streaming
        /// manager the machine's PRESENTATION room. If that value is the client's room, the
        /// host's own room drops out of the active set and its visual tilemap is torn down — the
        /// blue void. The anchor is the bound local player's room: the bind re-stamps its tile
        /// query on every local transition, and the remote relocation chain writes only the peer
        /// body's motor, never this.</summary>
        private static bool HostPresenceAnchorsToBoundPlayer(string session)
        {
            string presence = SourceLint.MethodBody(session, "private void ApplyHostRoomPresence()");
            if (!presence.Contains("RoomInstance localRoom = HostPresentationRoom();")) return false;

            string anchor = SourceLint.MethodBody(session, "internal RoomInstance HostPresentationRoom()");
            return anchor.Contains("_boundPlayer.Room")
                   && anchor.Contains("return CurrentRoomInstance();");
        }

        [Test]
        public void HostPresenceAnchorsThePresentationRoomToTheBoundLocalPlayer()
        {
            string session = ReadAdapter(SessionFile);
            Assert.That(HostPresenceAnchorsToBoundPlayer(session), Is.True,
                "ApplyHostRoomPresence must resolve the presentation room through "
                + "HostPresentationRoom(), which anchors to _boundPlayer.Room with a boot fallback.");

            // The relocation chain must stay motor-only. These are the absent controls: any one
            // of them appearing is the blue void coming back.
            string relocate = SourceLint.MethodBody(session,
                "private void RelocatePeerBody(byte slot, string roomId, float worldPixelX, float worldPixelY)");
            AssertAbsent(relocate, "SetCurrentRoom",
                "A remote relocation must never write LandMap.currentRoom: the overlay and the "
                + "presence pass both read that global as 'the local player's room'.");
            AssertAbsent(relocate, "SwitchRoom",
                "Same global, older writer: a peer's door is not the host player's door.");
            AssertAbsent(relocate, "ActivateRoom",
                "Room activation belongs to ApplyRoomPresence alone; a relocate that activates "
                + "directly would bypass presence accounting and could move the camera room.");
            AssertAbsent(relocate, "RoomVisualController",
                "A relocation must never touch the visual layer: activating a peer's room is a "
                + "SIMULATION act, and rebuilding the single visual tilemap for it is the blue void.");
            AssertAbsent(relocate, ".Initialize(",
                "No visual (re)initialisation may hide inside the relocation path.");
        }

        [Test]
        public void MutationControl_RemovingThePresentationRoomAnchor_IsDetected()
        {
            string session = ReadAdapter(SessionFile);
            Assert.That(HostPresenceAnchorsToBoundPlayer(session), Is.True, "Precondition.");

            Assert.That(HostPresenceAnchorsToBoundPlayer(
                    session.Replace("RoomInstance localRoom = HostPresentationRoom();",
                                    "RoomInstance localRoom = CurrentRoomInstance();")),
                Is.False,
                "Routing the presence pass straight back to the LandMap-led lookup — the play-test "
                + "#7 defect — was not detected.");

            Assert.That(HostPresenceAnchorsToBoundPlayer(
                    session.Replace("_boundPlayer.Room", "CurrentMap().currentRoom")),
                Is.False,
                "Anchoring to the LandMap global instead of the bound player was not detected.");
        }

        // ── F-12 Wave 2A: display-only motion interpolation ─────────────────────────────

        [Test]
        public void InterpolationRulesArePureAndCompiledIntoBothBuilds()
        {
            string rules = ReadAdapter(InterpolationRulesFile);
            AssertAbsent(rules, "UnityEngine",
                "The rules must stay pure: the offline wall executes this file, and a UnityEngine " +
                "type would drag the whole scene into a headless fixture.");
            AssertAbsent(rules, "FishNet",
                "The rules must stay transport-neutral.");
            AssertAbsent(rules, "Time.deltaTime",
                "The wall clock belongs to the views; a rule that read it could not run offline.");
            AssertContains(rules, "public const float SnapDistancePixelsSq = 128f * 128f;",
                "Pin the threshold expression: the boundary pins in " +
                "PfeRemoteInterpolationRulesTests are only meaningful against this exact constant.");
            AssertContains(rules, "public const float DefaultWindowSeconds = 1f / 30f;",
                "Pin the window expression: one easing window is one 30 Hz sim tick, the latency " +
                "budget that keeps the buffer invisible next to the network's own.");
            AssertContains(rules, "t > 1f) t = 1f;",
                "The clamp is the anti-wall-run guarantee: easing must never extrapolate past the " +
                "newest sample.");

            string core = File.ReadAllText(Path.Combine(Root, "PFE.Net.Core.csproj"));
            AssertContains(core,
                "<Compile Include=\"Assets\\PfeNet\\Core\\PfeRemoteInterpolationRules.cs\" />",
                "EnableDefaultItems=false: an unlisted file is a 0-error build that compiled nothing.");

            string assembly = File.ReadAllText(Path.Combine(Root, "Assembly-CSharp.csproj"));
            AssertAbsent(assembly, "Assets\\PfeNet\\PfeRemoteInterpolationRules.cs",
                "Absent control: the rules moved into PFE.Net.Core and must not be compiled twice.");

            string wall = File.ReadAllText(Path.Combine(Root, "AgentVerifyWall.csproj"));
            AssertContains(wall, "<ProjectReference Include=\"PFE.Net.Core.csproj\" />",
                "EnableDefaultItems=false: without this reference the new fixtures execute nothing.");
            AssertContains(wall,
                "<Compile Include=\".workbuddy-ai\\tools\\agentverify\\pfenet\\" +
                "PfeRemoteInterpolationRulesTests.cs\" />",
                "The offline fixture lives outside Assets, so no Unity-generated project lists it; " +
                "the wall csproj is the only place it can be compiled.");
            AssertAbsent(wall, "Assets\\PfeNet\\PfeRemoteInterpolationRules.cs",
                "Absent control: a direct compile item beside the reference duplicates the type.");
        }

        [Test]
        public void MirroredNpcsEaseBetweenSamplesAndOnlyTheMirrorWritesThePosition()
        {
            // The defect class: a mirrored NPC took the record straight into its transform, so every
            // enemy stepped at 15–30 Hz on a 60–144 Hz display while the remote-player ghost beside it
            // moved smoothly. The fix splits the write the way the ghost already splits it: the record
            // re-aims a buffer, and one render-frame tick owns the transform.
            string mirror = ReadAdapter(MirrorFile);
            string apply = SourceLint.MethodBody(mirror,
                "private void Apply(Entry entry, in SimUnitState state)");
            AssertContains(apply, "PushSample(entry, state.Px, state.Py);",
                "The record's position must reach the buffer, or a mirrored unit never moves.");

            string push = SourceLint.MethodBody(mirror,
                "private static void PushSample(Entry entry, float px, float py)");
            AssertContains(push, "PfeRemoteInterpolationRules.ShouldSnap(",
                "A room hand-off or respawn must snap instead of smearing across the screen.");
            AssertContains(push, "PfeRemoteInterpolationRules.Sample(",
                "A continuation window must start from the position the viewer actually sees.");
            AssertContains(push, "entry.Unit.transform.localPosition =",
                "A snapped sample must land immediately: easing it leaves the unit at its spawn " +
                "position for a frame, which is the teleport this branch exists to avoid.");

            string tick = SourceLint.MethodBody(mirror, "public void TickVisual(float dt)");
            AssertContains(tick, "PfeRemoteInterpolationRules.Sample(",
                "The per-frame tick must ease through the shared rule, not hand-roll a lerp.");
            AssertContains(tick, "entry.Unit.transform.localPosition =",
                "The buffer must actually reach the transform.");

            string session = ReadAdapter(SessionFile);
            AssertContains(session, "_unitMirror.TickVisual(Time.deltaTime);",
                "Without this call the buffer never advances and every mirrored enemy freezes at its " +
                "first sample.");

            // Absent control: exactly one writer. If ApplyMirroredState still wrote the position, the
            // snapshot would snap the unit and the tick would then ease from the snapped point —
            // smoothing nothing, while every counter still looked wired.
            string unit = SourceLint.ReadStripped(Path.Combine(
                Root, "Assets", "_PFE", "Entities", "Units", "UnitController.cs"));
            string mirrored = SourceLint.MethodBody(unit,
                "public void ApplyMirroredState(in SimUnitState state)");
            Assert.That(mirrored.IndexOf("transform.localPosition =", StringComparison.Ordinal),
                Is.LessThan(0),
                "ApplyMirroredState must not write the position: PfeUnitMirror owns it so it can " +
                "ease between samples. Two writers means the ease is undone on every snapshot.");
        }

        [Test]
        public void RemoteBodyAndProjectileViewEaseInsteadOfSnapping()
        {
            // The defect class: both views used to write the sample straight to the transform, so
            // remote players and rounds visibly stepped at the 15–30 Hz network rate. The sample
            // path may only re-aim the buffer; exactly one write per render frame may touch the
            // transform, and it must live in the render-frame tick.
            string body = ReadAdapter(BodyFile);
            string place = SourceLint.MethodBody(body, "public void ApplyState(in SimUnitState state)");
            Assert.That(place.IndexOf("_root.position =", StringComparison.Ordinal), Is.LessThan(0),
                "Absent control: ApplyState must no longer snap the transform — the render-frame " +
                "tick owns the only write.");
            AssertContains(place, "PushInterpTarget(state.Px, state.Py);",
                "The sample must still reach the buffer.");

            string push = SourceLint.MethodBody(body, "private void PushInterpTarget(float px, float py)");
            AssertContains(push, "PfeRemoteInterpolationRules.ShouldSnap(",
                "Teleport-sized displacement must snap instead of smearing across the screen.");
            // The snap test must compare consecutive SAMPLES. Anchoring it at _prevPx (the origin of
            // the current window) is the bug: that anchor does not move while the viewer is
            // mid-window, so a sustained dash accumulated against a fixed point and the fourth
            // sample snapped a peer who was merely running.
            AssertContains(push, "ShouldSnap(true, _targetPx, _targetPy, px, py)",
                "The teleport test must measure the displacement between two host samples.");
            AssertAbsent(push, "ShouldSnap(true, _prevPx, _prevPy, px, py)",
                "The window origin is an easing start, not a reference for teleport detection.");
            AssertContains(push, "PfeRemoteInterpolationRules.Sample(",
                "A continuation window starts from the position the viewer actually sees, not the " +
                "old target the viewer never reached.");
            AssertContains(push, "_interpElapsed = 0f;",
                "A new sample must restart the easing window.");

            string tick = SourceLint.MethodBody(body, "public void TickVisual(float dt)");
            AssertContains(tick, "if (_simulated || !_hasInterpTarget || _root == null) return;",
                "A simulated host body is authority: its motor owns the transform, never this buffer.");
            AssertContains(tick, "PfeRemoteInterpolationRules.Sample(",
                "The tick must ease through the shared rule, not hand-roll a lerp.");
            AssertContains(tick, "_root.position = WorldCoordinates.PixelToUnity(",
                "The buffer must actually reach the transform.");

            string view = ReadAdapter(ProjectileViewFile);
            string apply = SourceLint.MethodBody(view, "public bool ApplyState(in SimProjectileState state, long snapshotTick = 0)");
            Assert.That(apply.IndexOf("transform.position =", StringComparison.Ordinal), Is.LessThan(0),
                "Absent control: the projectile view must not snap either.");
            string tickView = SourceLint.MethodBody(view, "private void TickVisual(float dt)");
            AssertContains(tickView, "transform.position = WorldCoordinates.PixelToUnity(",
                "The projectile view's frame tick must own its transform write.");
            string update = SourceLint.MethodBody(view, "private void Update()");
            AssertContains(update, "TickVisual(Time.deltaTime);",
                "A MonoBehaviour's Update is the render-frame clock; without this call the buffer " +
                "never advances.");
            int tickFirst = update.IndexOf("TickVisual(Time.deltaTime);", StringComparison.Ordinal);
            int artGuard = update.IndexOf("if (_renderer == null || _frames == null",
                StringComparison.Ordinal);
            Assert.That(tickFirst, Is.GreaterThanOrEqualTo(0));
            Assert.That(artGuard, Is.GreaterThan(tickFirst),
                "Motion must run before the art guard returns: a round with an unresolved " +
                "definition still moves, its counters say it did.");
        }

        [Test]
        public void SessionTicksDisplayBodyVisualsEveryFrame()
        {
            // PfeRemoteBody is not a MonoBehaviour: without a caller its buffer never advances and
            // the ghost snaps on the network's clock exactly as before.
            string session = ReadAdapter(SessionFile);
            string update = SourceLint.MethodBody(session, "private void Update()");
            AssertContains(update, "TickDisplayBodyVisuals();",
                "The session's Update is the display bodies' only render-frame callback.");
            int initialized = update.IndexOf("EnsureInitialized();", StringComparison.Ordinal);
            int tick = update.IndexOf("TickDisplayBodyVisuals();", StringComparison.Ordinal);
            Assert.That(initialized, Is.GreaterThanOrEqualTo(0));
            Assert.That(tick, Is.GreaterThan(initialized),
                "Ticking before the session is initialized would ease against an empty buffer " +
                "list forever — harmless, but the call must live in the initialized path.");

            string helper = SourceLint.MethodBody(session, "private void TickDisplayBodyVisuals()");
            AssertContains(helper,
                "if (body.IsSimulated)",
                "Simulated host bodies are sampled on their own branch before the display tick.");
            AssertContains(helper,
                "body.TickVisual(Time.deltaTime);",
                "Only display bodies ease; a simulated host body's motor owns its transform.");
        }

        [Test]
        public void MutationControl_BreakingTheSnapDistanceConstant_IsDetected()
        {
            // The boundary pins in PfeRemoteInterpolationRulesTests are only as strong as the
            // constant they were written against: a source edit that breaks
            // SnapDistancePixelsSq must flip this predicate, or the behaviour pins could be
            // silently re-based and pass against a broken threshold.
            string rules = ReadAdapter(InterpolationRulesFile);
            Assert.That(PinsSnapThreshold(rules), Is.True, "Precondition.");

            Assert.That(PinsSnapThreshold(rules.Replace("128f * 128f", "64f * 64f")), Is.False,
                "Shrunk threshold (ordinary running smears) was not detected.");
            Assert.That(PinsSnapThreshold(rules.Replace("128f * 128f", "512f * 512f")), Is.False,
                "Widened threshold (teleports smear across the screen) was not detected.");
            Assert.That(PinsSnapThreshold(rules.Replace("128f * 128f", "128f")), Is.False,
                "Unsquared threshold (128 linear ~ 11 px effective, every step snaps) was not detected.");
        }

        private static bool PinsSnapThreshold(string rulesSource)
        {
            // The exact shipped expression. Both halves of the boundary (127 px eases, just past
            // 128 px snaps) are pinned in PfeRemoteInterpolationRulesTests against this constant.
            return rulesSource.Contains("public const float SnapDistancePixelsSq = 128f * 128f;");
        }

        // ── Slice 3: client-side projectile display ─────────────────────────────────────

        [Test]
        public void ProjectileRulesArePureAndCompiledIntoTheWall()
        {
            string rules = ReadAdapter(ProjectileRulesFile);
            AssertAbsent(rules, "UnityEngine",
                "The rules must stay pure: the offline wall executes this file, and a UnityEngine " +
                "type would drag the whole scene into a headless fixture.");
            AssertAbsent(rules, "FishNet",
                "The rules must stay transport-neutral.");
            AssertContains(rules, "SimStalenessRules.IsNewer",
                "The sample-ordering gate must be the project's wrap-safe comparison, not a " +
                "hand-rolled one that drifts the first time a session wraps.");

            string core = File.ReadAllText(Path.Combine(Root, "PFE.Net.Core.csproj"));
            AssertContains(core,
                "<Compile Include=\"Assets\\PfeNet\\Core\\PfeRemoteProjectileRules.cs\" />",
                "EnableDefaultItems=false: without this compile item the new fixtures execute nothing.");

            string wall = File.ReadAllText(Path.Combine(Root, "AgentVerifyWall.csproj"));
            AssertContains(wall, "<ProjectReference Include=\"PFE.Net.Core.csproj\" />",
                "Without this reference the wall runs zero projectile behaviour tests.");
        }

        [Test]
        public void ProjectileViewIsDisplayOnlyAndBuildsDisabledFirst()
        {
            // Same discipline as the remote body: a client-side view must never simulate. A rigidbody
            // or a collider here would run its own hit sweep against the host's replicated position.
            string view = ReadAdapter(ProjectileViewFile);
            AssertAbsent(view, "Rigidbody",
                "A display view with a body would fight the position the host just replicated.");
            AssertAbsent(view, "Collider",
                "A display view with a collider would run its own damage sweep.");
            AssertAbsent(view, "DamageSystem",
                "Damage is host-side truth; a view that can apply it double-spends the round.");

            int deactivate = view.IndexOf("go.SetActive(false)", StringComparison.Ordinal);
            int firstAdd = view.IndexOf("AddComponent<", StringComparison.Ordinal);
            int activate = view.IndexOf("go.SetActive(true)", StringComparison.Ordinal);
            Assert.That(deactivate, Is.GreaterThanOrEqualTo(0), "The view must be created inactive.");
            Assert.That(firstAdd, Is.GreaterThan(deactivate),
                "The first AddComponent must happen while the object is inactive.");
            Assert.That(activate, Is.GreaterThan(firstAdd),
                "Activation must be last, so Awake runs against a fully built object.");

            AssertContains(view, "ProjectileVisualDefaults.ResourcePath",
                "A round with no vbul must fall back to the oracle's visualBullet, exactly as " +
                "ProjectileFactory.ResolveVisual does — an invented fallback draws nothing.");
            AssertContains(view, "weapon.weaponVisual",
                "Thrown objects and mines draw the weapon's own vis<weaponId> art (WThrow.as:38), " +
                "not the visbul family.");
        }

        /// <summary>
        /// Play-test #8: "when the host fires, the client gets bullets somewhere around 0,0" — the
        /// lower-left void, outside the walls. One of the two ways that happens is a view that is
        /// <b>visible before it has a position</b>: the renderer used to be switched on by
        /// <c>Bind</c> while the transform was only written by the next <c>Update</c>, so any view
        /// whose first sample the ordering gate refused — or whose <c>Update</c> had not run yet —
        /// sat at the world origin for the whole life of the record, with every counter reading
        /// normally. Three source facts hold the fix in place, and none of them is observable from a
        /// behavioural fixture (a <c>MonoBehaviour</c> throws offline before the first assertion).
        /// </summary>
        [Test]
        public void ProjectileViewIsPositionedBeforeItCanDraw()
        {
            string view = ReadAdapter(ProjectileViewFile);

            string bind = SourceLint.MethodBody(
                view, "private void Bind(SpriteRenderer renderer, byte kind, WeaponDefinition weapon)");
            Assert.That(bind.IndexOf("enabled = true", StringComparison.Ordinal), Is.LessThan(0),
                "Bind must not switch the renderer on. A sprite that is on screen before the " +
                "transform is written is a round drawn at the world origin — the play-test #8 " +
                "symptom, and it survives every counter because nothing is wrong with the record.");

            string create = SourceLint.MethodBody(view, "public static PfeRemoteProjectileView Create(");
            AssertContains(create, "view.PlaceFromFirstSample(in firstState);",
                "Creation must adopt the record it was built for, or a new view has no position at " +
                "all — which is the same origin, reached by a different road.");
            Assert.That(create.IndexOf("view.PlaceFromFirstSample(in firstState);", StringComparison.Ordinal),
                Is.LessThan(create.IndexOf("go.SetActive(true);", StringComparison.Ordinal)),
                "Placement must precede activation, so not one frame of the view's life is drawn at " +
                "(0,0). Activation and the first Update are not guaranteed to be the same frame.");

            string place = SourceLint.MethodBody(
                view, "private void PlaceFromFirstSample(in SimProjectileState state)");
            AssertContains(place, "TickVisual(0f);",
                "The transform write must be synchronous here: waiting for the first Update is the " +
                "gap that produced a frame of sprite at the origin.");
            Assert.That(place.IndexOf("_renderer.enabled = true;", StringComparison.Ordinal),
                Is.GreaterThan(place.IndexOf("TickVisual(0f);", StringComparison.Ordinal)),
                "The renderer must be enabled AFTER the transform exists, never before. This is the " +
                "order the whole fix is: art without a position is a round at the origin.");
            Assert.That(place.IndexOf("AcceptsSample", StringComparison.Ordinal), Is.LessThan(0),
                "The first sample is adopted unconditionally. AcceptsSample is a wrap-safe " +
                "*ordering* gate — it exists so a later sample cannot step a drawn round " +
                "backwards, and a view that has never drawn anything has no history to protect. " +
                "Consulting it here is what left the sprite enabled at (0,0).");
        }

        /// <summary>
        /// Play-test #8: "the client has no NPCs". <c>EndSnapshot</c> retired a unit by absence even
        /// when this mirror had never mirrored it, so any identity or world mismatch turned every
        /// enemy into a silent <c>SetActive(false)</c> while the counters still described a quiet
        /// room. The guard makes the two faults <i>visible</i> instead: an unmirrored unit keeps
        /// running its own AI, which a play-test can see and the overlay can count.
        /// </summary>
        [Test]
        public void UnitMirrorRetiresOnlyUnitsItActuallyMirrored()
        {
            string mirror = ReadAdapter(MirrorFile);
            string end = SourceLint.MethodBody(mirror, "public void EndSnapshot()");

            AssertContains(end, "if (!entry.Mirroring) continue;",
                "Only a unit this mirror has actually mirrored may be retired by absence. Without " +
                "this, an id mismatch and a world divergence both read as \"the client has no " +
                "NPCs\" — and neither is countable, because hiding is silent.");
            Assert.That(end.IndexOf("if (!entry.Mirroring) continue;", StringComparison.Ordinal),
                Is.LessThan(end.IndexOf("entry.AbsentSnapshots++;", StringComparison.Ordinal)),
                "The guard must sit BEFORE the absence counter. After it, the counter climbs on a " +
                "unit that was never mirrored and the hide still fires — the guard would be " +
                "decoration.");
        }

        /// <summary>
        /// The net panel is a <b>tab on the character overlay</b>, not a second overlay with its own
        /// hotkey. F2 belongs to <c>PlayerDebugEditorOverlay</c> and to nothing else: legacy input
        /// has no "consume", so two <c>Update</c>s reading <c>KeyCode.F2</c> both see the press and a
        /// single tap opens two panels. The session publishes its rows to
        /// <c>NetReplicationDebugPanel</c>; the tab renders them and owns the flag that turns the
        /// floating box back on.
        ///
        /// <para><b>Why the direction is pinned too.</b> The producer is in <c>Assembly-CSharp</c>
        /// and the consumer in <c>PFE.View</c>, which the producer references — so the overlay
        /// <i>cannot</i> read the session. A future edit that "simplifies" this into a direct
        /// reference does not compile, and one that re-adds a hotkey compiles silently and re-opens
        /// the double-panel defect. Only this fixture can tell those apart.</para>
        /// </summary>
        [Test]
        public void NetPanelIsATabOnTheCharacterOverlayAndNotASecondHotkey()
        {
            string session = ReadAdapter(SessionFile);
            Assert.That(session.IndexOf("KeyCode.F2", StringComparison.Ordinal), Is.LessThan(0),
                "The net session must not read F2. That key is the character overlay's, and two " +
                "readers of one press open two panels.");

            string gui = SourceLint.MethodBody(ReadOverlay(), "internal void OnGUI()");
            // The rebuilt rows reach the tab from PumpOverlayRows now; the box remains in OnGUI.
            string pump = SourceLint.MethodBody(ReadOverlay(), "internal void PumpOverlayRows()");
            AssertContains(pump, "PFE.Core.Scripting.NetReplicationDebugPanel.Publish(_lines);",
                "The rebuilt rows must reach the tab, or the tab shows whatever it last saw.");
            AssertContains(gui, "if (!PFE.Core.Scripting.NetReplicationDebugPanel.DrawOverlay) return;",
                "The floating box is opt-in from the tab. Drawing it unconditionally is the cost " +
                "this whole change removed: IMGUI runs OnGUI at least twice per frame.");

            string overlay = ReadSource(Path.Combine(
                Root, "Assets", "_PFE", "Core", "Scripting", "PlayerDebugEditorOverlay.cs"));

            string update = SourceLint.MethodBody(overlay, "private void Update()");
            AssertContains(update, "UnityEngine.Input.GetKeyDown(ToggleKey)",
                "F2 must be unconditional again: the overlay is the only owner of the key.");
            Assert.That(update.IndexOf("NetReplicationDebugPanel", StringComparison.Ordinal), Is.LessThan(0),
                "Absent control: no arbitration may creep back into the key handler.");

            AssertContains(overlay, "\"🌐 Net\"",
                "The tab must be in the strip, or nothing on screen says the readbacks exist.");
            AssertContains(overlay, "case NetTab:",
                "A tab index with no case draws an empty panel — the strip would look wired and " +
                "show nothing.");
            AssertContains(overlay, "DrawNetTab();",
                "The case must actually call the tab body.");
            AssertContains(overlay, "_activeTab != NetTab",
                "Exempt from the no-player guard: every row is process-wide network state, and " +
                "\"a client joined but never found its player\" is exactly when it is worth opening.");

            string tab = SourceLint.MethodBody(overlay, "private void DrawNetTab()");
            AssertContains(tab, "NetReplicationDebugPanel.DrawOverlay = drawOverlay;",
                "The button is the only thing that may turn the floating box on.");
            AssertContains(tab, "NetReplicationDebugPanel.Lines",
                "The tab renders the published rows. Re-reading the session here would give the " +
                "panel a second source of truth for the same numbers.");
        }

        /// <summary>
        /// Play-test #8, the other half of "the host cannot see my gun": a peer's carried weapon
        /// could latch <b>unarmed for the whole session</b>, because two independent one-shot
        /// decisions were each taken at the worst possible instant.
        ///
        /// <para><b>The catalog latched an empty scan.</b> <c>EnsureLoaded</c> cached the result of
        /// the first <c>Resources.LoadAll</c> unconditionally, so a scan that ran before the folder
        /// was available — a session bootstrapped from the main menu, a body built on the first
        /// snapshot of a scene load — left an empty index for the rest of the process. Every peer
        /// weapon then resolved to null: the gun was invisible, every projectile was art-less, and
        /// the only readback that moved was <c>noDef</c> climbing. An empty scan is a <i>timing
        /// fact</i>, not an answer.</para>
        ///
        /// <para><b>The mount armed once per hash.</b> A transient failure at that instant left the
        /// mount unarmed until the peer changed weapon, and the peer's <c>FireHeld</c> then drove a
        /// controller that was never built — while every counter on the panel read healthy. The
        /// retry is deliberately <b>one</b> per weapon: an unarmed definition stays unarmed, and
        /// <c>Initialize</c> allocates, so retrying per command would leak.</para>
        ///
        /// <para>Neither defect is reachable from this harness — both need <c>Resources</c> and a
        /// live <c>MonoBehaviour</c> — so the <i>shape</i> is pinned here, and the control script
        /// proves every assertion below can actually fail.</para>
        /// </summary>
        [Test]
        public void RemoteWeaponArmingRetriesInsteadOfLatchingUnarmed()
        {
            string catalog = ReadAdapter(WeaponCatalogFile);
            string ensure = SourceLint.MethodBody(catalog, "private static void EnsureLoaded()");

            AssertContains(ensure, "if (_byHash != null && _scanSucceeded) return;",
                "The cache must be gated on a SUCCESSFUL scan. `_byHash != null` alone is the latch " +
                "that made an early, empty scan permanent.");

            int emptyReturn = ensure.IndexOf(
                "if (loaded == null || loaded.Length == 0) return;", StringComparison.Ordinal);
            int successMark = ensure.IndexOf("_scanSucceeded = _byHash.Count > 0;", StringComparison.Ordinal);

            Assert.That(emptyReturn, Is.GreaterThanOrEqualTo(0),
                "An empty scan must return without declaring the index loaded, or the retry this " +
                "whole fix is about can never happen.");
            Assert.That(successMark, Is.GreaterThan(emptyReturn),
                "`_scanSucceeded` must be set from the populated index, AFTER the empty-scan return. " +
                "Setting it before the scan re-latches the empty result one line lower, and the " +
                "defect returns with the guard still visibly present.");

            // A null index must never survive to the scan: Count, Resolve and ResolveById index into
            // it unconditionally, and this runs inside a per-snapshot path.
            Assert.That(ensure.IndexOf("_byHash = new Dictionary<ulong, WeaponDefinition>();", StringComparison.Ordinal),
                Is.GreaterThanOrEqualTo(0).And.LessThan(ensure.IndexOf("Resources.LoadAll", StringComparison.Ordinal)),
                "The dictionaries must exist before the scan runs. Otherwise the first empty scan " +
                "leaves Count throwing and Resolve returning nothing, which is a worse fault than " +
                "the one being fixed.");

            string body = ReadAdapter(BodyFile);
            string drive = SourceLint.MethodBody(body,
                "private void DriveWeapon(in PlayerCommand command, ulong weaponHash)");

            AssertContains(drive, "else if (weaponHash != 0UL && !_weaponMount.IsArmed && !_mountArmRetried)",
                "A carried weapon that failed to arm must get exactly one retry, and an unarmed hash " +
                "(punch, bare hooves) must not be retried at all. Without this branch the mount " +
                "stays unarmed until the peer changes weapon.");

            Assert.That(Regex.Matches(drive, Regex.Escape("TryArmMount(weaponHash);")).Count, Is.EqualTo(2),
                "Arming happens on the change path and on the retry path, and nowhere else. A third " +
                "call site is a third arming rule.");

            Assert.That(Regex.Matches(drive, Regex.Escape("_mountArmRetried = true;")).Count, Is.EqualTo(1),
                "One retry, one assignment. A second assignment is a second retry, which turns an " +
                "unarmed definition into an Initialize-per-command allocation leak.");

            Assert.That(Regex.Matches(drive, Regex.Escape("_mountArmRetried = false;")).Count, Is.EqualTo(1),
                "Changing weapon must spend a fresh retry. Without the reset, a peer who swaps from a " +
                "weapon that failed to arm to one that would arm is refused the arm that fixes it.");

            Assert.That(drive.IndexOf(".Initialize(", StringComparison.Ordinal), Is.LessThan(0),
                "Absent control: the mount is armed in TryArmMount only. Two arming sites is two " +
                "places to forget the retry.");
        }

        /// <summary>
        /// The forensics recorder is worth having only if <b>every link of the chain writes to
        /// it</b>, and a missing writer is completely invisible: the dump still renders, still has a
        /// key-space section, and still says nothing. That is the worst failure a diagnostic can
        /// have — it reads as "nothing wrong" — so every call site is pinned here rather than left
        /// to a code review that a future refactor will not repeat.
        ///
        /// <para>The recorders themselves are executed by <c>NetForensicsTests</c>; these lints cover
        /// the half that cannot be executed offline, because the writers are MonoBehaviours and
        /// <c>Resources</c> scans.</para>
        /// </summary>
        [Test]
        public void TheForensicsRecorderIsWiredIntoEveryChainItClaimsToWatch()
        {
            // ── The identity chain: this is the one that answers "separate instances". ──────────
            string mirror = ReadAdapter(MirrorFile);

            string rebuild = SourceLint.MethodBody(mirror, "private void RebuildIndex()");
            AssertContains(rebuild, "NetForensics.NoteLocalUnit(hash, unit.EntityId.ToString());",
                "The local key space must come from the index's own source. Noted anywhere else, it " +
                "would describe units a host record can never resolve against.");
            AssertContains(rebuild, "entry.Label = unit.EntityId.ToString();",
                "The bulk note runs once per generation and cannot reach the controller, so the " +
                "readable id has to be kept on the entry. Without it a dump prints two hex numbers " +
                "and the reader has to re-derive FNV by hand to learn one of them says player:0.");

            string rooms = SourceLint.MethodBody(mirror,
                "private void ApplyRoomUnitsCore(in SimRoomDelta room)");
            AssertContains(rooms, "NetForensics.NoteHostUnit(hash, room.RoomHash)",
                "The host key space must be the hashes actually arriving in the room deltas, with " +
                "the room they arrived in.");
            AssertContains(rooms, "NetForensicsLink.UnmatchedUnit",
                "An unresolvable host record must be recorded, or the dump's 'unmatched' section is " +
                "always empty and reads as success.");

            string end = SourceLint.MethodBody(mirror, "public void EndSnapshot()");
            AssertContains(end, "NoteLocalKeys();",
                "Recording can be switched on AFTER the index was built, and the index is only " +
                "re-noted on a rebuild. Without this the dump prints local=0 for a machine that " +
                "holds every id — the exact opposite of the truth.");

            // ── The weapon chain: "the host cannot see my weapon". ──────────────────────────────
            string body = ReadAdapter(BodyFile);

            string arm = SourceLint.MethodBody(body, "private void TryArmMount(ulong weaponHash)");
            AssertContains(arm, "NetForensicsLink.BodyArmed",
                "A successful arm is the positive control: its absence next to a weapon hash is the " +
                "whole diagnosis.");
            AssertContains(arm, "NetForensicsLink.BodyArmFailed",
                "A refused arm must carry its reason code, not merely 'did not arm'.");

            string drive = SourceLint.MethodBody(body,
                "private void DriveWeapon(in PlayerCommand command, ulong weaponHash)");
            AssertContains(drive, "NetForensicsLink.BodyWeapon",
                "The weapon hash the peer is carrying must be on the timeline.");
            AssertContains(drive, "PfeRemoteWeaponCatalog.Count",
                "The catalog size must be read AT the arm attempt: 'the scan was empty then' and " +
                "'the scan is empty now' are different faults, and only a value taken at the " +
                "instant can tell them apart.");

            // ── The animation chain: "no animation is playing when fire". ───────────────────────
            string apply = SourceLint.MethodBody(body,
                "private void ApplyAvatarState(in SimUnitState state)");

            AssertContains(apply, "NetForensicsLink.AnimPoseUnknown",
                "A pose the host never named must be counted as the HOST's fault, not left to look " +
                "like a client that ignored it.");
            AssertContains(apply, "NetForensicsLink.AnimPoseNoRig",
                "A pose that arrived with no assembler is a body-build fault and needs its own line.");
            AssertContains(apply, "NetForensicsLink.AnimPoseApplied",
                "The positive control: without it every other counter is a complaint with no baseline.");
            AssertContains(apply, "NetForensicsLink.AnimPoseRefused",
                "SetState returns silently on a missing clip — the one failure that looks exactly " +
                "like 'no animation is playing' and has no other symptom.");

            // The ordering is the whole fix: SetState leaves CurrentState untouched when the clip
            // is missing, so a count taken on entry reported a frozen body as animated.
            int readBack = apply.IndexOf("if (_assembler.CurrentState == animName)",
                StringComparison.Ordinal);
            int counted = apply.IndexOf("AnimStatesApplied++", StringComparison.Ordinal);
            Assert.Greater(readBack, -1,
                "The read-back is what distinguishes 'the rig took the pose' from 'SetState returned'.");
            Assert.Greater(counted, readBack,
                "AnimStatesApplied must be incremented AFTER the read-back, never on entering the " +
                "branch: counting the attempt is the defect that hid a missing clip.");

            // ── The session: role, verdict, snapshot flow, transients. ──────────────────────────
            string session = ReadAdapter(SessionFile);

            string init = SourceLint.MethodBody(session, "private void EnsureInitialized()");
            AssertContains(init, "NetForensicsLink.SessionStart",
                "A dump without its role is a list of numbers with no subject — and a two-process " +
                "play-test always has two dumps.");

            string client = SourceLint.MethodBody(session,
                "private void OnClientBroadcast(PfeReplicationBroadcast message, Channel channel)");
            AssertContains(client, "NetForensics.Bump(NetForensicsLink.SnapshotReceived)",
                "Snapshots applied is the client's heartbeat. Bump, not Mark: 15 Hz would evict " +
                "every diagnostic event in half a minute.");

            string destroy = SourceLint.MethodBody(session, "private void OnDestroy()");
            AssertContains(destroy, "NetForensicsLink.SessionEnd",
                "The end of the timeline is what says whether the session ran long enough to matter.");

            // ── The tab: the only place recording may start, and the only dump writer. ──────────
            string overlay = ReadSource(Path.Combine(
                Root, "Assets", "_PFE", "Core", "Scripting", "PlayerDebugEditorOverlay.cs"));

            string tab = SourceLint.MethodBody(overlay, "private void DrawNetForensics()");
            AssertContains(tab, "NetForensics.Enable(",
                "The toggle is what turns recording on; without it the tool cannot be used at all.");
            AssertContains(tab, "WriteNetForensicsDump()",
                "The tab must offer the dump, or the data can only be read while the game runs.");

            string dump = SourceLint.MethodBody(overlay, "private static string WriteNetForensicsDump()");
            AssertContains(dump, "File.WriteAllText(",
                "A dump that only logs is not diffable, and comparing the two processes' dumps is " +
                "the entire point of the tool.");
            AssertContains(dump, "NetForensics.BuildReport(",
                "The file must be the recorder's own report, not a second rendering of it.");

            // Absent control: recording may start in exactly one place. A second Enable() would
            // turn the tool on for a build that is supposed to pay one branch and nothing else.
            int starts = Regex.Matches(session + body + mirror + overlay, Regex.Escape("NetForensics.Enable(")).Count;
            Assert.AreEqual(1, starts,
                "Recording must start from the Net tab and nowhere else. Found " + starts +
                " call sites.");
        }

        [Test]
        public void ProjectileDisplayReconcilesTheFullSetPerSnapshot()
        {
            string display = ReadAdapter(ProjectileDisplayFile);
            AssertContains(display, "PfeRemoteBodyRules.CanPlaceBodyInRoom(rooms[r].RoomHash, localRoomHash)",
                "Positions are host pixels: a record from another room's delta would draw at wrong " +
                "coordinates in the room the camera follows.");
            AssertContains(display, "PfeRemoteProjectileRules.IsDisplayableRecord(in state)",
                "Hash-0 / unknown-kind / NaN records must be skipped before they reach a Transform.");
            AssertContains(display, "_seen.Add(state.EntityHash)",
                "Mark-and-sweep needs the mark: without it every view dies every snapshot.");
            AssertContains(display, "_live.Remove(_sweep[i]);",
                "The sweep must actually drop the record, or a destroyed view respawns next snapshot.");
            AssertContains(display, "view.DestroyView();",
                "A record the host dropped must tear its view down — a lingering round is a ghost.");
            AssertContains(display, "ContentInternContext.Weapons.GetContentId",
                "The interned id resolves through the ambient table, never a second hash scheme.");
            AssertContains(display, "PfeRemoteWeaponCatalog.ResolveById",
                "The content id resolves to the same Resources scan the held-weapon view uses.");
        }

        [Test]
        public void SessionAppliesProjectileStatesAfterBodiesAndClearsOnTeardown()
        {
            string session = ReadAdapter(SessionFile);
            string recv = SourceLint.MethodBody(session,
                "private void OnClientBroadcast(PfeReplicationBroadcast message, Channel channel)");
            AssertContains(recv, "_projectiles.Apply(snapshot, CurrentRoomHash());",
                "The transient set must reach the display spawner on every accepted snapshot.");
            int gate = recv.IndexOf("CanApplyHostState(World.Verdict)", StringComparison.Ordinal);
            int bodies = recv.IndexOf("ApplyBodyStates(snapshot);", StringComparison.Ordinal);
            int projectiles = recv.IndexOf("_projectiles.Apply(snapshot", StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThanOrEqualTo(0));
            Assert.That(bodies, Is.GreaterThan(gate),
                "A foreign-map snapshot must not spawn views either.");
            Assert.That(projectiles, Is.GreaterThan(bodies),
                "Projectiles come after bodies: both read the same room hash, and the body pass " +
                "documents the gate the projectile pass relies on.");

            string removeAll = SourceLint.MethodBody(session, "private void RemoveAllBodies()");
            AssertContains(removeAll, "_projectiles.Clear();",
                "A stopped client must not keep floating rounds next to its statues.");
        }

        [Test]
        public void OverlayReportsProjectileDisplayCounters()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");
            AssertContains(gui, "\"projView spawned=\" + _session._projectiles.Spawned",
                "Pin the expression: a firefight in view must move this on the client.");
            AssertContains(gui, "\"  updated=\" + _session._projectiles.Updated",
                "Per-snapshot motion must be visible next to the spawn count.");
            AssertContains(gui, "\"  destroyed=\" + _session._projectiles.Destroyed",
                "A round that impacted on the host must move this — a missing row hides ghosts.");
            AssertContains(gui, "\"  live=\" + _session._projectiles.LiveCount",
                "live>0 long after the fight ended is the ghost readback.");
            AssertContains(gui, "\"  noDef=\" + _session._projectiles.UnresolvedDefinitions",
                "noDef>0 is the content-set divergence readback: the wire named a weapon this " +
                "build does not have.");
        }

        // ── Phase 8: enemy replication, client reconciliation, interest narrowing ──────────
        //
        // Everything in this block is a WIRING fact, not an implementation detail: each one, if
        // missing, leaves a fully compiled feature that does nothing at runtime. The offline wall
        // cannot load PfeUnitMirror (it needs UnitController and RoomInstance), so a stripped-source
        // lint is the only guard that can fail before a two-process play-test.

        private static string UnitControllerFile =>
            Path.Combine(Root, "Assets", "_PFE", "Entities", "Units", "UnitController.cs");

        private static string EnemyBrainFile =>
            Path.Combine(Root, "Assets", "_PFE", "Entities", "Enemies", "Core", "EnemyBrain.cs");

        [Test]
        public void EnemyMirrorIsConstructedOnlyForClientsAndHandedToTheApplier()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session, "_unitMirror = new PfeUnitMirror(unitViews);",
                "The mirror must exist, built from the same UnitViewRegistry the projector reads: " +
                "that is what makes the producer and the consumer agree on what a live unit is.");
            AssertContains(session, "_applier.Units = _unitMirror;",
                "Without this one assignment the applier has a null sink, ApplyUnits returns " +
                "immediately, and every enemy record is decoded and thrown away exactly as before " +
                "— a 0-error build with the whole feature dead.");

            // Host-only: a host must NOT mirror. If it did, the host would overwrite its own
            // authoritative simulation with its own projection and stop being authoritative.
            string init = SourceLint.MethodBody(session,
                "private void EnsureInitialized()");
            int clientGuard = init.IndexOf("if (!_config.IsHost)", StringComparison.Ordinal);
            int construction = init.IndexOf("_unitMirror = new PfeUnitMirror", StringComparison.Ordinal);
            Assert.That(clientGuard, Is.GreaterThanOrEqualTo(0), "The client-only guard is missing.");
            Assert.That(construction, Is.GreaterThan(clientGuard),
                "The mirror must be constructed inside the `!IsHost` branch, never for a host.");
        }

        [Test]
        public void TheApplierFeedsTheUnitSinkBeforeTheTileJournal()
        {
            string applier = ReadAdapter(ApplierFile);
            AssertContains(applier, "sink.ApplyRoomUnits(rooms[r]);",
                "One sink call per room present on the wire is the whole contract.");
            AssertContains(applier, "sink.EndSnapshot();",
                "The end-of-snapshot pass is where a unit the host stopped reporting is retired; " +
                "without it a despawned enemy is never noticed.");

            string apply = SourceLint.MethodBody(applier, "public void Apply(in SimSnapshot snapshot)");
            int units = apply.IndexOf("ApplyUnits(snapshot.Rooms);", StringComparison.Ordinal);
            int journal = apply.IndexOf("SimTileMutation[] journal = snapshot.TileMutations;",
                StringComparison.Ordinal);
            Assert.That(units, Is.GreaterThanOrEqualTo(0), "The unit pass has no caller.");
            Assert.That(journal, Is.GreaterThan(units),
                "Units are applied against the geometry the host already saw, before this " +
                "snapshot's own tile mutations land — the reverse order places a unit against " +
                "walls that do not exist yet on this machine.");

            // The `Units` seam must be a settable property, not a constructor parameter: the
            // session builds the applier before it resolves the registry.
            AssertContains(applier, "public ISimUnitStateSink Units { get; set; }",
                "A constructor-only seam cannot be wired from the session's init order.");
        }

        [Test]
        public void MirrorModeStopsSimulationOnTheUnitAndOnTheBrain()
        {
            string unit = ReadSource(UnitControllerFile);
            string brain = ReadSource(EnemyBrainFile);

            AssertContains(unit, "_hasTilePhysics || SimDriven || _replicatedMirror",
                "FixedUpdate must not integrate a mirrored body: a second integrator would fight " +
                "the host's record and the two part company within a second.");
            AssertContains(SourceLint.MethodBody(unit, "private void FixedUpdate()"),
                "if (_hasTilePhysics || SimDriven || _replicatedMirror)",
                "Pin the gate inside the method, not just somewhere in the file.");
            AssertContains(SourceLint.MethodBody(unit, "public void SimTick(int tickIndex)"),
                "if (_replicatedMirror)",
                "The sim-clock step must be gated too; FixedUpdate alone leaves SimLoop driving it.");
            AssertContains(unit, "if (_replicatedMirror) return;",
                "TakeDamage must refuse locally: a mirrored unit that also takes local damage " +
                "flickers its health bar every frame the client's own hit test disagrees.");
            AssertContains(unit, "if (_replicatedMirror) return false;",
                "ApplyDamage must refuse and report 'not applied' — returning true would let the " +
                "caller believe a hit landed on a body the host owns.");
            AssertContains(unit, "IsAuthoritativeForDeath => !_replicatedMirror;",
                "A mirrored death must not run the authoritative death path on the client: that " +
                "path awards XP, drops loot and runs the death script, so a client that ran it " +
                "would drop a second copy of every kill's loot.");

            AssertContains(brain, "if (_replicatedMirror) return;",
                "RegisterSimDrive must refuse a mirrored brain. The lane unregistration is the " +
                "gate a SimTick override cannot bypass; this check closes the spawn race where the " +
                "flag is set between AddComponent and Initialize.");
            AssertContains(SourceLint.MethodBody(brain, "public virtual void SimTick(int tickIndex)"),
                "if (_replicatedMirror)",
                "Second line of defence: a subclass that overrides SimTick without calling base " +
                "still cannot tick, but the base must stay honest for the ones that do.");
            AssertContains(brain, "public void SetReplicatedMirror(bool mirrored)",
                "The mirror has no way to enter mirror mode without this entry point.");
        }

        [Test]
        public void TheMirrorExcludesTheLocalPlayerAndConsumesTheDespawnSet()
        {
            string mirror = ReadAdapter(MirrorFile);
            AssertContains(mirror, "public ulong LocalPlayerHash { get; set; }",
                "The host projects a copy of the client's own player, so the mirror needs the " +
                "exclusion as data.");
            AssertContains(mirror, "if (hash == localPlayer)",
                "The record filter must skip the local player's own hash.");
            AssertContains(mirror, "if (pair.Key == LocalPlayerHash) continue;",
                "The absence pass must skip it too: its record is never added to `_seen`, so " +
                "without this line the player is hidden after the absence threshold.");
            AssertContains(mirror, "if (unit.EntityId.Hash == LocalPlayerHash) continue;",
                "The index rebuild must skip it as well — it is the third resolver of the same " +
                "question and the only one that can resurrect the entry.");

            AssertContains(mirror, "ApplyRemovals(room);",
                "The explicit despawn set must be consumed, or a destroyed enemy stays on screen " +
                "for the whole absence window.");
            int removals = mirror.IndexOf("ApplyRemovals(room);", StringComparison.Ordinal);
            int records = mirror.IndexOf("SimUnitState[] units = room.Units;", StringComparison.Ordinal);
            Assert.That(records, Is.GreaterThan(removals),
                "Removals run first: a unit named as removed and also carried as a record is a " +
                "producer bug, and letting the record win is the safer answer.");

            string session = ReadAdapter(SessionFile);
            AssertContains(session, "_unitMirror.LocalPlayerHash = PfeRemoteBodyRules.LocalPlayerHash(_localSlot);",
                "The exclusion is per-tick, not once: the peer's slot is not known until the join " +
                "accept lands, and a stale zero excludes nothing.");
            AssertContains(session, "ReconcileLocalPlayer(snapshot);",
                "The local player is corrected, not mirrored; without this call the client's body " +
                "drifts from host truth forever and the other player shoots at a ghost.");
            AssertContains(session, "_unitMirror.Reset();",
                "Teardown must return every mirrored unit to simulation, or a process that later " +
                "hosts its own game inherits frozen NPCs.");
        }

        [Test]
        public void ProjectorEmitsTheDespawnSetFromTheWorldWideHashSet()
        {
            string projector = ReadProjector();
            AssertContains(projector, "RemovedEntityHashes = removedHashes,",
                "The field was encoded on the wire and never populated; without this the despawn " +
                "half of the spawn/despawn pair does not exist.");
            AssertContains(projector, "_worldUnitHashes.Clear();",
                "The per-tick world set is what stops a doorway walk from being reported as a " +
                "despawn-plus-spawn: a unit that changed room is absent from the old room's set " +
                "but present here.");
            AssertContains(projector, "if (removedHash == 0UL || _worldUnitHashes.Contains(removedHash)) continue;",
                "Pin the exclusion expression: dropping the world-set check blinks every avatar " +
                "that walks through a door.");
            AssertContains(projector, "if (roomSetChanged) _baselineInvalidated = true;",
                "A room-set change re-baselines every peer, so the previous hashes describe a " +
                "lifetime the client is about to discard.");
            // The baseline must advance only for frames the host actually published. Advancing it on
            // every projection (the old RememberUnitHashes call in SimTick) made a despawn on a
            // skipped tick invisible, because the baseline had already absorbed it.
            AssertAbsent(SourceLint.MethodBody(projector, "public void SimTick(int tickIndex)"),
                "RememberUnitHashes(",
                "SimTick must not advance the despawn baseline; ConsumeFrame owns that.");
            AssertContains(SourceLint.MethodBody(projector, "public void ConsumeFrame()"),
                "RememberUnitHashes(frame.Rooms[r].RoomHash, units, count);",
                "The baseline must advance from the frame the consumer took.");
            AssertContains(ReadAdapter(SessionFile), "_projector?.ConsumeFrame();",
                "A baseline nobody advances reports the same despawn forever; one advanced per "
                + "projection reports none.");
        }

        [Test]
        public void OverlayReportsTheMirrorReconcileAndInterestReadbacks()
        {
            string raw = ReadOverlayWithStrings();
            string gui = SourceLint.MethodBody(raw, "internal void PumpOverlayRows()");

            AssertContains(gui, "\"units applied=\" + _session._unitMirror.Applied",
                "mirroring climbing to the room's population is the feature working; without this " +
                "row a silent mirror is indistinguishable from no mirror.");
            AssertContains(gui, "\"  noUnit=\" + _session._unitMirror.SkippedNoUnit",
                "noUnit>0 means the host reports hashes this machine never spawned — a world or " +
                "content divergence, not packet loss.");
            AssertContains(gui, "\"  removed=\" + _session._unitMirror.Removed",
                "The immediate-despawn counter must be visible next to the absence counter, or a " +
                "broken producer reads as 'nothing despawned'.");
            AssertContains(gui, "\"  remUnknown=\" + _session._unitMirror.RemovedUnknown",
                "remUnknown>0 names the world mismatch from the other direction.");
            AssertContains(gui, "\"reconcile samples=\" + _session._reconcileSamples",
                "samples must climb every snapshot the player is in the host's room; a flat zero " +
                "means the correction never ran.");
            AssertContains(gui, "\"  snaps=\" + _session._reconcileSnaps",
                "snaps should be ~0 in steady play and 1 per room transition; a climbing count is " +
                "a real teleport, not a tuning choice.");
            AssertContains(gui, "\"interest rooms=\" + _session._interest.RoomsDeclared",
                "The declared interest set size is the only readback that proves the narrowing " +
                "happened; without it 'bandwidth is unchanged' is unfalsifiable.");
            AssertContains(gui, "\"  builds=\" + _session._interest.Builds",
                "builds climbing in a quiet room means the graph is being rebuilt per tick.");
            AssertContains(gui, "\"  projRemoved=\" + (_session._projector != null ? _session._projector.RemovedUnitCount : 0)",
                "The producer's despawn count must sit next to the client's, so a despawn that " +
                "never left the host is distinguishable from one that never arrived.");
        }

        [Test]
        public void SnapshotCadenceDrivesTheInterpolationWindow()
        {
            string session = ReadAdapter(SessionFile);
            AssertContains(session, "PfeRemoteInterpolationRules.Configure(",
                "The easing window must be derived from the configured snapshot cadence. A window " +
                "shorter than the cadence makes every remote body reach its sample early and then " +
                "stand still for the rest of the interval — a stutter at exactly the wire rate.");

            string init = SourceLint.MethodBody(session,
                "private void EnsureInitialized()");
            AssertContains(init, "loop.Clock.SimDt * Mathf.Max(1, _config.TicksPerSnapshot)",
                "Pin the expression, not the identifier: a bare `Configure(...)` with a constant " +
                "would satisfy an identifier pin and reintroduce the stutter.");

            string rules = ReadAdapter(InterpolationRulesFile);
            AssertContains(rules, "public static void Configure(float windowSeconds)",
                "The setter must exist and be static — the views read the static window.");
            AssertContains(rules, "public static float WindowSeconds { get; private set; }",
                "A settable property would let a view change the window mid-session.");
        }

        // ── The spawn-side identity gate ─────────────────────────────────────────────────────────
        //
        // RoomUnitSpawner is a MonoBehaviour, so the wall cannot execute it — every
        // RoomUnitSpawnerTests fixture dies with SecurityException. Source lints are therefore the
        // ONLY guard these three facts can have, and each one is a fact a play-test paid for:
        // `live=7 id=2` meant five units spent the session invisible because a single refusal at
        // spawn time was treated as final.

        private static string ReadSpawner()
        {
            return ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Map", "Rendering",
                "RoomUnitSpawner.cs"));
        }

        [Test]
        public void AnIdentityRefusalIsRecoveredRatherThanLeftAnonymous()
        {
            string source = ReadSpawner();

            int deterministic = source.IndexOf(
                "if (RuntimeEntityIdContext.TryRegister(unit, unit.entityId)", StringComparison.Ordinal);
            int recovery = source.IndexOf("else if (TryRecoverIdentity(unit, controller))",
                StringComparison.Ordinal);
            int unstamped = source.IndexOf("_unstampedUnits++;", StringComparison.Ordinal);

            Assert.That(deterministic, Is.GreaterThanOrEqualTo(0), "The deterministic attempt is gone.");
            Assert.That(recovery, Is.GreaterThan(deterministic),
                "The recovery must be the branch taken when the deterministic id is refused, not a " +
                "separate path: a refused unit has no id at all and is invisible to every peer.");
            Assert.That(unstamped, Is.GreaterThan(recovery),
                "A unit must be counted as unstamped only AFTER the recovery attempt failed. Counting " +
                "first makes the recovered units indistinguishable from the invisible ones.");

            // Absent control: the recovery must not retry the same refused id. The naive fix is a
            // second attempt with the same string, which fails for exactly the reason the first did —
            // the holder is still there.
            string recoveryBody = source.Substring(recovery,
                source.IndexOf("void DestroyUnit(UnitInstance unit)", StringComparison.Ordinal) - recovery);
            AssertAbsent(recoveryBody, "TryRegister(unit, unit.entityId)",
                "the recovery must mint a new id, not re-ask for the one that was refused");
        }

        [Test]
        public void TheRecoveryMintsAnIdBeforeItRegistersAndStampsTheView()
        {
            string source = ReadSpawner();

            int method = source.IndexOf("bool TryRecoverIdentity(UnitInstance unit, UnitController controller)",
                StringComparison.Ordinal);
            Assert.That(method, Is.GreaterThanOrEqualTo(0), "TryRecoverIdentity is gone.");

            int body = source.IndexOf("void DestroyUnit(UnitInstance unit)", StringComparison.Ordinal);
            Assert.That(body, Is.GreaterThan(method), "The recovery method has no body to read.");

            string recovery = source.Substring(method, body - method);

            int mint = recovery.IndexOf("AllocateRuntimeId()", StringComparison.Ordinal);
            int register = recovery.IndexOf("TryRegister(unit, minted)", StringComparison.Ordinal);
            int stamp = recovery.IndexOf("controller.AssignEntityId(", StringComparison.Ordinal);

            Assert.That(mint, Is.GreaterThanOrEqualTo(0), "The recovery must mint an id, not reuse one.");
            Assert.That(register, Is.GreaterThan(mint), "The minted id must be registered, not just minted.");
            Assert.That(stamp, Is.GreaterThan(register),
                "The view is stamped from what the registry answered; stamping before the registration " +
                "succeeds hands the controller an id no lookup can resolve.");

            AssertContains(recovery, "_recoveredUnits++",
                "A silent recovery trades a visible defect for an invisible one.");
            AssertContains(recovery, "minted.DebugString",
                "The warning must name the id the unit was actually given.");
        }

        [Test]
        public void TheRecoveredCountIsReadableFromOutsideTheSpawner()
        {
            string source = ReadSpawner();

            AssertContains(source, "public int RecoveredUnitCount => _recoveredUnits;",
                "Without a readback the trade-off is invisible: the owner sees a runtime id in the " +
                "dump and has nothing that says why the deterministic one was lost.");
            AssertContains(source, "public int UnstampedUnitCount => _unstampedUnits;",
                "The residual failure count must stay readable too.");
        }

        // ── A peer's player is not an unmatched unit ──────────────────────────────────────────────
        //
        // `noUnit=1872` in 65 seconds was one host player record per snapshot, counted as a unit the
        // client had never built. That single number is the loudest thing on the panel and it reads as
        // "the two machines have separate instances" — while the body channel was consuming the record
        // correctly the whole time.

        [Test]
        public void TheMirrorRoutesAPeerPlayerRecordToTheBodyChannelInsteadOfCountingItAsMissing()
        {
            string mirror = ReadAdapter(MirrorFile);

            int localSkip = mirror.IndexOf("if (hash == localPlayer)", StringComparison.Ordinal);
            int peerSkip = mirror.IndexOf("if (EntityId.PlayerSlotOf(hash) >= 0)", StringComparison.Ordinal);
            int lookup = mirror.IndexOf("_byHash.TryGetValue(hash, out entry)", StringComparison.Ordinal);

            Assert.That(localSkip, Is.GreaterThanOrEqualTo(0), "The local-player skip is gone.");
            Assert.That(peerSkip, Is.GreaterThan(localSkip),
                "The peer-player skip must follow the local-player skip: the local player is predicted " +
                "and corrected, a peer's player is mirrored by its body, and neither is a unit.");
            Assert.That(lookup, Is.GreaterThan(peerSkip),
                "The skip must happen BEFORE the index lookup, or the miss is counted as `noUnit` — " +
                "which is exactly the reading that sent the last play-test after a wire fault.");

            AssertContains(mirror, "SkippedRemotePlayer++;",
                "A silent skip would replace one invisible number with another.");
            AssertContains(mirror, "public int SkippedRemotePlayer { get; private set; }",
                "The count must be readable by the panel.");
        }

        [Test]
        public void ThePanelShowsThePeerPlayerCountBesideTheMissingUnitCount()
        {
            // ReadSource, not ReadAdapter: the needle is a string LITERAL, and ReadAdapter strips
            // literals (that is what makes it safe to pin code). Using it here would make this fixture
            // unsatisfiable — a guard that cannot pass is as useless as one that cannot fail.
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));

            AssertContains(overlay, "\"  peerPlayer=\" + _session._unitMirror.SkippedRemotePlayer",
                "`noUnit` without `peerPlayer` next to it is ambiguous: the reader cannot tell a unit " +
                "this machine should have had from a player record it never should have mirrored.");
        }

        // ── The unit records' storage is not gated on the drive flags ────────────────────────────
        //
        // Play-test #9's host: `live=7 sync=7 noId=0` — every NPC identified and stamped — beside
        // `id=2 unattr=1 projUnits=1`. Two units in the world, one on the wire, and no counter
        // reporting a skip, because the other five were never in the array. The projector reads the
        // world's dense slots, and a unit only lands in a slot when it knows the loop; the loop was
        // handed over behind `SimTickUnits || UnitMotor`, both of which default to FALSE. So the
        // storage was gated on a cadence flag, and a default build projected two units of seven.
        //
        // These four fixtures pin the split: binding the world is unconditional, it happens before
        // identity is stamped (or the hash lands in the fallback the world never reads), it does not
        // turn the drive on, and the teardown gives the slot back.

        [Test]
        public void TheWorldIsBoundOutsideTheSimDriveGate()
        {
            string coordinator = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Map",
                "Rendering", "RoomPresentationCoordinator.cs"));

            AssertContains(coordinator, "_visuals.BindSimWorld(simLoop);",
                "The coordinator must bind the unit records' storage. Without it every NPC keeps its " +
                "record in the private fallback, is absent from the world's slot array, and is " +
                "projected by nobody — with every counter reading healthy.");

            int bind = coordinator.IndexOf("_visuals.BindSimWorld(simLoop);", StringComparison.Ordinal);
            int gate = coordinator.IndexOf("bool simDriveUnits =", StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThan(0), "The drive gate moved; this lint must follow it.");
            Assert.That(bind, Is.LessThan(gate),
                "BindSimWorld must be called BEFORE the `simDriveUnits` gate. Inside it, the call " +
                "inherits the two flags that default to false, which is the exact defect this pins.");
        }

        [Test]
        public void AUnitsIdentityIsStampedAfterItsRecordHasAWorldSlot()
        {
            string spawner = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Map",
                "Rendering", "RoomUnitSpawner.cs"));

            int bind = spawner.IndexOf("controller.BindSimWorld(_recordLoop);", StringComparison.Ordinal);
            Assert.That(bind, Is.GreaterThan(0),
                "Spawn must bind the record's storage before it stamps an id; otherwise AssignEntityId " +
                "writes the hash into the fallback and the world slot stays 0 forever.");

            int stamp = spawner.IndexOf("controller.AssignEntityId(unitEntityId, unitLifetime);",
                StringComparison.Ordinal);
            Assert.That(stamp, Is.GreaterThan(0), "The identity stamp moved; this lint must follow it.");
            Assert.That(bind, Is.LessThan(stamp),
                "BindSimWorld must precede AssignEntityId — the hash goes into whichever record is " +
                "live at that instant, and nothing re-stamps it afterwards.");
        }

        [Test]
        public void BindingTheWorldDoesNotTurnTheSimDriveOn()
        {
            string unit = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Units",
                "UnitController.cs"));

            string bind = SourceLint.MethodBody(unit, "public void BindSimWorld(PFE.Core.SimLoop loop)");
            AssertAbsent(bind, "_simAttached",
                "BindSimWorld must not set _simAttached: that flag is what makes the unit step on " +
                "SimLoop at 30 Hz instead of Unity's 50 Hz FixedUpdate. A projection fix must not " +
                "silently change gameplay cadence — that A/B is what SimTickUnits exists to gate.");
            AssertAbsent(bind, "RegisterSimDrive",
                "BindSimWorld must not register a drive: the unit would then tick twice.");
            AssertAbsent(bind, "_simClock",
                "BindSimWorld binds storage, not the clock. Setting the clock is what makes " +
                "SimDriven true, which is the cadence change this seam exists to avoid.");
        }

        [Test]
        public void ARecordOnlyUnitStillGivesItsWorldSlotBack()
        {
            string unit = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Units",
                "UnitController.cs"));

            string destroy = SourceLint.MethodBody(unit, "protected virtual void OnDestroy()");
            AssertContains(destroy, "ReleaseStealthSlot();",
                "A unit bound for records only never registers a drive, so the `if (SimDriven) " +
                "UnregisterSimDrive()` branch never runs for it — and nothing else releases its " +
                "world slot. Every NPC in every room would leak one for the process lifetime.");
        }

        // ── The aim the mount is pointed with ───────────────────────────────────────────────────
        //
        // "the host's copy of my rounds always flies right": the peer's aim arrives on every
        // command, and the mount was pointed by the locomotion's snapshot — an echo of that angle
        // republished on the body's own FixedUpdate, which before its first publish reads 0.
        // Angle 0 is due east, so every round went right.

        [Test]
        public void TheMountIsAimedByTheCommandAndNotByItsEcho()
        {
            string body = ReadSource(Path.Combine(AdapterDir, BodyFile));
            string drive = SourceLint.MethodBody(body,
                "private void DriveWeapon(in PlayerCommand command, ulong weaponHash)");

            AssertContains(drive, "command.AimAngle * Mathf.Deg2Rad",
                "The weapon mount must be pointed by the angle the command carries: it is the only " +
                "channel that holds the peer's intent.");
            AssertAbsent(drive, "CurrentSnapshot.AimAngle",
                "The mount must not be pointed by the locomotion's snapshot. It is an echo of the " +
                "command's angle, one FixedUpdate behind, and 0 until the first publish — which " +
                "aims every round due east, exactly the reported fault.");
        }

        /// <summary>
        /// The aim the mount is pointed with must be projected from the GUN, not from the feet.
        ///
        /// <para><b>The defect this closes.</b> <c>RangedWeaponController</c> derives the shot angle
        /// from the weapon's own <c>State.X/Y</c> toward the target point (AS3
        /// <c>Weapon.as:1450-1460</c> does the same from <c>this.X/this.Y</c>). Projecting the target
        /// ten units along the ray from the body's <i>feet</i> therefore put a second origin into the
        /// chain: the mount aimed a point derived at the feet and then re-derived the direction from a
        /// gun up to half a body-width away. That is a 3°-7° offset at close range — and when the aim
        /// is close enough that the gun sits on the far side of the point, it also flips
        /// <c>Mathf.Sign(State.X - aimTarget.x)</c> and the recoil lift pushes the wrong way.</para>
        /// </summary>
        [Test]
        public void TheMountIsAimedFromTheGunAndNotFromTheFeet()
        {
            string body = ReadSource(Path.Combine(AdapterDir, BodyFile));
            string drive = SourceLint.MethodBody(body,
                "private void DriveWeapon(in PlayerCommand command, ulong weaponHash)");
            string aim = SourceLint.MethodBody(body,
                "private Vector3 ResolveAimTarget(in PlayerCommand command, float aimRad)");

            AssertContains(drive, "ResolveAimTarget(in command, aimRad)",
                "The projection origin resolves through the shared aim helper.");
            AssertContains(aim, "ComputeHoldWorldPosition()",
                "The projection origin must be the weapon's own hold point: that is the point the " +
                "controller measures the shot angle from on both sides.");
            AssertContains(aim, "origin = new Vector3(hold.Value.x, hold.Value.y, 0f);",
                "Resolving the hold point and not using it is the same as not resolving it.");

            int hold = aim.IndexOf("ComputeHoldWorldPosition()", StringComparison.Ordinal);
            int project = aim.IndexOf("* 10f", StringComparison.Ordinal);
            Assert.GreaterOrEqual(hold, 0, "the hold-point lookup moved; this lint must follow it");
            Assert.GreaterOrEqual(project, 0, "the aim projection moved; this lint must follow it");
            Assert.Less(hold, project,
                "The origin must be resolved BEFORE the point is projected along the ray, or the " +
                "projection still starts at the feet.");
        }

        /// <summary>
        /// The player's own reported aim angle must be measured from the same origin the mount uses.
        ///
        /// <para><b>One number, three consumers.</b> <c>PlayerController._aimAngle</c> is the command's
        /// <c>AimAngle</c> (the host's only aim channel), the avatar's replicated aim (what every other
        /// machine draws the gun at) and the local animation's aim input. Measuring it from the feet
        /// while the local weapon fired from the gun meant the reported angle was not the angle the
        /// player's own round followed — so the host's reconstruction could never match it, however
        /// carefully it was projected.</para>
        /// </summary>
        [Test]
        public void TheReportedAimAngleIsMeasuredFromTheSameGunOrigin()
        {
            string player = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Player",
                "PlayerController.cs"));
            string apply = SourceLint.MethodBody(player, "private void ApplyAimTarget(Vector3 targetWorld)");

            AssertContains(apply, "_loadout.TryGetAimOrigin(out Vector2 gunOrigin)",
                "The angle must be measured from the loadout's hold point; the body's transform is the " +
                "feet and is a different origin whenever a weapon is held.");
            AssertContains(apply, "(Vector2)targetWorld - origin",
                "The direction must be taken from the resolved origin — resolving it and then " +
                "subtracting transform.position is the defect with extra steps.");

            // The target has to reach the loadout FIRST: the hold point is a function of it.
            int target = apply.IndexOf("_loadout?.SetAimTarget(targetWorld);", StringComparison.Ordinal);
            int origin = apply.IndexOf("TryGetAimOrigin(", StringComparison.Ordinal);
            Assert.GreaterOrEqual(target, 0, "the aim target push moved; this lint must follow it");
            Assert.GreaterOrEqual(origin, 0, "the origin lookup moved; this lint must follow it");
            Assert.Less(target, origin,
                "AS3's setWeaponPos reads celX/celY to decide whether the gun reaches past the snout, " +
                "so the loadout must know this frame's target before it can answer where the gun is.");

            // The ASSIGNMENT is the dataflow, and pinning only the call and the subtraction is not
            // enough: a mutant that keeps `TryGetAimOrigin(...)` and `(Vector2)targetWorld - origin`
            // but writes `origin = transform.position;` over the answer passed every assertion above
            // while aiming from the feet again — the exact defect, with the fix still visibly present.
            // So the resolved value must be shown to REACH the variable the direction is taken from.
            int assign = apply.IndexOf("origin = gunOrigin;", StringComparison.Ordinal);
            int subtract = apply.IndexOf("(Vector2)targetWorld - origin", StringComparison.Ordinal);
            Assert.GreaterOrEqual(assign, 0,
                "`origin` must be assigned the resolved hold point. Calling TryGetAimOrigin and then " +
                "leaving `origin` at transform.position is the defect with extra steps.");
            Assert.Greater(assign, origin,
                "The override must follow the lookup that produces it, not precede it.");
            Assert.Less(assign, subtract,
                "The direction must be taken after `origin` holds the hold point; subtracting first " +
                "and resolving later measures the angle from the feet.");

            string loadout = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Weapons",
                "PlayerWeaponLoadout.cs"));
            string getOrigin = SourceLint.MethodBody(loadout, "public bool TryGetAimOrigin(out Vector2 origin)");
            AssertContains(getOrigin, "ResolveHoldPoint()",
                "The origin must be the same hold-point rule the presenter draws at and the controller " +
                "eases toward — a second copy of that rule would drift.");
        }

        /// <summary>
        /// A joined client must not create ranged rounds of its own.
        ///
        /// <para><b>Two machines, one trigger.</b> Both sides run the whole weapon stack, so a client's
        /// trigger produced a local round (deviation rolled from the client's own
        /// <c>RngStream.Combat</c>) while the host, re-simulating the same trigger from the peer's
        /// command, produced a second one from its stream. One muzzle, two angles, and which of them
        /// hit was decided by which machine's damage system ran. The client's round was never the
        /// authority, only a second opinion.</para>
        ///
        /// <para><b>What must stay local.</b> Only the projectile object is refused. The cues run
        /// before <c>SpawnProjectile</c> is reached, so the noise, the shooter's reveal, the muzzle
        /// flare and the fire sound all still happen — a client that fired silently and flashed nothing
        /// would be a worse bug than the duplicate round.</para>
        /// </summary>
        [Test]
        public void AJoinedClientDoesNotFireItsOwnRangedRounds()
        {
            string loadout = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Weapons",
                "PlayerWeaponLoadout.cs"));
            string tick = SourceLint.MethodBody(loadout, "private void FixedUpdate()");

            AssertContains(tick, "_projectileSpawner.SuppressPhysicsProjectiles =",
                "The local player's spawner is the only one allowed to set this, and it must be set " +
                "from the process role — the host's authority is what makes the round real.");
            AssertContains(tick, "SimPeerRole.Client",
                "The flag must follow the peer role, not a launch argument or a latched bool: the role " +
                "is pushed when the session initialises, which is after this component's Construct.");

            string spawner = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Weapons",
                "ProjectileSpawner.cs"));
            string spawn = SourceLint.MethodBody(spawner, "private void SpawnProjectile(ShotPlan plan)");

            int gate = spawn.IndexOf("if (SuppressPhysicsProjectiles)", StringComparison.Ordinal);
            int create = spawn.IndexOf("_factory.Create(", StringComparison.Ordinal);
            Assert.GreaterOrEqual(gate, 0, "the client gate is gone; a client fires a second bullet again");
            Assert.GreaterOrEqual(create, 0, "the projectile creation moved; this lint must follow it");
            Assert.Less(gate, create,
                "The gate must precede creation — checking afterwards spawns the round and then " +
                "reports that it did not.");

            // The cues must remain outside the gate. This is the half that a "suppress the whole
            // SpawnFromPlans call" fix would silently delete.
            string fromPlans = SourceLint.MethodBody(spawner, "public void SpawnFromPlans(");
            int flare = fromPlans.IndexOf("SpawnMuzzleFlare(plan);", StringComparison.Ordinal);
            int noise = fromPlans.IndexOf("AnnounceShot(plan);", StringComparison.Ordinal);
            int one = fromPlans.IndexOf("SpawnOne(plan);", StringComparison.Ordinal);
            Assert.GreaterOrEqual(noise, 0, "the shot's noise announcement moved; follow it");
            Assert.GreaterOrEqual(flare, 0, "the muzzle flare moved; follow it");
            Assert.GreaterOrEqual(one, 0, "the dispatch moved; follow it");
            Assert.Less(noise, one,
                "Noise must still be spent on a client: a silent shot is a stealth-design regression.");
            Assert.Less(flare, one,
                "The muzzle flare must still be drawn on a client: only the physics object is suppressed.");
        }

        [Test]
        public void TheAimPairAndTheFrameCountAreReadable()
        {
            // Both are string literals, so ReadSource rather than ReadAdapter.
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));

            AssertContains(overlay, "\" aimCmd=\"", "Without `aimCmd` the reader cannot tell a peer " +
                "that never aimed left from a mount that ignored it.");
            AssertContains(overlay, "\" aimUse=\"", "Without `aimUse` beside `aimCmd`, an aim that " +
                "arrived and was then dropped by the mount is invisible.");
            AssertContains(overlay, "\" frames=\"",
                "`anim` counts poses that took, which one frozen frame also does. `frames` is the " +
                "only readback that says the avatar actually moves.");
        }

        // ── The identity a late world slot never received ────────────────────────────────────────
        //
        // Play-test #10 measured `slots=16` beside `id=2`: the round-5 bind had put every unit's
        // record into the world array, and not one NPC's slot carried its hash. `AssignEntityId`
        // writes into whichever record is live at that instant, and a slot acquired afterwards is
        // never re-stamped — so the per-tick stamp is the only writer that can run after the fact.
        //
        // The number that names that fault is `noId`, not `slots`: world slots hold a controller
        // record AND a motor record per motored unit, so `slots > id` is ordinary and was misread as
        // a stamping fault for a whole round. `live = sync + noId` is the sound pair.

        [Test]
        public void TheWorldSlotIdentityIsReAssertedEveryTick()
        {
            string unit = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Units",
                "UnitController.cs"));

            string sync = SourceLint.MethodBody(unit, "public void SyncUnitRecordForProjection()");

            AssertContains(sync, "sim.EntityHash = EntityId.Hash;",
                "The per-tick stamp must write the identity into the LIVE record. Without it a unit " +
                "whose world slot arrived after AssignEntityId keeps hash 0 for the process " +
                "lifetime while `HasEntityId` says otherwise — the fault reads as `noId` climbing " +
                "beside `sync` (live = sync + noId), not as `slots` exceeding `id`.");

            // The guard is pinned as an EXPRESSION, not as the identifier `EntityId.IsValid`: an
            // inverted or weakened condition keeps the identifier and changes the behaviour, which
            // is the regression this fixture exists for.
            AssertContains(sync, "if (EntityId.IsValid)",
                "The identity write must stay behind `if (EntityId.IsValid)`. An unguarded write " +
                "would blank the hash of every unit that has not been stamped yet, on every tick.");

            int guard = sync.IndexOf("if (EntityId.IsValid)", StringComparison.Ordinal);
            int write = sync.IndexOf("sim.EntityHash = EntityId.Hash;", StringComparison.Ordinal);
            Assert.That(write, Is.GreaterThan(guard),
                "The guard must precede the write; a write above its own guard is unconditional.");
        }

        [Test]
        public void TheDefinitionStampNeverOverwritesWithTheSentinel()
        {
            string unit = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Units",
                "UnitController.cs"));

            string sync = SourceLint.MethodBody(unit, "public void SyncUnitRecordForProjection()");

            int guard = sync.IndexOf("ContentInternTable.Uninterned", StringComparison.Ordinal);
            int write = sync.IndexOf("sim.DefinitionId = DefinitionId;", StringComparison.Ordinal);

            // Expression, not identifier: `!=` inverted to `==` keeps every word of this guard and
            // inverts the rule, so the comparison itself is what has to be pinned.
            AssertContains(sync,
                "if (DefinitionId != PFE.Sim.Content.ContentInternTable.Uninterned)",
                "Uninterned (0) means \"this view was never told its definition\", not \"the " +
                "definition is 0\" — the same reading ApplyUnitState already encodes. The per-tick " +
                "stamp must carry that guard, and it must compare with `!=`, or a client mirror " +
                "whose ApplyUnitState wrote the host's definition id has it wiped back to 0 on the " +
                "very next tick.");

            Assert.That(guard, Is.GreaterThan(-1),
                "The Uninterned guard left the per-tick stamp entirely.");
            Assert.That(write, Is.GreaterThan(guard),
                "The definition write must sit inside the Uninterned guard, not above it.");
        }

        // ── The facing a peer body can only learn from its commands ─────────────────────────────
        //
        // "the host draws me facing right while I walk and fire left": snapshots are host → client
        // only, so the facing the client stamps into its own record never reaches the host. The
        // command is the sole channel, and the rule that reads it is pure (SimPeerFacingRules).

        [Test]
        public void ThePeerBodyTurnsOnTheCommandBecauseNoStateChannelCarriesFacing()
        {
            string body = ReadSource(Path.Combine(AdapterDir, BodyFile));
            string drive = SourceLint.MethodBody(body, "public void Drive(in PlayerCommand command)");

            AssertContains(drive, "SimPeerFacingRules.FacingFromIntent(",
                "The drive path must derive facing from the peer's movement intent. Without it the " +
                "body keeps the facing it was built with for the process lifetime — the aim arrives " +
                "on the command and the facing never does, so rounds fly left from a body drawn " +
                "facing right.");
            AssertContains(drive, "Unit.SetFacing(facing)",
                "Deriving the facing without writing it changes nothing: the record and the root " +
                "scale are two different facts, and only SetFacing writes both.");

            // Pin the PRODUCER of `facing`, not the absence of the token: the aim legitimately reaches
            // the weapon view a few lines below (the barrel must point at the cursor), so a blanket
            // AssertAbsent("command.AimAngle") fails on correct code — it did, at HEAD. What must never
            // happen is the facing LOCAL being fed from the aim, and the only thing that assigns it is
            // this declaration. Any other producer, aim or otherwise, breaks this literal.
            AssertContains(drive,
                "int facing = PFE.Sim.Replication.SimPeerFacingRules.FacingFromIntent(",
                "Facing must not be taken from the aim. The peer's own screen follows movement, so an " +
                "aim-derived facing turns a stationary peer toward the cursor while its own screen " +
                "stays put — the inverse of the fault being fixed. The aim may still reach the weapon " +
                "view; it must not reach the facing local.");
        }

        [Test]
        public void TheSampleCountIsTakenBeforeTheSimulatedReturn()
        {
            string body = ReadSource(Path.Combine(AdapterDir, BodyFile));
            string apply = SourceLint.MethodBody(body, "public void ApplyState(in SimUnitState state)");

            int count = apply.IndexOf("StateSamples++;", StringComparison.Ordinal);
            int early = apply.IndexOf("if (_simulated) return;", StringComparison.Ordinal);

            Assert.That(count, Is.GreaterThan(-1),
                "`samples` is the only body counter that means anything for a simulated body: the " +
                "three that follow the early return are unreachable there and always read 0.");
            Assert.That(early, Is.GreaterThan(-1),
                "The simulated early return moved; this lint must follow it.");
            Assert.That(count, Is.LessThan(early),
                "Counting after the early return puts the sample counter in the same unreachable " +
                "place as `state`, `anim` and `frames` — three zeros that diagnose nothing.");
        }

        [Test]
        public void ThePanelShowsTheFacingAndTheSampleCount()
        {
            // Both are string literals, so ReadSource rather than ReadAdapter.
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));

            AssertContains(overlay, "\" samples=\"",
                "Without `samples` a host peer body's `state=0` cannot be told apart from a silent " +
                "channel, because that counter can never move on a simulated body.");
            AssertContains(overlay, "\" face=\"",
                "`face` compares the drawn facing against the recorded one: equal and wrong names " +
                "the rule, drawn 1 beside recorded -1 names the mirror, and 0 names a body that " +
                "never got a facing at all.");
        }

        // ── Three readbacks that were lying, or could not answer ────────────────────────────────

        /// <summary>
        /// Play-test #11 printed <c>face=-1/0</c> and it read as "the wire carries facing 0". It was
        /// not: a VIEW body has no <c>UnitController</c>, so <c>RecordFacing</c> had nothing to read
        /// and returned 0. A zero from an absent source is not a measurement.
        /// </summary>
        [Test]
        public void TheFacingReadbackSaysWhenThereIsNoUnitToRead()
        {
            string body = ReadSource(Path.Combine(AdapterDir, BodyFile));
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));

            AssertContains(body, "public bool HasUnit => Unit != null;",
                "The panel must be able to tell 'facing 0' from 'there is no record to read'.");
            AssertContains(overlay, "\"(no unit)\"",
                "Printing the absent record's 0 without saying so is the exact lie that cost a " +
                "diagnosis: `face=-1/0` on a view body means nothing about the wire.");
        }

        /// <summary>
        /// <c>spawned=797 destroyed=797 live=0</c> while the host was still firing. The sweep treated
        /// absence from ONE snapshot as death, but the wire writes <c>items?.Length ?? 0</c>, so an
        /// empty array cannot distinguish "no rounds in flight" from "this room was not attributed
        /// projectiles this tick".
        /// </summary>
        [Test]
        public void TheProjectileSweepDoesNotKillAViewOnOneAmbiguousSnapshot()
        {
            string display = ReadSource(Path.Combine(AdapterDir, "PfeRemoteProjectileDisplay.cs"));

            AssertContains(display, "public const int MissesBeforeDestroy = 3;",
                "A single ambiguous snapshot must not destroy a round that is still in flight. The " +
                "budget is what turns 'presence IS liveness' into 'presence is liveness within a " +
                "grace window', which is the honest reading of a channel that cannot say null.");
            AssertContains(display, "misses < MissesBeforeDestroy",
                "The sweep must hold a view until the budget is spent, not destroy on the first miss.");
            AssertContains(display, "GraceHeld++",
                "Without a count of held views, a session where rounds still vanish cannot tell the " +
                "sweep apart from every other cause.");
        }

        /// <summary>
        /// <c>unattr=1</c> beside <c>projPlayers=0</c> and <c>reconcile samples=0</c> is a chain, but a
        /// count cannot confirm it. If the unattributed unit is the peer body, the host never emits a
        /// record for the client's own player, so the client's reconciliation has nothing to sample and
        /// the two copies drift with no correction anywhere — the reported "host does not sync client".
        /// </summary>
        [Test]
        public void TheUnattributedUnitNamesItself()
        {
            string projector = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Systems", "Replication",
                "SimProjectileSnapshotProjector.cs"));
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));

            AssertContains(projector, "public ulong UnattributedUnitHash => _lastUnattributedUnitHash;",
                "A count of unattributed units cannot answer 'is the missing one the peer body?'.");
            AssertContains(projector, "public int UnattributedUnitSlot => _lastUnattributedUnitSlot;",
                "The slot is the field that decides it: -1 means the missing unit is not a player.");
            AssertContains(overlay, "\" slot=\"",
                "The identity must reach the panel, or the next dump still cannot answer the question.");
        }

        // ── The peer body must join the replication view registry ────────────────────────────────
        //
        // Play-test #12, host dump:
        //   `unattr=1(0x215AAEF85A28CA4D slot=-1 room=0)`
        // That hash is the peer body built by this very method, and `room=0` is the whole fault.
        // `UnitRecordSyncSystem.SyncAll` stamps a unit's record AND its room key by walking
        // `UnitViewRegistry.Live` — it does not walk the world. A body built here was never in that
        // list, so it was never stamped, never projected, and the peer never received a record of
        // ITSELF: `projPlayers=0` → `reconcile samples=0` → no correction anywhere. That is the
        // reported "the host does not sync me when we mismatch".

        private static int CountChar(string text, char needle)
        {
            int count = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == needle) count++;
            }

            return count;
        }

        private static string ReadTryCreate()
        {
            return SourceLint.MethodBody(ReadAdapter(BodyFile),
                "public static PfeRemoteBody TryCreate(in PfeRemoteBodyContext ctx, out string error)");
        }

        [Test]
        public void ThePeerBodyJoinsTheReplicationViewRegistry()
        {
            string create = ReadTryCreate();

            AssertContains(create, "unit.AttachViewRegistries(unitViews, null);",
                "A peer body that never joins UnitViewRegistry.Live is never stamped by SyncAll: its " +
                "slot keeps room key 0, CollectUnits drops it as unattributed, and the peer is never " +
                "sent a record of itself.");
            AssertContains(create, "TryResolve(typeof(UnitViewRegistry)",
                "The registry has to be fetched from the container; AddComponent is never observed by " +
                "VContainer, so [Inject] never reaches a runtime-built entity.");

            // Deliberately NOT asserted: that the call precedes `go.SetActive(true)`. It is tempting
            // — the comment above the code talks about the inactive-object contract — but
            // `AttachViewRegistries` is documented as order-free and idempotent: it registers
            // retroactively when `isActiveAndEnabled`, and `OnEnable` registers through the attached
            // instance otherwise. Both orderings produce the same registry, so an ordering assertion
            // here would be a guard whose mutant is behaviourally identical to the original — the
            // exact shape of M12, which survived for a whole round because its expected value was the
            // same on both sides of the boundary. A guard that cannot fail is worse than no guard: it
            // reports a regression where there is none and hides the ones that are real.
        }

        /// <summary>
        /// The simulated peer body must carry a <c>Collider2D</c>, exactly like every unit the
        /// spawner and the player rig build.
        ///
        /// <para><b>The defect.</b> <c>TryCreate</c> added a <c>TilePhysicsController</c> and a
        /// <c>UnitController</c> to a bare <c>new GameObject</c>. <c>UnitController</c> declares
        /// <c>[RequireComponent(typeof(Rigidbody2D))]</c>, so the Rigidbody2D appeared on its own —
        /// but nothing requires, and nothing added, a <b>collider</b>. Every bounds question in
        /// <c>UnitController</c> reads <c>_collider</c>, and the one a room-wide sweep reaches is
        /// <c>RoomLocalBoundsPixels</c>, which <c>TriggerTrapModule.ScanRoom</c> calls for every unit
        /// in <c>UnitViewRegistry.Live</c> — a list this body joins a few lines later. So a room
        /// containing a plate, a tripwire or a laser, with the peer standing in it, threw
        /// <c>MissingComponentException: There is no 'Collider2D' attached to the "PfeRemotePlayer"
        /// game object</c> out of <c>SimLoop.StepOnce</c>. That aborts the tick: the host's world
        /// stopped, not just the peer's avatar.</para>
        ///
        /// <para><b>Why the size is not asserted here.</b> The collider is added bare and sized by
        /// <c>UnitController.ApplyDefinitionToBody</c> from the definition, the same single writer the
        /// local player relies on. Pinning a size at the construction site would pin a second writer
        /// that must not exist.</para>
        /// </summary>
        [Test]
        public void TheSimulatedPeerBodyCarriesABodyBox()
        {
            string create = ReadTryCreate();

            int simulated = create.IndexOf("if (ctx.Simulated)", StringComparison.Ordinal);
            int activate = create.IndexOf("go.SetActive(true);", StringComparison.Ordinal);

            Assert.That(simulated, Is.GreaterThanOrEqualTo(0),
                "The simulated arm is gone; this lint can no longer tell the two body shapes apart.");
            Assert.That(activate, Is.GreaterThan(simulated),
                "Activation must follow the simulated arm, or the substring below is empty and every " +
                "assertion on it is vacuous.");

            string arm = create.Substring(simulated, activate - simulated);
            AssertContains(arm, "go.AddComponent<BoxCollider2D>();",
                "A simulated peer body needs the body box every other unit has: UnitController reads " +
                "it for the ground probe, the tile query, the F6 overlay, and the room-wide bounds " +
                "sweep a trap performs — the one that crashed the host's tick.");

            // The absent control, and it is the other half of the rule rather than a bonus: the
            // client's ghost is display-only. A collider on it would block bullets and fire area
            // triggers a second time on the peer's own machine, where the host's snapshot is the
            // only authority.
            AssertAbsent(create.Substring(0, simulated), "BoxCollider2D",
                "The view body must stay non-colliding: it is a drawn copy of a body the host already " +
                "simulates, and a collider there double-counts every trigger and hit.");
        }

        /// <summary>
        /// The generic <c>TryResolve&lt;T&gt;</c> is a namespace-scoped <b>extension</b> in
        /// <c>VContainer</c>, and this file does not import that namespace — it fully-qualifies
        /// <c>VContainer.IObjectResolver</c> so the <c>EntityId</c> alias stays unambiguous. The
        /// generic form therefore does not compile, and the compiler is the real guard; the
        /// assertions below are the cheap restatement of the same fact, plus the control that keeps
        /// the restatement honest.
        /// </summary>
        [Test]
        public void ThePeerBodyResolvesTheRegistryWithTheTypeOverload()
        {
            string body = ReadAdapter(BodyFile);

            AssertContains(body, "TryResolve(typeof(UnitViewRegistry), out resolved)",
                "The interface member `bool TryResolve(Type, out object, object)` is the only " +
                "resolvable form in this file.");
            AssertAbsent(body, "TryResolve<",
                "No generic TryResolve here: `VContainer` is not imported, so it would not compile.");
            AssertAbsent(body, "using VContainer;",
                "Control: if this ever gains `using VContainer;`, the generic form becomes legal and " +
                "the absence asserted above stops protecting anything.");
        }

        /// <summary>
        /// The null-resolver case is not hypothetical: <c>PfeRemoteBodyContext.Resolver</c> is
        /// optional, and a body built without one must still be a body. Registering <b>inside</b> the
        /// guard would silently restore the original fault on exactly the machine that has no
        /// container — the fault wearing a guard, which is worse than the fault.
        ///
        /// <para>The check is brace balance rather than indentation: text matching cannot see
        /// nesting, and an indentation assertion is defeated by any reformat.</para>
        /// </summary>
        [Test]
        public void TheRegistrationHappensEvenWithNoResolver()
        {
            string create = ReadTryCreate();

            int guard = create.IndexOf("if (ctx.Resolver != null)", StringComparison.Ordinal);
            int attach = create.IndexOf("unit.AttachViewRegistries(unitViews, null);", StringComparison.Ordinal);
            Assert.That(guard, Is.GreaterThanOrEqualTo(0), "The null guard must exist.");
            Assert.That(attach, Is.GreaterThan(guard), "The registration follows the resolve.");

            string between = create.Substring(guard, attach - guard);
            Assert.AreEqual(CountChar(between, '{'), CountChar(between, '}'),
                "The braces between the guard and the registration must balance: a registration " +
                "nested inside `if (ctx.Resolver != null)` is skipped whenever there is no container, " +
                "which is the original fault wearing a guard.");
        }

        // ── A mirrored unit has THREE drivers, and only two stood down ────────────────────────────
        //
        // Play-test #12: "on client npc are flickering leftright repietedly still". The unit's own
        // step stood down for a mirror and the brain's decision half stood down too — but both of
        // `UnitController`'s drivers return before reading the mirror flag when the unit has a
        // motor, because a motored unit is owned by the motor. The motor knew nothing about mirrors,
        // and its step 8 writes `scale.x = Abs(scale.x) * facingDirection` with no gate at all. So
        // the host's record set the facing from the snapshot and the motor set it back, twice per
        // snapshot interval, which is exactly a sprite flicking left and right.

        [Test]
        public void AMirroredUnitsMotorStopsStepping()
        {
            string motor = ReadMotor();
            string step = SourceLint.MethodBody(motor, "private void StepMotor()");

            AssertContains(step, "if (replicatedMirror) return;",
                "StepMotor is the seam both drivers pass through, so a check here cannot be bypassed " +
                "by FixedUpdate, by SimTick, or by OnEnable re-registering the motor. Without it the " +
                "client keeps integrating the body it is being told the position of.");

            string mirror = ReadAdapter(MirrorFile);
            AssertContains(mirror, "entry.Motor = unit.GetComponent<PFE.Systems.Physics.TilePhysicsController>();",
                "The motor has to be resolved from the unit: `AddComponent` is never observed by the " +
                "container, so there is no injected reference to stop.");
            AssertContains(mirror, "entry.Motor.SetReplicatedMirror(true);",
                "The mirror must stop the motor when it takes a unit over, or the flag is never set " +
                "and the gate above never fires.");
            AssertContains(mirror, "MotorStopped++;",
                "The count must move, or the panel's `motor=` is a constant zero and reads as 'no " +
                "motor was stopped' while the motor is running — the one diagnosis it exists to " +
                "deliver, inverted.");
            AssertContains(mirror, "if (entry.Motor != null) entry.Motor.SetReplicatedMirror(false);",
                "And it must resume it in Reset, or a process that later hosts its own game inherits " +
                "frozen NPCs — the same reason the brain half is resumed there.");
        }

        /// <summary>
        /// The re-enable hole. <c>OnEnable</c> re-registers across a pooling or room-streaming cycle
        /// and must keep doing so, or a pooled motor silently stops ticking. But it must not do it
        /// for a <b>mirrored</b> motor: room streaming hides units routinely, and every hide/show
        /// round trip would quietly undo <c>SetReplicatedMirror</c> — the flicker returning one
        /// hide later, in a room the reader is not looking at, which is the hardest kind of
        /// regression to attribute.
        ///
        /// <para><b>The second assertion is the control.</b> Deleting the whole registration would
        /// satisfy the first one, and would also stop every pooled motor from ticking.</para>
        /// </summary>
        [Test]
        public void TheMotorDoesNotReRegisterItselfWhileMirrored()
        {
            string motor = ReadMotor();
            string enable = SourceLint.MethodBody(motor, "private void OnEnable()");

            AssertContains(enable, "&& !replicatedMirror",
                "A mirrored motor must not re-register on enable, or a hide/show round trip undoes " +
                "SetReplicatedMirror.");
            AssertContains(enable, "RegisterSimDrive();",
                "Control: the registration itself must survive, or the guard above is satisfied by " +
                "deleting the thing it guards.");
        }

        /// <summary>
        /// The counter that separates the two diagnoses a flipping sprite cannot tell apart: the host
        /// oscillating the facing (a producer fault, and the wire is to blame) versus a local writer
        /// undoing the snapshot (a wiring fault, and the wire is innocent).
        ///
        /// <para><b>The ordering here IS load-bearing, unlike the ordering deliberately left
        /// unasserted in <see cref="ThePeerBodyJoinsTheReplicationViewRegistry"/>.</b> The sign must
        /// be read <i>before</i> <c>ApplyMirroredState</c> writes it: read afterwards, the value
        /// compared is the one this mirror just wrote, so a host facing change would be counted as a
        /// contest and a local writer's flip would be masked — a counter that fires on the wrong
        /// event and misses the right one. That difference is visible in behaviour, which is the
        /// test for whether an ordering assertion is worth having.</para>
        /// </summary>
        [Test]
        public void ThePanelCanTellALocalFacingWriterFromAHostThatChangesItsMind()
        {
            string mirror = ReadAdapter(MirrorFile);

            AssertContains(mirror, "FacingContested++;",
                "The contest must be counted, not logged: a line per unit per snapshot would be the " +
                "loudest thing in the overlay.");
            AssertContains(mirror, "if (entry.LastFacing != 0 && observed != entry.LastFacing)",
                "The comparison must skip the first record, when there is no previous write to " +
                "compare against — otherwise every unit is 'contested' once on arrival.");

            int read = mirror.IndexOf("int observed = unit.transform.localScale.x < 0f ? -1 : 1;",
                StringComparison.Ordinal);
            int write = mirror.IndexOf("unit.ApplyMirroredState(state);", StringComparison.Ordinal);
            Assert.That(read, Is.GreaterThanOrEqualTo(0), "The observation must exist to order.");
            Assert.That(write, Is.GreaterThan(read),
                "The sign has to be read before the write, or the counter compares this mirror's own " +
                "value against itself.");

            // ReadSource, not ReadAdapter: the assertions below are on panel LITERALS, and
            // ReadAdapter strips string literals — an assertion on one there can never match, and an
            // absent match reads exactly like a missing feature.
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));
            AssertContains(overlay, "\"  facingContest=\"",
                "A counter the panel never prints is a counter nobody reads.");
            AssertContains(overlay, "\"  motor=\"",
                "`mirroring=N` with `motor=0` is the flicker, and the pair has to be readable side by " +
                "side or the reader has to guess which of the two numbers is the missing one.");
        }

        // ── The remote gun's fire animation ──────────────────────────────────────────────────────
        //
        // Play-test #12: "animation does not play when firing for weapon for both client and host
        // for each other". The view was documented as drawing the idle sprite and nothing else. The
        // two directions need two different signals, and neither needs a wire change:
        //
        //   client → host : `Button.FireHeld` on the admitted command. The host has no other channel.
        //   host → client : `SimProjectileState.LauncherHash` on a round seen for the first time.
        //                   A snapshot carries no trigger — `SimUnitState` has pose, aim and weapon
        //                   but no fire state — and the round already names the shooter.
        //
        // The clip itself is the local presenter's rule, not a new one: `TShoot` counts down from
        // three and the frame offset is `shootFrameCount - TShoot`.

        [Test]
        public void TheRemoteGunPlaysTheShootClipWhenItsOwnerFires()
        {
            string view = ReadAdapter(WeaponViewFile);

            AssertContains(view, "public void TriggerFire()",
                "The view has no weapon state, so the trigger has to be pushed in from the two " +
                "channels that know a peer fired.");
            AssertContains(view, "_tShoot = ShootWindowFrames;",
                "The window is the local presenter's: TShoot counts down from three.");
            AssertContains(view, "visual.shootFrameCount - _tShoot",
                "The frame offset must be the presenter's `shootFrameCount - TShoot`, or the clip " +
                "plays from the wrong end.");
            AssertContains(view, "visual.GetShootFrame(offset)",
                "The offset has to reach the sprite, or the clip is computed and never drawn.");
            AssertContains(view, "PFE.Core.SimClock.FramesPerSecond",
                "The clip must advance on the display clock the local presenter uses, or a remote " +
                "shot lasts a different time from the owner's.");

            // Control: the idle path must survive. Deleting it would satisfy every assertion above
            // while leaving every stationary gun invisible.
            AssertContains(view, "_renderer.sprite = visual.IdleSprite;",
                "Control: idle is still what a gun draws when it is not firing.");
        }

        /// <summary>
        /// Both directions must reach the same method. They are wired in three different files, so a
        /// refactor that keeps one and drops the other is invisible until someone watches a gun that
        /// does not move — which is exactly the report that started this.
        /// </summary>
        [Test]
        public void BothDirectionsFeedTheSameFireTrigger()
        {
            string body = ReadAdapter(BodyFile);
            AssertContains(body, "if (command.FireHeld && _weaponView != null) _weaponView.TriggerFire();",
                "The host's copy of a peer is driven by the command; FireHeld is the only fire " +
                "signal that reaches it.");

            string display = ReadAdapter(ProjectileDisplayFile);
            AssertContains(display, "RoundSpawned?.Invoke(state.LauncherHash);",
                "A round seen for the first time is the client's only evidence that a gun fired.");
            AssertContains(display, "if (state.LauncherHash != 0UL)",
                "A zero launcher must not be routed — it names no gun — but it must still be " +
                "counted, or a producer with no damage context looks like a silent wire.");

            string session = ReadAdapter(SessionFile);
            AssertContains(session, "_projectiles.RoundSpawned = OnRemoteRoundSpawned;",
                "A callback nobody subscribes to is a dead end.");
            AssertContains(session, "body.EntityHash != launcherHash",
                "The round has to be matched to a body by the identity they share.");
            AssertContains(session, "body.WeaponView.TriggerFire();",
                "And the matched body's gun has to be the thing that fires.");
        }

        /// <summary>
        /// The readbacks, because "the gun does not animate" is three different faults: the signal
        /// never arrived, it arrived and matched no gun, or it matched and the clip was not drawn.
        /// </summary>
        [Test]
        public void TheFireReadbacksCanTellTheThreeFaultsApart()
        {
            string view = ReadAdapter(WeaponViewFile);
            AssertContains(view, "FireTriggers++;",
                "Clips the gun was told to play. Zero while the other machine holds the trigger is " +
                "the signal never arriving.");
            AssertContains(view, "public int ShootFramesRemaining => _tShoot;",
                "Frames of clip still to draw: non-zero here with a motionless gun is the clip not " +
                "being drawn, which is a different fault from a missing signal.");

            // ReadSource: these are panel literals and ReadAdapter strips literals.
            string overlay = ReadSource(Path.Combine(AdapterDir, OverlayFile));
            AssertContains(overlay, "\" fire=\"",
                "The gun's own count has to be on the panel.");
            AssertContains(overlay, "\" shoot=\"",
                "And so does the clip remaining, or `fire` alone cannot separate 'not told' from " +
                "'not drawn'.");
            AssertContains(overlay, "\"  routed=\"",
                "Rounds that resolved to a peer body — the client's half of the chain.");
            AssertContains(overlay, "\"  unowned=\"",
                "Rounds with no launcher at all: a producer with no damage context.");
            AssertContains(overlay, "\"  unknown=\"",
                "Rounds whose launcher names no body here: an NPC, or a hash divergence. Both look " +
                "identical on screen to a missing signal.");
        }

        // ── Visibility is a decision, and it has to reach the wire ───────────────────────────────
        //
        // Play-test #12: "ghoul did not drawn on client for client, but took damage and died from
        // client". `ZombieBrain.UpdateAnimation` hides the animator while the unit is Buried
        // (`_animator.SetVisible(_currentState != Buried)`, AS3 aiState == 5) and re-asserts it every
        // tick — correct on the machine simulating the unit, a trap on a client. There the brain's
        // decision half is stopped by the mirror, so `_currentState` freezes: a unit frozen on
        // Buried hides itself every tick forever, and nothing ever shows it again. The unit stays
        // present, collidable and shootable, and invisible.

        // `UnitControllerFile` above is already the full path to this source; reused rather than
        // re-declared, because two constants for one file drift the moment one of them is moved.

        [Test]
        public void TheUnitsVisibilityRidesTheRecord()
        {
            string unit = ReadSource(UnitControllerFile);
            AssertContains(unit, "sim.IsHidden = !_isVis;",
                "Visibility is a decision, not a derived value — nothing else in the record says a " +
                "buried zombie is hidden. Unreplicated, a client's copy hides once and never returns.");
            AssertContains(unit, "SetVisible(!state.IsHidden);",
                "The mirror must write it back, or the field arrives and does nothing.");
            AssertContains(unit, "public bool IsVisible => _isVis;",
                "Control: the flag the capture reads must still exist.");

            string state = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Sim", "State",
                "SimUnitState.cs"));
            AssertContains(state, "private const byte FlagIsHidden = 1 << 7;",
                "The last free bit of the v10 flags byte. A new byte would be a protocol break for " +
                "no reason; this one was reserved for exactly this.");
            AssertContains(state, "state.IsHidden = (flags & FlagIsHidden) != 0;",
                "Written without being read is a one-way channel.");
            AssertContains(state, "if (IsHidden) flags |= FlagIsHidden;",
                "Read without being written is a constant.");

            string snapshot = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Sim", "State",
                "SimSnapshot.cs"));
            AssertContains(snapshot, "Mix(hash, prime, u.IsHidden);",
                "The snapshot hash is the change detector. A unit that ONLY became hidden would " +
                "otherwise hash identically to the previous snapshot and never be sent.");
        }

        /// <summary>
        /// The mirrored brain must stop driving visibility, and the write must go through the
        /// controller rather than straight to the animator.
        ///
        /// <para><b>The absence assertion is the actual fix.</b> `_animator.SetVisible` in
        /// <c>ZombieBrain.UpdateAnimation</c> is the defect; the guard around it is what makes it
        /// safe. Both are asserted, because deleting the call and guarding it are not the same
        /// change: unguarded, the host would stop hiding buried zombies too.</para>
        /// </summary>
        [Test]
        public void TheMirroredZombieDoesNotDriveItsOwnVisibility()
        {
            string brain = ReadSource(Path.Combine(Root, "Assets", "_PFE", "Entities", "Enemies",
                "Archetypes", "ZombieBrain.cs"));

            AssertContains(brain, "if (!IsReplicatedMirror && _controller != null)",
                "A mirrored zombie's state is frozen, so re-asserting it every tick is a permanent " +
                "hide. The guard is the fix.");
            AssertContains(brain, "_controller.SetVisible(_currentState != EnemyAIState.Buried);",
                "Through the controller, so UnitController.IsVisible — the one flag the capture " +
                "reads — stays truthful.");
            AssertAbsent(brain, "_animator.SetVisible",
                "Writing the animator directly leaves IsVisible true, so the record claims a buried " +
                "unit is visible and every client draws it.");
        }

        // ── The peer body's weapon-derived precision inputs ─────────────────────────────────────
        //
        // The host simulates a peer body from its admitted commands, so the same two weapon
        // situational terms the local PlayerController supplies to PlayerLocomotionController —
        // currentWeapon.massa (heavy-weapon run slow, Weapon.as:715-721) and
        // currentWeapon.storona != storona (back-penalty facing, Weapon.as:1060-1067) — must be
        // wired there too, or the host's run speed and shot precision drift from the client's own
        // prediction. Both are lambdas over the mount, so only a source lint can see them offline.

        [Test]
        public void RemoteBodyWiresWeaponMassAndFacingProviders()
        {
            string body = ReadAdapter(BodyFile);

            string wire = SourceLint.MethodBody(body, "private void WireLocomotionPrecisionProviders()");

            AssertContains(wire, "Locomotion.WeaponMassProvider =",
                "The host-simulated peer body must answer the locomotion layer's heavy-weapon mass " +
                "query from the mount's definition, or its run speed diverges from the client.");
            AssertContains(wire, "def.meleeMassa / 50f",
                "AS3 Weapon.massa is the raw meleeMassa divided by 50 (Weapon.as:715-721), the same " +
                "expression PlayerController uses; another divisor would make the slow disagree.");
            AssertContains(wire, "Locomotion.WeaponFacingDiffersProvider =",
                "Without the facing provider the host never applies the behind-the-back precision " +
                "penalty to a peer's shot.");
            AssertContains(wire, "_weaponMount == null || !_weaponMount.IsArmed || _weaponMount.Controller == null",
                "The provider must refuse to guess when the mount is missing or unarmed.");
            AssertContains(wire, "_lastWeaponAimTargetX > _weaponMount.Controller.State.X ? 1 : -1",
                "Pin the facing expression: it must apply AS3's `storona = X < celX ? 1 : -1` " +
                "(Weapon.as:1060-1067) against the mount's tracked barrel X, exactly as " +
                "PlayerController.cs:937-940 does for the local player.");
            AssertContains(wire, "return weaponFacing != Unit.FacingDirection;",
                "The weapon facing must be compared against the body's own facing; returning false " +
                "unconditionally would wire the provider and apply nothing.");
            AssertContains(wire, "Locomotion.SetCharacterStats(_characterStats);",
                "PlayerLocomotionController.PublishPrecisionState early-returns without a " +
                "CharacterStats; without this binding the facing provider is never consulted on the " +
                "host body.");
            AssertAbsent(wire, "Locomotion.SuppressSituationalPrecisionProvider =",
                "S.A.T.S. and lurk are [LocalOnly] interface state on PlayerController and are not " +
                "replicated to a peer body; the host must not synthesize a suppression flag.");

            string rawBody = File.ReadAllText(Path.Combine(AdapterDir, BodyFile));
            Assert.That(rawBody, Does.Contain("SuppressSituationalPrecisionProvider"),
                "The deliberate omission must stay documented in the source so a later edit does " +
                "not quietly wire it to an unreplicated value.");

            AssertContains(ReadTryCreate(), "body.WireLocomotionPrecisionProviders();",
                "TryCreate must actually call the wiring; an uncalled private method compiles clean " +
                "and leaves both providers null on every peer body.");

            // The aim the facing provider compares against is the projected command target (celX).
            string drive = SourceLint.MethodBody(body,
                "private void DriveWeapon(in PlayerCommand command, ulong weaponHash)");
            AssertContains(drive, "Vector3 target = ResolveAimTarget(in command, aimRad);",
                "The aim target is the point the mount is commanded to point at.");
            AssertContains(drive, "_lastWeaponAimTargetX = target.x;",
                "The facing provider reads the last aim target X; without this write it would stay 0.");

            // The mount's tracked barrel X must not start at the world origin — the first-tick
            // stale State.X the player's Equip() seeding also closes.
            string arm = SourceLint.MethodBody(body, "private void TryArmMount(ulong weaponHash)");
            AssertContains(arm, "_weaponMount.Controller.State.X = holdPoint.x;",
                "TryArmMount must seed the controller's State.X from the hold point so the first " +
                "precision publish does not compare the aim against the world origin.");
        }
    }

    /// <summary>
    /// Behaviour of the net panel's hand-over point, which is the one piece of the net diagnostics
    /// that is <b>pure C#</b> and therefore executable in this harness. The lints above can only
    /// prove the session publishes and the tab reads; they cannot prove the <i>counter</i> semantics,
    /// and the counter is the part with a real failure mode: a session torn down while another is
    /// live must not blank the other's panel, and a double teardown must not drive the count
    /// negative and leave the tab claiming a session that does not exist.
    ///
    /// <para>Every test drains the static first. It is process-global by design (one panel, one
    /// process), so a test that assumed a clean slate would pass alone and fail in a full run.</para>
    /// </summary>
    [TestFixture]
    public class NetReplicationDebugPanelTests
    {
        /// <summary>
        /// Return the static to "no publisher, no rows" <b>without calling the method under
        /// test</b>.
        ///
        /// <para>An earlier version ended with <c>Publish(null)</c>, which made the fixture's own
        /// isolation depend on <c>Publish</c>: deleting the null guard then failed every test in the
        /// fixture through <c>SetUp</c> instead of failing the one test about a null buffer, and the
        /// mutation wall read that cascade as "the guard is gone" for the wrong reason. The
        /// acquire/release pair forces the documented last-publisher clear through the release path,
        /// so a broken <c>Publish</c> can only break the tests that actually call it.</para>
        /// </summary>
        private static void Drain()
        {
            while (NetReplicationDebugPanel.PublisherCount > 0) NetReplicationDebugPanel.Release();
            NetReplicationDebugPanel.Acquire();
            NetReplicationDebugPanel.Release();
        }

        [SetUp]
        public void SetUp()
        {
            Drain();
        }

        [TearDown]
        public void TearDown()
        {
            Drain();
        }

        [Test]
        public void PublishCopiesTheRowsSoTheProducersBufferStaysItsOwn()
        {
            var buffer = new List<string> { "one", "two" };
            NetReplicationDebugPanel.Publish(buffer);

            Assert.AreEqual(2, NetReplicationDebugPanel.LineCount);
            Assert.AreEqual("two", NetReplicationDebugPanel.Lines[1]);

            // The producer reuses one list and clears it every rebuild. A panel that held that
            // reference would blank itself a quarter second later, on the producer's next rebuild.
            buffer.Clear();
            buffer.Add("three");

            Assert.AreEqual(2, NetReplicationDebugPanel.LineCount,
                "The panel must hold a copy: the session's buffer is cleared on every rebuild.");
            Assert.AreEqual("one", NetReplicationDebugPanel.Lines[0]);
        }

        /// <summary>
        /// The producer publishes the <b>whole</b> row set on every rebuild (4 Hz), into one reused
        /// buffer. A publish that appends instead of replacing is therefore not a cosmetic bug: the
        /// list grows by ~40 rows a quarter second for the life of the session, and the tab renders
        /// every duplicate — within a minute it is thousands of rows of the same counters, which
        /// reads as a hang rather than as a leak.
        ///
        /// <para>This is also the only fixture that pins <c>Publish</c>'s clear: the copy test above
        /// starts from an empty panel, so a publish that merely appended would satisfy it.</para>
        /// </summary>
        [Test]
        public void RepublishingReplacesTheRowsInsteadOfAppending()
        {
            NetReplicationDebugPanel.Publish(new List<string> { "a", "b" });
            NetReplicationDebugPanel.Publish(new List<string> { "c" });

            Assert.AreEqual(1, NetReplicationDebugPanel.LineCount,
                "Each rebuild replaces the rows. An append grows the panel without bound and the " +
                "tab shows every duplicate.");
            Assert.AreEqual("c", NetReplicationDebugPanel.Lines[0]);
        }

        [Test]
        public void ReleasingOneOfTwoSessionsKeepsTheOtherOnesRows()
        {
            NetReplicationDebugPanel.Acquire();
            NetReplicationDebugPanel.Acquire();
            NetReplicationDebugPanel.Publish(new List<string> { "host rows" });

            NetReplicationDebugPanel.Release();

            Assert.AreEqual(1, NetReplicationDebugPanel.PublisherCount);
            Assert.AreEqual(1, NetReplicationDebugPanel.LineCount,
                "A teardown must not blank a panel another live session is still publishing to — " +
                "the tab would then read \"no session\" while a session is running.");
        }

        [Test]
        public void ReleasingTheLastSessionClearsTheRowsAndTheCountCannotGoNegative()
        {
            NetReplicationDebugPanel.Acquire();
            NetReplicationDebugPanel.Publish(new List<string> { "stale rows" });

            NetReplicationDebugPanel.Release();
            Assert.AreEqual(0, NetReplicationDebugPanel.LineCount,
                "A dead session's last numbers must not keep reading as live.");

            // A session destroyed twice must not make the tab claim a session with no owner.
            NetReplicationDebugPanel.Release();
            NetReplicationDebugPanel.Release();
            Assert.AreEqual(0, NetReplicationDebugPanel.PublisherCount);
        }

        [Test]
        public void PublishWithNoRowsLeavesAnEmptyPanelRatherThanThrowing()
        {
            NetReplicationDebugPanel.Publish(null);
            Assert.AreEqual(0, NetReplicationDebugPanel.LineCount);
            Assert.IsNotNull(NetReplicationDebugPanel.Lines,
                "Lines must never be null: the tab iterates it on every repaint.");
        }
    }

    /// <summary>
    /// The forensics recorder, executed for real. It is pure C# by construction, which is the whole
    /// reason it is worth writing this way: the defects that matter in a diagnostic are
    /// <b>silent</b> ones — a recorder that records nothing, a ring that keeps the wrong 512 events,
    /// a set that reports 0 when it means 137. None of those throw, and none of them show up in a
    /// play-test that is already failing for another reason.
    ///
    /// <para>Every test resets first: the recorder is process-global by design (one dump per
    /// process), so a test that assumed a clean slate would pass alone and fail in a full run.</para>
    /// </summary>
    [TestFixture]
    public class NetForensicsTests
    {
        [SetUp]
        public void SetUp()
        {
            NetForensics.Reset();
            // The role is a fact about the process, not part of a recording, so Reset leaves it
            // alone — which means a test that sets it must clear it or leak into the next one.
            NetForensics.SetRole(NetForensicsRole.Unknown);
        }

        [TearDown]
        public void TearDown()
        {
            NetForensics.Reset();
            NetForensics.SetRole(NetForensicsRole.Unknown);
        }

        /// <summary>
        /// Off by default, and off means <b>every</b> entry point is inert. A recorder that costs a
        /// dictionary probe per unit per snapshot in a shipping build is a performance bug; one that
        /// records while claiming to be off is a privacy-and-noise bug.
        /// </summary>
        [Test]
        public void RecordingIsOffByDefaultAndEveryEntryPointIsGated()
        {
            Assert.IsFalse(NetForensics.Enabled, "Recording must be opt-in: the Net tab turns it on.");

            NetForensics.Mark(NetForensicsLink.Note, 1f, 0UL, 0UL, 0, "should not be recorded");
            NetForensics.Bump(NetForensicsLink.SnapshotReceived);
            bool hostNew = NetForensics.NoteHostUnit(0xAAUL, 7UL);
            bool localNew = NetForensics.NoteLocalUnit(0xBBUL);

            Assert.AreEqual(0, NetForensics.EventsEver, "No event may be recorded while disabled.");
            Assert.AreEqual(0, NetForensics.EventCount, "The ring must stay empty while disabled.");
            Assert.AreEqual(0, NetForensics.HostUnitCount, "No host hash may be noted while disabled.");
            Assert.AreEqual(0, NetForensics.LocalUnitCount, "No local hash may be noted while disabled.");
            Assert.IsFalse(hostNew, "A disabled recorder must not claim a first sighting.");
            Assert.IsFalse(localNew, "A disabled recorder must not claim a first sighting.");
        }

        [Test]
        public void EnablingClearsWhateverWasHeldAndStartsTheClock()
        {
            NetForensics.Enable(10f);
            NetForensics.Mark(NetForensicsLink.Note, 10f, 0UL, 0UL, 0, "old run");
            NetForensics.NoteLocalUnit(1UL);

            NetForensics.Enable(100f);

            Assert.AreEqual(0, NetForensics.EventsEver,
                "Turning recording on must clear the previous run, or the dump mixes two sessions.");
            Assert.AreEqual(0, NetForensics.LocalUnitCount,
                "The key spaces must be cleared with everything else.");
            Assert.AreEqual(3f, NetForensics.Elapsed(103f), 0.001f,
                "Elapsed is measured from the Enable that is actually recording.");

            NetForensics.Reset();
            Assert.IsFalse(NetForensics.Enabled, "Reset returns the recorder to its shipped state.");
            Assert.AreEqual(0f, NetForensics.Elapsed(999f), 0.001f,
                "A recorder that was never enabled must not report a duration.");

            // The generation is how a producer that notes its keys only when they CHANGE (the unit
            // mirror, from an index rebuilt rarely) knows the recorder was cleared under it. A
            // Reset that did not bump it leaves that producer silent, and the dump then prints
            // local=0 for a machine holding every id.
            int before = NetForensics.Generation;
            NetForensics.Reset();
            Assert.AreNotEqual(before, NetForensics.Generation,
                "Reset must bump the generation, or a producer's 'already noted' flag survives a " +
                "clear and the key space is never repopulated.");
        }

        /// <summary>
        /// The ring is bounded and the counters are not. Both halves matter: an unbounded ring is a
        /// leak in a long session, and bounded counters would make "how many unmatched records"
        /// unanswerable exactly when the number got large.
        /// </summary>
        [Test]
        public void TheRingIsBoundedButTheCountersAreNot()
        {
            NetForensics.Enable(0f);
            for (int i = 0; i < NetForensics.RingCapacity + 88; i++)
            {
                NetForensics.Mark(NetForensicsLink.Note, i, 0UL, 0UL, i, "event " + i);
            }

            Assert.AreEqual(NetForensics.RingCapacity, NetForensics.EventCount,
                "The ring must stop growing at its capacity.");
            Assert.AreEqual(NetForensics.RingCapacity + 88, NetForensics.EventsEver,
                "The total must keep counting past the ring's capacity.");
            Assert.AreEqual(NetForensics.RingCapacity + 88, NetForensics.CountOf(NetForensicsLink.Note),
                "Per-link counters are unbounded: they are how a dump says '4212 of these happened'.");

            string report = NetForensics.BuildReport("test", null, 0f);
            int last = NetForensics.RingCapacity + 87;
            Assert.That(report, Does.Contain("event " + last),
                "The tail must hold the NEWEST events — a ring that keeps the oldest is a ring that " +
                "shows the join and not the failure.");
            Assert.That(report, Does.Not.Contain("event 100 "),
                "The oldest events must be gone, or the ring is not a ring.");
        }

        /// <summary>
        /// <see cref="NetForensics.Bump"/> counts without spending a ring slot. Without this split a
        /// 15 Hz snapshot counter evicts every diagnostic event within half a minute, so the tool
        /// erases its own evidence precisely in the long sessions worth dumping.
        /// </summary>
        [Test]
        public void BumpCountsWithoutSpendingARingSlot()
        {
            NetForensics.Enable(0f);
            for (int i = 0; i < 1000; i++) NetForensics.Bump(NetForensicsLink.SnapshotReceived);
            NetForensics.Mark(NetForensicsLink.Note, 1f, 0UL, 0UL, 0, "still here");

            Assert.AreEqual(1000, NetForensics.CountOf(NetForensicsLink.SnapshotReceived));
            Assert.AreEqual(1, NetForensics.EventCount,
                "A Bump must not evict a recorded event: that is the whole point of the split.");
            Assert.That(NetForensics.BuildReport("test", null, 0f), Does.Contain("still here"));
        }

        [Test]
        public void NoteHostUnitReportsOnlyTheFirstSighting()
        {
            NetForensics.Enable(0f);

            Assert.IsTrue(NetForensics.NoteHostUnit(0xAAUL, 7UL), "The first sighting is the one to record.");
            Assert.IsFalse(NetForensics.NoteHostUnit(0xAAUL, 7UL),
                "A hash seen again in the next snapshot is not news, and recording it would flood " +
                "the ring with one event per record per snapshot.");
            Assert.IsFalse(NetForensics.NoteHostUnit(0UL, 7UL),
                "A zero hash is malformed and must not occupy the key space.");
            Assert.AreEqual(1, NetForensics.HostUnitCount);
        }

        /// <summary>
        /// The report's reason for existing: the two identity key spaces and their intersection.
        /// A counter can say <c>noUnit</c> is climbing; only a set difference says whether the two
        /// machines minted different ids or whether one side has no ids at all.
        /// </summary>
        [Test]
        public void TheReportNamesTheTwoKeySpacesAndTheirIntersection()
        {
            NetForensics.Enable(0f);
            NetForensics.NoteHostUnit(1UL, 9UL);
            NetForensics.NoteHostUnit(2UL, 9UL);
            NetForensics.NoteHostUnit(3UL, 9UL);
            NetForensics.NoteLocalUnit(3UL);
            NetForensics.NoteLocalUnit(4UL);

            Assert.AreEqual(3, NetForensics.HostUnitCount);
            Assert.AreEqual(2, NetForensics.LocalUnitCount);
            Assert.AreEqual(1, NetForensics.SharedUnitCount,
                "Only hash 3 is on both sides, so exactly one id is shared.");

            string report = NetForensics.BuildReport("test", null, 0f);
            Assert.That(report, Does.Match(@"local units with an id\s*:\s*2"));
            Assert.That(report, Does.Match(@"host unit hashes seen\s*:\s*3"));
            Assert.That(report, Does.Match(@"both\s*:\s*1"));

            // The samples are the diff, not the sets: a sample that repeats the shared hash would
            // look like evidence of agreement in a report whose whole job is to show the opposite.
            Assert.That(report, Does.Contain("host-only sample: 0x0000000000000001 0x0000000000000002"),
                "Host-only must be the sorted host-minus-local set.");
            Assert.That(report, Does.Contain("local-only sample: 0x0000000000000004"),
                "Local-only must be the sorted local-minus-host set.");
            Assert.That(report, Does.Not.Contain("ZERO shared ids"),
                "Absent control: one shared id must not print the alarm.");
        }

        /// <summary>
        /// The intersection walks whichever side is <b>smaller</b>, so there are two walks, chosen by
        /// <c>_localHashes.Count &lt;= _hostRoomOf.Count</c>. A fixture that only ever builds one
        /// shape leaves the other walk unexecuted, and an unexecuted walk is where a "count
        /// everything" bug lives undisturbed.
        ///
        /// <para><b>The larger side must hold more than one key.</b> The first version of this test
        /// used a one-key side for the host walk, where "count every host key" and "count the shared
        /// ones" are the same number — an equivalent mutant, which reads as a hole in the fixture
        /// when it is really a hole in the data.</para>
        /// </summary>
        [Test]
        public void TheIntersectionIsSymmetricWhicheverSideIsSmaller()
        {
            // Local is LARGER, so the walk runs over the host keys — and the host holds two, only
            // one of which the client knows.
            NetForensics.Enable(0f);
            NetForensics.NoteHostUnit(1UL, 9UL);
            NetForensics.NoteHostUnit(2UL, 9UL);
            NetForensics.NoteLocalUnit(1UL);
            NetForensics.NoteLocalUnit(3UL);
            NetForensics.NoteLocalUnit(4UL);
            Assert.AreEqual(1, NetForensics.SharedUnitCount,
                "Host keys are walked here: counting all of them would say 2.");

            // Host is LARGER, so the walk runs over the local keys.
            NetForensics.Reset();
            NetForensics.Enable(0f);
            NetForensics.NoteHostUnit(1UL, 9UL);
            NetForensics.NoteHostUnit(2UL, 9UL);
            NetForensics.NoteHostUnit(3UL, 9UL);
            NetForensics.NoteLocalUnit(1UL);
            Assert.AreEqual(1, NetForensics.SharedUnitCount,
                "Local keys are walked here. Same answer, or the two branches disagree about what " +
                "'shared' means.");
        }

        [Test]
        public void AZeroIntersectionIsCalledOutWhenBothSidesHaveIds()
        {
            NetForensics.Enable(0f);
            NetForensics.NoteHostUnit(0x11UL, 9UL);
            NetForensics.NoteHostUnit(0x22UL, 9UL);
            NetForensics.NoteLocalUnit(0x33UL);
            NetForensics.NoteLocalUnit(0x44UL);

            Assert.AreEqual(0, NetForensics.SharedUnitCount);

            string report = NetForensics.BuildReport("test", null, 0f);
            Assert.That(report, Does.Contain("ZERO shared ids"),
                "Both sides hold ids and they do not overlap: this is the line that names the " +
                "'separate instances' failure.");
            Assert.That(report, Does.Contain("DIFFERENT ids"),
                "The zero case must say which of the three causes it is, not merely that it is zero.");
        }

        [Test]
        public void TheKeySetsAreCappedAndTheReportSaysSo()
        {
            NetForensics.Enable(0f);
            for (int i = 0; i < NetForensics.KeyCapacity + 5; i++)
            {
                NetForensics.NoteHostUnit((ulong)(i + 1), 9UL);
            }

            Assert.AreEqual(NetForensics.KeyCapacity, NetForensics.HostUnitCount,
                "The key set is capped: an unbounded set of every hash ever seen is a leak.");
            Assert.AreEqual(5, NetForensics.HostKeysDropped,
                "Dropped keys must be counted, or the report silently claims a complete sample.");

            string report = NetForensics.BuildReport("test", null, 0f);
            Assert.That(report, Does.Contain("dropped"),
                "A truncated key space must say so in the dump.");
        }

        [Test]
        public void TheReportIsDeterministic()
        {
            NetForensics.Enable(5f);
            NetForensics.Mark(NetForensicsLink.Note, 6f, 0UL, 0UL, 0, "x");

            string first = NetForensics.BuildReport("h", null, 7f);
            string second = NetForensics.BuildReport("h", null, 7f);

            Assert.AreEqual(first, second,
                "Rendering must not mutate the recorder: a dump taken twice must read the same, or " +
                "the second copy in a bug report contradicts the first.");
        }

        /// <summary>
        /// A dump that prints only hashes is a puzzle, not a report. The last play-test produced
        /// <c>host-only sample: 0x215AADF85A28C89A</c>, and identifying it as <c>player:0</c> meant
        /// re-implementing this project's FNV-1a in another language to hash candidate strings.
        /// <c>EntityId.DebugString</c> already holds the answer, so the sample has to carry it.
        /// </summary>
        [Test]
        public void TheSampleCarriesTheReadableIdWhenOneWasSupplied()
        {
            NetForensics.Enable(0f);
            NetForensics.NoteLocalUnit(0xAAUL, "player:0");
            NetForensics.NoteHostUnit(0xBBUL, 0x11UL, "room:torch:001");

            string report = NetForensics.BuildReport("test", null, 0f);

            Assert.That(report, Does.Contain("0x00000000000000AA (player:0)"),
                "The local sample must say what the hash means, not only what it is.");
            Assert.That(report, Does.Contain("0x00000000000000BB (room:torch:001)"),
                "The host sample needs it for the same reason: the two dumps are compared by eye.");
        }

        /// <summary>
        /// The other half: a producer that has no readable id must still render a usable sample. A
        /// label is an addition, never a requirement — the hash alone has to stay parseable.
        /// </summary>
        [Test]
        public void ASampleWithoutALabelStaysBareHex()
        {
            NetForensics.Enable(0f);
            NetForensics.NoteLocalUnit(0xCCUL);

            string report = NetForensics.BuildReport("test", null, 0f);

            Assert.That(report, Does.Contain("0x00000000000000CC"));
            Assert.That(report, Does.Not.Contain("0x00000000000000CC ("),
                "Absent control: no label was supplied, so none may be invented.");
        }

        /// <summary>
        /// "No animation is playing when fire" has three owners — the host's state table, the body
        /// build, and the character definition — and a frozen body looks identical in all three.
        /// The section must not merely print four numbers: when nothing was drawn it has to say
        /// which non-zero line is the culprit, because the reader is looking at a body that is not
        /// moving and has no way to tell them apart.
        /// </summary>
        [Test]
        public void TheAnimationSectionNamesTheFaultThatStoppedThePose()
        {
            NetForensics.Enable(0f);
            NetForensics.Bump(NetForensicsLink.AnimPoseUnknown);
            NetForensics.Bump(NetForensicsLink.AnimPoseUnknown);
            NetForensics.Bump(NetForensicsLink.AnimPoseRefused);

            string report = NetForensics.BuildReport("test", null, 0f);

            Assert.That(report, Does.Contain("-- animation chain"),
                "The animation chain needs its own section, or its counters are buried in a list.");
            Assert.That(report, Does.Contain("records with no usable pose : 2"),
                "The counts must be rendered, not summarised: 2 misses and 1 refusal are different.");
            Assert.That(report, Does.Contain("poses the rig refused       : 1"));
            Assert.That(report, Does.Contain("NOT ONE POSE WAS DRAWN"),
                "Zero drawn poses with non-zero misses is a fault and must be called one.");
            Assert.That(report, Does.Contain("`no usable pose` = the HOST"),
                "The alarm is useless without saying which counter names which owner.");
            Assert.That(report, Does.Not.Contain("no pose was ever seen"),
                "Absent control: poses DID arrive, so the 'nothing arrived' wording is a lie here.");
        }

        /// <summary>
        /// The alarm must be about the absence of drawn poses, not about the presence of misses. A
        /// body that draws every pose and occasionally sees a state it cannot name is working; a
        /// section that alarms on any non-zero counter trains the reader to ignore it.
        /// </summary>
        [Test]
        public void TheAnimationSectionIsQuietOnceTheRigDrewThePose()
        {
            NetForensics.Enable(0f);
            NetForensics.Bump(NetForensicsLink.AnimPoseApplied);
            NetForensics.Bump(NetForensicsLink.AnimPoseUnknown);

            string report = NetForensics.BuildReport("test", null, 0f);

            Assert.That(report, Does.Contain("poses applied by the rig     : 1"));
            Assert.That(report, Does.Not.Contain("NOT ONE POSE WAS DRAWN"),
                "Absent control: one drawn pose is healthy even with a stale miss beside it.");
        }

        /// <summary>
        /// An all-zero animation section is not the same fact as a failing one: it means no unit
        /// record carrying animation ever arrived, which points at the snapshot path rather than at
        /// the animation path. The two empties are as distinguishable here as in the unmatched list.
        /// </summary>
        [Test]
        public void TheAnimationSectionSaysWhenNoPoseEverArrived()
        {
            NetForensics.Enable(0f);

            string report = NetForensics.BuildReport("test", null, 0f);

            Assert.That(report, Does.Contain("(no pose was ever seen"),
                "Four zeros must be explained as 'nothing arrived', not left to be read as a fault.");
            Assert.That(report, Does.Not.Contain("NOT ONE POSE WAS DRAWN"),
                "Absent control: nothing arrived is a different diagnosis from something arriving broken.");
        }

        /// <summary>
        /// The empty "unmatched" section must say <b>which</b> empty it is. "No unit record ever
        /// arrived" and "every record resolved" are opposite diagnoses, and a section that says only
        /// "none" invites the reader to pick the wrong one — in a tool whose entire job is to stop
        /// guessing.
        ///
        /// <para><b>The assertions are the full parenthetical, not the sentence.</b> A first version
        /// asserted only <c>"no unit record ever arrived"</c>, which the <i>identity</i> section's
        /// host=0 branch also prints — so the assertion passed with the unmatched section saying the
        /// opposite, and the mutant that collapses the two wordings survived. A needle has to be
        /// unique to the thing it claims to pin.</para>
        /// </summary>
        [Test]
        public void AnEmptyUnmatchedSectionSaysWhichEmptyItIs()
        {
            NetForensics.Enable(0f);
            NetForensics.NoteLocalUnit(1UL);

            string nothingArrived = NetForensics.BuildReport("test", null, 0f);
            Assert.That(nothingArrived,
                Does.Contain("(none — no unit record ever arrived from the host)"),
                "With host=0 the unmatched section must name the wire, not claim agreement.");

            NetForensics.Reset();
            NetForensics.Enable(0f);
            NetForensics.NoteHostUnit(1UL, 9UL);
            NetForensics.NoteLocalUnit(1UL);

            string allResolved = NetForensics.BuildReport("test", null, 0f);
            Assert.That(allResolved,
                Does.Contain("(none — no unmatched record was recorded; every host hash resolved)"),
                "With host records present and no unmatched event, the section must say so.");
            Assert.That(allResolved, Does.Not.Contain("no unit record ever arrived from the host"),
                "Absent control: the two wordings are mutually exclusive.");
        }

        /// <summary>
        /// The projector notes the host's own ids. On a client that would be catastrophic for the
        /// diagnostic: the host's ids would land in the client's <c>local</c> set, <c>shared</c> would
        /// look healthy, and the report would print the healthy answer for the broken case. The
        /// guard therefore lives inside the recorder, not at the call site.
        /// </summary>
        [Test]
        public void ProjectedHashesAreIgnoredUnlessThisProcessIsTheHost()
        {
            NetForensics.Enable(0f);

            NetForensics.SetRole(NetForensicsRole.Client);
            Assert.IsFalse(NetForensics.NoteProjectedUnit(0xAAUL),
                "A client must never adopt a projected hash as one of its own.");
            Assert.AreEqual(0, NetForensics.LocalUnitCount,
                "A client's local set describes what IT spawned, and nothing else.");

            NetForensics.SetRole(NetForensicsRole.Host);
            Assert.IsTrue(NetForensics.NoteProjectedUnit(0xAAUL),
                "On the host the projected ids ARE the local key space: they are what it emits.");
            Assert.AreEqual(1, NetForensics.LocalUnitCount);
        }

        /// <summary>
        /// The host's report must not say "host=0: no unit record ever arrived" — a host emits unit
        /// records and never receives them, so that sentence would send the reader to the wire on a
        /// machine where the wire is doing exactly what it should.
        /// </summary>
        [Test]
        public void TheHostsReportSaysWhatItsOwnNumbersMean()
        {
            NetForensics.SetRole(NetForensicsRole.Host);
            NetForensics.Enable(0f);
            NetForensics.NoteProjectedUnit(0x11UL);
            NetForensics.NoteProjectedUnit(0x22UL);

            string report = NetForensics.BuildReport("HOST port 7777", null, 0f);
            Assert.That(report, Does.Contain("This process is the HOST"),
                "The host's zero intersection is the healthy state and must be explained, not alarmed.");
            Assert.That(report, Does.Contain("Compare that sample against the CLIENT"),
                "The host dump is only useful as one half of a comparison; it must say so.");
            Assert.That(report, Does.Not.Contain("host=0: no unit record ever arrived"),
                "Absent control: the client-side diagnosis must not appear on a host.");
        }

        /// <summary>
        /// The counter array is sized by <see cref="NetForensics.LinkCount"/>. Adding a link without
        /// growing it makes that link's counts vanish — silently, in the one artefact the owner is
        /// supposed to trust.
        /// </summary>
        [Test]
        public void TheLinkCountStillMatchesTheEnum()
        {
            int declared = Enum.GetValues(typeof(NetForensicsLink)).Length;
            Assert.AreEqual(declared, NetForensics.LinkCount,
                "NetForensics.LinkCount must equal the number of enum members, or the counts of " +
                "the members past the end are silently dropped.");
        }

        // ── The identity section must not cry wolf ────────────────────────────────────────────────
        //
        // The play-test dump read `local 2 · host 1 · both 0` and the report concluded that "the two
        // machines minted DIFFERENT ids for the same NPCs". It was false: the one host id was
        // `player:0`, and the local player's id is excluded from `local` by design, so the
        // intersection could not be anything but empty. The sentence sent the owner hunting an
        // id-minting bug while the real defect was five NPCs with no id at all.

        [Test]
        public void APlayerOnlyHostSampleIsNotReportedAsADifferentIdScheme()
        {
            NetForensics.SetRole(NetForensicsRole.Client);
            NetForensics.Enable(0f);

            NetForensics.NoteHostUnit(EntityId.CreateForPlayer(0).Hash, 0UL);
            NetForensics.NoteLocalUnit(EntityId.CreateForRoomSpawn("r_01", "zombie", 0).Hash);

            string report = NetForensics.BuildReport("CLIENT port 7770", null, 0f);

            Assert.That(report, Does.Not.Contain("DIFFERENT ids for the same NPCs"),
                "A player id is excluded from `local` by design, so an empty intersection is the " +
                "expected state and must never be reported as an id-minting divergence.");
            Assert.That(report, Does.Contain("PLAYER id"),
                "The report must name the reason the intersection is empty, or the reader is left " +
                "with a correct count and a wrong conclusion.");
            Assert.That(report, Does.Contain("GAVE its NPCs ids"),
                "The report must point at the fault this state actually hides: anonymous NPCs.");
        }

        /// <summary>
        /// The positive control for the fixture above: a host sample that contains a <b>non-player</b>
        /// id still gets the divergence warning. Without this, deleting the warning entirely would
        /// satisfy the negative fixture.
        /// </summary>
        [Test]
        public void ANonPlayerHostSampleStillGetsTheDivergenceWarning()
        {
            NetForensics.SetRole(NetForensicsRole.Client);
            NetForensics.Enable(0f);

            NetForensics.NoteHostUnit(EntityId.CreateForRoomSpawn("r_01", "zombie", 0).Hash, 0UL);
            NetForensics.NoteLocalUnit(EntityId.CreateForRoomSpawn("r_01", "zombie", 1).Hash);

            string report = NetForensics.BuildReport("CLIENT port 7770", null, 0f);

            Assert.That(report, Does.Contain("DIFFERENT ids for the same NPCs"),
                "Same room, same spawnType, different index and no overlap IS a divergence and must " +
                "still be reported as one.");
            Assert.That(report, Does.Not.Contain("PLAYER id"),
                "Absent control: the player-only explanation must not appear for a non-player sample.");
        }

        /// <summary>
        /// The classification is by number, not by label: the receiving machine has never seen the
        /// host's id strings, so a label-based test would classify nothing in exactly the case the
        /// report needs it.
        /// </summary>
        [Test]
        public void IsPlayerKeyRecognizesEverySlotFromTheNumberAlone()
        {
            for (int slot = 0; slot < NetForensics.MaxPlayerSlots; slot++)
            {
                Assert.IsTrue(NetForensics.IsPlayerKey(EntityId.CreateForPlayer(slot).Hash),
                    "player:" + slot + " must classify as a player id with no label supplied.");
            }

            Assert.IsFalse(NetForensics.IsPlayerKey(EntityId.CreateForRoomSpawn("r_01", "zombie", 0).Hash),
                "A room-spawn id is not a player id.");
            Assert.IsFalse(NetForensics.IsPlayerKey(0UL),
                "A zero hash is anonymous — classifying it as a player would hide the anonymous case.");
        }
    }
}
