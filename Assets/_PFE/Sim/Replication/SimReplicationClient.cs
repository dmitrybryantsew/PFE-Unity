using System;
using System.Collections.Generic;
using PFE.Core.Input;
using PFE.Sim.State;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// Phase 4 (F-11): client endpoint of the transport-neutral replication loop.
    ///
    /// <para><b>Admission is a pipeline, not a flag.</b> A packet must name this host's session, come
    /// from the admitted peer id, and (except for baseline chunks) be strictly newer in the host's
    /// per-peer envelope sequence. Baseline chunks are the deliberate exception: they are placed by
    /// <c>ChunkIndex</c> and are idempotent, so a re-delivered or reordered part does not have to be
    /// refused — but a re-delivered <i>snapshot</i> does, because applying one twice would re-run its
    /// loot full-replace and its reliable-journal duplicate check on stale state.</para>
    ///
    /// <para><b>Why the ack carries the receiver's readback.</b> <c>LastEventSequence</c> is
    /// <see cref="SimSnapshotReceiver.LastEventSequence"/>, which only moves when a snapshot was
    /// actually applied. An ack minted from the incoming sequence instead would let a corrupt or stale
    /// snapshot trim the host's journal — the exact "ack must not outrun the consumer" failure.</para>
    /// </summary>
    public sealed class SimReplicationClient
    {
        private readonly ISimReplicationWire _wire;
        private readonly ulong _clientNonce;
        private readonly List<SimBaselineChunk> _chunks = new List<SimBaselineChunk>(8);
        private readonly Queue<SimGrantItem> _pendingGrants = new Queue<SimGrantItem>(8);
        private readonly Queue<SimLandExpansion> _pendingExpansions = new Queue<SimLandExpansion>(4);
        private readonly Queue<SimLandTransition> _pendingLandTransitions = new Queue<SimLandTransition>(2);
        private readonly Queue<SimPeerLeft> _pendingPeersLeft = new Queue<SimPeerLeft>(4);

        /// <summary>
        /// Script presentation calls waiting to be replayed on this client's own
        /// <c>IScriptPresentationHost</c>.
        ///
        /// <para><b>A queue, and drained in order, because a cutscene is a sequence.</b> <c>beginBeg</c>
        /// is a control lock, then four dialogue lines, then a blackout and a camera turn; reordering
        /// any two of them shows the wrong line under the wrong lock. The drain is on the view side
        /// (<c>PfeReplicationSession</c>), which is the first place a real UI exists.</para>
        /// </summary>
        private readonly Queue<SimScriptPresentation> _pendingPresentations =
            new Queue<SimScriptPresentation>(16);

        /// <summary>Campaign updates in arrival order: state, flag and quest messages share one stream.</summary>
        private readonly Queue<SimCampaignEvent> _pendingCampaign = new Queue<SimCampaignEvent>(16);

        // Scratch for SendCommands, which runs every tick per peer. The arrays are sized to the
        // exact command count because the wire record writes their raw Length; in steady state the
        // window size does not change, so after warmup they are reused with zero allocation.
        private PlayerCommand[] _commandAllScratch = Array.Empty<PlayerCommand>();
        private PlayerCommand[] _commandWindowScratch = Array.Empty<PlayerCommand>();

        private SimSnapshotReceiver _receiver = new SimSnapshotReceiver();

        private uint _envelopeSequence;
        private uint _commandEnvelopeSequence;
        private uint _heartbeatEnvelopeSequence;

        /// <summary>
        /// The host's reliable-stream high-water mark: <c>JoinAccept</c>, <c>GrantItem</c>,
        /// <c>LandExpansion</c>, <c>LandTransition</c>, <c>PeerLeft</c>.
        /// </summary>
        private uint _hostReliableEnvelopeSequence;

        /// <summary>
        /// The host's snapshot high-water mark, deliberately separate from
        /// <see cref="_hostReliableEnvelopeSequence"/>.
        ///
        /// <para><b>Why two host counters and not one.</b> Snapshots are 15 Hz and unreliable; grants
        /// and land events are rare and reliable. One shared counter meant a reliable <c>GrantItem</c>
        /// sent at sequence 100, retransmitted while snapshot 101 landed first, was then refused as
        /// stale — the item was destroyed on the host and never appeared in the inventory, with no
        /// error anywhere. Splitting the counters makes the two streams independent, exactly as
        /// <c>_commandEnvelopeSequence</c> already does for the uplink.</para>
        /// </summary>
        private uint _hostSnapshotEnvelopeSequence;

        private ulong _sessionId;
        private uint _peerId;
        private long _worldRevision;
        private bool _isJoined;
        private bool _baselinePending;

        public SimReplicationClient(ulong clientNonce, ISimReplicationWire wire)
        {
            if (clientNonce == 0UL) throw new ArgumentException("A client nonce must be non-zero.", nameof(clientNonce));
            if (wire == null) throw new ArgumentNullException(nameof(wire));

            _clientNonce = clientNonce;
            _wire = wire;
        }

        public bool IsJoined => _isJoined;
        public ulong SessionId => _sessionId;
        public uint PeerId => _peerId;
        public long WorldRevision => _worldRevision;
        public SimSnapshotReceiver Receiver => _receiver;
        public int RejectedEnvelopeCount { get; private set; }
        public int RejectedSnapshotCount { get; private set; }
        public int AcksSent { get; private set; }
        public int BaselineChunksReceived { get; private set; }
        public int DuplicateChunkCount { get; private set; }
        public int AssembledBaselineCount { get; private set; }
        public SimBaselineAssemblyResult LastAssemblyResult { get; private set; }
        public SimJoinRejectReason LastJoinRejectReason { get; private set; }

        /// <summary>
        /// The snapshot this endpoint last <i>applied</i>, so a caller does not have to decode the
        /// same bytes a second time. Null until the first snapshot or baseline is admitted.
        ///
        /// <para>Admission already parsed the bytes; handing the result back keeps one decode per
        /// packet instead of two, and guarantees the view applies exactly the state the receiver
        /// accepted rather than a re-read that could differ if the buffer were reused.</para>
        /// </summary>
        public SimSnapshot? LastAdmittedSnapshot { get; private set; }

        /// <summary>Sequence of <see cref="LastAdmittedSnapshot"/>; 0 when none was admitted.</summary>
        public long LastAdmittedSnapshotSequence { get; private set; }
        public int CommandBatchesSent { get; private set; }
        public int CommandsSent { get; private set; }
        public int RejectedCommandSendCount { get; private set; }
        public int LastCommandBatchSize { get; private set; }
        public int RoomTransitionsSent { get; private set; }
        public int RejectedRoomTransitionSendCount { get; private set; }
        public int TakeDropRequestsSent { get; private set; }
        public int DropItemRequestsSent { get; private set; }
        public int LoadoutsSent { get; private set; }
        public int GrantsReceived { get; private set; }
        public int LandExpansionsReceived { get; private set; }
        public int LandTransitionsReceived { get; private set; }
        public int PeersLeftReceived { get; private set; }
        public int PresentationsReceived { get; private set; }
        public int CampaignStatesReceived { get; private set; }
        public int CampaignFlagsReceived { get; private set; }
        public int CampaignQuestsReceived { get; private set; }
        public int HeartbeatsSent { get; private set; }

        /// <summary>
        /// Host messages whose payload could not be read. A datagram is untrusted input: a truncated
        /// or forged body must become a counted refusal, never an exception unwinding a FishNet
        /// receive callback. Non-zero here means the wire is delivering bytes this build cannot parse
        /// — a version skew or a corrupt link, both of which were previously invisible.
        /// </summary>
        public int MalformedEnvelopeCount { get; private set; }

        public bool TryDequeueGrantItem(out SimGrantItem grant)
        {
            if (_pendingGrants.Count > 0) { grant = _pendingGrants.Dequeue(); return true; }
            grant = default;
            return false;
        }

        public bool TryDequeueLandExpansion(out SimLandExpansion expansion)
        {
            if (_pendingExpansions.Count > 0) { expansion = _pendingExpansions.Dequeue(); return true; }
            expansion = default;
            return false;
        }

        public bool TryDequeueLandTransition(out SimLandTransition transition)
        {
            if (_pendingLandTransitions.Count > 0) { transition = _pendingLandTransitions.Dequeue(); return true; }
            transition = default;
            return false;
        }

        public bool TryDequeuePeerLeft(out SimPeerLeft peerLeft)
        {
            if (_pendingPeersLeft.Count > 0) { peerLeft = _pendingPeersLeft.Dequeue(); return true; }
            peerLeft = default;
            return false;
        }

        public bool TryDequeuePresentation(out SimScriptPresentation presentation)
        {
            if (_pendingPresentations.Count > 0) { presentation = _pendingPresentations.Dequeue(); return true; }
            presentation = default;
            return false;
        }

        public bool TryDequeueCampaignEvent(out SimCampaignEvent campaignEvent)
        {
            if (_pendingCampaign.Count > 0) { campaignEvent = _pendingCampaign.Dequeue(); return true; }
            campaignEvent = default;
            return false;
        }

        public void Join(SimPeerInterest interest)
        {
            Join(interest, SimReplicationProtocolRules.CurrentProtocolVersion);
        }

        /// <summary>
        /// Join declaring a protocol version. A real old build still forms a valid envelope; it is the
        /// <i>claim inside the join</i> that the host must check before admitting the peer. Exposed so
        /// the incompatible-peer guard can be proven able to fail.
        /// </summary>
        public void Join(SimPeerInterest interest, uint declaredProtocolVersion)
        {
            SendClient(SimReplicationMessageKind.JoinRequest, 0UL, 0u,
                SimReplicationPayloadSerializer.Serialize(
                    new SimJoinRequest(declaredProtocolVersion, _clientNonce, interest)));
        }

        public void UpdateInterest(SimPeerInterest interest)
        {
            SendClient(SimReplicationMessageKind.InterestUpdate, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimInterestUpdate(interest)));
        }

        /// <summary>
        /// Phase 5: publish the redundant last-N window of the local command tape to the host.
        ///
        /// <para><b>Why the whole window, every call.</b> D4's answer to a lost command datagram is a
        /// redundant window rather than a resend protocol: the next batch repeats the commands the
        /// host may have missed, so no ack, no hole list and no retransmission state is needed. The
        /// host's overlap-integrity check makes a repeat harmless. <paramref name="windowSize"/> is
        /// caller-supplied — the pure layer owns no invented <c>N</c>.</para>
        ///
        /// <para><b>Why the slot is re-stamped.</b> <c>PlayerController</c> builds commands with the
        /// local slot (0 in single-player). The host assigns controller slots from peer ids, so the
        /// wire must name the <b>host's</b> slot for this peer; otherwise the ingress refuses the
        /// batch as an attempt to drive another player's body. Slot is session metadata, not intent,
        /// so re-stamping does not change what the player asked to do. The local tape is left
        /// untouched — local prediction still uses the local slot.</para>
        ///
        /// <para><b>A channel of its own.</b> Command batches ride a separate unreliable channel with a
        /// dedicated <c>_commandEnvelopeSequence</c>, exactly as the FishNet wire sends them: the
        /// redundant window repairs a lost batch at the app layer, so a fast batch must never
        /// advance the reliable counter and mark a slower SnapshotAck or PeerRoomTransition
        /// stale.</para>
        /// </summary>
        public bool SendCommands(PlayerCommandBuffer buffer, int windowSize)
        {
            if (!_isJoined || buffer == null || windowSize <= 0)
            {
                RejectedCommandSendCount++;
                return false;
            }

            byte slot;
            if (!SimCommandAdmissionRules.TrySlotForPeer(_peerId, out slot))
            {
                RejectedCommandSendCount++;
                return false;
            }

            int total = buffer.Count;
            if (total == 0) return false;   // Nothing to publish is not an error and sends no packet.

            int take = total < windowSize ? total : windowSize;
            if (_commandAllScratch.Length != total)
            {
                _commandAllScratch = new PlayerCommand[total];
            }
            PlayerCommand[] all = _commandAllScratch;
            int copied = buffer.CopyOldestFirst(all);
            if (copied != total)
            {
                RejectedCommandSendCount++;
                return false;
            }

            // A tape longer than the window contributes its newest suffix; dropping the oldest keeps
            // the batch contiguous in ticks, which the ingress requires.
            if (_commandWindowScratch.Length != take)
            {
                _commandWindowScratch = new PlayerCommand[take];
            }
            PlayerCommand[] window = _commandWindowScratch;
            int start = total - take;
            for (int i = 0; i < take; i++)
            {
                PlayerCommand command = all[start + i];
                command.SlotIndex = slot;
                window[i] = command;
            }

            SendClient(SimReplicationMessageKind.PlayerCommandBatch, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimPlayerCommandBatch
                {
                    SessionId = _sessionId,
                    PeerId = _peerId,
                    Commands = window,
                }));

            CommandBatchesSent++;
            CommandsSent += take;
            LastCommandBatchSize = take;
            return true;
        }

        /// <summary>
        /// Tell the host the local player crossed into another room. A room change is a
        /// discontinuous teleport the command stream cannot express: the host simulates this
        /// player's body, and without the message the body keeps walking against the room we
        /// already left, which reads on both screens as a position desync.
        ///
        /// <para><b>Why a declaration, not just movement news.</b> The host also uses the first
        /// transition after join to place the peer's body: before it arrives the only room the
        /// host has seen is its own, and a body built there is a body in the wrong room. The view
        /// layer therefore sends one transition right after joining even when the player stands
        /// still.</para>
        ///
        /// <para><b>Reliable channel only.</b> Transitions share the client envelope counter with acks
        /// and interest updates; command batches have their own unreliable counter (see
        /// <see cref="SendCommands"/>), so a fast batch can neither overtake nor age out this
        /// declaration.</para>
        /// </summary>
        /// <param name="roomId">The entered room's own id — the same string the projector hashes
        /// into <c>RoomHash</c>.</param>
        /// <param name="worldPixelX">Arrival position in world pixels, the one coordinate space
        /// both processes agree on verbatim.</param>
        public bool SendRoomTransition(string roomId, float worldPixelX, float worldPixelY)
        {
            if (!_isJoined || string.IsNullOrEmpty(roomId)
                || roomId.Length > SimPeerRoomTransition.MaxRoomIdLength
                || float.IsNaN(worldPixelX) || float.IsInfinity(worldPixelX)
                || float.IsNaN(worldPixelY) || float.IsInfinity(worldPixelY))
            {
                RejectedRoomTransitionSendCount++;
                return false;
            }

            SendClient(SimReplicationMessageKind.PeerRoomTransition, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimPeerRoomTransition
                {
                    SessionId = _sessionId,
                    PeerId = _peerId,
                    RoomId = roomId,
                    WorldPixelX = worldPixelX,
                    WorldPixelY = worldPixelY,
                }));

            RoomTransitionsSent++;
            return true;
        }

        /// <summary>Request the host to atomically grant a replicated floor drop to this peer.</summary>
        public bool SendTakeDropRequest(ulong roomHash, ulong dropEntityHash)
        {
            if (!_isJoined || roomHash == 0UL || dropEntityHash == 0UL) return false;

            SendClient(SimReplicationMessageKind.TakeDropRequest, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimTakeDropRequest
                {
                    SessionId = _sessionId,
                    PeerId = _peerId,
                    RoomHash = roomHash,
                    DropEntityHash = dropEntityHash,
                }));
            TakeDropRequestsSent++;
            return true;
        }

        /// <summary>Request the host to spawn a dropped item/weapon from this peer's local inventory.</summary>
        public bool SendDropItemRequest(ulong roomHash, string itemId, bool isWeapon,
            int quantity, int variant, float condition, float worldPixelX, float worldPixelY)
        {
            if (!_isJoined || roomHash == 0UL || string.IsNullOrEmpty(itemId)
                || itemId.Length > SimDropItemRequest.MaxItemIdLength || quantity <= 0
                || float.IsNaN(condition) || float.IsInfinity(condition)
                || float.IsNaN(worldPixelX) || float.IsInfinity(worldPixelX)
                || float.IsNaN(worldPixelY) || float.IsInfinity(worldPixelY))
            {
                return false;
            }

            SendClient(SimReplicationMessageKind.DropItemRequest, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimDropItemRequest
                {
                    SessionId = _sessionId,
                    PeerId = _peerId,
                    RoomHash = roomHash,
                    ItemId = itemId,
                    IsWeapon = isWeapon,
                    Quantity = quantity,
                    Variant = variant,
                    Condition = condition,
                    WorldPixelX = worldPixelX,
                    WorldPixelY = worldPixelY,
                }));
            DropItemRequestsSent++;
            return true;
        }

        /// <summary>
        /// Announce this peer's character — stats, perks, gear and what they own — so the host can
        /// simulate the body with the real sheet instead of <c>new UnitStats()</c>.
        ///
        /// <para><b>Refuses an impossible sheet locally</b> rather than letting the host count a
        /// malformed loadout: the reader rejects <c>Level &lt; 1</c> or a non-positive <c>MaxHp</c>, and
        /// a sender that produced one has a bug on this side of the wire, not a lossy link.</para>
        /// </summary>
        public bool SendPeerLoadout(in SimPeerLoadout loadout)
        {
            if (!_isJoined) return false;
            if (loadout.Level < 1 || loadout.MaxHp <= 0f) return false;

            SendClient(SimReplicationMessageKind.PeerLoadout, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(loadout));
            LoadoutsSent++;
            return true;
        }

        /// <summary>Send a lightweight liveness heartbeat so idle/paused WAN peers don't time out.</summary>
        public bool SendHeartbeat()
        {
            if (!_isJoined) return false;
            SendClient(SimReplicationMessageKind.Heartbeat, _sessionId, _peerId, Array.Empty<byte>());
            HeartbeatsSent++;
            return true;
        }

        public void Receive(SimReplicationEnvelope envelope)
        {
            if (envelope.Kind == SimReplicationMessageKind.JoinReject)
            {
                if (_isJoined) { RejectedEnvelopeCount++; return; }
                try
                {
                    LastJoinRejectReason =
                        SimReplicationPayloadSerializer.ReadJoinReject(envelope.Payload).Reason;
                }
                catch (Exception e) when (IsMalformedPayload(e))
                {
                    MalformedEnvelopeCount++;
                }
                return;
            }

            if (envelope.Kind == SimReplicationMessageKind.JoinAccept)
            {
                // A second accept in the same attempt is a duplicate connection, not a re-join.
                if (_isJoined) { RejectedEnvelopeCount++; return; }

                SimJoinAccept accept;
                try
                {
                    accept = SimReplicationPayloadSerializer.ReadJoinAccept(envelope.Payload);
                }
                catch (Exception e) when (IsMalformedPayload(e))
                {
                    MalformedEnvelopeCount++;
                    return;
                }

                if (!SimReplicationProtocolRules.IsCompatible(accept.ProtocolVersion)
                    || accept.SessionId == 0UL || accept.PeerId == 0u)
                {
                    RejectedEnvelopeCount++;
                    return;
                }

                _sessionId = accept.SessionId;
                _peerId = accept.PeerId;
                _worldRevision = accept.WorldRevision;
                // The accept is the first reliable host envelope; both host streams start here, so a
                // snapshot at sequence 1 is admitted and a reliable event at sequence 2 is too.
                _hostReliableEnvelopeSequence = envelope.Sequence;
                _hostSnapshotEnvelopeSequence = 0u;
                _isJoined = true;
                _baselinePending = true;
                _chunks.Clear();
                return;
            }

            if (!_isJoined || envelope.SessionId != _sessionId || envelope.PeerId != _peerId
                || envelope.ProtocolVersion != SimReplicationProtocolRules.CurrentProtocolVersion
                || envelope.Payload == null)
            {
                RejectedEnvelopeCount++;
                return;
            }

            // Check kind BEFORE advancing the ordered-channel guard. A garbage packet with a high
            // sequence must not advance the high-water mark on its way to being refused, or every
            // legitimate packet after it would look stale.
            bool isHostKind = envelope.Kind == SimReplicationMessageKind.BaselineChunk
                || envelope.Kind == SimReplicationMessageKind.Snapshot
                || envelope.Kind == SimReplicationMessageKind.GrantItem
                || envelope.Kind == SimReplicationMessageKind.LandExpansion
                || envelope.Kind == SimReplicationMessageKind.LandTransition
                || envelope.Kind == SimReplicationMessageKind.PeerLeft
                || envelope.Kind == SimReplicationMessageKind.ScriptPresentation
                || envelope.Kind == SimReplicationMessageKind.CampaignState
                || envelope.Kind == SimReplicationMessageKind.CampaignFlag
                || envelope.Kind == SimReplicationMessageKind.CampaignQuest;
            if (!isHostKind)
            {
                RejectedEnvelopeCount++;
                return;
            }

            // Indexed chunks are idempotent and order-independent; snapshots are ordered on their own
            // counter; everything else is ordered on the reliable counter.
            if (envelope.Kind == SimReplicationMessageKind.Snapshot)
            {
                if (!SimReplicationProtocolRules.AcceptEnvelope(
                        envelope.Sequence, _hostSnapshotEnvelopeSequence))
                {
                    RejectedEnvelopeCount++;
                    return;
                }
                _hostSnapshotEnvelopeSequence = envelope.Sequence;
            }
            else if (envelope.Kind != SimReplicationMessageKind.BaselineChunk)
            {
                if (!SimReplicationProtocolRules.AcceptEnvelope(
                        envelope.Sequence, _hostReliableEnvelopeSequence))
                {
                    RejectedEnvelopeCount++;
                    return;
                }
                _hostReliableEnvelopeSequence = envelope.Sequence;
            }

            // Payload reads are inside the refusal boundary, not around it: a truncated or forged
            // body from the host is data, and the counter is the only place it can show up.
            try
            {
                switch (envelope.Kind)
                {
                    case SimReplicationMessageKind.BaselineChunk:
                        ReceiveBaselineChunk(envelope.Payload);
                        break;
                    case SimReplicationMessageKind.Snapshot:
                        ReceiveSnapshot(envelope.Payload);
                        break;
                    case SimReplicationMessageKind.GrantItem:
                        _pendingGrants.Enqueue(SimReplicationPayloadSerializer.ReadGrantItem(envelope.Payload));
                        GrantsReceived++;
                        break;
                    case SimReplicationMessageKind.LandExpansion:
                        _pendingExpansions.Enqueue(SimReplicationPayloadSerializer.ReadLandExpansion(envelope.Payload));
                        LandExpansionsReceived++;
                        break;
                    case SimReplicationMessageKind.LandTransition:
                        _pendingLandTransitions.Enqueue(SimReplicationPayloadSerializer.ReadLandTransition(envelope.Payload));
                        LandTransitionsReceived++;
                        break;
                    case SimReplicationMessageKind.PeerLeft:
                        _pendingPeersLeft.Enqueue(SimReplicationPayloadSerializer.ReadPeerLeft(envelope.Payload));
                        PeersLeftReceived++;
                        break;
                    case SimReplicationMessageKind.ScriptPresentation:
                        _pendingPresentations.Enqueue(
                            SimReplicationPayloadSerializer.ReadScriptPresentation(envelope.Payload));
                        PresentationsReceived++;
                        break;
                    case SimReplicationMessageKind.CampaignState:
                        _pendingCampaign.Enqueue(new SimCampaignEvent
                        {
                            Kind = SimCampaignEventKind.State,
                            State = SimReplicationPayloadSerializer.ReadCampaignState(envelope.Payload),
                        });
                        CampaignStatesReceived++;
                        break;
                    case SimReplicationMessageKind.CampaignFlag:
                        _pendingCampaign.Enqueue(new SimCampaignEvent
                        {
                            Kind = SimCampaignEventKind.Flag,
                            Flag = SimReplicationPayloadSerializer.ReadCampaignTrigger(envelope.Payload),
                        });
                        CampaignFlagsReceived++;
                        break;
                    case SimReplicationMessageKind.CampaignQuest:
                        _pendingCampaign.Enqueue(new SimCampaignEvent
                        {
                            Kind = SimCampaignEventKind.Quest,
                            Quest = SimReplicationPayloadSerializer.ReadCampaignQuest(envelope.Payload),
                        });
                        CampaignQuestsReceived++;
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
            return e is System.IO.InvalidDataException || e is System.IO.EndOfStreamException
                || e is System.IO.IOException || e is ArgumentException
                || e is FormatException || e is OverflowException
                || e is IndexOutOfRangeException;
        }

        private void ReceiveBaselineChunk(byte[] payload)
        {
            SimBaselineChunk chunk = SimReplicationPayloadSerializer.ReadBaselineChunk(payload);

            if (chunk.WorldRevision > _worldRevision)
            {
                // A lifetime change is announced by its baseline. The host bumps a peer's revision on
                // a world change or an interest gain, and the chunks are the first bytes of that
                // lifetime; parts of the previous baseline are then meaningless.
                _chunks.Clear();
                _worldRevision = chunk.WorldRevision;
                _baselinePending = true;
            }
            else if (chunk.WorldRevision != _worldRevision)
            {
                RejectedEnvelopeCount++;
                return;
            }

            for (int i = 0; i < _chunks.Count; i++)
            {
                if (_chunks[i].ChunkIndex != chunk.ChunkIndex) continue;

                if (!_chunks[i].Equals(chunk))
                {
                    // Same index, different bytes: a forged or re-ordered part must not silently
                    // overwrite the one already held.
                    RejectedEnvelopeCount++;
                    return;
                }

                DuplicateChunkCount++;
                return;
            }

            // A lifetime's baseline is already whole. Keeping an unknown part would leave an orphan
            // that re-triggers reassembly and overwrites the good result, so refuse it.
            if (!_baselinePending)
            {
                RejectedEnvelopeCount++;
                return;
            }

            _chunks.Add(chunk);
            BaselineChunksReceived++;

            if (_chunks.Count < chunk.ChunkCount) return;

            byte[] assembled;
            SimBaselineAssemblyResult result;
            if (!SimReplicationBaselineRules.TryAssemble(_chunks, out assembled, out result))
            {
                LastAssemblyResult = result;
                return;
            }

            LastAssemblyResult = result;
            SimSnapshot baseline = SimSnapshotSerializer.Deserialize(assembled);

            if (baseline.WorldRevision != _worldRevision)
            {
                RejectedSnapshotCount++;
                return;
            }

            SimSnapshotReceipt receipt = _receiver.Accept(baseline);
            if (!receipt.Applied)
            {
                RejectedSnapshotCount++;
                return;
            }

            _baselinePending = false;
            // Keep the assembled parts as this lifetime's idempotency record. A reliable channel may
            // re-deliver the final part after assembly; it must be recognised as a duplicate rather
            // than stored as the first part of a baseline that does not exist.
            AssembledBaselineCount++;
            LastAdmittedSnapshot = baseline;
            LastAdmittedSnapshotSequence = baseline.SnapshotSequence;
            SendAck(baseline.SnapshotSequence);
        }

        private void ReceiveSnapshot(byte[] payload)
        {
            // F-11's ordering rule: no unreliable snapshot may overtake the final baseline chunk.
            // Applying one first would let an older snapshot overwrite the world the baseline built.
            if (_baselinePending)
            {
                RejectedSnapshotCount++;
                return;
            }

            SimSnapshot snapshot = SimSnapshotSerializer.Deserialize(payload);
            if (snapshot.WorldRevision != _worldRevision)
            {
                RejectedSnapshotCount++;
                return;
            }

            SimSnapshotReceipt receipt = _receiver.Accept(snapshot);
            if (!receipt.Applied)
            {
                RejectedSnapshotCount++;
                return;
            }

            LastAdmittedSnapshot = snapshot;
            LastAdmittedSnapshotSequence = snapshot.SnapshotSequence;
            SendAck(snapshot.SnapshotSequence);
        }

        private void SendAck(uint snapshotSequence)
        {
            SendClient(SimReplicationMessageKind.SnapshotAck, _sessionId, _peerId,
                SimReplicationPayloadSerializer.Serialize(new SimSnapshotAck
                {
                    WorldRevision = _receiver.WorldRevision,
                    LastEventSequence = _receiver.LastEventSequence,
                    SnapshotSequence = snapshotSequence,
                }));
            AcksSent++;
        }

        private void SendClient(SimReplicationMessageKind kind, ulong sessionId, uint peerId, byte[] payload)
        {
            // Each unreliable kind owns a counter; everything else shares the reliable one.
            //
            // Why the heartbeat is here and not on the reliable counter: it rides
            // Channel.Unreliable (see PfeFishNetWire.RidesUnreliable), so it can arrive before an
            // ack that was sent earlier. On a shared counter that reordering makes the ack look
            // stale and the host drops it — trimming the journal late for no reason, or (worse)
            // letting the peer's reliable stream stall behind a mark that only a heartbeat
            // advanced. A private counter means a lost heartbeat costs one heartbeat.
            uint seq;
            if (kind == SimReplicationMessageKind.PlayerCommandBatch)
            {
                _commandEnvelopeSequence =
                    SimReplicationProtocolRules.NextEnvelopeSequence(_commandEnvelopeSequence);
                seq = _commandEnvelopeSequence;
            }
            else if (kind == SimReplicationMessageKind.Heartbeat)
            {
                _heartbeatEnvelopeSequence =
                    SimReplicationProtocolRules.NextEnvelopeSequence(_heartbeatEnvelopeSequence);
                seq = _heartbeatEnvelopeSequence;
            }
            else
            {
                _envelopeSequence = SimReplicationProtocolRules.NextEnvelopeSequence(_envelopeSequence);
                seq = _envelopeSequence;
            }

            _wire.Send(new SimReplicationEnvelope
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = sessionId,
                PeerId = peerId,
                Kind = kind,
                Sequence = seq,
                Payload = payload,
            });
        }
    }
}
