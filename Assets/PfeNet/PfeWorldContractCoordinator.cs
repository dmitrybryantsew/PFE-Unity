using System.Collections.Generic;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Transporting;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Core.Scripting;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Replication;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The world/campaign handshake: what this process generated, what the host says it generated,
    /// and the verdict that decides whether a host snapshot may be applied.
    ///
    /// <para><b>Extracted from <see cref="PfeReplicationSession"/> verbatim.</b> The contract is the
    /// only thing that can say "these two processes are in different worlds", and it was four methods
    /// interleaved with the transport callbacks. It owns the contract objects, the verdict and its
    /// counters; it borrows the session's map, campaign, config and connection bookkeeping.</para>
    /// </summary>
    internal sealed class PfeWorldContractCoordinator
    {
        private readonly PfeReplicationSession _session;

        private PfeWorldContract _local;
        private PfeWorldContract _host;
        private PfeWorldVerdict _verdict = PfeWorldVerdict.Unknown;
        private string _reason = "none";
        private int _recordedVerdict = -1;
        private int _sent;
        private int _received;
        private int _errors;
        private int _appliesSkipped;

        internal PfeWorldContractCoordinator(PfeReplicationSession session)
        {
            _session = session;
        }

        /// <summary>This process's world as last captured, or null before the first capture.</summary>
        internal PfeWorldContract LocalContract => _local;

        /// <summary>The host's contract as last received, or null before the first one.</summary>
        internal PfeWorldContract HostContract => _host;

        /// <summary>Whether a host snapshot may be applied. Every verdict but a proven foreign map
        /// says yes, or a healthy session would freeze at startup.</summary>
        internal PfeWorldVerdict Verdict => _verdict;

        /// <summary>Why the verdict says what it says, printed verbatim on the panel.</summary>
        internal string Reason => _reason;

        internal int ContractsSent => _sent;
        internal int ContractsReceived => _received;
        internal int ContractErrors => _errors;
        internal int AppliesSkipped => _appliesSkipped;

        /// <summary>Count one refused snapshot. A counter only: this fires every snapshot while the
        /// verdict is bad, and the event ring is reserved for things that happen once.</summary>
        internal void NoteApplySkipped()
        {
            _appliesSkipped++;
        }

        /// <summary>The verdict belongs to the DEAD host. Keeping a WorldMismatch from it would block
        /// every snapshot from the next host we connect to.</summary>
        internal void ResetForNewHost()
        {
            _host = null;
            _local = null;
            _verdict = PfeWorldVerdict.Unknown;
            _reason = "no host yet";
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
        internal PfeWorldContract Capture()
        {
            LandMap map = _session.CurrentMap();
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
                WorldSeed = _session._worldSeed != null ? _session._worldSeed.Value : 0UL,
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
        internal void PublishPending()
        {
            if (_session._pendingContractPeers.Count == 0) return;

            _local = Capture();
            if (!PfeWorldContractRules.IsWorldReady(_local)) return;

            byte[] bytes;
            string reason;
            if (!PfeWorldContractCodec.TrySerialize(_local, out bytes, out reason))
            {
                _errors++;
                _session._lastError = "world contract refused: " + reason;
                return;
            }

            for (int i = _session._pendingContractPeers.Count - 1; i >= 0; i--)
            {
                NetworkConnection peer = _session._pendingContractPeers[i];
                if (peer == null)
                {
                    _session._pendingContractPeers.RemoveAt(i);
                    continue;
                }

                int connectionId = peer.ClientId;
                bool published = _session._contractSentConnectionIds.Contains(connectionId);
                if (!PfeWorldContractRules.ShouldPublish(_session._config.IsHost, published, _local))
                {
                    _session._pendingContractPeers.RemoveAt(i);
                    continue;
                }

                // requireAuthenticated (FishNet's spellings DIFFER: RegisterBroadcast takes
                // requireAuthentication) MUST be false: this bootstrap installs no authenticator, so
                // the default true would drop the packet and the client would wait forever.
                _session._manager.ServerManager.Broadcast(peer,
                    new PfeWorldContractBroadcast { Bytes = bytes },
                    requireAuthenticated: false, channel: Channel.Reliable);
                _session._contractSentConnectionIds.Add(connectionId);
                _sent++;
                _session._pendingContractPeers.RemoveAt(i);
            }
        }

        internal void OnClientContract(PfeWorldContractBroadcast message, Channel channel)
        {
            if (_session._config == null || _session._config.IsHost) return;
            _received++;

            PfeWorldContract contract;
            string reason;
            if (!PfeWorldContractCodec.TryDeserialize(message.Bytes, out contract, out reason))
            {
                // Network input never throws out of FishNet's receive loop.
                _errors++;
                _session._lastError = "world contract refused: " + reason;
                return;
            }

            _host = contract;
            Refresh();
        }

        internal void Refresh()
        {
            _local = Capture();
            _verdict = PfeWorldContractRules.Compare(_host, _local, out _reason);

            // The first line of any dump: two processes in different worlds explain almost every
            // other symptom at once, and no counter on the panel says so as plainly as this event.
            // Only on a CHANGE: this method is retried while the local world is still building, and
            // one event per retry would fill the ring with the same verdict.
            int verdict = (int)_verdict;
            if (verdict != _recordedVerdict)
            {
                _recordedVerdict = verdict;
                NetForensics.Mark(NetForensicsLink.WorldVerdict, Time.unscaledTime, 0UL, 0UL,
                    verdict, PfeWorldContractRules.Describe(_verdict));
            }

            if (_verdict == PfeWorldVerdict.WorldMismatch)
            {
                _session._lastError = "host world mismatch: " + _reason + "; host state not applied";
            }
        }

        internal static int RoomCount(PfeWorldContract contract)
        {
            return contract != null ? contract.RoomCount : 0;
        }
    }
}
