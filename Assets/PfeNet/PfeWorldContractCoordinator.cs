using System;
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
using PFE.Systems.Map.Serialization;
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
    internal sealed class PfeWorldContractCoordinator : ISimCampaignStateSource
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

        // Campaign sync bookkeeping
        private CampaignManager _hookedCampaign;
        private SimCampaignState _lastCampaignState;
        private bool _hasCampaignState;
        private bool _hasFingerprint;
        private ulong _lastFingerprint;
        private bool _forceContractPublish;
        private bool _hasPublishedContract;
        private ulong _lastPublishedFingerprint;
        private int _lastPublishedRoomCount;
        private byte[] _lastPublishedContractBytes;
        private bool _landRepairPending;
        private int _campaignStatesApplied;
        private int _campaignFlagsApplied;
        private int _campaignQuestsApplied;
        private int _campaignStatesBroadcast;
        private int _campaignFlagsBroadcast;
        private int _campaignQuestsBroadcast;
        private SimCampaignState _pendingClientState;
        private bool _hasPendingClientState;
        private SaveManager _hookedSaveManager;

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

        internal int CampaignStatesApplied => _campaignStatesApplied;
        internal int CampaignFlagsApplied => _campaignFlagsApplied;
        internal int CampaignQuestsApplied => _campaignQuestsApplied;
        internal int CampaignStatesBroadcast => _campaignStatesBroadcast;
        internal int CampaignFlagsBroadcast => _campaignFlagsBroadcast;
        internal int CampaignQuestsBroadcast => _campaignQuestsBroadcast;
        internal bool RepairPending => _landRepairPending;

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
            _landRepairPending = false;
            _hasCampaignState = false;
            _lastCampaignState = default;
            _hasPendingClientState = false;
            _pendingClientState = default;
            SaveManager.SuppressCheckpointSave = false;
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
                RememberPublishedContract(bytes, _local);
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
            RepairStartLand(contract);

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

            // A start-land move is handled by RepairStartLand / the replicated CampaignState — the
            // contract alone does not carry the host's resolved run difficulty.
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
            if (!_hasCampaignState) return; // the full CampaignState message drives the initial join repair

            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;
            _session.CurrentMap();
            if (_landRepairPending || (_session._mapBridge != null && _session._mapBridge.IsLandTransitionInFlight))
                return;

            string builtLand = ResolveBuiltLand(campaign);
            LandDefinition landDef = campaign.Catalog != null
                ? campaign.Catalog.GetLand(contract.LandId) : null;
            bool layoutDiffers = false;
            if (landDef != null && landDef.isProcedural)
            {
                LandRuntimeState existing = campaign.LandStates.Get(contract.LandId);
                layoutDiffers = existing.landStage != contract.LandStage
                    || existing.visited != contract.LandVisited
                    || campaign.GetTrigger("mbase_visited").IsGreaterThanZero() != contract.LandMbaseVisited;
            }
            bool landDiffers = !string.IsNullOrEmpty(builtLand)
                && !string.Equals(builtLand, contract.LandId, StringComparison.OrdinalIgnoreCase);
            if (!landDiffers && !layoutDiffers) return;

            Debug.LogWarning("[PfeNet] Host world changed: this client built '" + builtLand +
                             "' and the host is in '" + contract.LandId + "'. Repairing the land — " +
                             "the session would otherwise refuse every snapshot as a world mismatch.");

            _landRepairPending = true;
            _session.ApplyHostLandTransition(new SimLandTransition
            {
                LandId = contract.LandId,
                WorldSeed = contract.WorldSeed,
                LandStage = contract.LandStage,
                LandVisited = contract.LandVisited,
                LandMbaseVisited = contract.LandMbaseVisited,
                HasEntryCoord = false,
                RunDifficulty = _hasCampaignState ? _lastCampaignState.RunDifficulty : 0,
            });
        }

        // ── Live campaign / quest replication ───────────────────────────────────────────

        /// <summary>ISimCampaignStateSource: the host's full campaign state, captured live for baseline.</summary>
        public bool TryCaptureCampaignState(out SimCampaignState state)
        {
            state = default;
            if (_session == null || _session._config == null || !_session._config.IsHost) return false;
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return false;
            state = CaptureCampaignState(campaign);
            return true;
        }

        private static SimCampaignState CaptureCampaignState(CampaignManager campaign)
        {
            string landId = campaign.CurrentLandId != null
                ? campaign.CurrentLandId.CurrentValue ?? string.Empty
                : string.Empty;
            CampaignManager.CheckpointRecord? checkpoint = campaign.CurrentCheckpoint;
            LandRuntimeState currentState = campaign.LandStates.Get(landId);
            LandDefinition landDef = campaign.Catalog != null
                ? campaign.Catalog.GetLand(landId) : null;
            bool proceduralLand = landDef != null && landDef.isProcedural;
            int landStage = proceduralLand && currentState != null ? currentState.landStage : 0;
            bool landVisited = proceduralLand && currentState != null && currentState.visited;
            bool landMbaseVisited = proceduralLand && campaign.GetTrigger("mbase_visited").IsGreaterThanZero();

            var landStates = new List<SimCampaignLandState>();
            foreach (LandRuntimeState ls in campaign.LandStates.All)
            {
                if (ls == null || string.IsNullOrEmpty(ls.landId)) continue;
                landStates.Add(new SimCampaignLandState
                {
                    LandId = ls.landId,
                    LandStage = ls.landStage,
                    UpStage = ls.upStage,
                    LastCpCode = ls.lastCpCode ?? string.Empty,
                    Access = ls.access,
                    Visited = ls.visited,
                    Passed = ls.passed,
                });
            }
            landStates.Sort((a, b) => string.CompareOrdinal(a.LandId, b.LandId));

            var triggers = new List<SimCampaignTrigger>();
            foreach (KeyValuePair<string, TriggerValue> pair in campaign.Triggers)
            {
                if (string.IsNullOrEmpty(pair.Key)) continue;
                triggers.Add(ToWireTrigger(pair.Key, pair.Value));
            }
            triggers.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            List<QuestSaveEntry> questSave = campaign.CaptureQuestSave();
            questSave.Sort((a, b) => string.CompareOrdinal(a?.questId ?? string.Empty, b?.questId ?? string.Empty));
            var quests = new List<SimCampaignQuest>(questSave.Count);
            for (int i = 0; i < questSave.Count; i++)
            {
                QuestSaveEntry entry = questSave[i];
                if (entry == null || string.IsNullOrEmpty(entry.questId)) continue;
                quests.Add(ToWireQuest(entry));
            }

            return new SimCampaignState
            {
                LandId = landId,
                MissionId = campaign.MissionId ?? string.Empty,
                HasCheckpoint = checkpoint.HasValue,
                CheckpointLandId = checkpoint.HasValue ? checkpoint.Value.landId ?? string.Empty : string.Empty,
                CheckpointRoomX = checkpoint.HasValue ? checkpoint.Value.roomX : 0,
                CheckpointRoomY = checkpoint.HasValue ? checkpoint.Value.roomY : 0,
                CheckpointRoomZ = checkpoint.HasValue ? checkpoint.Value.roomZ : 0,
                CheckpointCode = checkpoint.HasValue ? checkpoint.Value.code ?? string.Empty : string.Empty,
                Difficulty = GlobalDifficulty.Value,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
                RunDifficulty = LandSessionService.ResolveRunDifficulty(campaign, MapBridge.LocalPlayerLevel),
                LandStates = landStates.ToArray(),
                Triggers = triggers.ToArray(),
                Quests = quests.ToArray(),
            };
        }

        private static SimCampaignTrigger ToWireTrigger(string name, TriggerValue value)
        {
            switch (value.Kind)
            {
                case TriggerValue.TriggerKind.Int:
                    return new SimCampaignTrigger
                    {
                        Name = name,
                        Kind = SimCampaignTrigger.KindInt,
                        IntValue = value.RawInt,
                        StringValue = string.Empty,
                    };
                case TriggerValue.TriggerKind.String:
                    return new SimCampaignTrigger
                    {
                        Name = name,
                        Kind = SimCampaignTrigger.KindString,
                        IntValue = 0,
                        StringValue = value.RawString ?? string.Empty,
                    };
                default:
                    return new SimCampaignTrigger
                    {
                        Name = name,
                        Kind = SimCampaignTrigger.KindUnset,
                        IntValue = 0,
                        StringValue = string.Empty,
                    };
            }
        }

        private static TriggerValue FromWireTrigger(SimCampaignTrigger value)
        {
            switch (value.Kind)
            {
                case SimCampaignTrigger.KindInt: return TriggerValue.FromInt(value.IntValue);
                case SimCampaignTrigger.KindString: return TriggerValue.FromString(value.StringValue ?? string.Empty);
                default: return TriggerValue.Unset;
            }
        }

        private static SimCampaignQuest ToWireQuest(QuestSaveEntry entry)
        {
            QuestSubSaveEntry[] source = entry.subs;
            var subs = new List<SimCampaignQuestSub>(source?.Length ?? 0);
            if (source != null)
            {
                for (int i = 0; i < source.Length; i++)
                {
                    QuestSubSaveEntry sub = source[i];
                    if (sub == null || string.IsNullOrEmpty(sub.subId)) continue;
                    subs.Add(new SimCampaignQuestSub
                    {
                        SubId = sub.subId,
                        State = sub.state,
                        Est = sub.est,
                        Gived = sub.gived,
                        Invis = sub.invis,
                    });
                }
            }
            return new SimCampaignQuest
            {
                QuestId = entry.questId,
                State = entry.state,
                Subs = subs.ToArray(),
            };
        }

        private static SimCampaignQuest ToWireQuest(QuestRuntimeState runtime)
        {
            var subs = new List<SimCampaignQuestSub>(runtime.Subs.Count);
            for (int i = 0; i < runtime.Subs.Count; i++)
            {
                QuestSubState sub = runtime.Subs[i];
                if (sub == null || string.IsNullOrEmpty(sub.SubId)) continue;
                subs.Add(new SimCampaignQuestSub
                {
                    SubId = sub.SubId,
                    State = sub.State,
                    Est = sub.Est,
                    Gived = sub.Gived,
                    Invis = sub.Invis,
                });
            }
            return new SimCampaignQuest
            {
                QuestId = runtime.QuestId,
                State = runtime.State,
                Subs = subs.ToArray(),
            };
        }

        private static QuestSaveEntry ToQuestSaveEntry(SimCampaignQuest quest)
        {
            var entry = new QuestSaveEntry
            {
                questId = quest.QuestId,
                state = quest.State,
                subs = Array.Empty<QuestSubSaveEntry>(),
            };
            if (quest.Subs != null && quest.Subs.Length > 0)
            {
                var subs = new List<QuestSubSaveEntry>(quest.Subs.Length);
                for (int i = 0; i < quest.Subs.Length; i++)
                {
                    SimCampaignQuestSub sub = quest.Subs[i];
                    if (string.IsNullOrEmpty(sub.SubId)) continue;
                    subs.Add(new QuestSubSaveEntry
                    {
                        subId = sub.SubId,
                        state = sub.State,
                        est = sub.Est,
                        gived = sub.Gived,
                        invis = sub.Invis,
                    });
                }
                entry.subs = subs.ToArray();
            }
            return entry;
        }

        /// <summary>
        /// Host tick: keeps the campaign hook subscribed, detects campaign-identity changes and
        /// broadcasts both the full CampaignState and a refreshed world contract.
        /// </summary>
        internal void TickHost()
        {
            if (_session == null || _session._config == null || !_session._config.IsHost) return;
            EnsureCampaignHooks();
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;

            ulong fingerprint = CampaignFingerprint(campaign);
            if (!_hasFingerprint)
            {
                _hasFingerprint = true;
                _lastFingerprint = fingerprint;
            }
            else if (fingerprint != _lastFingerprint)
            {
                _lastFingerprint = fingerprint;
                if (_session._host != null && _session._host.JoinedPeerCount > 0
                    && TryCaptureCampaignState(out SimCampaignState state))
                {
                    _session._host.BroadcastCampaignState(in state);
                    _campaignStatesBroadcast++;
                }

                _forceContractPublish = true;
            }

            if (_session._host != null && _session._host.JoinedPeerCount > 0)
            {
                PublishChangedContract(campaign, fingerprint);
            }
        }

        private void EnsureCampaignHooks()
        {
            CampaignManager campaign = CampaignManager.Current;
            if (ReferenceEquals(campaign, _hookedCampaign)) return;

            if (_hookedCampaign != null)
            {
                _hookedCampaign.TriggerWritten -= OnHostTriggerWritten;
                _hookedCampaign.QuestWritten -= OnHostQuestWritten;
            }

            _hookedCampaign = campaign;
            if (campaign != null)
            {
                campaign.TriggerWritten += OnHostTriggerWritten;
                campaign.QuestWritten += OnHostQuestWritten;
            }

            EnsureSaveLoadedHook();
        }

        private void EnsureSaveLoadedHook()
        {
            SaveManager manager = SaveManager.Instance;
            if (ReferenceEquals(manager, _hookedSaveManager)) return;

            if (_hookedSaveManager != null)
            {
                _hookedSaveManager.OnGameLoaded -= OnHostGameLoaded;
            }

            _hookedSaveManager = manager;
            if (manager != null)
            {
                manager.OnGameLoaded += OnHostGameLoaded;
            }
        }

        private void OnHostGameLoaded(string saveId)
        {
            if (_session == null || _session._config == null || !_session._config.IsHost) return;

            EnsureCampaignHooks();
            _forceContractPublish = true;
            if (_session._host != null && _session._host.JoinedPeerCount > 0
                && TryCaptureCampaignState(out SimCampaignState state))
            {
                _session._host.BroadcastCampaignState(in state);
                _campaignStatesBroadcast++;
            }
            Refresh();
        }

        internal void DisposeHostHooks()
        {
            if (_hookedCampaign != null)
            {
                _hookedCampaign.TriggerWritten -= OnHostTriggerWritten;
                _hookedCampaign.QuestWritten -= OnHostQuestWritten;
                _hookedCampaign = null;
            }

            if (_hookedSaveManager != null)
            {
                _hookedSaveManager.OnGameLoaded -= OnHostGameLoaded;
                _hookedSaveManager = null;
            }

            SaveManager.SuppressCheckpointSave = false;
        }

        private void OnHostTriggerWritten(string name, TriggerValue value)
        {
            if (_session == null || _session._config == null || !_session._config.IsHost
                || _session._host == null || _session._host.JoinedPeerCount == 0)
            {
                return;
            }
            if (string.IsNullOrEmpty(name)) return;

            SimCampaignTrigger flag = ToWireTrigger(name, value);
            _session._host.BroadcastCampaignFlag(in flag);
            _campaignFlagsBroadcast++;

            if (string.Equals(name, "mbase_visited", StringComparison.OrdinalIgnoreCase))
            {
                _forceContractPublish = true;
            }
        }

        private void OnHostQuestWritten(string questId)
        {
            if (_session == null || _session._config == null || !_session._config.IsHost
                || _session._host == null || _session._host.JoinedPeerCount == 0)
            {
                return;
            }
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null || string.IsNullOrEmpty(questId)) return;
            if (!campaign.TryGetQuestRuntime(questId, out QuestRuntimeState runtime) || runtime == null) return;

            SimCampaignQuest quest = ToWireQuest(runtime);
            _session._host.BroadcastCampaignQuest(in quest);
            _campaignQuestsBroadcast++;
        }

        internal void NotifyHostWorldDirty()
        {
            _forceContractPublish = true;
        }

        internal void MarkLandRepairPending()
        {
            _landRepairPending = true;
        }

        internal void OnLocalLandRebuilt()
        {
            _landRepairPending = false;
            SaveManager.SuppressCheckpointSave = false;

            if (_hasPendingClientState)
            {
                SimCampaignState state = _pendingClientState;
                _hasPendingClientState = false;
                CampaignManager campaign = CampaignManager.Current;
                if (campaign != null)
                {
                    ApplyCampaignState(campaign, in state);
                    _lastCampaignState = state;
                    _hasCampaignState = true;
                    _campaignStatesApplied++;
                }
            }

            Refresh();
        }

        private void RememberPublishedContract(byte[] bytes, PfeWorldContract local)
        {
            _lastPublishedContractBytes = bytes;
            _hasPublishedContract = true;
            _lastPublishedFingerprint = CampaignFingerprint(CampaignManager.Current);
            _lastPublishedRoomCount = local != null ? local.RoomCount : 0;
            _forceContractPublish = false;
        }

        private void PublishChangedContract(CampaignManager campaign, ulong fingerprint)
        {
            if (_session._mapBridge != null && _session._mapBridge.IsLandTransitionInFlight) return;
            LandMap map = _session.CurrentMap();
            if (map == null) return;
            int roomCount = map.GetRoomCount();
            if (roomCount == 0) return;

            if (!_forceContractPublish && _hasPublishedContract
                && _lastPublishedFingerprint == fingerprint
                && _lastPublishedRoomCount == roomCount)
            {
                return;
            }

            PfeWorldContract contract = Capture();
            if (!PfeWorldContractRules.IsWorldReady(contract)) return;

            if (!PfeWorldContractCodec.TrySerialize(contract, out byte[] bytes, out string reason))
            {
                _errors++;
                _session._lastError = "world contract refused: " + reason;
                return;
            }

            bool same = _lastPublishedContractBytes != null && SameBytes(_lastPublishedContractBytes, bytes);
            _lastPublishedFingerprint = fingerprint;
            _lastPublishedRoomCount = roomCount;
            _forceContractPublish = false;
            if (same) return;

            BroadcastContractToJoinedPeers(bytes);
            _lastPublishedContractBytes = bytes;
            _hasPublishedContract = true;
        }

        private void BroadcastContractToJoinedPeers(byte[] bytes)
        {
            if (_session._host == null || _session._manager == null || _session._manager.ServerManager == null)
                return;

            uint[] peers = _session._host.JoinedPeerIds();
            for (int i = 0; i < peers.Length; i++)
            {
                int connectionId;
                if (!_session._router.TryGetConnection(peers[i], out connectionId)) continue;
                NetworkConnection connection;
                if (!_session._manager.ServerManager.Clients.TryGetValue(connectionId, out connection)
                    || connection == null)
                {
                    continue;
                }

                _session._manager.ServerManager.Broadcast(connection,
                    new PfeWorldContractBroadcast { Bytes = bytes },
                    requireAuthenticated: false, channel: Channel.Reliable);
                _sent++;
            }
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

        private static ulong CampaignFingerprint(CampaignManager campaign)
        {
            if (campaign == null) return 0UL;
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                MixString(ref hash, campaign.CurrentLandId != null ? campaign.CurrentLandId.CurrentValue : string.Empty);
                MixString(ref hash, campaign.MissionId);
                CampaignManager.CheckpointRecord? cp = campaign.CurrentCheckpoint;
                hash = Mix(hash, cp.HasValue ? 1UL : 0UL);
                if (cp.HasValue)
                {
                    MixString(ref hash, cp.Value.landId);
                    hash = Mix(hash, unchecked((ulong)(uint)cp.Value.roomX));
                    hash = Mix(hash, unchecked((ulong)(uint)cp.Value.roomY));
                    hash = Mix(hash, unchecked((ulong)(uint)cp.Value.roomZ));
                    MixString(ref hash, cp.Value.code);
                }
                hash = Mix(hash, unchecked((ulong)(uint)GlobalDifficulty.Value));
                hash = Mix(hash, unchecked((ulong)(uint)RunRules.Value));
                hash = Mix(hash, campaign.GetTrigger("mbase_visited").IsGreaterThanZero() ? 1UL : 0UL);

                foreach (LandRuntimeState ls in campaign.LandStates.All)
                {
                    if (ls == null) continue;
                    MixString(ref hash, ls.landId);
                    hash = Mix(hash, unchecked((ulong)(uint)ls.landStage));
                    ulong flags = (ls.upStage ? 1UL : 0UL) | (ls.access ? 2UL : 0UL)
                        | (ls.visited ? 4UL : 0UL) | (ls.passed ? 8UL : 0UL);
                    hash = Mix(hash, flags);
                    MixString(ref hash, ls.lastCpCode);
                }
                return hash;
            }
        }

        private static ulong Mix(ulong hash, ulong value)
        {
            unchecked
            {
                for (int i = 0; i < 8; i++)
                {
                    hash ^= (byte)(value >> (i * 8));
                    hash *= 1099511628211UL;
                }
                return hash;
            }
        }

        private static void MixString(ref ulong hash, string value)
        {
            unchecked
            {
                if (value != null)
                {
                    for (int i = 0; i < value.Length; i++)
                    {
                        hash ^= value[i];
                        hash *= 1099511628211UL;
                    }
                }
                hash ^= 0xFFUL;
                hash *= 1099511628211UL;
            }
        }

        internal void OnClientCampaignState(SimCampaignState state)
        {
            if (_session == null || _session._config == null || _session._config.IsHost) return;
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;

            _pendingClientState = state;
            _hasPendingClientState = true;

            // Boot-order race: MapBridge.Start() has not finished building the boot land yet, so
            // campaign.CurrentLandId still names the boot land. Applying the host state here would
            // trip MapBridge into stamping the host's land ID onto the wrong built land.
            _session.CurrentMap();
            if (_session._mapBridge == null || string.IsNullOrEmpty(_session._mapBridge.CurrentLandId)) return;
            if (_landRepairPending || _session._mapBridge.IsLandTransitionInFlight) return;

            string builtLand = ResolveBuiltLand(campaign);
            LandDefinition landDef = campaign.Catalog != null
                ? campaign.Catalog.GetLand(state.LandId) : null;
            bool layoutDiffers = false;
            if (landDef != null && landDef.isProcedural)
            {
                LandRuntimeState existing = campaign.LandStates.Get(state.LandId);
                layoutDiffers = existing.landStage != state.LandStage
                    || existing.visited != state.LandVisited
                    || campaign.GetTrigger("mbase_visited").IsGreaterThanZero() != state.LandMbaseVisited;
            }

            bool landDiffers = !string.IsNullOrEmpty(builtLand)
                && !string.Equals(builtLand, state.LandId, StringComparison.OrdinalIgnoreCase);

            if (landDiffers || layoutDiffers)
            {
                // Keep the host state queued: applying it BEFORE the rebuild corrupts the client's
                // checkpoint/autosave and is then overwritten by CompleteLandEntry. Re-apply once the
                // transition finishes in OnLocalLandRebuilt.
                TryAlignLand(in state, builtLand, layoutDiffers);
                return;
            }

            _hasPendingClientState = false;
            ApplyCampaignState(campaign, in state);
            _lastCampaignState = state;
            _hasCampaignState = true;
            _campaignStatesApplied++;
            Refresh();
        }

        private bool ClientBootLandReady()
        {
            _session.CurrentMap();
            MapBridge bridge = _session._mapBridge;
            return bridge != null && !string.IsNullOrEmpty(bridge.CurrentLandId);
        }

        internal void TickClient()
        {
            if (_session == null || _session._config == null || _session._config.IsHost) return;

            if (_landRepairPending && _session._mapBridge != null
                && !_session._mapBridge.IsLandTransitionInFlight)
            {
                _landRepairPending = false;
                SaveManager.SuppressCheckpointSave = false;
            }

            if (!_hasPendingClientState) return;
            if (_landRepairPending) return;
            if (_session._mapBridge != null && _session._mapBridge.IsLandTransitionInFlight) return;
            if (!ClientBootLandReady()) return;

            OnClientCampaignState(_pendingClientState);
        }

        internal void OnClientCampaignFlag(SimCampaignTrigger flag)
        {
            if (_session == null || _session._config == null || _session._config.IsHost) return;
            if (string.IsNullOrEmpty(flag.Name)) return;
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;

            if (flag.Kind == SimCampaignTrigger.KindUnset)
            {
                campaign.RemoveTrigger(flag.Name);
            }
            else
            {
                campaign.SetTrigger(flag.Name, FromWireTrigger(flag));
            }
            _campaignFlagsApplied++;

            if (string.Equals(flag.Name, "mbase_visited", StringComparison.OrdinalIgnoreCase))
            {
                Refresh();
            }
        }

        internal void OnClientCampaignQuest(SimCampaignQuest quest)
        {
            if (_session == null || _session._config == null || _session._config.IsHost) return;
            if (string.IsNullOrEmpty(quest.QuestId)) return;
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;

            List<QuestSaveEntry> entries = campaign.CaptureQuestSave();
            bool replaced = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] != null
                    && string.Equals(entries[i].questId, quest.QuestId, StringComparison.OrdinalIgnoreCase))
                {
                    entries[i] = ToQuestSaveEntry(quest);
                    replaced = true;
                    break;
                }
            }
            if (!replaced) entries.Add(ToQuestSaveEntry(quest));
            campaign.RestoreQuestSave(entries);
            _campaignQuestsApplied++;
        }

        private static void ApplyCampaignState(CampaignManager campaign, in SimCampaignState state)
        {
            if (!string.IsNullOrEmpty(state.LandId))
            {
                campaign.RestoreLandAndMission(state.LandId, state.MissionId);
            }
            campaign.SetMissionId(state.MissionId);

            if (state.HasCheckpoint)
            {
                campaign.RestoreCheckpoint(true, state.CheckpointLandId, state.CheckpointRoomX,
                    state.CheckpointRoomY, state.CheckpointRoomZ, state.CheckpointCode);
            }
            else
            {
                campaign.RestoreCheckpoint(false, null, 0, 0, 0, null);
            }

            if (GlobalDifficulty.Value != state.Difficulty)
            {
                GlobalDifficulty.Seed(state.Difficulty);
            }

            var landStates = new List<LandRuntimeStateSaveData>();
            if (state.LandStates != null)
            {
                for (int i = 0; i < state.LandStates.Length; i++)
                {
                    SimCampaignLandState ls = state.LandStates[i];
                    if (string.IsNullOrEmpty(ls.LandId)) continue;
                    landStates.Add(new LandRuntimeStateSaveData
                    {
                        id = ls.LandId,
                        st = ls.LandStage,
                        up = ls.UpStage,
                        cp = ls.LastCpCode ?? string.Empty,
                        acc = ls.Access,
                        vis = ls.Visited,
                        pass = ls.Passed,
                    });
                }
            }
            campaign.LandStates.LoadFromSaveData(landStates.ToArray());

            var triggers = new List<KeyValuePair<string, TriggerValue>>();
            if (state.Triggers != null)
            {
                for (int i = 0; i < state.Triggers.Length; i++)
                {
                    SimCampaignTrigger t = state.Triggers[i];
                    if (string.IsNullOrEmpty(t.Name)) continue;
                    triggers.Add(new KeyValuePair<string, TriggerValue>(t.Name, FromWireTrigger(t)));
                }
            }
            campaign.LoadTriggers(triggers);

            var quests = new List<QuestSaveEntry>();
            if (state.Quests != null)
            {
                for (int i = 0; i < state.Quests.Length; i++)
                {
                    SimCampaignQuest q = state.Quests[i];
                    if (string.IsNullOrEmpty(q.QuestId)) continue;
                    quests.Add(ToQuestSaveEntry(q));
                }
            }
            campaign.RestoreQuestSave(quests);
        }

        private string ResolveBuiltLand(CampaignManager campaign)
        {
            _session.CurrentMap();
            string built = _session._mapBridge != null ? _session._mapBridge.CurrentLandId : null;
            if (!string.IsNullOrEmpty(built)) return built;
            return campaign != null && campaign.CurrentLandId != null
                ? campaign.CurrentLandId.CurrentValue ?? string.Empty
                : string.Empty;
        }

        private bool TryAlignLand(in SimCampaignState state, string builtLand, bool layoutDiffers)
        {
            if (string.IsNullOrEmpty(state.LandId)) return false;
            _session.CurrentMap();
            if (_session._mapBridge == null) return false;
            if (_landRepairPending || _session._mapBridge.IsLandTransitionInFlight) return false;

            bool landDiffers = !string.IsNullOrEmpty(builtLand)
                && !string.Equals(builtLand, state.LandId, StringComparison.OrdinalIgnoreCase);
            if (!landDiffers && !layoutDiffers) return false;

            _landRepairPending = true;
            Debug.LogWarning("[PfeNet] Campaign sync: the client world ('" + builtLand +
                             "') differs from the host's ('" + state.LandId + "', stage " +
                             state.LandStage + "). Rebuilding the host's land.");

            _session.ApplyHostLandTransition(new SimLandTransition
            {
                LandId = state.LandId,
                WorldSeed = _session._worldSeed != null ? _session._worldSeed.Value : 0UL,
                LandStage = state.LandStage,
                LandVisited = state.LandVisited,
                LandMbaseVisited = state.LandMbaseVisited,
                HasEntryCoord = false,
                RunDifficulty = state.RunDifficulty,
            });
            return true;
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
