using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.Content;
using PFE.Sim.State;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using UnityEngine;
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Systems.Replication
{
    /// <summary>
    /// Build a client-side unit from a host unit record whose hash the client has never seen.
    ///
    /// <para><b>Why this exists.</b> The client generates the same deterministic world as the host,
    /// so authored room NPCs already exist locally with the same ids. A dynamic host spawn — a
    /// robocell robot ejected by <c>robocellActivate()</c>, a Boss Dron child, Thunder Head's
    /// turret swarm — is not authored in the room template: the host creates it at runtime and
    /// tells every client about it through the next snapshot. The mirror's old "match by hash or
    /// skip" rule therefore dropped exactly those units as <c>noUnit</c>.</para>
    ///
    /// <para><b>Identity is the host's hash, never a local mint.</b> The new <see cref="RoomInstance"/>
    /// record is pre-registered with <c>new EntityId(state.EntityHash, ...)</c> BEFORE the spawner
    /// refreshes; <c>RoomUnitSpawner.Spawn</c>'s idempotent registration then finds the host id and
    /// stamps it onto the controller, so the next snapshot resolves the mirror entry and the local
    /// unit-id set agrees with the host's.</para>
    /// </summary>
    public static class ReplicatedUnitSpawner
    {
        public const string ReplicatedIdPrefix = "replicated:";

        public static bool TrySpawn(
            RoomInstance room, in SimUnitState state, out UnitController unit, out string reason)
        {
            unit = null;
            reason = "none";

            if (room == null) { reason = "no live room"; return false; }
            if (state.EntityHash == 0UL) { reason = "zero entity hash"; return false; }
            if (state.DefinitionId == ContentInternTable.Uninterned)
            {
                reason = "record carries no interned definition";
                return false;
            }

            // A dead record names a body that is already gone on the host; spawning it alive here
            // and killing it the same frame would only flicker a corpse with no authoritative id.
            if (state.IsDead) { reason = "record is already dead"; return false; }

            string contentId = ContentInternContext.Units.GetContentId(state.DefinitionId);
            if (string.IsNullOrEmpty(contentId))
            {
                reason = "definition key " + state.DefinitionId + " is not in this build's unit table";
                return false;
            }

            if (!ResourcesUnitDefinitionProvider.Shared.TryGetUnit(contentId, out UnitDefinition definition)
                || definition == null)
            {
                reason = "no UnitDefinition for '" + contentId + "'";
                return false;
            }

            RoomVisualController controller = RoomVisualController.FindForRoom(room);
            if (controller == null) { reason = "room has no live visual controller"; return false; }

            float health = state.HasRuntimeHealth && state.MaxHealth > 0f
                ? state.MaxHealth
                : definition.health;

            var instance = new UnitInstance
            {
                entityId = string.Empty,
                unitId = contentId,
                unitType = contentId,
                position = new Vector2(state.Px, state.Py),
                facingDirection = state.FacingDirection == 0 ? 1 : state.FacingDirection,
                isDead = false,
                maxHealth = health,
                currentHealth = state.HasRuntimeHealth && state.Health > 0f ? state.Health : health,
                hasRuntimeHealth = state.HasRuntimeHealth,
                controllerId = string.Empty,
                attributes = new List<MapObjectAttributeData>(),
                digger = state.Digger > 0 ? state.Digger : 0,
            };

            if (state.Faction >= 0 && state.Faction <= 100)
            {
                instance.fraction = (FactionType)state.Faction;
            }

            var hostId = new EntityId(state.EntityHash, ReplicatedIdPrefix + state.EntityHash.ToString("X16"));
            if (!RuntimeEntityIdContext.TryRegister(instance, hostId))
            {
                reason = "host hash refused by the local entity registry";
                return false;
            }

            Vector3 worldPosition = controller.RoomPixelToWorld(instance.position);
            if (!controller.SpawnUnitNow(instance, worldPosition))
            {
                RuntimeEntityIdContext.Unregister(instance);
                reason = "RoomVisualController.SpawnUnitNow refused";
                return false;
            }

            if (!controller.TryGetSpawnedUnit(instance, out GameObject spawned) || spawned == null)
            {
                reason = "spawned GameObject missing";
                return false;
            }

            unit = spawned.GetComponent<UnitController>();
            if (unit == null)
            {
                reason = "spawned object has no UnitController";
                return false;
            }

            return true;
        }
    }
}
