using UnityEngine;
using System;
using System.Collections.Generic;
using PFE.Entities.Player;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Physics;

namespace PFE.Systems.Map.Streaming
{
    /// <summary>
    /// Manages room transitions when the player uses doors.
    /// Handles coordinate conversion, player repositioning, and camera transitions.
    /// From AS3: Room transition system (fe/land/Land.as lines 1800-2100)
    ///
    /// <para><b>Why the locating static survived thread E.</b> This component is placed IN the scene
    /// with inspector-serialized references (<c>landMap</c>, <c>streamingManager</c>,
    /// <c>visualController</c>), which a container-created copy could not carry; its consumers are
    /// physics callbacks (<see cref="DoorTrigger"/>), per-unit components
    /// (<c>TilePhysicsController</c>), AddComponent-built presenters and a boot-order lint that pins
    /// the lazy <c>FindFirstObjectByType</c> resolution (<c>MapBridgeBootOrderLintTests</c>) —
    /// "the manager may not exist yet" is a designed state, not an accident. Thread E's other
    /// migrations hand instances down where a container can reach; this one cannot be reached, and
    /// <see cref="Instance"/> is its documented seam, the same pattern
    /// <c>CampaignManager.Current</c>'s doc cites as the project's answer for scene components.
    /// </para>
    /// </summary>
    public class RoomTransitionManager : MonoBehaviour, IRoomLayerTransition, PFE.Systems.Map.Actions.IProbRoomHost
    {
        private static RoomTransitionManager _instance;
        public static RoomTransitionManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = FindFirstObjectByType<RoomTransitionManager>();
                }
                return _instance;
            }
        }

        [Header("References")]
        [Tooltip("The LandMap containing all rooms")]
        [SerializeField] private LandMap landMap;

        [Tooltip("The RoomStreamingManager for activating/deactivating rooms")]
        [SerializeField] private RoomStreamingManager streamingManager;

        [Tooltip("The RoomVisualController for re-rendering rooms on transition")]
        [SerializeField] private RoomVisualController visualController;

        [Header("Transition Settings")]
        [Tooltip("Duration of room transition in seconds")]
        [SerializeField] private float transitionDuration = 0.3f;

        [Tooltip("Offset from door when spawning player in new room")]
        [SerializeField] private float spawnOffset = 1f;

        // Events
        public event Action<RoomInstance, RoomInstance> OnRoomTransitionStart;
        public event Action<RoomInstance, RoomInstance> OnRoomTransitionComplete;

        private bool isTransitioning = false;
        private float transitionStartTime;

        /// <summary>
        /// Cells whose opposite layer has already been reported as missing, so a player leaning on the
        /// interact key gets one explanation rather than one per press.
        ///
        /// <para>Keyed on the coordinate that was <i>wanted</i>, not the cell the player stood in. A banded
        /// land has several doors per cell (one per direction), so keying on the cell would let the first
        /// missing direction silence the report for every other one — including the one that is actually
        /// broken.</para>
        /// </summary>
        private readonly HashSet<Vector3Int> _reportedMissingLayers = new HashSet<Vector3Int>();

        /// <summary>
        /// AS3's <c>loc_t</c>: a short lock after a band step, so the door the player arrives on cannot
        /// immediately fire back.
        ///
        /// <para><b>Why a banded land needs this and a two-layer flip barely did.</b> Every portal is a
        /// <i>pair</i> of doors — one per band, with opposite <c>zstep</c> — and they share a tile. Without a
        /// lock, holding interact walks the whole stack in a second: arrive on band 1, the band-1 door is
        /// still under the player and still says <c>-1</c>, and <c>ComeInAction</c> re-fires on the next
        /// interaction tick. The comment on <see cref="ToggleLayer"/> already said the lock "belongs with the
        /// interaction timer"; this is that timer, and it is checked in <see cref="CanStepLayer"/> so a
        /// refused step costs nothing.</para>
        /// </summary>
        private const float LayerStepLockSeconds = 0.6f;

        private float _layerStepLockUntil = float.NegativeInfinity;

        #region Initialization

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
        }

        private void Start()
        {
            if (visualController == null)
            {
                visualController = FindFirstObjectByType<RoomVisualController>();
            }

            if (streamingManager == null)
            {
                streamingManager = FindFirstObjectByType<RoomStreamingManager>();
            }
        }

        #endregion

        #region Public API

        /// <summary>
        /// Set the LandMap reference (call this if not set in Inspector).
        /// </summary>
        public void SetLandMap(LandMap map)
        {
            landMap = map;
        }

        /// <summary>
        /// Set the RoomVisualController.
        /// </summary>
        public void SetVisualController(RoomVisualController controller)
        {
            visualController = controller;
        }

        /// <summary>
        /// Set the RoomStreamingManager reference.
        /// </summary>
        public void SetStreamingManager(RoomStreamingManager manager)
        {
            streamingManager = manager;
        }

        /// <summary>
        /// Transition to a new room through a door.
        /// </summary>
        /// <param name="door">The door being used</param>
        /// <param name="player">The player GameObject</param>
        public void TransitionThroughDoor(DoorInstance door, GameObject player)
        {
            if (isTransitioning || door == null || player == null || landMap == null)
            {
                Debug.LogWarning("RoomTransitionManager: Invalid transition request");
                return;
            }

            if (RefuseWhileHoldingTelekineticObject(player, "door"))
            {
                return;
            }

            if (!door.isActive)
            {
                Debug.LogWarning($"RoomTransitionManager: Door {door.doorIndex} is not active");
                return;
            }

            RoomInstance currentRoom = landMap.currentRoom;
            RoomInstance targetRoom = landMap.GetRoom(door.targetRoomPosition);

            if (targetRoom == null)
            {
                Debug.LogError($"RoomTransitionManager: Target room at {door.targetRoomPosition} does not exist");
                return;
            }

            StartCoroutine(PerformTransition(currentRoom, targetRoom, door, player));
        }

        /// <summary>
        /// Direct transition to a specific room (for debugging or teleportation).
        /// </summary>
        public void TransitionToRoom(Vector3Int roomPosition, GameObject player)
        {
            if (isTransitioning || player == null || landMap == null)
            {
                return;
            }

            RoomInstance currentRoom = landMap.currentRoom;
            RoomInstance targetRoom = landMap.GetRoom(roomPosition);

            if (targetRoom == null)
            {
                Debug.LogError($"RoomTransitionManager: Room at {roomPosition} does not exist");
                return;
            }

            // Find spawn point in target room (center in Unity units)
            Vector2 roomCenterPixels = new Vector2(
                (roomPosition.x + 0.5f) * WorldConstants.CellSizePixels.x,
                WorldCoordinates.LandRowToWorldPixelY(roomPosition.y) + 0.5f * WorldConstants.CellSizePixels.y
            );
            Vector3 spawnPos = WorldCoordinates.PixelToUnity(roomCenterPixels);
            spawnPos.z = player.transform.position.z;

            StartCoroutine(PerformTransition(currentRoom, targetRoom, null, player, spawnPos));
        }

        /// <summary>
        /// Transition to an adjacent room when crossing room boundaries.
        /// Port of AS3 Land.gotoLoc(1..4).
        /// 1 = Left, 2 = Right, 3 = Bottom, 4 = Top
        /// Returns true if a transition was started.
        /// </summary>
        public bool TransitionThroughEdge(int direction, GameObject player)
        {
            if (isTransitioning || player == null || landMap == null) return false;
            if (RefuseWhileHoldingTelekineticObject(player, "edge")) return false;

            RoomInstance current = landMap.currentRoom;
            if (current == null) return false;

            // AS3 gotoLoc reads a prob room's neighbours from the prob land's grid, which holds only
            // that one room, so a step off a prob room's edge always refuses (Land.as:1335-1350). The
            // port has no second grid, so the same rule is the predicate below. It is not optional:
            // a prob room's coordinate is the origin, so without this a player at the edge of one
            // would step into the real land's origin cell or its neighbour.
            if (!PFE.Systems.Map.Generation.ProbTransition.AdmitsGridStep(current)) return false;

            Vector3Int targetPos = current.landPosition;
            switch (direction)
            {
                case 1: targetPos.x -= 1; break; // Left
                case 2: targetPos.x += 1; break; // Right
                case 3: targetPos.y += 1; break; // Bottom (Y increases downward in LandMap grid)
                case 4: targetPos.y -= 1; break; // Top (Y decreases upward in LandMap grid)
                default: return false;
            }

            RoomInstance targetRoom = landMap.GetRoom(targetPos);
            if (targetRoom == null) return false;

            Vector3 spawnPos = ComputeEdgeSpawnPosition(direction, current, targetRoom, player.transform.position);

            StartCoroutine(PerformTransition(current, targetRoom, null, player, spawnPos));
            return true;
        }

        /// <summary>
        /// Whether the player can step to the opposite z layer of the cell they are in.
        /// See <see cref="IRoomLayerTransition"/>.
        ///
        /// <para><b>A missing opposite layer is reported, once per cell.</b> Refusing silently is the
        /// worst available behaviour: <c>ComeInAction</c> turns this into <c>Refused</c>, the door
        /// presenter returns without opening, and the player sees a Z door that does nothing at all —
        /// indistinguishable from a door whose script was never ported.</para>
        ///
        /// <para><b>There are two causes and they need different fixes</b>, so
        /// <see cref="ReportMissingOppositeLayer"/> names which one it is rather than asserting the rarer
        /// one. The <c>z = 1</c> layer of a cell comes from two different places in AS3: an authored room
        /// with <c>z="1"</c> (<c>Room.as:42-44</c>, story lands) and the cell's own
        /// <c>&lt;options back="…"&gt;</c> (<c>Land.as:392-406</c>, procedural lands). A stale import can
        /// only break the first — <c>room_0_0_1</c> is authored <c>z="1"</c> in <c>RoomsCamp.as:239</c> but
        /// an asset imported before <c>AS3ToUnityConverter</c> stopped hardcoding z still carries
        /// <c>fixedPosition z: 0</c>, so it collides with <c>room_0_0</c> and <c>LandMap.AddRoom</c> drops
        /// it. The second is a build-path bug, and no re-import can touch it.</para>
        /// </summary>
        public bool CanToggleLayer
        {
            get
            {
                if (isTransitioning || landMap == null || landMap.currentRoom == null)
                {
                    return false;
                }

                // A prob room has no opposite layer to step to: AS3 reads the toggle target from the
                // prob land's grid, which holds only this room (Land.as:1343-1350). Refusing here also
                // keeps the "no room occupies (x, y, 1)" warning below from firing for a cell the prob
                // room never claimed — it would name a real cell and blame a stale import for it.
                if (!PFE.Systems.Map.Generation.ProbTransition.AdmitsGridStep(landMap.currentRoom))
                {
                    return false;
                }

                Vector3Int here = landMap.currentRoom.landPosition;
                if (landMap.GetLayerToggleTarget(here) != null)
                {
                    return true;
                }

                ReportMissingOppositeLayer(landMap.currentRoom);
                return false;
            }
        }

        /// <summary>
        /// Whether the player can move <paramref name="delta"/> bands on the current cell.
        /// See <see cref="IRoomLayerTransition"/>.
        ///
        /// <para><b>Same guards as <see cref="CanToggleLayer"/>, one different lookup.</b> A prob room still
        /// refuses, and for the same reason: it is not on the land grid, so there is no band above it to
        /// find. What changes is the target — <see cref="LandMap.GetLayerStepTarget"/> instead of the
        /// AS3 flip — because <c>1 - z</c> cannot name a band in a stack deeper than two.</para>
        ///
        /// <para><b>The missing-band report is deliberately not <see cref="ReportMissingOppositeLayer"/>.</b>
        /// That message explains a two-layer cell and tells the reader to check `<options back>` on the room
        /// template, which is exactly wrong advice for a banded land: there, the interior is a room the
        /// provider registers on <c>z = 1..D-1</c>, and a missing band means the provider skipped one. See
        /// <see cref="ReportMissingLayer"/>.</para>
        /// </summary>
        public bool CanStepLayer(int delta)
        {
            if (delta == 0 || isTransitioning || landMap == null || landMap.currentRoom == null)
            {
                return false;
            }

            // The paired door under the player's feet must go quiet for a moment, or one held key walks
            // the entire stack. See LayerStepLockSeconds.
            if (Time.time < _layerStepLockUntil)
            {
                return false;
            }

            if (!PFE.Systems.Map.Generation.ProbTransition.AdmitsGridStep(landMap.currentRoom))
            {
                return false;
            }

            Vector3Int here = landMap.currentRoom.landPosition;
            if (landMap.GetLayerStepTarget(here, delta) != null)
            {
                return true;
            }

            ReportMissingLayer(here, delta);
            return false;
        }

        /// <summary>
        /// Name a band that a <c>zstep</c> door reached for and did not find, once per coordinate.
        ///
        /// <para><b>Why this is a separate message from <see cref="ReportMissingOppositeLayer"/>.</b> The two
        /// failures have nothing in common except the symptom. A two-layer cell with no interior is an
        /// <i>authoring</i> gap — the room template never declared `<options back>` — and re-importing
        /// cannot help. A banded land with a hole in its stack is a <i>provider</i> gap: the land registered
        /// <c>z = 0, 1, 2</c> and drew a door to <c>3</c>, or it declared <c>BoundsMax.z = 4</c> and built
        /// only three bands. Sending that reader to look at `<options back>` would waste their afternoon.</para>
        /// </summary>
        private void ReportMissingLayer(Vector3Int here, int delta)
        {
            Vector3Int wanted = new Vector3Int(here.x, here.y, here.z + delta);
            if (!_reportedMissingLayers.Add(wanted))
            {
                return;
            }

            Debug.LogWarning(
                $"[RoomTransitionManager] A `zstep` (band door) was refused at land {here}: no room occupies " +
                $"{wanted} (delta {delta:+0;-0}). A banded land must register a room on every band it draws a " +
                "door towards, and its BoundsMax.z must cover the deepest band — check the provider's band " +
                "count against the zstep values it emits.");
        }

        /// <summary>
        /// Name the cell and the coordinate that was looked for, once per cell.
        ///
        /// <para><b>Which of the two causes it is changes the fix, so it says which.</b> The previous
        /// message asserted the stale-import story unconditionally and told the reader to re-import the
        /// rooms — which is wrong, and unfixable, for the far commoner cause: a procedural cell whose room
        /// template declares no interior, or a build path that built one but never registered it as the
        /// <c>z = 1</c> layer. Re-importing cannot change either. <see cref="RoomInstance.hasBackgroundLayer"/>
        /// is the discriminator because <c>WorldBuilder.BuildBackgroundLayer</c> sets it in the same breath
        /// as the registration — so if it is false, no interior was ever built for this cell.</para>
        /// </summary>
        private void ReportMissingOppositeLayer(RoomInstance room)
        {
            Vector3Int here = room.landPosition;
            Vector3Int wanted = new Vector3Int(here.x, here.y, 1 - here.z);
            if (!_reportedMissingLayers.Add(wanted))
            {
                return;
            }

            if (!room.hasBackgroundLayer)
            {
                Debug.LogWarning(
                    $"[RoomTransitionManager] A `comein` (Z door) was refused at land {here}: no room occupies " +
                    $"{wanted}, and this cell never had an interior built. A cell only gets one when its room " +
                    "template declares `<options back=\"…\">` (AS3 Land.as:392-406), so a room without that " +
                    "attribute carries a Z door prop with nowhere to go. Nothing to re-import — check the " +
                    "room's `<options back>` in the source XML.");
                return;
            }

            // hasBackgroundLayer is set by WorldBuilder.BuildBackgroundLayer in the same breath as the
            // registration, so reaching here means the two disagree — an invariant break, not bad data.
            Debug.LogWarning(
                $"[RoomTransitionManager] A `comein` (Z door) was refused at land {here}: no room occupies " +
                $"{wanted}, but '{room.id}' claims an interior (hasBackgroundLayer = true). The layer was " +
                "built without being registered in LandMap.rooms — see WorldBuilder.BuildBackgroundLayer.");
        }

        /// <summary>
        /// Step to the opposite z layer of the current cell, arriving at <paramref name="worldPosition"/>.
        /// Port of AS3 <c>Land.gotoLoc(5, x, y)</c> — the branch an object reaches when its
        /// <c>allact</c> is <c>comein</c> (<c>Interact.as:1619-1621</c>).
        ///
        /// <para>Unlike <see cref="TransitionThroughEdge"/> this does not move x or y, and unlike a door
        /// it does not look up a target door: the arrival point is the trigger itself, which AS3 passes in
        /// as <c>param2</c>/<c>param3</c> (<c>Land.as:1367-1371</c>). Both layers share one Unity world
        /// origin, so the same coordinates are correct on either side — that is a property of the AS3
        /// model, not a shortcut.</para>
        ///
        /// <para>Routed through <see cref="PerformTransition"/> so streaming, re-render, the movement
        /// motor's authoritative position and the camera snap all stay on one code path; a bespoke swap
        /// here is exactly how the "bookkeeping updated, nothing else did" bug happened before.</para>
        ///
        /// <para><b>Known gap:</b> AS3 also sets <c>loc_t = 150</c> (<c>Land.as:1377</c>), a five-second
        /// lock on further transitions. This port has no equivalent — <c>isTransitioning</c> only covers
        /// the coroutine. It matters more here than for an edge crossing, because the player arrives
        /// standing on the trigger and can immediately toggle back. The lock belongs with the interaction
        /// timer rather than being invented here.</para>
        /// </summary>
        public bool ToggleLayer(GameObject player, Vector3 worldPosition)
        {
            if (isTransitioning || player == null || landMap == null)
            {
                return false;
            }
            if (RefuseWhileHoldingTelekineticObject(player, "layer toggle"))
            {
                return false;
            }

            RoomInstance current = landMap.currentRoom;
            if (current == null)
            {
                return false;
            }

            Vector3Int? target = landMap.GetLayerToggleTarget(current.landPosition);
            if (target == null)
            {
                return false;
            }

            RoomInstance targetRoom = landMap.GetRoom(target.Value);
            if (targetRoom == null)
            {
                return false;
            }

            Vector3 spawnPos = new Vector3(worldPosition.x, worldPosition.y, player.transform.position.z);
            StartCoroutine(PerformTransition(current, targetRoom, null, player, spawnPos));
            return true;
        }

        /// <summary>
        /// Move the player <paramref name="delta"/> bands on the current cell, arriving at
        /// <paramref name="worldPosition"/>.
        ///
        /// <para><b>The multi-band form of <see cref="ToggleLayer"/>, and it exists for one reason:</b> a
        /// banded land can stack four layers on one <c>(x, y)</c>, and AS3's flip (<c>1 - z</c>) cannot
        /// express "one band up" in a stack that deep. Everything else is identical, including the routing
        /// through <see cref="PerformTransition"/> — a bespoke swap here is how the "bookkeeping updated,
        /// nothing else did" bug happened, and stacking bands makes that failure much easier to miss than
        /// a two-layer flip does.</para>
        ///
        /// <para>The same <c>loc_t</c> gap documented on <see cref="ToggleLayer"/> applies, and it is worse:
        /// a banded land puts a door on both sides of every portal, so a player who holds the interact key
        /// can walk a whole stack in a second. The lock still belongs with the interaction timer.</para>
        /// </summary>
        public bool StepLayer(GameObject player, Vector3 worldPosition, int delta)
        {
            if (delta == 0 || isTransitioning || player == null || landMap == null)
            {
                return false;
            }
            if (RefuseWhileHoldingTelekineticObject(player, "layer step"))
            {
                return false;
            }

            RoomInstance current = landMap.currentRoom;
            if (current == null)
            {
                return false;
            }

            Vector3Int? target = landMap.GetLayerStepTarget(current.landPosition, delta);
            if (target == null)
            {
                return false;
            }

            RoomInstance targetRoom = landMap.GetRoom(target.Value);
            if (targetRoom == null)
            {
                return false;
            }

            Vector3 spawnPos = new Vector3(worldPosition.x, worldPosition.y, player.transform.position.z);
            _layerStepLockUntil = Time.time + LayerStepLockSeconds;
            StartCoroutine(PerformTransition(current, targetRoom, null, player, spawnPos));
            return true;
        }

        /// <summary>
        /// Apply a room that came out of a save file. Same swap as <see cref="PerformTransition"/>,
        /// but synchronous - a load has no door and no transition to animate.
        ///
        /// <para>A load is not a door transition, so it used to skip the swap entirely.
        /// <c>WorldSaveData.RestoreToMap</c> calls <c>LandMap.SwitchRoom</c>, which only flips the
        /// LandMap's OWN bookkeeping (<c>currentRoom</c> / <c>currentCoord</c>, plus
        /// <c>RoomInstance.isActive</c>). Nothing told <see cref="RoomStreamingManager"/> and
        /// nothing told the visual controller, so loading into a different room reported the right
        /// room, moved the player to the right coordinates, and then drew, ticked and collided
        /// against the room the player had been standing in before.</para>
        ///
        /// <para>Order is the same three steps, and it matters: activate in the streaming manager
        /// (which also rebuilds the low-level physics world geometry, via
        /// <c>PhysicsWorldService.OnRoomActivated</c>), mirror the bookkeeping onto the LandMap,
        /// then re-render last - <c>RoomVisualController.Initialize</c> reads the room's tile
        /// state, so it has to run after the restored tiles are in place.</para>
        /// </summary>
        /// <param name="room">Room to make current - normally <c>landMap.currentRoom</c> after a load.</param>
        /// <param name="player">Optional; used only for the camera snap. Located by type when null.</param>
        public void ApplyRestoredRoom(RoomInstance room, GameObject player = null)
        {
            if (room == null || landMap == null)
            {
                Debug.LogWarning("RoomTransitionManager: Cannot apply a null room (or no LandMap is wired)");
                return;
            }

            // A restored room is a forced switch: release anything the player was telekinetically
            // carrying before the room layers change, so the owning layer is still the old room's.
            GameObject holder = player;
            if (holder == null)
            {
                PlayerController pc = FindFirstObjectByType<PlayerController>();
                holder = pc != null ? pc.gameObject : null;
            }
            DropHeldTelekineticObject(holder);

            // Read the streaming manager's idea of the current room BEFORE activating it, so the
            // room being left is what gets recorded as previous/buffered rather than the new one.
            RoomInstance previous = streamingManager != null ? streamingManager.CurrentRoom : landMap.previousRoom;

            if (streamingManager != null)
            {
                // No-ops when the load stayed in the same room (ActivateRoom refuses to reactivate);
                // the re-render below still has to run, because the tiles may have been restored.
                streamingManager.ActivateRoom(room, previous);
            }

            landMap.SetCurrentRoom(room);

            // A forced room restore (save load or console/mod teleport) leaves behind whatever cutscene,
            // NPC dialogue, or tutorial popup was active in the room the player was just pulled out of.
            // Abort all in-flight scripts and release the control lock BEFORE initializing the restored
            // room so the new room starts unlocked and nothing from the old room can keep ticking or
            // strand PlayerScriptControlLock locked.
            PFE.Systems.Map.Scripting.ScriptSystem.Current?.AbortAllRunners(resetOverlay: false);
            FindFirstObjectByType<PFE.UI.HUD.ImpMessView>()?.Dismiss();

            if (visualController != null)
            {
                visualController.Initialize(room);
            }
            else
            {
                Debug.LogWarning("[RoomTransitionManager] Restored room left unrendered: no RoomVisualController wired.");
            }

            // Snap the camera the way a door transition does. CameraFollow smooths, so without this
            // the view pans in from the room the player just left. In room-static mode the snap has
            // to land on the ROOM centre, not the player: CameraFollow.LateUpdate would correct it
            // on the following frame, but that leaves one frame of player-centred view on every
            // room restore.
            GameObject target = player;
            if (target == null)
            {
                var pc = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
                if (pc != null)
                {
                    target = pc.gameObject;
                }
            }

            Camera mainCam = Camera.main;
            if (mainCam != null && target != null)
            {
                var follow = mainCam.GetComponent<PFE.Core.CameraFollow>();
                float camZ = follow != null ? follow.offset.z : -10f;
                Vector3 playerPos = target.transform.position;
                if (PFE.Core.CameraFollow.NeedsWholeRoomFit(room))
                {
                    // Oversized room (the Thunder Head arena): park on the room centre at the
                    // whole-room fit, the same view CameraFollow holds while the room is current.
                    Vector3 center = PFE.Core.CameraFollow.GetRoomFitCenter(room);
                    mainCam.transform.position = new Vector3(center.x, center.y, camZ);
                    mainCam.orthographicSize = PFE.Core.CameraFollow.GetRoomFitOrthoSize(room, mainCam.aspect);
                }
                else if (PFE.Core.CameraFollow.StaticRoomCamera)
                {
                    // Room-static fits the live room rather than the standard 48x25 land cell, so a
                    // large non-sky procedural room (RandomRooms 64x32 .. 500x250) shows whole.
                    Vector3 center = PFE.Core.CameraFollow.GetRoomFitCenter(room);
                    mainCam.transform.position = new Vector3(center.x, center.y, camZ);
                    mainCam.orthographicSize = PFE.Core.CameraFollow.GetRoomFitOrthoSize(room, mainCam.aspect);
                }
                else
                {
                    mainCam.transform.position = new Vector3(playerPos.x, playerPos.y, camZ);
                }
            }

            Debug.Log($"[RoomTransitionManager] Applied restored room {room.id} (left: {(previous != null ? previous.id : "None")})");
        }

        // =====================================================================
        //  IProbRoomHost — the detached-room half of AS3 Land.gotoProb
        //  (Land.as:1391-1438). The pure decision is ProbTransition; this is the
        //  engine work it deliberately does not do.
        // =====================================================================

        /// <summary>
        /// The prob rooms built for the current land, keyed by prob id — AS3 <c>this.probs</c>
        /// (<c>Land.as:801-802</c>). Set once per land build, by whoever composed the context.
        /// </summary>
        private PFE.Systems.Map.Generation.IProbDoorContext _probContext;

        /// <summary>
        /// The scene's particle adapter, held only so <c>doorsOnOff</c>'s sparkle can reach
        /// <see cref="PFE.Systems.Map.ObjectShineEmitter"/>. Null is a legitimate state — a scene with no
        /// particle registration still seals rooms, it just does not flash them, and
        /// <c>ObjectShineEmitter</c> reports the missing emitter once by name rather than per door.
        ///
        /// <para>Handed in by <c>MapBridge</c> next to <see cref="SetProbContext"/>, because the two must
        /// arrive in that order: the sessions are built by the former and bind this delegate at build
        /// time. <see cref="SetParticleEmitter"/> re-binds an existing registry anyway, so the order is
        /// not load-bearing.</para>
        /// </summary>
        private PFE.Systems.Particles.Adapters.RoomParticleEmitter _particleEmitter;

        /// <summary>
        /// The room-cleared decision for every prob room this land built — one
        /// <see cref="PFE.Systems.Map.Generation.ProbationState"/> per detached room, built here because
        /// this is the one object that is handed both the registry and the rooms and outlives the build.
        /// Rebuilt wholesale by <see cref="SetProbContext"/>, which is AS3's own <c>Land</c> replacement
        /// rule: a new land means new <c>Location</c>s and a fresh <c>Probation</c> for each.
        ///
        /// <para><b>Read per call, not cached, by the two consumers.</b> <c>AreaTriggerSystem</c> and
        /// <c>RoomUnitSpawner</c> resolve it through <see cref="ProbSessions"/> at the moment of the check
        /// rather than holding the reference, for the same reason <c>LandHost</c> is a per-call read: a
        /// land swap replaces the object and a stale reference would answer about rooms that no longer
        /// exist.</para>
        /// </summary>
        private PFE.Systems.Map.Generation.ProbRoomSessions _probSessions;

        /// <summary>The live sessions, or null between lands. See <see cref="_probSessions"/>.</summary>
        public PFE.Systems.Map.Generation.ProbRoomSessions ProbSessions => _probSessions;

        /// <summary>
        /// Where to put the player back — AS3 <c>retLocX/retLocY/retLocZ</c> plus <c>retX/retY</c>
        /// (<c>Land.as:1411-1424</c>). Valid only while <see cref="_savedRoom"/> is non-null.
        /// </summary>
        private PFE.Systems.Map.Generation.ProbReturnPoint _savedReturn;

        /// <summary>AS3 <c>retLoc*</c> resolved back to a room — the room the player came from.</summary>
        private RoomInstance _savedRoom;

        /// <summary>Prob ids already reported as unbuilt, so one bad door says so once.</summary>
        private readonly HashSet<string> _reportedMissingProbRooms = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Hand over the scene's particle adapter so <c>doorsOnOff</c> can flash a door it is about to
        /// hide or reveal (<c>Probation.as:295</c>). Safe to call before or after
        /// <see cref="SetProbContext"/>: an already-built registry is re-bound here.
        /// </summary>
        public void SetParticleEmitter(PFE.Systems.Particles.Adapters.RoomParticleEmitter emitter)
        {
            _particleEmitter = emitter;
            if (_probSessions != null) _probSessions.Shine = BuildShine(_particleEmitter);

            // The security commands' own `shine()` hook (Interact.as:1678-1686) has the same
            // static-publisher shape as ProbRoomSessions.Shine — bind it to the same emitter.
            PFE.Systems.Security.SecurityRuntime.ShineRequested = BuildShine(_particleEmitter);
        }

        /// <summary>
        /// The one binding of <see cref="PFE.Systems.Map.Generation.ProbRoomSessions.Shine"/> — kept in a
        /// method so <see cref="SetProbContext"/> and <see cref="SetParticleEmitter"/> cannot drift apart.
        /// Mirrors <c>AreaTriggerSystem</c>, which binds the same verb to the same emitter.
        /// </summary>
        private static Action<RoomInstance, ObjectInstance> BuildShine(
            PFE.Systems.Particles.Adapters.RoomParticleEmitter emitter)
        {
            if (emitter == null) return null;
            return (room, obj) => PFE.Systems.Map.ObjectShineEmitter.Emit(emitter, room, obj);
        }

        /// <summary>
        /// Hand over the prob rooms for the land being entered — AS3 builds them with the land
        /// (<c>Land.buildProbs</c>, <c>Land.as:752-768</c>), so this is set alongside a land build and not
        /// per door.
        ///
        /// <para>Called with the same <c>ProbDoorContext</c> the world builder was given, so the room the
        /// door opens into is the room the builder built and registered — not a second lookup that could
        /// disagree. A null argument is a legitimate state (a land with no prob rooms) and turns the prob
        /// branch into a reported refusal.</para>
        /// </summary>
        public void SetProbContext(PFE.Systems.Map.Generation.IProbDoorContext context)
        {
            _probContext = context;
            _reportedMissingProbRooms.Clear();
            BuildProbSessions();

            // A new land means a new AS3 `Land` object, and `prob` / `retLocX` / `retX` are fields of
            // that object — so they start empty by construction (Land.as:102-105, :1391-1438). The port
            // keeps them on a scene singleton that outlives the build, so it has to clear them here.
            //
            // What this fixes: leaving a prob room through its **exit box** (allact='exit' →
            // Game.gotoNextLevel, Game.as:464-472) rebuilds the whole land and never calls
            // `TryReturnFromProb`, which was the only place `_savedRoom` was cleared. The player is
            // standing in a brand-new land but `IsInProbRoom` still answers true, so `CanEnterProb` is
            // false and every later prob door answers `Refused` — the interaction animation plays and
            // nothing happens. That is the "second descent will not let me through" symptom, and it is
            // permanent for the rest of the run.
            //
            // The same clear also covers a land change of any other kind, which is the same AS3 rule:
            // the fields belong to the land, not to the player.
            _savedRoom = null;
            _savedReturn = default(PFE.Systems.Map.Generation.ProbReturnPoint);
        }

        /// <summary>
        /// Materialises the room-cleared state for every prob room the context registered.
        ///
        /// <para><b>Only registered rooms get a session.</b> AS3 builds a <c>Probation</c> for a prob when
        /// it builds the prob's <c>Location</c> (<c>Land.as:790-803</c>), which happens exactly where
        /// this port's <c>WorldBuilder.BuildAndRegisterProbRoom</c> runs. A door placed without its room
        /// is a reported refusal, and it must not silently acquire an inert state machine.</para>
        ///
        /// <para><b>An exit room gets a session with no definition.</b> <c>Land.buildProbs</c> builds it
        /// from the <c>prob</c> land's collection with no <c>&lt;prob&gt;</c> child behind it, so its
        /// <c>con</c> list is empty — and an empty list is satisfied (<c>Probation.as:194</c>), so the
        /// exit room would close on its first check. AS3 never checks it, because nothing in an exit room
        /// calls <c>prob.check()</c>: the checks come from opening a box (<c>Interact.as:880</c>,
        /// <c>:1321</c>, <c>:1753</c>) or killing a unit (<c>Unit.as:4400</c>). That is why the empty
        /// definition is safe here rather than a bug.</para>
        /// </summary>
        private void BuildProbSessions()
        {
            _probSessions?.Clear();

            if (_probContext == null)
            {
                _probSessions = null;
                return;
            }

            var sessions = new PFE.Systems.Map.Generation.ProbRoomSessions
            {
                // AS3 `gui.messText` — the room's name on entry (`Probation.as:230`) and the wave
                // countdown (`:396`). Forwarded to the static seam rather than to a HUD reference: this
                // component has no container, and `BuildProbSessions` replaces the registry wholesale on
                // every land build, so the sink has to outlive it. See ProbRoomFeedback.
                Notify = PFE.Systems.Map.Generation.ProbRoomFeedback.ShowBanner,

                // AS3 `gui.infoText("closeProb", nazv)` (`:209`) — the corner message list. The key and
                // its argument are forwarded unresolved; the HUD owns the `f` table.
                NotifyInfo = PFE.Systems.Map.Generation.ProbRoomFeedback.ShowInfo,

                // AS3 `Snd.ps("quest_ok")` (`:210`), the line under it.
                NotifyCloseSound = PFE.Systems.Map.Generation.ProbRoomFeedback.AnnounceRoomClosed,

                // AS3 `inter.shine()` from `doorsOnOff` (`Probation.as:295`). Bound here because this is
                // the object that owns both the registry and the scene's particle adapter; null when the
                // scene registered no emitter, which only costs the flash.
                Shine = BuildShine(_particleEmitter),

                // AS3 `Location.createWave` → `waveSpawn` (`Location.as:3003-3026`). A static, so the
                // delegate is the method itself; it resolves the room's `enspawn` markers and its
                // renderer per call, which is why it does not need to be built here.
                SpawnWave = PFE.Systems.Map.Rendering.ProbWaveSpawner.Spawn,

                // AS3 `Probation` running `<prob><scr eve='…'>` through `Script`. Resolved per call, not
                // captured: `BuildProbSessions` runs at LAND build, and a prob room's controller does
                // not exist until its `Location` is built and presented. A captured null would freeze
                // all four event scripts for the life of the land.
                RunScript = (room, script) =>
                    PFE.Systems.Map.Rendering.RoomVisualController.FindForRoom(room)
                        ?.AreaTriggerSystem?.ExecuteScript(room, script),
            };

            // AS3 `World.w.game.triggers` — the run-state store `closeProb` increments. Null until a
            // campaign manager exists, and a registry with no store still closes rooms (it just cannot
            // persist the count), so this is the one place the seam is optional.
            PFE.Systems.Campaign.ICampaignManager campaign = PFE.Systems.Campaign.CampaignManager.Current;
            sessions.TriggerStore = campaign == null
                ? null
                : new PFE.Systems.Map.Generation.CampaignTriggerStore(campaign);

            foreach (string probId in _probContext.RegisteredProbIds)
            {
                if (!_probContext.TryGetRoom(probId, out RoomInstance probRoom) || probRoom == null) continue;

                _probContext.TryGetProbDefinition(probId, out PFE.Data.Definitions.Campaign.ProbRoomDefinition def);

                // AS3 `this.nazv = Res.txt("m", this.id)` (Probation.as:71) — the `map` table's row, so
                // a cleared `labirint` reads "Maze". Resolved HERE rather than inside Register because
                // the table is a `Resources` read, and `ProbRoomSessions` has to stay constructible
                // outside the editor for its fixtures to run at all.
                string displayName = PFE.Systems.Map.Generation.ProbRoomSessions.DisplayNameOrId(
                    PFE.UI.Common.PfeTextTableProvider.Shared, def?.id);

                PFE.Systems.Map.Generation.ProbRoomSession session =
                    sessions.Register(probRoom, def, def != null ? def.waves : null, displayName);

                if (session == null) continue;

                // AS3 `prepare()` runs at build time (Land.as:764-766), not on entry.
                sessions.Prepare(probRoom);
            }

            _probSessions = sessions;
        }

        /// <inheritdoc />
        public bool CanEnterProb
        {
            get
            {
                if (_probContext == null || landMap == null || landMap.currentRoom == null) return false;

                // A prob room is a detached room, so the player must not already be inside one: entering
                // from inside would overwrite the only record of where to come back to, and the return
                // door would then lead into the prob room the player just left.
                return !IsInProbRoom;
            }
        }

        /// <inheritdoc />
        public bool IsInProbRoom => _savedRoom != null;

        /// <inheritdoc />
        public bool TryEnterProb(string probId, Vector3 doorWorldPosition)
        {
            if (!CanEnterProb)
            {
                return false;
            }

            if (!_probContext.TryGetRoom(probId, out RoomInstance probRoom) || probRoom == null)
            {
                // AS3 ativateLoc's `this.probs[this.prob] == null` guard (Land.as:1237-1240). The cause is
                // always the same: the door was placed but its room never built — see
                // WorldBuilder.PlaceCellObjects, which has to build the exit room as well as the
                // trial/battle ones.
                if (_reportedMissingProbRooms.Add(probId))
                {
                    Debug.LogWarning(
                        $"[RoomTransitionManager] prob '{probId}' has no built room, so the door that opens " +
                        "into it refuses (AS3 ativateLoc returns false and moves nobody). The door was " +
                        "placed without its room: check that the prob id is in the land's room collection " +
                        "and that the builder registered it.");
                }

                return false;
            }

            GameObject player = ResolvePlayerObject();
            if (player == null)
            {
                Debug.LogWarning("[RoomTransitionManager] Cannot enter a prob room: no PlayerController in the scene.");
                return false;
            }
            if (RefuseWhileHoldingTelekineticObject(player, "prob entry"))
            {
                return false;
            }

            RoomInstance from = landMap.currentRoom;

            // The save happens BEFORE the swap starts, because PerformTransition yields a frame — and
            // because AS3 writes retLoc*/retX/retY before ativateLoc (Land.as:1411-1424), so a failed
            // activation still has them and rolls the room back with them (:1431-1435).
            //
            // Units: the positions are this port's Unity world units, not AS3's source pixels. The oracle
            // passes gg.X/gg.Y (pixels) and stores them verbatim; the port has one world space and
            // converts once, at the end, in PerformTransition. Storing what the port actually has keeps a
            // round trip through PixelToUnity out of the save/restore pair, which is where a units bug
            // would hide.
            Vector3 playerPos = player.transform.position;
            _savedReturn = PFE.Systems.Map.Generation.ProbTransition.SaveReturnPoint(
                from.landPosition,
                playerPos.x,
                playerPos.y,
                doorWorldPosition.x,
                doorWorldPosition.y);
            _savedRoom = from;

            // AS3's entry branch ends with setGGToSpawnPoint() (Land.as:1426), so the player arrives at the
            // prob room's own spawn point rather than at the door they used.
            //
            // `GetPlayerSpawnWorldUnity`, not `PixelToUnity(GetPlayerSpawnPoint())`: the latter is
            // room-LOCAL, so it was a world position only while every prob room sat at land (0,0). A prob
            // room is off the land grid by construction, and this port's contract is that its origin
            // (ProbTransition.ProbRoomLandPosition) is a real coordinate that every world quantity
            // derived from the room comes from — see RoomInstance's probId remarks.
            Vector3 arrival = probRoom.GetPlayerSpawnWorldUnity();
            arrival.z = playerPos.z;

            // `over()` is NOT called here — it runs from PerformTransition, once the room is active.
            // AS3 calls it at the end of `Location.reactivate` (`Location.as:2236`), on a location that
            // is already active; `activateProb` refuses when it is not (`Probation.as:275`), and this
            // coroutine's first statement is a `yield return null`, so at this point the room is still
            // inactive. Calling it here sealed nothing — `close='1'` rooms simply never closed.
            StartCoroutine(PerformTransition(from, probRoom, null, player, arrival));
            return true;
        }

        /// <inheritdoc />
        public bool TryReturnFromProb()
        {
            if (_savedRoom == null || landMap == null)
            {
                return false;
            }

            GameObject player = ResolvePlayerObject();
            if (player == null)
            {
                Debug.LogWarning("[RoomTransitionManager] Cannot leave a prob room: no PlayerController in the scene.");
                return false;
            }
            if (RefuseWhileHoldingTelekineticObject(player, "prob exit"))
            {
                return false;
            }

            PFE.Systems.Map.Generation.ProbArrival arrival =
                PFE.Systems.Map.Generation.ProbTransition.PlanReturn(_savedReturn);

            Vector3 target = arrival.Kind == PFE.Systems.Map.Generation.ProbArrivalKind.SavedPlayerPosition
                ? new Vector3(arrival.PlayerX, arrival.PlayerY, player.transform.position.z)
                // The (0,0) sentinel: AS3 falls back to the room's spawn point (Land.as:1401-1408).
                // World-space for the same reason as the entry branch above.
                : _savedRoom.GetPlayerSpawnWorldUnity();

            RoomInstance destination = _savedRoom;

            // AS3 `Location.out()` ends with `if(this.prob) this.prob.out()` (Location.as:2269), and the
            // prob it refers to is the room the player is LEAVING — the detached one — not the
            // destination. So it is read before the save is spent, and it is the current room, which is
            // exactly `landMap.currentRoom` at this point.
            RoomInstance leaving = landMap.currentRoom;

            // Spend the save before starting the swap: the coroutine yields a frame, and leaving the save
            // live across it would let a second press re-enter the same return.
            _savedRoom = null;

            // `out()` BEFORE the swap, unlike `over()`. AS3's `ativateLoc` calls `out()` on the old loc as
            // it deactivates it, and `out()` is the branch that loots the prizes of a CLEARED room
            // (Probation.as:247-251) — so it must observe the prob room still being the current one.
            _probSessions?.Leave(leaving);

            StartCoroutine(PerformTransition(landMap.currentRoom, destination, null, player, target));
            return true;
        }

        /// <inheritdoc />
        public bool ShowHelp(RoomInstance room)
        {
            // AS3's guard is `if(this.loc.prob)` (`Interact.as:1600-1605`): a `termh` is an ordinary
            // object, so the same object id is placed in rooms that are not challenges. Asking the
            // registry rather than reading `room.probId` is deliberate — a room id can carry a prob
            // suffix without a session behind it (an unbuilt prob is a reported refusal), and a page
            // for a room that will never close would be a lie.
            PFE.Systems.Map.Generation.ProbRoomSession session = _probSessions?.For(room);
            if (session == null) return false;

            // No panel is a legitimate state — a headless harness or a scene without a script layer.
            // Reported rather than silent, because the only other way to notice is a terminal that
            // does nothing, which is the bug this method exists to remove.
            PFE.Systems.Map.Scripting.IScriptPresentationHost presentation =
                PFE.Systems.Map.Scripting.ScriptSystem.Current?.Presentation;
            if (presentation == null)
            {
                Debug.LogWarning(
                    $"[RoomTransitionManager] prob '{session.ProbId}' cannot show its help page: there is " +
                    "no IScriptPresentationHost in the scene, so `gui.informText` has nowhere to go.");
                return false;
            }

            // The page is composed from the ROOM's own flags and its own localisation row — that is
            // what makes it correct for a peer standing in a different challenge room. Nothing here
            // reads the local player or `landMap.currentRoom`.
            RoomEnvironment env = room != null ? room.environment : null;
            bool levitationOff = env != null && env.levitationOff;
            bool teleportOff = env != null && env.teleportOff;
            // `destroyOn` is the POSITIVE flag in this port and the oracle's is too (`Location.as:209`),
            // so "off" is its negation. The other two are stored as the negative flag — see
            // RoomEnvironment's remarks for why the two shapes differ.
            bool destroyOff = env != null && !env.destroyOn;

            // `Res.txt("m", id)` / `…, 1)` / `…, 3)` — the display name, the rule text and the hint. The
            // name comes from the table rather than `session.State.nazv` because `nazv` was seeded with
            // the id when the text table had no port (ProbRoomSessions.Register); the table is now the
            // source of record, and it is the oracle's own expression.
            PFE.UI.PipBuck.PipTextTable table = PFE.UI.Common.PfeTextTableProvider.Shared;
            string displayName = table.Map(session.ProbId);
            string info = table.TextInTable("m", session.ProbId, 1);
            string help = table.TextInTable("m", session.ProbId, 3);

            string page = PFE.Systems.Map.Generation.ProbHelpText.Compose(
                displayName,
                info,
                help,
                levitationOff,
                teleportOff,
                destroyOff,
                table.Gui("restr_levit"),
                table.Gui("restr_port"),
                table.Gui("restr_des"),
                table.Gui("need_help"));

            // `World.w.gui.informText(info, withHelp)` — mod 1 is the information panel, not the
            // dialogue window, and it does not push onto the dialogue stack: the page is a reference
            // the player reopens, not a conversation that has to be advanced. `wait: true` is AS3's own
            // fourth argument (GUI.as's `informText` signature takes it as "block input while shown").
            presentation.ShowRawDialogue(page, 1, false, true);
            return true;
        }

        /// <summary>
        /// AS3 <c>World.w.gg.Y &lt; 300</c> — where the room-name banner lands
        /// (<c>Probation.as:230</c>). <c>gg.Y</c> is in the oracle's source pixels, so the port converts
        /// the room-local height of the player back into those units rather than comparing Unity world
        /// units against 300, which would be a units bug hidden inside a cosmetic flag.
        /// </summary>
        bool IsPlayerAboveTopThreshold(GameObject player, RoomInstance room)
        {
            if (player == null || room == null) return false;

            Vector3 roomOrigin = GetRoomOriginUnity(room);
            Vector2 roomLocalPixels = PFE.Systems.Map.WorldCoordinates.UnityToPixel(
                player.transform.position - roomOrigin);

            return roomLocalPixels.y < 300f;
        }

        /// <summary>
        /// The player object, found by type when the caller has no reference. Same lookup
        /// <see cref="ApplyRestoredRoom"/> uses, so the two cannot drift onto different objects.
        /// </summary>
        private GameObject ResolvePlayerObject()
        {
            var pc = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            return pc != null ? pc.gameObject : null;
        }

        private static PlayerTelekinesisController ResolveTelekinesis(GameObject player)
        {
            return player != null ? player.GetComponent<PlayerTelekinesisController>() : null;
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.outLoc</c> (`:540-545`) refuses a manual room change while <c>teleObj</c>
        /// is held. Forced/scripted transitions drop the object instead (see <see cref="PerformTransition"/>).
        /// </summary>
        private static bool RefuseWhileHoldingTelekineticObject(GameObject player, string transitionKind)
        {
            PlayerTelekinesisController telekinesis = ResolveTelekinesis(player);
            if (telekinesis == null || !telekinesis.IsHoldingObject)
            {
                return false;
            }

            Debug.Log($"[RoomTransitionManager] {transitionKind} transition refused: the player is " +
                      "telekinetically holding an object (UnitPlayer.outLoc:540-545).");
            return true;
        }

        private static void DropHeldTelekineticObject(GameObject player)
        {
            PlayerTelekinesisController telekinesis = ResolveTelekinesis(player);
            if (telekinesis != null && telekinesis.IsHoldingObject)
            {
                telekinesis.Drop("room transition");
            }
        }

        #endregion

        #region Private Methods

        private System.Collections.IEnumerator PerformTransition(
            RoomInstance fromRoom,
            RoomInstance toRoom,
            DoorInstance door,
            GameObject player,
            Vector3? customSpawnPos = null)
        {
            // Forced / scripted / debug transitions drop any held telekinetic object before the room
            // swap, so the release happens through the owning layer while the old room is still current.
            DropHeldTelekineticObject(player);

            isTransitioning = true;
            transitionStartTime = Time.time;

            // Yield a frame so any physics callback that triggered the transition (e.g. OnTriggerEnter2D)
            // finishes completely before rooms are swapped and game objects recreated
            yield return null;

            if (player == null || toRoom == null)
            {
                isTransitioning = false;
                yield break;
            }

            // Notify start of transition
            OnRoomTransitionStart?.Invoke(fromRoom, toRoom);

            // Calculate spawn position
            Vector3 spawnPos = customSpawnPos ?? CalculateSpawnPosition(door, toRoom, player.transform.position);

            // Begin transition
            Debug.Log($"Transitioning from {fromRoom?.id} to {toRoom.id}");

            // Update streaming (activate new room, deactivate old)
            if (streamingManager != null)
            {
                streamingManager.ActivateRoom(toRoom, fromRoom);
            }

            // AS3 `Location.reactivate` ends with `if(this.prob) this.prob.over()`
            // (`Location.as:2236`), and reactivate runs on EVERY entry — so a cleared room re-runs it,
            // with both branches then no-ops, which is what keeps a cleared room's doors open
            // (`Probation.as:242-244`).
            //
            // AFTER `ActivateRoom`, and that ordering is the whole of the lock-in: `over()` →
            // `activateProb()` returns early while `loc.active` is false (`Probation.as:275`), and
            // `ActivateRoom` is what sets it. This used to run in `TryEnterProb`, one frame earlier,
            // while the room was still inactive — so a `close='1'` room computed the seal, refused to
            // apply it, and stayed open. `ProbEnterOrderingLintTests` pins the order.
            //
            // `toRoom.probId` is the test for "this transition is into a prob room": only
            // `TryEnterProb` produces one, and the return path's target is a land room with an empty id.
            if (!string.IsNullOrEmpty(toRoom.probId))
            {
                _probSessions?.Enter(toRoom, IsPlayerAboveTopThreshold(player, fromRoom));
            }

            // LandMap's own bookkeeping was never updated here, so `landMap.currentRoom` kept
            // pointing at the room the player started in. RoomStreamingManager had just set
            // that old room's isActive = false, and RoomInstance.Update() early-returns when
            // inactive — so LandMap.Update() became a no-op and the room the player is actually
            // in never ticked its units or objects. It also made the NEXT transition compute
            // `fromRoom` from the wrong room. Activation stays with the streaming manager; this
            // only fixes the bookkeeping.
            if (landMap != null && toRoom != null)
            {
                landMap.SetCurrentRoom(toRoom);
            }

            // Release any lingering local cutscene control lock or dialogue window before entering the
            // destination room (covers debug TransitionToRoom and co-op parked rooms whose
            // AreaTriggerSystem stayed alive for a remote peer).
            PFE.Systems.Map.Scripting.ScriptSystem.Current?.ReleaseControlAndDialogue();

            // Re-render visuals for the new room
            if (visualController != null)
            {
                visualController.Initialize(toRoom);
            }

            // Move player to spawn position
            player.transform.position = spawnPos;

            // P0-2: the transform move alone desyncs the movement motor. TilePhysicsController
            // keeps its own authoritative posX/posY plus currentRoom, and none of those were
            // updated — so the next tick collided against the OLD room's tiles at the NEW
            // room's coordinates (falling through floors / sticking in walls), or fought the
            // transform back to the old position. Hand off explicitly instead.
            // motor == null is legitimate: an AI-driven or legacy object has no motor, and a
            // transform-only move is correct for it.
            IMovementMotor motor = player.GetComponent<IMovementMotor>();
            if (motor != null && toRoom != null)
            {
                motor.RepositionForRoom(toRoom, spawnPos);
            }

            var playerController = player.GetComponent<PFE.Entities.Player.PlayerController>();
            if (playerController != null && toRoom != null)
            {
                playerController.SetObjectPhysicsLayer(toRoom.ObjectPhysicsLayer);
            }

            // Snap camera directly to player in the new room — or to the room centre when the
            // room-static camera is enabled. Same one-frame-flash reason as ApplyRestoredRoom.
            Camera mainCam = Camera.main;
            if (mainCam != null)
            {
                var follow = mainCam.GetComponent<PFE.Core.CameraFollow>();
                float camZ = follow != null ? follow.offset.z : -10f;
                if (PFE.Core.CameraFollow.NeedsWholeRoomFit(toRoom))
                {
                    // Oversized room (the Thunder Head arena): park on the room centre at the
                    // whole-room fit, the same view CameraFollow holds while the room is current.
                    Vector3 center = PFE.Core.CameraFollow.GetRoomFitCenter(toRoom);
                    mainCam.transform.position = new Vector3(center.x, center.y, camZ);
                    mainCam.orthographicSize = PFE.Core.CameraFollow.GetRoomFitOrthoSize(toRoom, mainCam.aspect);
                }
                else if (PFE.Core.CameraFollow.StaticRoomCamera)
                {
                    Vector3 center = PFE.Core.CameraFollow.GetRoomFitCenter(toRoom);
                    mainCam.transform.position = new Vector3(center.x, center.y, camZ);
                    mainCam.orthographicSize = PFE.Core.CameraFollow.GetRoomFitOrthoSize(toRoom, mainCam.aspect);
                }
                else
                {
                    mainCam.transform.position = new Vector3(spawnPos.x, spawnPos.y, camZ);
                }
            }

            // Wait for transition duration
            yield return new WaitForSeconds(transitionDuration);

            // Transition complete
            OnRoomTransitionComplete?.Invoke(toRoom, fromRoom);

            isTransitioning = false;

            Debug.Log($"Transition complete. Now in {toRoom.id}");
        }

        public Vector3 CalculateSpawnPosition(DoorInstance door, RoomInstance targetRoom, Vector3 currentPlayerPos)
        {
            return ComputeSpawnPosition(door, targetRoom, currentPlayerPos, spawnOffset);
        }

        public static Vector3 GetRoomOriginUnity(RoomInstance room)
        {
            if (room == null) return Vector3.zero;
            int borderOffset = Mathf.Max(0, room.borderOffset);
            Vector2 roomPixelPos = new Vector2(
                WorldCoordinates.RoomOriginPixelX(room.landPosition.x, borderOffset),
                WorldCoordinates.RoomOriginPixelY(room.landPosition.y, borderOffset)
            );
            return WorldCoordinates.PixelToUnity(roomPixelPos);
        }

        /// <summary>
        /// Compute entry spawn position when walking through an edge/passage into an adjacent room.
        /// Port of AS3 Land.gotoLoc(1..4).
        /// Direction: 1 = Left, 2 = Right, 3 = Bottom, 4 = Top
        /// </summary>
        public static Vector3 ComputeEdgeSpawnPosition(
            int direction,
            RoomInstance fromRoom,
            RoomInstance toRoom,
            Vector3 currentPlayerPos,
            float offsetUnits = 0.4f)
        {
            if (toRoom == null) return currentPlayerPos;

            Vector3 fromOrigin = GetRoomOriginUnity(fromRoom);
            Vector3 toOrigin = GetRoomOriginUnity(toRoom);

            float relX = currentPlayerPos.x - fromOrigin.x;
            float relY = currentPlayerPos.y - fromOrigin.y;

            float toWidthUnits = toRoom.width * WorldConstants.TILE_SIZE * 0.01f;
            float toHeightUnits = toRoom.height * WorldConstants.TILE_SIZE * 0.01f;

            float spawnX = toOrigin.x;
            float spawnY = toOrigin.y;

            switch (direction)
            {
                case 1: // Exited Left, enter toRoom from Right
                    spawnX = toOrigin.x + toWidthUnits - offsetUnits;
                    spawnY = toOrigin.y + Mathf.Clamp(relY, offsetUnits, toHeightUnits - offsetUnits);
                    break;

                case 2: // Exited Right, enter toRoom from Left
                    spawnX = toOrigin.x + offsetUnits;
                    spawnY = toOrigin.y + Mathf.Clamp(relY, offsetUnits, toHeightUnits - offsetUnits);
                    break;

                case 3: // Exited Bottom, enter toRoom from Top
                    spawnX = toOrigin.x + Mathf.Clamp(relX, offsetUnits, toWidthUnits - offsetUnits);
                    spawnY = toOrigin.y + toHeightUnits - offsetUnits;
                    break;

                case 4: // Exited Top, enter toRoom from Bottom
                    spawnX = toOrigin.x + Mathf.Clamp(relX, offsetUnits, toWidthUnits - offsetUnits);
                    spawnY = toOrigin.y + offsetUnits;
                    break;

                default:
                    return currentPlayerPos;
            }

            return new Vector3(spawnX, spawnY, currentPlayerPos.z);
        }

        public static Vector3 ComputeSpawnPosition(DoorInstance door, RoomInstance targetRoom, Vector3 currentPlayerPos, float offsetUnits = 0.4f)
        {
            if (targetRoom == null)
            {
                return currentPlayerPos;
            }

            // Find the target door in the new room
            DoorInstance targetDoor = null;
            if (door != null && targetRoom.doors != null)
            {
                foreach (var d in targetRoom.doors)
                {
                    if (d.doorIndex == door.targetDoorIndex)
                    {
                        targetDoor = d;
                        break;
                    }
                }
            }

            if (targetDoor == null)
            {
                // No target door, spawn at center of room
                Vector2 roomCenterPixels = new Vector2(
                    (targetRoom.landPosition.x + 0.5f) * WorldConstants.CellSizePixels.x,
                    WorldCoordinates.LandRowToWorldPixelY(targetRoom.landPosition.y) + 0.5f * WorldConstants.CellSizePixels.y
                );
                Vector3 centerUnity = WorldCoordinates.PixelToUnity(roomCenterPixels);
                centerUnity.z = currentPlayerPos.z;
                return centerUnity;
            }

            // Calculate door center position in world pixels
            Vector2 tilePixel = WorldCoordinates.TileToPixel(targetDoor.tilePosition) +
                                new Vector2(WorldConstants.TILE_SIZE * 0.5f, WorldConstants.TILE_SIZE * 0.5f);
            Vector2 doorWorldPixel = WorldCoordinates.LandToWorld(targetRoom.landPosition, tilePixel);

            // Convert to Unity world coordinates
            Vector3 doorWorldUnity = WorldCoordinates.PixelToUnity(doorWorldPixel);

            // Determine spawn offset based on door side (offset pushes player INSIDE the target room)
            Vector2 offset = Vector2.zero;
            switch (targetDoor.side)
            {
                case DoorSide.Left:
                    // Door is at left room boundary: push right (+X) into room
                    offset = new Vector2(offsetUnits, 0f);
                    break;
                case DoorSide.Right:
                    // Door is at right room boundary: push left (-X) into room
                    offset = new Vector2(-offsetUnits, 0f);
                    break;
                case DoorSide.Top:
                    // Door is at top room boundary: push down (-Y) into room
                    offset = new Vector2(0f, -offsetUnits);
                    break;
                case DoorSide.Bottom:
                    // Door is at bottom room boundary: push up (+Y) into room
                    offset = new Vector2(0f, offsetUnits);
                    break;
            }

            Vector3 spawnPos = doorWorldUnity + (Vector3)offset;
            spawnPos.z = currentPlayerPos.z;
            return spawnPos;
        }

        #endregion

        #region Debug

        private void OnDrawGizmos()
        {
            if (!isTransitioning) return;

            Gizmos.color = Color.cyan;
            Gizmos.DrawWireCube(transform.position, Vector3.one * 2f);
        }

        #endregion
    }
}
