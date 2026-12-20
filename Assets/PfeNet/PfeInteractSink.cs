using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Interaction;
using PFE.Systems.Loot;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Security;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The view-layer <see cref="ISimInteractSink"/> — the host-side executor of a peer's admitted
    /// "open this container" edge. Closes the loop the command uplink opened: the client's press
    /// arrives as a <see cref="SimInteractRequest"/>, and THIS class resolves it against the live host
    /// world and runs the one authoritative open, so both machines spill the same chest exactly once.
    ///
    /// <para><b>Why every guard is resolved here and not in the pure layer.</b> The admission ORDER is
    /// pure (<see cref="SimHostInteractRules"/>) but each input needs the host's scene: the room table
    /// (a live <c>LandMap</c>), the peer's simulated body (its motor's current room), the object's
    /// <c>spawnIndex</c> scan, and the lock profile. This class gathers the bools; the rule decides.
    /// The applied/refused counters are the readback that separates "the peer never pressed" from
    /// "the host never ran it" — a sink that silently drops everything looks like a healthy session
    /// with a broken E key.</para>
    ///
    /// <para><b>Authority direction.</b> The open runs on the host's world state with the PEER's own
    /// body as the acting user (see <see cref="ContainerPropPresenter.InteractHost"/>): once that peer
    /// has announced a loadout the host has a real <c>CharacterStats</c> for them, so the lock, trap and
    /// perk-dependent branches roll against the character who actually pressed the key. Before the
    /// loadout kind existed this passed no user at all and every one of those branches silently fell
    /// back to the unknown-actor defaults — recorded then as a slice-1 gap, closed here. A peer who
    /// never announces still gets the old behaviour, because inventing a user would let one player's
    /// skills act for another.</para>
    /// </summary>
    public sealed class PfeInteractSink : ISimInteractSink
    {
        private readonly Func<ulong, RoomInstance> _roomByHash;
        private readonly Func<byte, PfeRemoteBody> _bodyBySlot;
        private readonly Func<IEnumerable<PfeRemoteBody>> _allBodies;

        public PfeInteractSink(Func<ulong, RoomInstance> roomByHash, Func<byte, PfeRemoteBody> bodyBySlot)
            : this(roomByHash, bodyBySlot, null)
        {
        }

        public PfeInteractSink(Func<ulong, RoomInstance> roomByHash, Func<byte, PfeRemoteBody> bodyBySlot,
            Func<IEnumerable<PfeRemoteBody>> allBodies)
        {
            _roomByHash = roomByHash ?? throw new ArgumentNullException(nameof(roomByHash));
            _bodyBySlot = bodyBySlot ?? throw new ArgumentNullException(nameof(bodyBySlot));
            _allBodies = allBodies;
        }

        /// <summary>How many admitted edges became authoritative opens.</summary>
        public int AppliedOpens { get; private set; }

        /// <summary>How many edges a guard refused. Non-zero with a healthy command counter means the
        /// host is seeing presses and declining them — read <see cref="LastRefusal"/>.</summary>
        public int RefusedOpens { get; private set; }

        /// <summary>How many admitted edges became authoritative door toggles (the door half of the
        /// interact uplink). The readback that separates "the peer pressed E on a door" from "the
        /// host never ran it".</summary>
        public int AppliedDoorToggles { get; private set; }

        /// <summary>How many door edges the admission gate refused — read <see cref="LastRefusal"/>
        /// for the first broken link.</summary>
        public int RefusedDoorToggles { get; private set; }

        /// <summary>The first broken link of the most recent refusal, in operator words.</summary>
        public string LastRefusal { get; private set; } = "none";

        /// <summary>Optional host lookup for unit-target interact requests (traders/npcs), keyed by
        /// <c>EntityId.Hash</c>. Set by the session after construction so the pinned constructor shape
        /// stays unchanged.</summary>
        public Func<ulong, UnitController> UnitLookup { get; set; }

        /// <summary>How many intermediately-admitted non-door world object interacts ran (terminals,
        /// buttons, script triggers).</summary>
        public int AppliedWorldInteracts { get; private set; }

        /// <summary>How many non-door world object requests the admission gate refused.</summary>
        public int RefusedWorldInteracts { get; private set; }

        /// <summary>How many unit-target interacts ran (traders/npcs).</summary>
        public int AppliedUnitInteracts { get; private set; }

        /// <summary>How many unit-target interacts the admission gate refused.</summary>
        public int RefusedUnitInteracts { get; private set; }

        public void Apply(uint peerId, byte slot, in SimInteractRequest request)
        {
            if (request.IsWorldUnit)
            {
                ApplyUnit(peerId, slot, in request);
                return;
            }

            RoomInstance room = _roomByHash(request.RoomHash);
            PfeRemoteBody body = _bodyBySlot(slot);

            bool roomFound = room != null;
            bool bodyFound = body != null && body.IsSimulated;
            // The peer must be standing in the room it asks the host to loot: a body in another room
            // naming this hash is asking the host to empty a chest across the map.
            bool peerInRoom = bodyFound && ReferenceEquals(body.Room, room);

            ObjectInstance obj = roomFound ? FindBySpawnIndex(room, request.ObjectIndex) : null;
            bool objectFound = obj != null;

            // The container test reads the object's own data through the same rule the presenter
            // caches — `cont` resolved placement-first then definition — so the sink and the presenter
            // cannot disagree about what a container is.
            string cont = objectFound
                ? ContainerRule.ResolveCont(
                    obj.GetAttribute("cont", null),
                    obj.definition != null ? obj.definition.containerId : null)
                : null;
            bool isContainer = objectFound && ContainerRule.IsContainer(cont);
            bool alreadyLooted = objectFound
                && obj.runtimeState != null
                && obj.runtimeState.lootState > 0;
            bool locked = objectFound && SecurityGate.IsLocked(obj, room);

            // An interact edge names an OBJECT, not a verb: the same press that opens a chest also
            // toggles a door. Container first (the slice-1 path); when the object is a door box, the
            // door admission gate decides; any other interactable world object (terminal, button,
            // script trigger) runs through the non-door admission gate.
            if (!isContainer)
            {
                if (!objectFound || obj.IsDoorBox())
                {
                    ApplyDoor(peerId, slot, request, room, body, roomFound, bodyFound,
                        peerInRoom: bodyFound && ReferenceEquals(body.Room, room),
                        obj, objectFound, locked);
                }
                else
                {
                    ApplyWorldObject(peerId, slot, request, room, body, roomFound, bodyFound,
                        peerInRoom, obj, objectFound, locked);
                }
                return;
            }

            ContainerPropPresenter presenter = null;
            bool presenterFound = objectFound
                && ContainerPropPresenter.TryGetPresenter(obj, out presenter);

            SimHostInteractVerdict verdict = SimHostInteractRules.Admit(
                roomFound, bodyFound, peerInRoom, objectFound,
                isContainer, alreadyLooted, locked, presenterFound);

            if (verdict != SimHostInteractVerdict.Admit)
            {
                RefusedOpens++;
                LastRefusal = SimHostInteractRules.Describe(verdict) +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            if (!HasObjectInteractionLineOfSight(room, body, obj, null))
            {
                RefusedOpens++;
                LastRefusal = "open: blocked by wall or closed door" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            bool applied;
            using (SimAuthorityContext.EnterRemoteActorInteract())
            {
                applied = presenter.InteractHost(RemoteActorFor(body));
            }

            if (applied)
            {
                AppliedOpens++;
                LastRefusal = "none";
            }
            else
            {
                // The presenter's own Admits re-check refused — the chest was opened between the
                // admission read and the call. Counted as a refusal so applied+refused still sums to
                // every admitted edge.
                RefusedOpens++;
                LastRefusal = "already looted (presenter recheck)" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
            }
        }

        private void ApplyDoor(uint peerId, byte slot, in SimInteractRequest request,
            RoomInstance room, PfeRemoteBody body,
            bool roomFound, bool bodyFound, bool peerInRoom,
            ObjectInstance obj, bool objectFound, bool locked)
        {
            bool isDoor = objectFound && obj != null && obj.IsDoorBox();

            DoorPropPresenter door = null;
            bool presenterFound = objectFound
                && DoorPropPresenter.TryGetPresenter(obj, out door);
            bool isCheckpoint = presenterFound && door != null && door.IsCheckpoint;

            SimHostDoorVerdict verdict = SimHostDoorRules.Admit(
                roomFound, bodyFound, peerInRoom, objectFound,
                isDoor, locked, presenterFound, isCheckpoint);

            if (verdict != SimHostDoorVerdict.Admit)
            {
                RefusedDoorToggles++;
                LastRefusal = "door: " + SimHostDoorRules.Describe(verdict) +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            if (!HasObjectInteractionLineOfSight(room, body, obj, door))
            {
                RefusedDoorToggles++;
                LastRefusal = "door: blocked by wall or closed door" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            bool applied;
            using (SimAuthorityContext.EnterRemoteActorInteract())
            {
                applied = door.InteractHost(RemoteActorFor(body));
            }

            if (applied)
            {
                AppliedDoorToggles++;
                LastRefusal = "none";
            }
            else
            {
                // The presenter's own re-check refused — the door was toggled between the admission
                // read and the call. Counted as a refusal so applied+refused still sums to every
                // admitted door edge.
                RefusedDoorToggles++;
                LastRefusal = "door: toggle refused by presenter recheck" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
            }
        }

        private void ApplyWorldObject(uint peerId, byte slot, in SimInteractRequest request,
            RoomInstance room, PfeRemoteBody body,
            bool roomFound, bool bodyFound, bool peerInRoom,
            ObjectInstance obj, bool objectFound, bool locked)
        {
            DoorPropPresenter door = null;
            bool presenterFound = objectFound && DoorPropPresenter.TryGetPresenter(obj, out door);
            bool isInteractable = presenterFound && door != null && door.IsInteractableDoor;

            SimHostWorldInteractVerdict verdict = SimHostWorldInteractRules.Admit(
                roomFound, bodyFound, peerInRoom, objectFound,
                isInteractable, locked, presenterFound);

            if (verdict != SimHostWorldInteractVerdict.Admit)
            {
                RefusedWorldInteracts++;
                LastRefusal = "world: " + SimHostWorldInteractRules.Describe(verdict) +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            if (!HasObjectInteractionLineOfSight(room, body, obj, door))
            {
                RefusedWorldInteracts++;
                LastRefusal = "world: blocked by wall or closed door" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
                return;
            }

            bool applied;
            using (SimAuthorityContext.EnterRemoteActorInteract())
            {
                applied = door.InteractHost(RemoteActorFor(body));
            }

            if (applied)
            {
                AppliedWorldInteracts++;
                LastRefusal = "none";
            }
            else
            {
                RefusedWorldInteracts++;
                LastRefusal = "world: presenter refused" +
                              " (room 0x" + request.RoomHash.ToString("X16") +
                              ", object " + request.ObjectIndex + ", peer " + peerId + ")";
            }
        }

        private void ApplyUnit(uint peerId, byte slot, in SimInteractRequest request)
        {
            PfeRemoteBody body = _bodyBySlot(slot);
            bool bodyFound = body != null && body.IsSimulated && body.Unit != null;

            UnitController unit = bodyFound && UnitLookup != null ? UnitLookup(request.EntityHash) : null;
            bool targetFound = unit != null;

            GameObject actor = bodyFound ? body.Unit.gameObject : null;
            IInteractable interactable = targetFound
                ? (unit.GetComponent<IInteractable>() ?? unit.GetComponentInChildren<IInteractable>())
                : null;

            bool targetInRoom = bodyFound && targetFound
                && ReferenceEquals(unit.Room, body.Room);
            bool withinReach = bodyFound && targetFound
                && Vector2.Distance(unit.transform.position, body.Unit.transform.position)
                   <= WorldConstants.ACTION_REACH;
            bool targetAdmits = targetFound && interactable != null && interactable.CanInteract(actor);

            SimHostUnitInteractVerdict verdict = SimHostUnitInteractRules.Admit(
                bodyFound, targetFound, targetInRoom, withinReach, targetAdmits);

            if (verdict != SimHostUnitInteractVerdict.Admit)
            {
                RefusedUnitInteracts++;
                LastRefusal = "unit: " + SimHostUnitInteractRules.Describe(verdict) +
                              " (unit 0x" + request.EntityHash.ToString("X16") +
                              ", peer " + peerId + ")";
                return;
            }

            if (bodyFound && targetFound && body.Room != null
                && !HasUnitInteractionLineOfSight(body.Room, body, unit))
            {
                RefusedUnitInteracts++;
                LastRefusal = "unit: blocked by wall or closed door" +
                              " (unit 0x" + request.EntityHash.ToString("X16") +
                              ", peer " + peerId + ")";
                return;
            }

            using (SimAuthorityContext.EnterRemoteActorInteract())
            {
                interactable.Interact(actor);
            }
            AppliedUnitInteracts++;
            LastRefusal = "none";
        }

        private static bool HasObjectInteractionLineOfSight(
            RoomInstance room, PfeRemoteBody body, ObjectInstance obj, DoorPropPresenter door)
        {
            if (body == null || body.Unit == null || room == null || room.tiles == null || obj == null)
            {
                return true;
            }

            UnitController unit = body.Unit;
            ITileQueryService query = ResolveHostTileQuery(unit, room);
            if (query == null)
            {
                return true;
            }

            Vector2 ownerFeetPx = new Vector2(unit.transform.position.x, unit.FeetWorldY)
                                  * TileQueryConstants.UnitToPixel;
            float bodyHeight = unit.Stats != null && unit.Stats.Height > 0f ? unit.Stats.Height : 0.7f;
            float bodyHeightPx = bodyHeight * TileQueryConstants.UnitToPixel;

            Vector2 sizePx = obj.GetApproximatePixelSize();
            Vector2 targetCentrePx = obj.position + query.OriginPixel
                                     + new Vector2(0f, sizePx.y * 0.5f);

            bool exemptDoorCells = door != null && obj.IsDoorBox();
            int txMin = 0, txMax = -1, tyMin = 0, tyMax = -1;
            if (exemptDoorCells)
            {
                door.GetCoveredTileRange(out txMin, out txMax, out tyMin, out tyMax);
            }

            return !MeleeLineOfSightMath.IsInteractionBlocked(
                ownerFeetPx, bodyHeightPx, targetCentrePx,
                px => IsInteractionBlockingAtPx(query, px, exemptDoorCells, txMin, txMax, tyMin, tyMax));
        }

        private static bool HasUnitInteractionLineOfSight(
            RoomInstance room, PfeRemoteBody body, UnitController target)
        {
            if (body == null || body.Unit == null || target == null || room == null || room.tiles == null)
            {
                return true;
            }

            UnitController unit = body.Unit;
            ITileQueryService query = ResolveHostTileQuery(unit, room);
            if (query == null)
            {
                return true;
            }

            Vector2 ownerFeetPx = new Vector2(unit.transform.position.x, unit.FeetWorldY)
                                  * TileQueryConstants.UnitToPixel;
            float bodyHeight = unit.Stats != null && unit.Stats.Height > 0f ? unit.Stats.Height : 0.7f;
            float bodyHeightPx = bodyHeight * TileQueryConstants.UnitToPixel;

            float targetHeight = target.Stats != null && target.Stats.Height > 0f ? target.Stats.Height : 0.7f;
            Vector2 targetCentrePx = new Vector2(
                target.transform.position.x, target.FeetWorldY + targetHeight * 0.5f)
                * TileQueryConstants.UnitToPixel;

            return !MeleeLineOfSightMath.IsInteractionBlocked(
                ownerFeetPx, bodyHeightPx, targetCentrePx,
                px => IsInteractionBlockingAtPx(query, px, false, 0, -1, 0, -1));
        }

        private static ITileQueryService ResolveHostTileQuery(UnitController unit, RoomInstance room)
        {
            ITileQueryService query = unit != null ? unit.TileQuery : null;
            if (query != null && ReferenceEquals(query.Room, room))
            {
                return query;
            }

            return new UnifiedTileQueryService(room);
        }

        private static bool IsInteractionBlockingAtPx(
            ITileQueryService query, Vector2 worldPx,
            bool exemptDoorCells, int txMin, int txMax, int tyMin, int tyMax)
        {
            Vector2 localPx = worldPx - query.OriginPixel;
            Vector2Int coord = WorldCoordinates.PixelToTile(localPx);

            if (query.ClassifySurface(coord) != SurfaceKind.Solid)
            {
                return false;
            }

            TileData tile = query.Room.GetTileAtCoord(coord);
            if (tile == null || !ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                    coord.x, coord.y, tile.HeightScale, localPx))
            {
                return false;
            }

            if (exemptDoorCells && tile.doorOcclusion != TileData.NoDoorOcclusion
                && coord.x >= txMin && coord.x <= txMax && coord.y >= tyMin && coord.y <= tyMax)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// The GameObject whose sheet the lock/trap roll should read for this peer — their body once a
        /// loadout has given it a <c>CharacterStats</c>, otherwise null.
        ///
        /// <para><b>Null is a real answer, not a placeholder.</b> A peer who has never announced a
        /// loadout has no sheet on this machine, and <c>SecurityRuntime.ReadActor(null)</c> resolves
        /// AS3's unknown-actor defaults. Passing some other player's body instead would make one
        /// player's lockpicking skill open another player's doors — the exact substitution the
        /// original comment refused to make.</para>
        /// </summary>
        private static GameObject RemoteActorFor(PfeRemoteBody body)
        {
            if (body == null || !body.HasCharacterSheet) return null;
            return body.Unit != null ? body.Unit.gameObject : null;
        }

        /// <summary>How many peer revive presses became an authoritative revive.</summary>
        public int AppliedRevives { get; private set; }

        /// <summary>How many peer revive presses the host declined — nothing downed at the caller's
        /// feet, or the target's Debt forbade it.</summary>
        public int RefusedRevives { get; private set; }

        /// <summary>
        /// The host-side half of a peer's revive press: pick up whichever downed player is standing —
        /// lying — at that peer's feet.
        ///
        /// <para><b>Why "at their feet" and not a target id.</b> A revive names a person, and a person is
        /// not addressable on the interact uplink (no room hash, no spawn index). Proximity is also the
        /// rule the cursor already applies on the host's own screen — <c>ACTION_REACH</c> — so both
        /// directions of the verb measure the same distance.</para>
        ///
        /// <para><b>The acting body must be simulated here.</b> A press from a peer whose body this host
        /// never built is a press from nowhere: there is no position to measure from, and reviving from
        /// it would let a player who has not finished joining pick up a teammate across the map.</para>
        /// </summary>
        public void ApplyRevive(uint peerId, byte slot)
        {
            PfeRemoteBody body = _bodyBySlot(slot);
            if (body == null || !body.IsSimulated || body.Unit == null)
            {
                RefusedRevives++;
                LastRefusal = "revive: no simulated body for slot " + slot + " (peer " + peerId + ")";
                return;
            }

            // A body on the floor cannot pick a teammate up: the local player's input is disabled
            // while downed, and a peer's stale edge must not slip past the same rule.
            if (body.IsDowned || !body.Unit.IsAlive)
            {
                RefusedRevives++;
                LastRefusal = "revive: slot " + slot + " is downed or dead (peer " + peerId + ")";
                return;
            }

            if (!FindDownedPlayerNear(body, out ReviveTarget target))
            {
                RefusedRevives++;
                LastRefusal = "revive: nothing downed within reach of slot " + slot + " (peer " + peerId + ")";
                return;
            }

            bool revived = target.Local != null
                ? target.Local.TryRevive()
                : target.Remote != null && target.Remote.TryRevive();

            if (revived)
            {
                AppliedRevives++;
                LastRefusal = "none";
                return;
            }

            RefusedRevives++;
            LastRefusal = "revive: the target refused (carrying a Debt, or no longer downed)";
        }

        /// <summary>One candidate's concrete handle: the host player or a simulated peer body.</summary>
        private readonly struct ReviveTarget
        {
            public ReviveTarget(PFE.Entities.Player.PlayerController local, PfeRemoteBody remote)
            {
                Local = local;
                Remote = remote;
            }

            public PFE.Entities.Player.PlayerController Local { get; }
            public PfeRemoteBody Remote { get; }
        }

        /// <summary>
        /// The revivable teammate nearest <paramref name="from"/>, within <c>ACTION_REACH</c>.
        ///
        /// <para><b>Every rescuer uses the same proximity rule.</b> The local host player and every
        /// simulated peer body are candidates, so a host can pick up a peer, a peer can pick up the
        /// host, and one peer can pick up another. The acting body's own slot is excluded: a downed
        /// body must never revive itself. The nearest-candidate arithmetic itself lives in
        /// <see cref="SimReviveTargetRules"/> so the pure layer can be executed offline.</para>
        /// </summary>
        private bool FindDownedPlayerNear(PfeRemoteBody actingBody, out ReviveTarget target)
        {
            target = default;
            if (actingBody == null || actingBody.Unit == null) return false;

            RoomInstance actingRoom = actingBody.Room;
            if (actingRoom == null) return false;

            Vector3 from = actingBody.Unit.transform.position;
            var candidates = new List<SimReviveCandidate>(8);
            var targets = new List<ReviveTarget>(8);

            PFE.Entities.Player.PlayerController player = MapBridge.LocalPlayer;
            if (player != null && player.transform != null)
            {
                RoomInstance candidateRoom = player.CurrentRoom ?? player.Room;
                if (ReferenceEquals(candidateRoom, actingBody.Room))
                {
                    Vector3 p = player.transform.position;
                    candidates.Add(new SimReviveCandidate(p.x, p.y, player.IsDowned && !player.HasDebt));
                    targets.Add(new ReviveTarget(player, null));
                }
            }

            var bodies = new List<PfeRemoteBody>(8);
            foreach (PfeRemoteBody body in EnumerateBodies())
            {
                if (body == null || !body.IsSimulated || body.Unit == null) continue;
                if (body.Slot == actingBody.Slot) continue;
                RoomInstance candidateRoom = body.Room;
                if (!ReferenceEquals(candidateRoom, actingBody.Room)) continue;
                bodies.Add(body);
            }
            bodies.Sort((a, b) => a.Slot.CompareTo(b.Slot));

            for (int i = 0; i < bodies.Count; i++)
            {
                PfeRemoteBody body = bodies[i];
                Vector3 p = body.Unit.transform.position;
                candidates.Add(new SimReviveCandidate(p.x, p.y, body.IsDowned && !body.HasDebt));
                targets.Add(new ReviveTarget(null, body));
            }

            int index = SimReviveTargetRules.FindNearest(
                from.x, from.y, candidates.ToArray(), WorldConstants.ACTION_REACH);
            if (index < 0)
            {
                target = default;
                return false;
            }

            target = targets[index];
            return true;
        }

        private IEnumerable<PfeRemoteBody> EnumerateBodies()
        {
            if (_allBodies != null) return _allBodies();

            // Fallback for the two-argument constructor: byte slots are bounded, so a slot walk is a
            // complete enumeration with no extra session seam.
            return EnumerateBodiesBySlot();
        }

        private IEnumerable<PfeRemoteBody> EnumerateBodiesBySlot()
        {
            for (int i = 0; i <= byte.MaxValue; i++)
            {
                PfeRemoteBody body = _bodyBySlot((byte)i);
                if (body != null) yield return body;
            }
        }

        private static ObjectInstance FindBySpawnIndex(RoomInstance room, int spawnIndex)
        {
            // List order is not stable (RemoveObject closes gaps), which is exactly why the wire
            // addresses containers by the stable population index instead.
            List<ObjectInstance> objects = room.objects;
            if (objects == null) return null;
            for (int i = 0; i < objects.Count; i++)
            {
                ObjectInstance candidate = objects[i];
                if (candidate != null && candidate.spawnIndex == spawnIndex) return candidate;
            }
            return null;
        }
    }
}
