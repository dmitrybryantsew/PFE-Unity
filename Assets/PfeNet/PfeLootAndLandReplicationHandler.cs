using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Entities.Player;
using PFE.Sim.State;
using PFE.Data.Definitions;
using PFE.Sim.Replication;
using PFE.Systems.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// Host-authoritative loot and the land transition that carries it: who may take a drop, what
    /// the host sends when it grants one, and the room/land handover a peer follows.
    ///
    /// <para><b>Extracted from <see cref="PfeReplicationSession"/> verbatim.</b> These are the
    /// handlers the rest of the game raises — a peer's TakeDrop, a drop the inventory wanted, a land
    /// that expanded — and each of them was interleaved with the transport callbacks. The counters
    /// stay on the session because the play-test panel prints them.</para>
    /// </summary>
    internal sealed class PfeLootAndLandReplicationHandler
    {
        private readonly PfeReplicationSession _session;

        internal PfeLootAndLandReplicationHandler(PfeReplicationSession session)
        {
            _session = session;
        }

        // ── Host-authoritative loot (TakeDrop / DropItem / GrantItem) ───────────────────

        public void OnTakeDrop(uint peerId, byte slot, in SimTakeDropRequest request)
        {
            if (_session._config == null || !_session._config.IsHost || _session._host == null) return;

            RoomInstance room = _session.FindRoomByHash(request.RoomHash);
            PfeRemoteBody body = _session.LookupBodyBySlot(slot);
            if (room == null || body == null || !body.IsSimulated || !ReferenceEquals(body.Room, room))
            {
                _session._lootTakeRefused++;
                return;
            }

            List<DroppedItemInstance> drops = room.droppedItems;
            if (drops == null || drops.Count == 0)
            {
                _session._lootTakeRefused++;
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
                _session._lootTakeRefused++;
                return;
            }

            // Reach check in room-local pixels (generous margin for auto-pickup magnet & RTT lag).
            if (body.Unit != null)
            {
                Vector2 bodyLocalPx = WorldCoordinates.UnityToPixel(body.Unit.transform.position)
                    - WorldCoordinates.RoomOriginPixel(room);
                float dx = bodyLocalPx.x - target.position.x;
                float dy = bodyLocalPx.y - target.position.y;
                if (dx * dx + dy * dy > PfeReplicationSession.MaxTakeDropReachPixels * PfeReplicationSession.MaxTakeDropReachPixels)
                {
                    _session._lootTakeRefused++;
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

            if (_session._host.SendGrantItem(peerId, in grant))
            {
                _session._lootGrantsSent++;

                // The floor drop is already gone at this point, so the host's mirror is now the only
                // record that this peer holds the item. Not crediting it would make their next drop of
                // the same item look like a duplication and be refused.
                _session._loadoutApplier?.CreditGrant(slot, grant.ItemId, grant.IsWeapon, grant.Quantity);
            }
        }

        public void OnDropItem(uint peerId, byte slot, in SimDropItemRequest request)
        {
            if (_session._config == null || !_session._config.IsHost) return;

            RoomInstance room = _session.FindRoomByHash(request.RoomHash);
            PfeRemoteBody body = _session.LookupBodyBySlot(slot);
            if (room == null || body == null || !body.IsSimulated || !ReferenceEquals(body.Room, room))
            {
                _session._lootTakeRefused++;
                return;
            }

            // Reach check, mirroring the pickup path. Without it a peer could name any world pixel
            // in a room it stands in and spawn loot at the far wall — the same authority hole the
            // pickup side already closes.
            //
            // Identity and quantity used to be "the client's word" (this comment said so, and recorded
            // host-side inventories as the fix). They no longer are: the drop is now paid for out of
            // the host's mirror of what that peer announced they own. A peer who never announced has
            // no mirror to check against, so the drop is allowed but counted as UNVALIDATED — never
            // silently counted as checked.
            PfePeerInventoryMirror mirror = _session._loadoutApplier?.MirrorFor(slot);
            if (mirror != null && mirror.Revision != 0U)
            {
                if (!_session._loadoutApplier.TryConsumeDrop(slot, request.ItemId, request.IsWeapon,
                        Math.Max(1, request.Quantity)))
                {
                    _session._lootDropsRefused++;
                    return;
                }
            }
            else
            {
                _session._lootDropsUnvalidated++;
            }
            if (body.Unit != null)
            {
                Vector2 bodyLocalPx = WorldCoordinates.UnityToPixel(body.Unit.transform.position)
                    - WorldCoordinates.RoomOriginPixel(room);
                Vector2 dropLocalPx = new Vector2(request.WorldPixelX, request.WorldPixelY)
                    - WorldCoordinates.RoomOriginPixel(room);
                float ddx = bodyLocalPx.x - dropLocalPx.x;
                float ddy = bodyLocalPx.y - dropLocalPx.y;
                if (ddx * ddx + ddy * ddy > PfeReplicationSession.MaxTakeDropReachPixels * PfeReplicationSession.MaxTakeDropReachPixels)
                {
                    _session._lootTakeRefused++;
                    return;
                }
            }

            Vector3 worldPos = WorldCoordinates.PixelToUnity(new Vector2(request.WorldPixelX, request.WorldPixelY));
            RoomInstance hostPresentation = _session.HostPresentationRoom();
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
                        _session._lootDropsSpawned++;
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
                        _session._lootDropsSpawned++;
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
            _session._lootDropsSpawned++;
        }

        // ── Client loot & world coordination handlers ───────────────────────────────────

        internal void HandleClientReplicatedPickupRequested(RoomInstance room, DroppedItemInstance record)
        {
            if (_session._config == null || _session._config.IsHost || _session._client == null || !_session._client.IsJoined) return;
            if (room == null || string.IsNullOrEmpty(room.id) || record == null || record.entityHash == 0UL) return;

            ulong roomHash = SimSnapshotProjectionRules.RoomKey(room.id);
            _session._client.SendTakeDropRequest(roomHash, record.entityHash);
        }

        internal bool HandleClientReplicatedDropRequested(
            string itemId, bool isWeapon, int quantity, int variant, float condition, Vector3 worldPos)
        {
            if (_session._config == null || _session._config.IsHost || _session._client == null || !_session._client.IsJoined) return false;
            ulong roomHash = _session.CurrentRoomHash();
            if (roomHash == 0UL) return false;

            Vector2 worldPx = WorldCoordinates.UnityToPixel(worldPos);
            return _session._client.SendDropItemRequest(
                roomHash, itemId, isWeapon, quantity, variant, condition, worldPx.x, worldPx.y);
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
        internal void RequestReplacementDrop(in SimGrantItem grant)
        {
            if (_session._client == null || !_session._client.IsJoined || string.IsNullOrEmpty(grant.ItemId)) return;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            ulong roomHash = _session.CurrentRoomHash();
            if (roomHash == 0UL) return;

            Vector2 worldPx = WorldCoordinates.UnityToPixel(player.transform.localPosition);
            _session._client.SendDropItemRequest(roomHash, grant.ItemId, grant.IsWeapon,
                Math.Max(1, grant.Quantity), grant.Variant, grant.Condition, worldPx.x, worldPx.y);
        }

        internal void ApplyGrantedItem(in SimGrantItem grant)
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
                _session._lootGrantsRefused++;
                RequestReplacementDrop(in grant);
                return;
            }

            _session._lootGrantsApplied++;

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

        internal void ApplyHostLandTransition(in SimLandTransition tx)
        {
            _session.CurrentMap();
            if (_session._mapBridge == null || string.IsNullOrEmpty(tx.LandId)) return;

            CampaignManager campaign = CampaignManager.Current;
            if (campaign != null)
            {
                LandRuntimeState state = campaign.LandStates.Get(tx.LandId);
                state.landStage = tx.LandStage;
                state.visited = tx.LandVisited;
                campaign.RestoreLandAndMission(tx.LandId, null);
            }
            _session.World.MarkLandRepairPending();

            _session._predictionHistory.Clear();
            _session._declaredTransitionRoomId = null;
            _session._interest.Invalidate();
            _session._interestRetries = 0;

            Vector3Int? entry = tx.HasEntryCoord
                ? new Vector3Int(tx.EntryX, tx.EntryY, tx.EntryZ)
                : (Vector3Int?)null;

            // Stage the host's procedural launch on the local provider BEFORE the transition builds.
            // The build reads the provider's pending request, so this has to land first; doing it
            // after the coroutine started would race the build and produce the old behaviour — the
            // client rolling a seed of its own in the host's land.
            if (tx.HasProceduralLaunch && _session._mapBridge != null)
            {
                _session._mapBridge.ApplyRemoteProceduralLaunchRequest(
                    new PFE.ModAPI.ProceduralLandLaunchRequest
                    {
                        LandId = tx.LandId,
                        Seed = tx.ProceduralSeed,
                        Biome = tx.ProceduralBiome,
                        Settings = PFE.ModAPI.ProceduralLaunchSettings.Decode(tx.ProceduralSettings),
                    });
            }

            // Build at the host's difficulty, not ours. Passing it explicitly (rather than setting a
            // field the build might read later) is what makes the rule true even if two transitions
            // overlap: the value travels with the call.
            PFE.Systems.Map.Serialization.SaveManager.SuppressCheckpointSave = true;
            _session._mapBridge.StartCoroutine(
                _session._mapBridge.PerformLandTransition(tx.LandId, entry, tx.RunDifficulty));
        }

        internal void HandleHostLandExpanded(string landId, Vector2Int triggerPos, Vector2Int minBounds, Vector2Int maxBounds)
        {
            if (_session._config == null || !_session._config.IsHost || _session._host == null) return;
            _session._host.BroadcastLandExpansion(new SimLandExpansion
            {
                LandId = landId,
                TriggerX = triggerPos.x,
                TriggerY = triggerPos.y,
                MinX = minBounds.x,
                MinY = minBounds.y,
                MaxX = maxBounds.x,
                MaxY = maxBounds.y,
            });
            _session.World.NotifyHostWorldDirty();
        }

        internal void HandleHostLandTransitionStarted(string targetLand, Vector3Int? entry)
        {
            if (_session._config == null || !_session._config.IsHost || _session._host == null || string.IsNullOrEmpty(targetLand)) return;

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

            _session._hostBackgroundRooms.Clear();

            // The launch the host is about to build from, frozen a moment ago in
            // MapBridge.PerformLandTransition. Null for an authored land, which is most of them.
            //
            // This is what makes a procedural land the same land on both machines: without it the
            // client received a land id and nothing else, rolled its own clock-seeded RNG and built
            // an unrelated dungeon behind the same name.
            PFE.ModAPI.ProceduralLandLaunchRequest launch = _session._mapBridge != null
                ? _session._mapBridge.GetFrozenProceduralLaunchRequest(targetLand)
                : null;

            _session._host.BroadcastLandTransition(new SimLandTransition
            {
                LandId = targetLand,
                WorldSeed = _session._worldSeed != null ? _session._worldSeed.Value : 0UL,
                LandStage = landStage,
                LandVisited = landVisited,
                LandMbaseVisited = landMbaseVisited,
                HasEntryCoord = entry.HasValue,
                EntryX = entry.HasValue ? entry.Value.x : 0,
                EntryY = entry.HasValue ? entry.Value.y : 0,
                EntryZ = entry.HasValue ? entry.Value.z : 0,
                // The host's own param3, resolved here because the announcement goes out before the
                // build. Same helper the build uses, so the number sent is the number built.
                RunDifficulty = PFE.Systems.Map.LandSessionService.ResolveRunDifficulty(
                    campaign, MapBridge.LocalPlayerLevel),
                HasProceduralLaunch = launch != null,
                // Resolved, not "a seed to resolve": the freeze already wrote the build's seed back
                // into this request, so a client that builds from these fields builds this land.
                ProceduralSeed = launch != null && launch.Seed.HasValue ? launch.Seed.Value : 0u,
                ProceduralBiome = launch != null ? launch.Biome ?? string.Empty : string.Empty,
                ProceduralSettings = launch != null
                    ? PFE.ModAPI.ProceduralLaunchSettings.Encode(launch.Settings)
                    : string.Empty,
            });
        }
    }
}
