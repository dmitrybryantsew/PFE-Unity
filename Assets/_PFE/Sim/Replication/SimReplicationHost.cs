using System;
using System.Collections.Generic;
using System.IO;
using PFE.Sim.State;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// Phase 4 (F-11): host endpoint of the transport-neutral replication loop.
    ///
    /// <para><b>The one problem this class exists to solve.</b> <see cref="SimSnapshotReceiver"/>
    /// requires the tile journal to be a <i>contiguous</i> reliable run, because a gap means lost
    /// geometry. §8's owed item asks for per-peer interest filtering — but simply deleting the events
    /// of rooms a peer is not in punches holes in the global sequence numbering, and the receiver
    /// would reject every filtered snapshot. So each peer gets its <b>own</b> reliable sequence space:
    /// the host ingests the global journal, keeps only the events in that peer's interest, and
    /// re-stamps them into a contiguous 1..N stream with a peer-local <c>WorldRevision</c>. The
    /// receiver's rules stay untouched and still mean exactly what they meant.</para>
    ///
    /// <para><b>Why a peer-local WorldRevision.</b> A peer's reliable lifetime ends whenever the global
    /// world revision changes <i>or</i> the peer gains a room it has no history for. Reusing the global
    /// revision would make those two events indistinguishable, and a peer whose interest changed would
    /// keep comparing new events against an old sequence space. The revision on the wire is therefore
    /// a lifetime marker for that peer, not a copy of the projector's field.</para>
    ///
    /// <para><b>Ack.</b> A client only acks a snapshot it actually applied. The host records, per sent
    /// snapshot, the global journal high-water mark at send time; an ack for that snapshot therefore
    /// proves the peer no longer needs any global event up to that mark. The host takes the
    /// <b>minimum</b> across joined peers and calls <see cref="SimTileJournal.Acknowledge"/> with it —
    /// a fast peer must not let the host discard an event a slow peer still needs. This is the call
    /// §8 records as missing.</para>
    /// </summary>
    public sealed class SimReplicationHost
    {
        private sealed class PeerState
        {
            public uint PeerId;
            public ulong ClientNonce;
            public SimPeerInterest Interest;

            /// <summary>Peer-local reliable lifetime. Bumped on a world change or an interest gain.</summary>
            public long WorldRevision;

            /// <summary>
            /// The host → client reliable stream: <c>JoinAccept</c>, <c>BaselineChunk</c>,
            /// <c>GrantItem</c>, <c>LandExpansion</c>, <c>LandTransition</c>, <c>PeerLeft</c>.
            /// </summary>
            public uint ReliableEnvelopeSequence;

            /// <summary>
            /// The host → client snapshot stream, on its own counter.
            ///
            /// <para><b>Why snapshots do not share <see cref="ReliableEnvelopeSequence"/>.</b>
            /// Snapshots are 15 Hz and unreliable; a grant or a land event is rare and reliable. On
            /// one counter, a reliable event retransmitted behind a snapshot that already landed was
            /// refused by the client as stale and lost forever — the host had already destroyed the
            /// floor drop, so the item simply vanished. Two counters make the streams independent in
            /// the same way the uplink already splits commands from acks.</para>
            /// </summary>
            public uint SnapshotEnvelopeSequence;

            public uint ClientEnvelopeSequence;

            /// <summary>High-water mark of the peer's unreliable command stream. Deliberately separate
            /// from <see cref="ClientEnvelopeSequence"/>: batches ride their own channel and counter,
            /// so a fast batch can never mark a reliable ack or transition stale.</summary>
            public uint ClientCommandEnvelopeSequence;

            /// <summary>High-water mark of the peer's unreliable heartbeat stream. A third counter,
            /// for the same reason as the command one: an unreliable ping must never advance the
            /// reliable mark that acks and transitions are ordered on.</summary>
            public uint ClientHeartbeatEnvelopeSequence;

            public uint SnapshotSequence;

            public uint NextLocalEventSequence;
            public uint LastAckedLocalSequence;
            public uint LastGlobalSequenceConsumed;
            public uint GlobalAckedSequence;

            /// <summary>The newest loadout revision this peer has announced, and whether it ever has.
            /// Held so a retransmit cannot roll the host back to an older sheet — see
            /// <c>HandlePeerLoadout</c>.</summary>
            public uint LoadoutRevision;
            public bool HasLoadout;

            /// <summary>Last client command tick processed by the host for this peer (stamped into
            /// outgoing snapshots for tick-aligned prediction reconciliation).</summary>
            public long LastProcessedCommandTick;

            /// <summary>Host tick when the last valid envelope arrived from this peer.</summary>
            public long LastHeardTick;

            public bool NeedsBaseline;
            public int BaselinesSent;

            /// <summary>
            /// A join was admitted before the producer had a frame for this consumer, so the accept
            /// and its baseline are still owed. <see cref="Tick"/> sends both together on the first
            /// tick with a fresh frame — see <c>HandleJoin</c> for why they cannot be split.
            /// </summary>
            public bool AcceptPending;

            /// <summary>Unacknowledged peer-local reliable events, repeated every snapshot.</summary>
            public readonly List<SimTileMutation> View = new List<SimTileMutation>(16);

            /// <summary>Snapshot sequence -> global journal high-water mark at the moment it was sent.</summary>
            public readonly Dictionary<uint, uint> HighWaterBySnapshot = new Dictionary<uint, uint>();

            /// <summary>Last sent unit state per entity hash for WAN delta/heartbeat culling.</summary>
            public readonly Dictionary<ulong, SimUnitState> LastSentUnits = new Dictionary<ulong, SimUnitState>(32);

            // ── Per-peer sized scratch ─────────────────────────────────────────────────────────
            // These arrays are sized to THIS peer's AOI shape and reused across ticks. They used to
            // live on the host, where two peers with different room counts (or different filtered
            // unit counts per room) reallocated the shared arrays against each other on every tick.
            // Keeping them per peer lets each stabilize at its own shape with zero cross-peer
            // thrashing. The unsized List<T> scratch stays on the host: it is cleared and consumed
            // synchronously within one peer's send and never observed by another.

            /// <summary>Filtered rooms for this peer's interest, reused tick to tick.</summary>
            public SimRoomDelta[] RoomFilterScratchArray = Array.Empty<SimRoomDelta>();

            /// <summary>Bandwidth-filtered room set for this peer, reused tick to tick.</summary>
            public SimRoomDelta[] BandwidthRoomScratch = Array.Empty<SimRoomDelta>();

            /// <summary>Per-room kept-unit arrays for bandwidth filtering, indexed by room slot.</summary>
            public SimUnitState[][] BandwidthUnitScratch = Array.Empty<SimUnitState[]>();

            /// <summary>
            /// Snapshot copy of <see cref="View"/>. <see cref="SimSnapshot"/> is serialized
            /// synchronously inside <c>SendSnapshot</c>/<c>SendBaseline</c> and never retained
            /// afterwards (only the serialized <c>byte[]</c> crosses the wire), so the snapshot can
            /// alias this array instead of allocating a fresh <c>ToArray()</c> every send.
            /// </summary>
            public SimTileMutation[] ViewScratch = Array.Empty<SimTileMutation>();
        }

        private readonly ulong _sessionId;
        private readonly ISimReplicationSnapshotSource _source;
        private readonly ISimReplicationWire _wire;
        private readonly int _chunkSize;
        private readonly SimCommandIngress _commands;
        private readonly ISimRoomTransitionSink _roomTransitions;
        private readonly ISimLootSink _lootSink;
        private readonly ISimPeerLoadoutSink _loadoutSink;
        private readonly ISimCampaignStateSource _campaignSource;

        private readonly Dictionary<uint, PeerState> _peers = new Dictionary<uint, PeerState>();
        private readonly Dictionary<ulong, uint> _peerByNonce = new Dictionary<ulong, uint>();
        private readonly List<SimTileMutation> _baselineScratch = new List<SimTileMutation>(16);

        // Scratch state for the per-tick / per-ack paths. Each list is owned by one call site so a
        // nested send (RemovePeer broadcasting PeerLeft while RemoveTimedOutPeers iterates) cannot
        // clobber the outer iteration's snapshot of the peer set.
        private readonly List<uint> _tickPeerIds = new List<uint>(16);
        private readonly List<uint> _removalPeerIds = new List<uint>(16);
        private readonly List<uint> _broadcastPeerIds = new List<uint>(16);
        private readonly List<uint> _staleSnapshotScratch = new List<uint>(16);
        private readonly List<SimTileMutation> _journalScratch = new List<SimTileMutation>(64);
        private readonly List<SimRoomDelta> _roomFilterScratch = new List<SimRoomDelta>(16);
        private readonly List<SimUnitState> _bandwidthKeptScratch = new List<SimUnitState>(64);

        private uint _nextPeerId = 1u;
        private long _globalRevision;
        private bool _hasGlobalRevision;
        private long _hostTick;
        private int _unitHeartbeatInterval = 1;

        /// <summary>
        /// <paramref name="commandWindow"/> / <paramref name="commandSink"/> configure the Phase 5
        /// uplink. Both are optional so the Phase 4 loop (state only) keeps its exact constructor;
        /// a window without a sink still parses and orders batches but refuses them with
        /// <c>NoConsumer</c> rather than silently discarding intent. A session with
        /// <c>commandWindow == 0</c> has no uplink at all and refuses the kind before touching the
        /// peer's command high-water mark.
        /// </summary>
        /// <param name="roomTransitionSink">The consumer of admitted
        /// <see cref="SimReplicationMessageKind.PeerRoomTransition"/> envelopes, or null to refuse
        /// the kind. Optional so the Phase 4/5 constructor shapes keep working; a net session that
        /// admits peers but cannot move their bodies strands every peer in the first room, which
        /// reads on both screens as a position desync.</param>
        /// <param name="interactSink">The consumer of admitted interact edges carried in command
        /// batches, or null when the session does not drive containers. Optional for the same reason
        /// as the two sinks above: a host that admits intent but cannot act on the container half
        /// leaves every chest closed on both screens while the client believes it pressed the key.</param>
        /// <param name="lootSink">Optional host-side consumer of client pickup and drop requests.</param>
        /// <param name="loadoutSink">Optional host-side consumer of an announced peer loadout. Null
        /// refuses the kind and counts the refusal rather than dropping it silently: a host that
        /// admits peers but never learns their stats simulates every one of them as a 100-hp body
        /// with no perks, which is a wrong answer that looks like a healthy session.</param>
        public SimReplicationHost(ulong sessionId, ISimReplicationSnapshotSource source,
            ISimReplicationWire wire, int chunkSize, int commandWindow = 0,
            ISimCommandSink commandSink = null, ISimRoomTransitionSink roomTransitionSink = null,
            ISimInteractSink interactSink = null, ISimLootSink lootSink = null,
            ISimPeerLoadoutSink loadoutSink = null, ISimCampaignStateSource campaignSource = null)
        {
            if (sessionId == 0UL) throw new ArgumentException("A host session id must be non-zero.", nameof(sessionId));
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (wire == null) throw new ArgumentNullException(nameof(wire));
            if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
            if (commandWindow < 0) throw new ArgumentOutOfRangeException(nameof(commandWindow));

            _sessionId = sessionId;
            _source = source;
            _wire = wire;
            _chunkSize = chunkSize;
            _roomTransitions = roomTransitionSink;
            _lootSink = lootSink;
            _loadoutSink = loadoutSink;
            _campaignSource = campaignSource;

            // The producer only projects while a consumer is attached (a single-player session has
            // none, and its projector is 0.37 ms/tick of a 2.48 ms tick spent on a payload nobody
            // reads). The consumer is this object and nobody else, so it announces itself here
            // rather than in the bootstrap: a session manager that forgot the call would silently
            // stop all replication, which is the failure mode this project pays the most for.
            source.SetConsumerAttached(true);

            if (commandWindow > 0)
            {
                _commands = new SimCommandIngress(sessionId, commandWindow,
                    peerId => _peers.ContainsKey(peerId), commandSink, interactSink);
            }
        }

        public ulong SessionId => _sessionId;
        public int JoinedPeerCount => _peers.Count;
        public int SentSnapshotCount { get; private set; }
        public int SentBaselineChunkCount { get; private set; }
        public int AppliedAckCount { get; private set; }
        public int RejectedEnvelopeCount { get; private set; }

        /// <summary>Client messages whose payload could not be read. Non-zero means a peer is sending
        /// bytes this build cannot parse — a version skew or a corrupt link, previously invisible
        /// because the throw escaped the receive callback.</summary>
        public int MalformedEnvelopeCount { get; private set; }
        public int AcceptedCommandBatchCount { get; private set; }
        public int RejectedCommandBatchCount { get; private set; }
        public int AcceptedRoomTransitionCount { get; private set; }
        public int RejectedRoomTransitionCount { get; private set; }
        public int RemovedPeerCount { get; private set; }
        public int AcceptedLootRequestCount { get; private set; }
        public int RejectedLootRequestCount { get; private set; }

        /// <summary>Loadouts admitted and applied by the sink. Zero with joined peers means the host is
        /// simulating every body from a default <c>UnitStats</c>.</summary>
        public int AcceptedLoadoutCount { get; private set; }

        /// <summary>Loadouts refused for malformed bytes or a peer with no controller slot.</summary>
        public int RejectedLoadoutCount { get; private set; }

        /// <summary>Loadouts delivered in order but older than the revision the host already holds.
        /// Non-zero on a healthy link means the sender is re-announcing an old sheet, not that the
        /// link is lossy.</summary>
        public int StaleLoadoutCount { get; private set; }
        public long HostTick => _hostTick;

        /// <summary>
        /// WAN bandwidth hygiene: how often unchanged idle NPCs are refreshed on unreliable snapshots.
        /// Default <c>1</c> sends every unit on every snapshot (preserving deterministic full-state
        /// fixtures). Values &gt; 1 (e.g. 6) always send players and changed NPCs immediately while
        /// staggering unchanged idle NPCs well below the client's 30-snapshot absence window.
        /// Baselines always include 100% of units.
        /// </summary>
        public int UnitHeartbeatInterval
        {
            get => _unitHeartbeatInterval;
            set => _unitHeartbeatInterval = value < 1 ? 1 : value;
        }

        /// <summary>The live ingress, or null when this host was built without a command window.
        /// Exposed for readbacks, not for callers to drive: only <see cref="Receive"/> may admit a
        /// batch, because the command channel's high-water mark lives here.</summary>
        public SimCommandIngress Commands => _commands;

        /// <summary>The producer's unacknowledged reliable events. The readback that proves an ack
        /// reached the journal, not just this endpoint.</summary>
        public int JournalCount => _source.Journal.JournalCount;

        public uint[] JoinedPeerIds()
        {
            var ids = new uint[_peers.Count];
            _peers.Keys.CopyTo(ids, 0);
            Array.Sort(ids);
            return ids;
        }

        /// <summary>
        /// Fill <paramref name="destination"/> with the joined peer ids, sorted, reusing the caller's
        /// list. A receive callback runs per packet per peer, so it must not allocate an array and
        /// sort it every time just to diff the peer set before and after a message.
        /// </summary>
        public void CopyJoinedPeerIds(List<uint> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));

            destination.Clear();
            if (_peers.Count == 0) return;
            foreach (uint peerId in _peers.Keys) destination.Add(peerId);
            destination.Sort();
        }

        public long PeerWorldRevision(uint peerId)
        {
            PeerState peer;
            return _peers.TryGetValue(peerId, out peer) ? peer.WorldRevision : 0L;
        }

        public int PeerViewCount(uint peerId)
        {
            PeerState peer;
            return _peers.TryGetValue(peerId, out peer) ? peer.View.Count : 0;
        }

        /// <summary>
        /// Record the latest client command tick actually executed on the host body for
        /// <paramref name="peerId"/>. Stamped into the next snapshot's <see cref="SimSnapshot.AckedCommandTick"/>.
        /// </summary>
        public void SetPeerAckedCommandTick(uint peerId, long tickIndex)
        {
            if (tickIndex <= 0) return;
            PeerState peer;
            if (_peers.TryGetValue(peerId, out peer) && tickIndex > peer.LastProcessedCommandTick)
            {
                peer.LastProcessedCommandTick = tickIndex;
            }
        }

        /// <summary>
        /// Remove a disconnected or timed-out peer cleanly so bodies are not resurrected, dead peers
        /// stop blocking <see cref="SimTileJournal"/> trimming, and remaining peers are notified.
        /// </summary>
        public bool RemovePeer(uint peerId)
        {
            PeerState peer;
            if (!_peers.TryGetValue(peerId, out peer)) return false;

            _peers.Remove(peerId);
            _peerByNonce.Remove(peer.ClientNonce);
            _commands?.RemovePeer(peerId);
            RemovedPeerCount++;

            // Recompute the journal trim minimum now that the departed peer is no longer pinning it.
            TrimGlobalJournal();

            // Notify remaining peers so they can tear down the departed peer's remote avatar.
            byte leftSlot;
            if (SimCommandAdmissionRules.TrySlotForPeer(peerId, out leftSlot))
            {
                BroadcastPeerLeft(peerId, leftSlot);
            }

            return true;
        }

        /// <summary>
        /// Evict any joined peer from which no valid packet has arrived within
        /// <paramref name="timeoutTicks"/> host ticks. Populates <paramref name="removedPeers"/>
        /// when non-null so the session layer can clean up router bindings and simulated bodies.
        /// </summary>
        public int RemoveTimedOutPeers(long timeoutTicks, List<uint> removedPeers = null)
        {
            if (timeoutTicks <= 0 || _peers.Count == 0) return 0;

            CopyJoinedPeerIds(_removalPeerIds);
            int removed = 0;
            for (int i = 0; i < _removalPeerIds.Count; i++)
            {
                uint peerId = _removalPeerIds[i];
                PeerState peer;
                if (!_peers.TryGetValue(peerId, out peer)) continue;
                if (_hostTick - peer.LastHeardTick > timeoutTicks)
                {
                    if (RemovePeer(peerId))
                    {
                        removedPeers?.Add(peerId);
                        removed++;
                    }
                }
            }
            return removed;
        }

        /// <summary>Send an authoritative item grant reliably to one peer.</summary>
        public bool SendGrantItem(uint peerId, in SimGrantItem grant)
        {
            PeerState peer;
            if (!_peers.TryGetValue(peerId, out peer)) return false;
            Send(peer, SimReplicationMessageKind.GrantItem, SimReplicationPayloadSerializer.Serialize(grant));
            return true;
        }

        /// <summary>Broadcast a procedural land expansion reliably to all joined peers.</summary>
        public void BroadcastLandExpansion(in SimLandExpansion expansion)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(expansion);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.LandExpansion, payload);
            }
        }

        /// <summary>Broadcast a host-coordinated land transition reliably to all joined peers.</summary>
        public void BroadcastLandTransition(in SimLandTransition transition)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(transition);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.LandTransition, payload);
            }
        }

        /// <summary>
        /// Broadcast one script presentation call reliably to all joined peers.
        ///
        /// <para><b>Reliable, and ordered on the same channel as the land transitions.</b> A cutscene
        /// line dropped by an unreliable channel is a client that misses the story; a line reordered is
        /// a client that reads it under the wrong speaker. Presentation is cheap and rare, so there is
        /// nothing to gain from anything but the reliable path.</para>
        ///
        /// <para>No peers is the overwhelmingly common case — single-player — and returns before
        /// serializing, so a solo session pays nothing for this existing.</para>
        /// </summary>
        public void BroadcastScriptPresentation(in SimScriptPresentation presentation)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(presentation);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.ScriptPresentation, payload);
            }
        }

        /// <summary>Broadcast the host's full campaign state reliably to all joined peers.</summary>
        public void BroadcastCampaignState(in SimCampaignState state)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(state);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.CampaignState, payload);
            }
        }

        /// <summary>Broadcast one story-trigger mutation reliably to all joined peers.</summary>
        public void BroadcastCampaignFlag(in SimCampaignTrigger flag)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(flag);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.CampaignFlag, payload);
            }
        }

        /// <summary>Broadcast one quest's runtime state reliably to all joined peers.</summary>
        public void BroadcastCampaignQuest(in SimCampaignQuest quest)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(quest);
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.CampaignQuest, payload);
            }
        }

        private void BroadcastPeerLeft(uint leftPeerId, byte leftSlot)
        {
            if (_peers.Count == 0) return;
            byte[] payload = SimReplicationPayloadSerializer.Serialize(new SimPeerLeft
            {
                LeftPeerId = leftPeerId,
                LeftSlot = leftSlot,
            });
            CopyJoinedPeerIds(_broadcastPeerIds);
            for (int i = 0; i < _broadcastPeerIds.Count; i++)
            {
                Send(_peers[_broadcastPeerIds[i]], SimReplicationMessageKind.PeerLeft, payload);
            }
        }

        /// <summary>
        /// Build and send one snapshot (or a fresh baseline where a peer's lifetime changed) to every
        /// joined peer. Called once per simulation tick by the session layer.
        /// </summary>
        public void Tick()
        {
            _hostTick++;

            // The producer was idle until the constructor attached it, so the frame in Current on
            // the first tick can be the boot frame of a session that has been running for an hour.
            // Sending it would place every mirrored body where it stood at process start, then
            // correct one snapshot later — a visible jump on join, and a baseline the receiver
            // would have to throw away. Skip the tick instead; the next projection is fresh.
            if (!_source.HasFrameForConsumer) return;

            SimSnapshot source = _source.Current;

            // The first observed revision is the starting point, not a change: a peer that joined
            // before the first tick already received a baseline and must not be given a second one.
            bool globalChanged = _hasGlobalRevision && source.WorldRevision != _globalRevision;
            _globalRevision = source.WorldRevision;
            _hasGlobalRevision = true;

            if (globalChanged)
            {
                // A new global lifetime restarts the global sequence at 1. An ack number from the old
                // lifetime would otherwise clamp Acknowledge() to the new LastSequence and trim the
                // baseline before a single peer had applied it.
                foreach (KeyValuePair<uint, PeerState> entry in _peers)
                {
                    entry.Value.GlobalAckedSequence = 0u;
                }
            }

            // Deterministic peer order: two hosts with the same inputs must emit identical bytes.
            CopyJoinedPeerIds(_tickPeerIds);
            for (int i = 0; i < _tickPeerIds.Count; i++)
            {
                PeerState peer = _peers[_tickPeerIds[i]];

                // A join admitted before the producer had a frame. The accept and the baseline go
                // out together, on the first tick that has one, so the revision in the accept is the
                // revision the chunks carry — see HandleJoin.
                if (peer.AcceptPending)
                {
                    if (!_source.HasFrameForConsumer) continue;
                    peer.AcceptPending = false;
                    peer.LastHeardTick = _hostTick;
                    ResetPeerLifetime(peer);
                    SendJoinAccept(peer);
                    SendBaseline(peer, source);
                    continue;
                }

                if (globalChanged || peer.NeedsBaseline)
                {
                    ResetPeerLifetime(peer);
                    SendBaseline(peer, source);
                    continue;
                }

                IngestGlobalEvents(peer);
                SendSnapshot(peer, source);
            }
        }

        /// <summary>Handle one client → host envelope.</summary>
        public void Receive(SimReplicationEnvelope envelope)
        {
            // A join request is the one message a peer can send before it knows the host's session id;
            // it must carry 0, or a peer could name a session it was never admitted to.
            bool admitted = envelope.Kind == SimReplicationMessageKind.JoinRequest
                ? envelope.SessionId == 0UL
                  && envelope.ProtocolVersion == SimReplicationProtocolRules.CurrentProtocolVersion
                : envelope.SessionId == _sessionId
                  && envelope.ProtocolVersion == SimReplicationProtocolRules.CurrentProtocolVersion;

            if (!admitted || envelope.Kind == SimReplicationMessageKind.None || envelope.Payload == null)
            {
                RejectedEnvelopeCount++;
                return;
            }

            // One refusal boundary for every payload read. A datagram is untrusted input: a
            // truncated or forged body must become a counted refusal, never an exception unwinding
            // FishNet's receive loop — which would abort the rest of that connection's packets and
            // look exactly like "the peer stopped sending". Each handler parses before it commits
            // its sequence watermark, so a throw here cannot advance an ordered stream.
            try
            {
                switch (envelope.Kind)
                {
                    case SimReplicationMessageKind.JoinRequest:
                        HandleJoin(envelope);
                        break;

                    case SimReplicationMessageKind.SnapshotAck:
                        HandleAck(envelope);
                        break;

                    case SimReplicationMessageKind.InterestUpdate:
                        HandleInterest(envelope);
                        break;

                    case SimReplicationMessageKind.PlayerCommandBatch:
                        HandleCommandBatch(envelope);
                        break;

                    case SimReplicationMessageKind.PeerRoomTransition:
                        HandlePeerRoomTransition(envelope);
                        break;

                    case SimReplicationMessageKind.TakeDropRequest:
                        HandleTakeDropRequest(envelope);
                        break;

                    case SimReplicationMessageKind.DropItemRequest:
                        HandleDropItemRequest(envelope);
                        break;

                    case SimReplicationMessageKind.Heartbeat:
                        HandleHeartbeat(envelope);
                        break;

                    case SimReplicationMessageKind.PeerLoadout:
                        HandlePeerLoadout(envelope);
                        break;

                    default:
                        RejectedEnvelopeCount++;
                        break;
                }
            }
            catch (Exception e) when (IsMalformedPayload(e))
            {
                MalformedEnvelopeCount++;
            }
        }

        /// <summary>The exception set a strict reader throws on bytes that are not the record it
        /// expects. Anything outside this set is a bug in this assembly and must still surface.</summary>
        private static bool IsMalformedPayload(Exception e)
        {
            return e is InvalidDataException || e is EndOfStreamException || e is IOException
                || e is ArgumentException || e is FormatException || e is OverflowException
                || e is IndexOutOfRangeException;
        }

        private void HandleJoin(SimReplicationEnvelope envelope)
        {
            SimJoinRequest request = SimReplicationPayloadSerializer.ReadJoinRequest(envelope.Payload);

            if (!SimReplicationProtocolRules.IsCompatible(request.ProtocolVersion))
            {
                SendJoinReject(0u, 1u, SimJoinRejectReason.IncompatibleProtocol);
                return;
            }

            if (_peerByNonce.ContainsKey(request.ClientNonce))
            {
                // A retried join with the same nonce is a duplicate connection attempt, not a new
                // peer. Admitting it would give one client two reliable streams over the same state.
                SendJoinReject(0u, 1u, SimJoinRejectReason.AlreadyJoined);
                return;
            }

            byte ignoredSlot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(_nextPeerId, out ignoredSlot))
            {
                // A controller slot is not optional: admitting a peer that can never send intent
                // would look exactly like an idle player to every diagnostic.
                SendJoinReject(0u, 1u, SimJoinRejectReason.NoControllerSlot);
                return;
            }

            uint peerId = _nextPeerId;
            _nextPeerId = SimReplicationProtocolRules.NextEnvelopeSequence(_nextPeerId);

            var peer = new PeerState
            {
                PeerId = peerId,
                ClientNonce = request.ClientNonce,
                Interest = request.ToInterest(),
                ClientEnvelopeSequence = envelope.Sequence,
                LastHeardTick = _hostTick,
                NeedsBaseline = true,
            };

            _peers[peerId] = peer;
            _peerByNonce[request.ClientNonce] = peerId;

            // ── The join that arrives before the producer has a frame ────────────────────────────
            // Tick() refuses to publish a frame built before the host attached (HasFrameForConsumer),
            // and this path used to bypass that: a JoinRequest landing between the constructor and
            // the first post-attach projection was answered with SendBaseline(peer, _source.Current)
            // — the boot frame, possibly minutes old, and a journal from a lifetime that predates the
            // session. The peer would have adopted that as its baseline and cleared NeedsBaseline.
            //
            // The accept is therefore DEFERRED, not the baseline alone. Sending JoinAccept now and
            // the baseline later would name one WorldRevision in the accept and another in the
            // chunks (ResetPeerLifetime bumps it on every call), and the client refuses chunks from
            // a lifetime it was never told about. Both messages wait for the same tick so they always
            // agree; the peer is already in _peers, so it counts as joined and its interest is known.
            if (!_source.HasFrameForConsumer)
            {
                peer.NeedsBaseline = true;
                peer.AcceptPending = true;
                return;
            }

            // Lifetime first: the accept must name the revision the baseline chunks actually carry,
            // or a client would admit chunks from a lifetime it was never told about.
            ResetPeerLifetime(peer);
            SendJoinAccept(peer);
            SendBaseline(peer, _source.Current);
        }

        /// <summary>
        /// The accept half of the join handshake, split out so <see cref="Tick"/> can send it on the
        /// same tick as the baseline it names. <see cref="ResetPeerLifetime"/> must have run first:
        /// the revision here is the one the chunks will carry.
        /// </summary>
        private void SendJoinAccept(PeerState peer)
        {
            Send(peer, SimReplicationMessageKind.JoinAccept,
                SimReplicationPayloadSerializer.Serialize(new SimJoinAccept
                {
                    SessionId = _sessionId,
                    PeerId = peer.PeerId,
                    ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                    WorldRevision = peer.WorldRevision,
                }));
        }

        private void HandleAck(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            SimSnapshotAck ack = SimReplicationPayloadSerializer.ReadSnapshotAck(envelope.Payload);

            // Commit the watermark only after the body parsed: a truncated ack must not age out the
            // stream it never belonged to.
            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            if (ack.WorldRevision != peer.WorldRevision)
            {
                // An ack from a previous peer lifetime must not trim the current one's stream.
                RejectedEnvelopeCount++;
                return;
            }

            uint highWater;
            if (!peer.HighWaterBySnapshot.TryGetValue(ack.SnapshotSequence, out highWater))
            {
                // An ack for a snapshot this host never sent is not evidence of anything.
                RejectedEnvelopeCount++;
                return;
            }

            if (SimStalenessRules.IsNewer(highWater, peer.GlobalAckedSequence))
            {
                peer.GlobalAckedSequence = highWater;
            }

            if (SimStalenessRules.IsNewer(ack.LastEventSequence, peer.LastAckedLocalSequence))
            {
                peer.LastAckedLocalSequence = ack.LastEventSequence;

                int remove = 0;
                while (remove < peer.View.Count
                       && !SimStalenessRules.IsNewer(peer.View[remove].EventSequence, ack.LastEventSequence))
                {
                    remove++;
                }
                if (remove > 0) peer.View.RemoveRange(0, remove);
            }

            // Drop high-water entries at or below the acked snapshot; the dictionary must not grow
            // for the whole session.
            _staleSnapshotScratch.Clear();
            foreach (KeyValuePair<uint, uint> entry in peer.HighWaterBySnapshot)
            {
                if (!SimStalenessRules.IsNewer(entry.Key, ack.SnapshotSequence))
                {
                    _staleSnapshotScratch.Add(entry.Key);
                }
            }
            for (int i = 0; i < _staleSnapshotScratch.Count; i++)
            {
                peer.HighWaterBySnapshot.Remove(_staleSnapshotScratch[i]);
            }

            AppliedAckCount++;
            TrimGlobalJournal();
        }

        private void HandleInterest(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            SimInterestUpdate update = SimReplicationPayloadSerializer.ReadInterestUpdate(envelope.Payload);
            SimPeerInterest next = update.ToInterest();

            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            if (SimReplicationInterestRules.RequiresNewLifetime(peer.Interest, next))
            {
                peer.NeedsBaseline = true;
            }
            peer.Interest = next;
        }

        /// <summary>
        /// Phase 5: admit a client → host command window. Batches arrive on the peer's unreliable
        /// channel and are gated by the dedicated <see cref="PeerState.ClientCommandEnvelopeSequence"/>
        /// high-water mark, NOT the reliable mark acks and transitions use — a fast batch commits
        /// only its own watermark, so it cannot age out a slower SnapshotAck or room transition
        /// (the head-of-line stutter Wave 1A splits this channel to fix). Contiguity and overlap
        /// integrity inside the window are the ingress's job, on TickIndex, not on this counter.
        /// A session built without an ingress refuses before that mark moves — otherwise packets
        /// nobody can read would still burn the command channel.
        /// </summary>
        private void HandleCommandBatch(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence,
                    peer.ClientCommandEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            if (_commands == null) { RejectedEnvelopeCount++; return; }
            peer.ClientCommandEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            SimCommandReceipt receipt = _commands.Receive(envelope);
            if (receipt.Applied) AcceptedCommandBatchCount++;
            else RejectedCommandBatchCount++;
        }

        /// <summary>
        /// A peer's room change. Shares the per-peer reliable high-water mark with acks and interest
        /// updates; command batches keep their own mark, so an overtaking batch can neither
        /// re-admit nor refuse this declaration.
        /// </summary>
        private void HandlePeerRoomTransition(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            if (_roomTransitions == null) { RejectedEnvelopeCount++; return; }

            SimPeerRoomTransition transition;
            try
            {
                transition = SimReplicationPayloadSerializer.ReadPeerRoomTransition(envelope.Payload);
            }
            catch (Exception e) when (e is InvalidDataException || e is EndOfStreamException
                                      || e is IOException || e is ArgumentException
                                      || e is FormatException)
            {
                RejectedRoomTransitionCount++;
                return;
            }

            if (transition.SessionId != envelope.SessionId)
            {
                RejectedRoomTransitionCount++;
                return;
            }
            if (transition.PeerId != envelope.PeerId)
            {
                RejectedRoomTransitionCount++;
                return;
            }

            byte slot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(envelope.PeerId, out slot))
            {
                RejectedRoomTransitionCount++;
                return;
            }

            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            _roomTransitions.Apply(envelope.PeerId, slot, transition.RoomId,
                transition.WorldPixelX, transition.WorldPixelY);
            AcceptedRoomTransitionCount++;
        }

        private void HandleTakeDropRequest(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            if (_lootSink == null) { RejectedEnvelopeCount++; return; }

            SimTakeDropRequest request;
            try
            {
                request = SimReplicationPayloadSerializer.ReadTakeDropRequest(envelope.Payload);
            }
            catch (Exception e) when (e is InvalidDataException || e is EndOfStreamException
                                      || e is IOException || e is ArgumentException)
            {
                RejectedLootRequestCount++;
                return;
            }

            if (request.SessionId != envelope.SessionId || request.PeerId != envelope.PeerId)
            {
                RejectedLootRequestCount++;
                return;
            }

            byte slot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(envelope.PeerId, out slot))
            {
                RejectedLootRequestCount++;
                return;
            }

            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            _lootSink.OnTakeDrop(envelope.PeerId, slot, in request);
            AcceptedLootRequestCount++;
        }

        /// <summary>
        /// Admit a peer's announced loadout. Reliable and ordered like the loot uplink, because a
        /// loadout is a whole-character statement rather than an increment: a reordered pair would
        /// leave the host simulating an older sheet until the next change.
        ///
        /// <para><b>Revision, not just sequence.</b> The envelope sequence proves delivery order; the
        /// loadout's own <c>Revision</c> proves freshness. A retransmitted or duplicated loadout is
        /// still <i>in order</i>, so it passes the watermark and must then be refused on revision —
        /// otherwise a stale retransmit arriving after a fresh change would roll the host back, and the
        /// symptom would be "my perks stopped working a second after I spent the point".</para>
        /// </summary>
        private void HandlePeerLoadout(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            if (_loadoutSink == null) { RejectedEnvelopeCount++; return; }

            SimPeerLoadout loadout;
            try
            {
                loadout = SimReplicationPayloadSerializer.ReadPeerLoadout(envelope.Payload);
            }
            catch (Exception e) when (IsMalformedPayload(e))
            {
                RejectedLoadoutCount++;
                return;
            }

            byte slot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(envelope.PeerId, out slot))
            {
                RejectedLoadoutCount++;
                return;
            }

            // The watermark advances for a delivered envelope even when the content is stale: the
            // stream really did carry it, and refusing to advance would make the *next* message look
            // out of order and be dropped too.
            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            if (peer.HasLoadout && !State.SimStalenessRules.IsNewer(loadout.Revision, peer.LoadoutRevision))
            {
                StaleLoadoutCount++;
                return;
            }

            peer.HasLoadout = true;
            peer.LoadoutRevision = loadout.Revision;

            _loadoutSink.OnPeerLoadout(envelope.PeerId, slot, in loadout);
            AcceptedLoadoutCount++;
        }

        private void HandleDropItemRequest(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(envelope.Sequence, peer.ClientEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }

            if (_lootSink == null) { RejectedEnvelopeCount++; return; }

            SimDropItemRequest request;
            try
            {
                request = SimReplicationPayloadSerializer.ReadDropItemRequest(envelope.Payload);
            }
            catch (Exception e) when (e is InvalidDataException || e is EndOfStreamException
                                      || e is IOException || e is ArgumentException)
            {
                RejectedLootRequestCount++;
                return;
            }

            if (request.SessionId != envelope.SessionId || request.PeerId != envelope.PeerId)
            {
                RejectedLootRequestCount++;
                return;
            }

            byte slot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(envelope.PeerId, out slot))
            {
                RejectedLootRequestCount++;
                return;
            }

            peer.ClientEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;

            _lootSink.OnDropItem(envelope.PeerId, slot, in request);
            AcceptedLootRequestCount++;
        }

        /// <summary>
        /// A liveness ping. Gated on its own unreliable high-water mark, never on
        /// <see cref="PeerState.ClientEnvelopeSequence"/>: a heartbeat that arrives before an ack
        /// sent earlier would otherwise make that ack look stale and the host would drop it —
        /// exactly the trim the peer needed. Carries no payload, so there is nothing to parse.
        /// </summary>
        private void HandleHeartbeat(SimReplicationEnvelope envelope)
        {
            PeerState peer;
            if (!_peers.TryGetValue(envelope.PeerId, out peer)) { RejectedEnvelopeCount++; return; }

            if (!SimReplicationProtocolRules.AcceptEnvelope(
                    envelope.Sequence, peer.ClientHeartbeatEnvelopeSequence))
            {
                RejectedEnvelopeCount++;
                return;
            }
            peer.ClientHeartbeatEnvelopeSequence = envelope.Sequence;
            peer.LastHeardTick = _hostTick;
        }

        /// <summary>
        /// The global journal can only discard an event when <b>every</b> joined peer has moved past
        /// it. One slow peer is enough to keep the prefix alive.
        ///
        /// <para><b>Zero peers is not "nothing to trim".</b> Returning early there was a leak: a host
        /// with nobody joined kept appending to the journal for the whole session, and every
        /// projection copies the journal into the snapshot it builds — so the list grew without
        /// bound for events no peer could ever ask for. Acknowledging the last sequence is safe for a
        /// late joiner because its baseline is rebuilt from the divergence table
        /// (<c>CopyBaselineTo</c>), which <c>Acknowledge</c> does not touch.</para>
        /// </summary>
        private void TrimGlobalJournal()
        {
            if (_peers.Count == 0)
            {
                _source.Journal.Acknowledge(_source.Journal.LastSequence);
                return;
            }

            uint minimum = 0u;
            bool first = true;

            foreach (KeyValuePair<uint, PeerState> entry in _peers)
            {
                uint acked = entry.Value.GlobalAckedSequence;
                if (first)
                {
                    minimum = acked;
                    first = false;
                }
                else if (SimStalenessRules.IsNewer(minimum, acked))
                {
                    minimum = acked;
                }
            }

            _source.Journal.Acknowledge(minimum);
        }

        private void ResetPeerLifetime(PeerState peer)
        {
            peer.WorldRevision = unchecked(peer.WorldRevision + 1);
            peer.View.Clear();
            peer.HighWaterBySnapshot.Clear();
            peer.LastSentUnits.Clear();

            // Drop the sized scratch references at a lifetime boundary so arrays that alias a previous
            // AOI shape (and the SimRoomDelta unit arrays they hold) are not retained across a world
            // change or an interest gain. The baseline that follows re-sizes them to the new shape.
            peer.RoomFilterScratchArray = Array.Empty<SimRoomDelta>();
            peer.BandwidthRoomScratch = Array.Empty<SimRoomDelta>();
            peer.BandwidthUnitScratch = Array.Empty<SimUnitState[]>();
            peer.ViewScratch = Array.Empty<SimTileMutation>();
            peer.NextLocalEventSequence = SimSnapshotReceiver.FirstReliableEventSequence;
            peer.LastAckedLocalSequence = 0u;
            peer.NeedsBaseline = false;
            peer.BaselinesSent++;

            // A fresh lifetime is a full divergence baseline for the rooms this peer cares about, not
            // a suffix of the global journal (which may already have been trimmed by other peers).
            _baselineScratch.Clear();
            _source.Journal.CopyBaselineTo(peer.WorldRevision, _baselineScratch);
            SimTileMutation[] interesting = SimReplicationInterestRules.FilterJournal(
                _baselineScratch.ToArray(), peer.Interest);

            for (int i = 0; i < interesting.Length; i++)
            {
                SimTileMutation mutation = interesting[i];
                mutation.EventSequence = peer.NextLocalEventSequence;
                peer.NextLocalEventSequence =
                    SimSnapshotProjectionRules.NextReliableEventSequence(peer.NextLocalEventSequence);
                peer.View.Add(mutation);
            }

            peer.LastGlobalSequenceConsumed = _source.Journal.LastSequence;
        }

        private void IngestGlobalEvents(PeerState peer)
        {
            SimTileJournal journal = _source.Journal;

            // Steady state: the peer has consumed the global high-water mark, so there is nothing to
            // filter, copy or re-stamp. This is the overwhelmingly common tick and used to allocate a
            // journal copy, a `fresh` list and a filtered array to discover it had no work to do.
            if (!SimStalenessRules.IsNewer(journal.LastSequence, peer.LastGlobalSequenceConsumed))
            {
                return;
            }

            journal.CopyJournalTo(_journalScratch);
            for (int i = 0; i < _journalScratch.Count; i++)
            {
                SimTileMutation mutation = _journalScratch[i];
                if (!SimStalenessRules.IsNewer(mutation.EventSequence, peer.LastGlobalSequenceConsumed))
                {
                    continue;
                }
                if (!peer.Interest.Contains(mutation.RoomHash))
                {
                    continue;
                }

                mutation.WorldRevision = peer.WorldRevision;
                mutation.EventSequence = peer.NextLocalEventSequence;
                peer.NextLocalEventSequence =
                    SimSnapshotProjectionRules.NextReliableEventSequence(peer.NextLocalEventSequence);
                peer.View.Add(mutation);
            }

            peer.LastGlobalSequenceConsumed = journal.LastSequence;
        }

        private void SendBaseline(PeerState peer, SimSnapshot source)
        {
            peer.SnapshotSequence = SimSnapshotProjectionRules.NextSnapshotSequence(peer.SnapshotSequence);
            SimRoomDelta[] rooms = FilterRoomsForPeer(peer, source.Rooms);
            RecordBaselineUnits(peer, rooms);

            var baseline = new SimSnapshot
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                TickIndex = source.TickIndex,
                SnapshotSequence = peer.SnapshotSequence,
                WorldRevision = peer.WorldRevision,
                BaselineHash = 0UL,
                AckedCommandTick = peer.LastProcessedCommandTick,
                Rooms = rooms,
                TileMutations = SnapshotView(peer),
            };

            RecordHighWater(peer, baseline.SnapshotSequence);

            byte[] payload = SimSnapshotSerializer.Serialize(baseline);
            byte[][] chunks = SimReplicationBaselineRules.Split(payload, _chunkSize);
            ulong hash = SimReplicationProtocolRules.ComputePayloadHash(payload);

            for (int i = 0; i < chunks.Length; i++)
            {
                Send(peer, SimReplicationMessageKind.BaselineChunk,
                    SimReplicationPayloadSerializer.Serialize(new SimBaselineChunk
                    {
                        WorldRevision = peer.WorldRevision,
                        ChunkIndex = i,
                        ChunkCount = chunks.Length,
                        PayloadHash = hash,
                        Bytes = chunks[i],
                    }));
            }

            SentBaselineChunkCount += chunks.Length;

            // The campaign rides every baseline, not only the first one: a peer joining a loaded save
            // must adopt the host's flags/quests instead of starting on its own new-game defaults.
            if (_campaignSource != null
                && _campaignSource.TryCaptureCampaignState(out SimCampaignState campaignState))
            {
                Send(peer, SimReplicationMessageKind.CampaignState,
                    SimReplicationPayloadSerializer.Serialize(campaignState));
            }
        }

        private void SendSnapshot(PeerState peer, SimSnapshot source)
        {
            peer.SnapshotSequence = SimSnapshotProjectionRules.NextSnapshotSequence(peer.SnapshotSequence);
            SimRoomDelta[] rooms = FilterRoomsForPeer(peer, source.Rooms);
            if (_unitHeartbeatInterval > 1)
            {
                rooms = FilterUnitsForBandwidth(peer, rooms);
            }

            var snapshot = new SimSnapshot
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                TickIndex = source.TickIndex,
                SnapshotSequence = peer.SnapshotSequence,
                WorldRevision = peer.WorldRevision,
                BaselineHash = 0UL,
                AckedCommandTick = peer.LastProcessedCommandTick,
                Rooms = rooms,
                TileMutations = SnapshotView(peer),
            };

            RecordHighWater(peer, snapshot.SnapshotSequence);
            Send(peer, SimReplicationMessageKind.Snapshot, SimSnapshotSerializer.Serialize(snapshot));
            SentSnapshotCount++;
        }

        private static void RecordBaselineUnits(PeerState peer, SimRoomDelta[] rooms)
        {
            peer.LastSentUnits.Clear();
            if (rooms == null) return;
            for (int r = 0; r < rooms.Length; r++)
            {
                SimUnitState[] units = rooms[r].Units;
                if (units == null) continue;
                for (int u = 0; u < units.Length; u++)
                {
                    if (units[u].EntityHash != 0UL)
                    {
                        peer.LastSentUnits[units[u].EntityHash] = units[u];
                    }
                }
            }
        }

        private SimRoomDelta[] FilterRoomsForPeer(PeerState peer, SimRoomDelta[] rooms)
        {
            SimPeerInterest interest = peer.Interest;
            if (interest == null) throw new ArgumentNullException(nameof(interest));
            if (rooms == null || rooms.Length == 0) return Array.Empty<SimRoomDelta>();

            _roomFilterScratch.Clear();
            for (int i = 0; i < rooms.Length; i++)
            {
                if (interest.Contains(rooms[i].RoomHash)) _roomFilterScratch.Add(rooms[i]);
            }

            int count = _roomFilterScratch.Count;
            if (count == 0) return Array.Empty<SimRoomDelta>();

            // Sized to this peer's AOI room count and reused across ticks. A second peer with a
            // different room count never touches this array, so there is no cross-peer resize churn.
            SimRoomDelta[] filtered = peer.RoomFilterScratchArray;
            if (filtered.Length != count)
            {
                filtered = new SimRoomDelta[count];
                peer.RoomFilterScratchArray = filtered;
            }
            for (int i = 0; i < count; i++)
            {
                filtered[i] = _roomFilterScratch[i];
            }
            return filtered;
        }

        private static SimTileMutation[] SnapshotView(PeerState peer)
        {
            int count = peer.View.Count;
            if (count == 0) return Array.Empty<SimTileMutation>();

            // The snapshot is serialized synchronously and never retained, so the view copy may alias
            // this per-peer scratch. Reusing it turns the repeated unacked-tile send from a fresh
            // ToArray() every snapshot into a stable array copy.
            SimTileMutation[] scratch = peer.ViewScratch;
            if (scratch.Length != count)
            {
                scratch = new SimTileMutation[count];
                peer.ViewScratch = scratch;
            }
            for (int i = 0; i < count; i++)
            {
                scratch[i] = peer.View[i];
            }
            return scratch;
        }

        private SimRoomDelta[] FilterUnitsForBandwidth(PeerState peer, SimRoomDelta[] rooms)
        {
            if (rooms == null || rooms.Length == 0) return rooms;

            uint interval = (uint)_unitHeartbeatInterval;
            if (peer.BandwidthRoomScratch.Length != rooms.Length)
            {
                peer.BandwidthRoomScratch = new SimRoomDelta[rooms.Length];
            }
            if (peer.BandwidthUnitScratch.Length < rooms.Length)
            {
                var grown = new SimUnitState[rooms.Length][];
                Array.Copy(peer.BandwidthUnitScratch, grown, peer.BandwidthUnitScratch.Length);
                peer.BandwidthUnitScratch = grown;
            }

            for (int r = 0; r < rooms.Length; r++)
            {
                SimRoomDelta room = rooms[r];
                if (room.RemovedEntityHashes != null)
                {
                    for (int k = 0; k < room.RemovedEntityHashes.Length; k++)
                    {
                        peer.LastSentUnits.Remove(room.RemovedEntityHashes[k]);
                    }
                }

                SimUnitState[] units = room.Units;
                if (units == null || units.Length == 0)
                {
                    peer.BandwidthRoomScratch[r] = room;
                    continue;
                }

                _bandwidthKeptScratch.Clear();
                bool filtered = false;
                for (int u = 0; u < units.Length; u++)
                {
                    SimUnitState unit = units[u];
                    bool include = unit.ControllerSlot >= 0
                        || PFE.Core.Ids.EntityId.PlayerSlotOf(unit.EntityHash) >= 0
                        || unit.EntityHash == 0UL;

                    if (!include)
                    {
                        SimUnitState prev;
                        if (!peer.LastSentUnits.TryGetValue(unit.EntityHash, out prev)
                            || !prev.Equals(unit)
                            || ((peer.SnapshotSequence + (uint)unit.EntityHash) % interval) == 0u)
                        {
                            include = true;
                        }
                    }

                    if (include)
                    {
                        if (unit.EntityHash != 0UL) peer.LastSentUnits[unit.EntityHash] = unit;
                        _bandwidthKeptScratch.Add(unit);
                    }
                    else
                    {
                        filtered = true;
                    }
                }

                if (filtered)
                {
                    int count = _bandwidthKeptScratch.Count;
                    if (count == 0)
                    {
                        room.Units = Array.Empty<SimUnitState>();
                    }
                    else
                    {
                        SimUnitState[] target = peer.BandwidthUnitScratch[r];
                        if (target == null || target.Length != count)
                        {
                            target = new SimUnitState[count];
                            peer.BandwidthUnitScratch[r] = target;
                        }
                        for (int i = 0; i < count; i++) target[i] = _bandwidthKeptScratch[i];
                        room.Units = target;
                    }
                }
                peer.BandwidthRoomScratch[r] = room;
            }

            return peer.BandwidthRoomScratch;
        }

        private void RecordHighWater(PeerState peer, uint snapshotSequence)
        {
            peer.HighWaterBySnapshot[snapshotSequence] = _source.Journal.LastSequence;
        }

        private void Send(PeerState peer, SimReplicationMessageKind kind, byte[] payload)
        {
            // Snapshots carry their own counter; every other host → client kind is reliable and
            // ordered on the reliable one. See PeerState.SnapshotEnvelopeSequence for why a shared
            // counter silently destroyed reliable loot and land events.
            uint seq;
            if (kind == SimReplicationMessageKind.Snapshot)
            {
                peer.SnapshotEnvelopeSequence =
                    SimReplicationProtocolRules.NextEnvelopeSequence(peer.SnapshotEnvelopeSequence);
                seq = peer.SnapshotEnvelopeSequence;
            }
            else
            {
                peer.ReliableEnvelopeSequence =
                    SimReplicationProtocolRules.NextEnvelopeSequence(peer.ReliableEnvelopeSequence);
                seq = peer.ReliableEnvelopeSequence;
            }

            _wire.Send(new SimReplicationEnvelope
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = _sessionId,
                PeerId = peer.PeerId,
                Kind = kind,
                Sequence = seq,
                Payload = payload,
            });
        }

        private void SendJoinReject(uint peerId, uint sequence, SimJoinRejectReason reason)
        {
            _wire.Send(new SimReplicationEnvelope
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = _sessionId,
                PeerId = peerId,
                Kind = SimReplicationMessageKind.JoinReject,
                Sequence = sequence,
                Payload = SimReplicationPayloadSerializer.Serialize(new SimJoinReject
                {
                    Reason = reason,
                    ExpectedProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                }),
            });
        }
    }
}
