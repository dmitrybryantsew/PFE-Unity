using System.Collections.Generic;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Transporting;
using PFE.Core;
using PFE.Sim.Content;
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
                RuleFlags = RunRules.Value,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
                // The digest both peers must agree on before a WeaponKey/DefinitionId ordinal is
                // trusted. 0 means "content not populated yet" and is treated as unknown, not a
                // mismatch — see PfeWorldContractRules.Compare.
                ContentHash = ContentInternTable.CombineContentHash(
                    ContentInternContext.Units, ContentInternContext.Weapons),
            };
        }

        /// <summary>Send one contract per newly bound peer, on the reliable channel. The peer is queued
        /// at join and served on a later tick so a half-built world cannot be published.
        ///
        /// <para><b>The host can legitimately publish <c>ContentHash == 0UL</c>.</b> <see cref="Capture"/>
        /// reads the interned tables lazily, and the host's own content load may not have finished when
        /// its world is. That is safe, not a startup blocker: <see cref="PfeWorldContractRules.Compare"/>
        /// treats a zero digest as "unknown" (a match), and
        /// <see cref="PfeWorldContractRules.ShouldRetryContentHash"/> only re-captures the client while
        /// the <i>host</i> digest is non-zero, so a zero-host session behaves exactly as it did before
        /// v5 — it simply cannot prove a content divergence it does not know about.</para>
        /// </summary>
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

            // BEFORE the comparison, not after. Four of the six rules change what this process builds
            // and how it progresses, so a client that compared first would report a mismatch caused
            // entirely by its own menu and then refuse every snapshot — a dead session whose only
            // clue is a verdict string.
            AdoptHostRules(contract);

            Refresh();
        }

        /// <summary>
        /// Take the host's new-game rule set, so both machines play the same run.
        ///
        /// <para><b>Idempotent by value, not by a latch.</b> The host re-broadcasts its contract on
        /// land changes, and <c>RunRules.Seed</c> fires <c>Changed</c> unconditionally, so adopting an
        /// unchanged set would rebuild every listener's curve for nothing. Comparing the value keeps a
        /// genuine mid-session change adoptable.</para>
        ///
        /// <para><b>What the client does with it.</b> <c>RunRules.Changed</c> already reaches
        /// <c>PlayerController</c>, which rebuilds the level curve, the bag's limits and the
        /// authoritative hardcore flag — so adoption needs no second code path.</para>
        ///
        /// <para><b>Slow learner is not here on purpose.</b> It belongs to the character
        /// (<c>RPGSaveData.slowLearner</c>): a client brings its own sheet, and the host has no
        /// business retuning it.</para>
        /// </summary>
        private void AdoptHostRules(PfeWorldContract contract)
        {
            int local = RunRules.Value;
            if (local == contract.RuleFlags) return;

            RunRules.SeedFromSave(contract.RuleFlags);

            Debug.Log("[PfeNet] Run rules adopted from host: "
                      + (PFE.UI.MainMenu.NewGameRuleFlags)local + " -> "
                      + (PFE.UI.MainMenu.NewGameRuleFlags)contract.RuleFlags + ".");

            // The one rule that changes the WORLD rather than a number. A client that booted into a
            // different start land than the host built different rooms, and the verdict will say so
            // until it moves. Naming it here means the next reader does not have to rediscover that
            // `SkipTraining` is the only rule with a map consequence.
            if (((local ^ contract.RuleFlags) & (int)PFE.UI.MainMenu.NewGameRuleFlags.SkipTraining) != 0)
            {
                RepairStartLand(contract);
            }
        }

        /// <summary>
        /// Move this client onto the host's start land, because <c>SkipTraining</c> disagreed.
        ///
        /// <para><b>Why the client has to move at all.</b> <c>CampaignManager.Initialize</c> picks the
        /// start land from the local menu long before a contract can arrive, and the two choices are
        /// different lands with different room counts. <c>PfeWorldContractRules.Compare</c> then reports
        /// a world mismatch, and <c>CanApplyHostState</c> refuses every snapshot — a session that is
        /// alive, connected and permanently inert, whose only symptom is a verdict string that reads
        /// like a determinism failure.</para>
        ///
        /// <para><b>Why a land transition and not a rebuild.</b> It is the same path the host's own
        /// scripted transitions take: prediction history cleared, interest invalidated, the host's
        /// difficulty and stage carried in. A second, bespoke "rebuild the world" path would be a
        /// second set of those five steps, and the one that forgot one would desync silently.</para>
        ///
        /// <para><b>What it costs.</b> The client's first land is thrown away, so a player who joins a
        /// session started with different rules sees one short build flash before the host's land
        /// arrives. That is the price of the client choosing before it can know, and it is why the
        /// log names the repair rather than performing it quietly.</para>
        /// </summary>
        private void RepairStartLand(in PfeWorldContract contract)
        {
            if (string.IsNullOrEmpty(contract.LandId)) return;

            CampaignManager campaign = CampaignManager.Current;
            string current = campaign != null && campaign.CurrentLandId != null
                ? campaign.CurrentLandId.CurrentValue
                : null;

            // The two start-land choices can coincide (both rules can resolve to the same authored
            // land); moving then would rebuild an identical world for nothing.
            if (!string.IsNullOrEmpty(current) && current == contract.LandId) return;

            Debug.LogWarning("[PfeNet] Skip-training differs from the host: this client built '" + current +
                             "' and the host is in '" + contract.LandId + "'. Repairing the start land — " +
                             "the session would otherwise refuse every snapshot as a world mismatch.");

            _session.ApplyHostLandTransition(new SimLandTransition
            {
                LandId = contract.LandId,
                WorldSeed = contract.WorldSeed,
                LandStage = contract.LandStage,
                LandVisited = contract.LandVisited,
                LandMbaseVisited = contract.LandMbaseVisited,
                HasEntryCoord = false,
                RunDifficulty = contract.Difficulty,
            });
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
            else if (_verdict == PfeWorldVerdict.ContentMismatch)
            {
                _session._lastError = "host content mismatch: " + _reason + "; host state not applied";
            }
        }

        internal static int RoomCount(PfeWorldContract contract)
        {
            return contract != null ? contract.RoomCount : 0;
        }
    }
}
