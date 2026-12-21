using UnityEngine;
using PFE.Systems.Map;
using PFE.Systems.Physics;

namespace PFE.Core
{
    /// <summary>
    /// Simple 2D camera follow for the player, plus the room-static mode of the AS3 original.
    /// Smoothly follows the target with optional lookahead and bounds, or — when
    /// <see cref="StaticRoomCamera"/> is on — parks on the centre of the room and fits the whole
    /// room into the viewport.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the mode flag is static.</b> The camera component is serialized into
    /// <c>SampleScene.unity</c> with its <c>target</c> wired to the Player prefab instance, and
    /// <c>MapBridge.SetupCameraFollow</c> also configures it at runtime. The F2 tab and the two
    /// room-transition snaps are all separate callers that need the SAME answer. A serialized field
    /// would give each of them a different component to ask (and no answer at all when the component
    /// is missing), which is exactly the failure mode the Inspector-wired camera invites. One static
    /// value behind every front end, read live, with no cached copy.</para>
    ///
    /// <para><b>Oracle.</b> <c>fe/inter/Camera.as:setLoc()</c> sets <c>moved=false</c> and centres the
    /// room container when the room fits the stage. The shipped default <c>zoom100=false</c> selects
    /// <c>isZoom=2</c> (<c>scaleV = min(1280/1920, 800/1000)</c>), so a standard 48x25 room fits and
    /// <c>calc()</c> clamps to <c>-maxvx/2, -maxvy/2</c> — a fixed centred view.
    /// <c>fe/inter/PipPageOpt.as:594-615</c> toggles that live. This is that option.</para>
    /// </remarks>
    public class CameraFollow : MonoBehaviour
    {
        /// <summary>
        /// True = the room-static camera of the AS3 default; false = the port's player-follow camera.
        /// Runtime-only for now (the toggle lives in the F2 debug panel); not persisted to an options
        /// file. Read live every <c>LateUpdate</c>, so flipping it takes effect on the next frame.
        /// </summary>
        public static bool StaticRoomCamera { get; set; }

        /// <summary>
        /// True = oversized sky rooms (the Thunder Head arena, AS3 <c>Land.as:1267-1272</c>) auto-fit
        /// the whole room into the viewport; false = always follow the player, even in an oversized
        /// sky room. Runtime-only (the toggle lives in the F2 Camera tab); not persisted to an options
        /// file. Read live every <c>LateUpdate</c>, so flipping it takes effect on the next frame.
        /// </summary>
        public static bool AutoFitOversizedSkyRooms { get; set; } = true;

        /// <summary>
        /// AS3 <c>Camera.showOn</c> (<c>Camera.as:58</c>) — a scripted focus on a unit
        /// (<c>Obj.command("show")</c>, <c>Obj.as:221-229</c> sets <c>showOn/showX/showY</c>). While
        /// true the camera pans toward <see cref="ShowTarget"/> and stops following the player until
        /// it arrives or <see cref="ClearShowOn"/> clears it.
        /// </summary>
        public static bool ShowOn { get; private set; }

        /// <summary>The world-space point <see cref="ShowOn"/> is panning toward.</summary>
        public static Vector3 ShowTarget { get; private set; }

        /// <summary>
        /// Raised whenever <see cref="ShowOnUnit"/> is called, with the world-space target. The
        /// camera's own pan reads the static state; this event lets an offline fixture (or a custom
        /// camera rig) observe the request without needing a <c>LateUpdate</c>.
        /// </summary>
        public static event System.Action<Vector3> FocusRequested;

        /// <summary>
        /// AS3 <c>Obj.command("show")</c> (<c>Obj.as:221-229</c>) — focus the camera on
        /// <paramref name="worldPosition"/> (a unit's <c>transform.position</c>).
        /// </summary>
        public static void ShowOnUnit(Vector3 worldPosition)
        {
            ShowOn = true;
            ShowTarget = worldPosition;
            FocusRequested?.Invoke(worldPosition);
        }

        /// <summary>
        /// AS3 <c>Script.com("show")</c> (<c>Script.as:416-419</c>) — clears the camera's focus pan.
        /// </summary>
        public static void ClearShowOn()
        {
            ShowOn = false;
        }

        /// <summary>AS3 <c>World.w.quake(param1, param2)</c> (<c>World.as:1420-1447</c>) clamps the
        /// camera's shake offset to ±20 px; <c>Location.earthQuake(40)</c> calls
        /// <c>quake(40, 10)</c> (<c>Location.as:3032-3039</c>).</summary>
        public const float MaxQuakePixels = 20f;

        /// <summary>How long a quake offset decays over, in seconds.</summary>
        const float QuakeDurationSeconds = 0.35f;

        /// <summary>The latched quake strength in pixels (<c>0</c> when idle), clamped to
        /// <see cref="MaxQuakePixels"/>.</summary>
        public static float QuakeMagnitude { get; private set; }

        /// <summary>Seconds left on the current quake decay.</summary>
        public static float QuakeTimeRemaining { get; private set; }

        static float s_quakePhase;

        /// <summary>
        /// Raised whenever <see cref="RequestQuake"/> is called, with the requested magnitude
        /// (<c>40</c> from the raider boss's <c>quake()</c>). Lets an offline fixture observe the shake
        /// request without running <c>LateUpdate</c>, the same contract as
        /// <see cref="FocusRequested"/>.
        /// </summary>
        public static event System.Action<float> QuakeRequested;

        /// <summary>
        /// AS3 <c>Location.earthQuake</c> / <c>World.quake</c> — request a camera shake. The port has
        /// no per-room quake buffer yet, so the largest recent request wins; the offset in
        /// <c>LateUpdate</c> applies <see cref="MaxQuakePixels"/> and decays it with a deterministic
        /// oscillation (no new unseeded RNG site).
        /// </summary>
        public static void RequestQuake(float magnitude)
        {
            if (magnitude <= 0f) return;

            QuakeMagnitude = Mathf.Clamp(magnitude, 0f, MaxQuakePixels);
            QuakeTimeRemaining = QuakeDurationSeconds;
            s_quakePhase = 0f;
            QuakeRequested?.Invoke(magnitude);
        }

        /// <summary>Drop any active quake — fixtures and room transitions.</summary>
        public static void ResetQuakeForTests()
        {
            QuakeMagnitude = 0f;
            QuakeTimeRemaining = 0f;
            s_quakePhase = 0f;
        }

        static Vector3 ConsumeQuakeOffset()
        {
            if (QuakeTimeRemaining <= 0f) return Vector3.zero;

            float dt = UnityEngine.Time.deltaTime;
            QuakeTimeRemaining = Mathf.Max(0f, QuakeTimeRemaining - dt);
            s_quakePhase += dt * 90f;

            float fade = QuakeTimeRemaining / QuakeDurationSeconds;
            float amplitudeUnits = QuakeMagnitude * fade * 0.01f; // pixels -> Unity units (100 px/unit)
            return new Vector3(
                Mathf.Sin(s_quakePhase) * amplitudeUnits,
                Mathf.Cos(s_quakePhase * 1.7f) * amplitudeUnits * 0.25f,
                0f);
        }

        /// <summary>Standard room size in Unity units: 48 x 25 cells of 40 px at 100 px/unit.</summary>
        public static Vector2 RoomSizeUnity => WorldConstants.CellSizePixels / 100f;

        /// <summary>
        /// The centre of the room cell containing <paramref name="playerWorldUnity"/>, in Unity units.
        /// Deliberately mirrors <c>RoomTransitionManager</c>'s "no target door -> centre of room"
        /// arithmetic, including the land-Y flip: a room at row r spans [-r*H, (1-r)*H).
        /// </summary>
        /// <remarks>
        /// Derived from the player's position rather than from a room-change event, so door
        /// transitions, edge walks, restored rooms and save loads all re-centre with no wiring.
        /// Standard-sized fallback only: this resolves the <b>land cell</b>, not the live room, so it
        /// cannot see a room's own size. The camera prefers the live room's own centre and extent
        /// (<see cref="GetRoomFitCenter"/>, <see cref="GetRoomFitOrthoSize"/>) whenever the target's
        /// motor reports one, and falls back to this land-cell answer only for a roomless scene.
        /// </remarks>
        public static Vector3 GetStaticRoomCenter(Vector3 playerWorldUnity)
        {
            Vector2 pixel = WorldCoordinates.UnityToPixel(playerWorldUnity);
            Vector3Int land = WorldCoordinates.WorldToLand(pixel);
            Vector2 centerPixel = new Vector2(
                (land.x + 0.5f) * WorldConstants.CellSizePixels.x,
                WorldCoordinates.LandRowToWorldPixelY(land.y) + 0.5f * WorldConstants.CellSizePixels.y);
            return WorldCoordinates.PixelToUnity(centerPixel);
        }

        /// <summary>
        /// Orthographic size that fits the whole room at the current aspect ratio — the port's
        /// equivalent of AS3 <c>scaleV = min(screenX/maxsx, screenY/maxsy)</c>. At 16:9 this is
        /// 5.4 rather than the scene's 5.0, which is the difference between seeing all 19.2 units
        /// of room width and clipping ~140 px off the sides.
        /// </summary>
        public static float GetStaticOrthoSize(float aspect)
        {
            Vector2 room = RoomSizeUnity;
            return Mathf.Max(room.y * 0.5f, room.x * 0.5f / Mathf.Max(0.1f, aspect));
        }

        /// <summary>
        /// True when <paramref name="room"/> is an <b>oversized sky room</b> — the case
        /// <c>Land.as:1267-1272</c> zooms out for (<c>if(this.loc.sky) { ... cam.setZoom(2); }</c>):
        /// the Thunder Head arena (<c>rooms_thunder/room_0_0</c>, <c>&lt;options sky="1" zoom="3"/&gt;</c>,
        /// generated as 144×75 cells = 5760×3000 px). A large non-sky room — the procedural lands'
        /// 64×32 default up to 500×250 — keeps the follow camera, and a standard 48×25 room answers
        /// false whether or not it is a sky room.
        ///
        /// <para><see cref="AutoFitOversizedSkyRooms"/> turns the auto-fit off: when false every room
        /// answers false so the F2 Camera tab can keep the follow camera in an oversized sky arena
        /// too.</para>
        ///
        /// <para><b>Why it is not "larger than the viewport".</b> The follow camera's default view
        /// (ortho 5 → ~1777×1000 px at 16:9) is already narrower than a standard 1920 px room, so a
        /// viewport test would fire on every room and turn the follow camera into the static one.
        /// The oracle's distinction is the room itself: a standard room fits the 1280×800 stage at
        /// <c>isZoom=2</c>, the arena does not and is shown in full at <c>scaleV = 0.222</c>.</para>
        /// </summary>
        public static bool NeedsWholeRoomFit(RoomInstance room)
        {
            if (!AutoFitOversizedSkyRooms) return false;
            if (room == null) return false;
            bool isSkyRoom = room.environment != null && room.environment.hasSky;
            return isSkyRoom && (room.width > WorldConstants.ROOM_WIDTH || room.height > WorldConstants.ROOM_HEIGHT);
        }

        /// <summary>
        /// Orthographic size that fits a whole oversized room at the current aspect — the port's
        /// equivalent of AS3 <c>Camera.setZoom(2)</c>: <c>scaleV = min(screenX/maxsx, screenY/maxsy)</c>
        /// (<c>Camera.as:123-126</c>). For the 5760×3000 px arena at 16:9 this is
        /// <c>max(15, 28.8/1.778) = 16.2</c> rather than the follow view's 5.
        /// </summary>
        public static float GetRoomFitOrthoSize(RoomInstance room, float aspect)
        {
            if (room == null) return 0f;
            float widthUnits = room.width * WorldConstants.TILE_SIZE / 100f;
            float heightUnits = room.height * WorldConstants.TILE_SIZE / 100f;
            return Mathf.Max(heightUnits * 0.5f, widthUnits * 0.5f / Mathf.Max(0.1f, aspect));
        }

        /// <summary>
        /// Centre of an oversized room in Unity world units — where the camera parks while the room
        /// is shown in full. AS3's <c>calc()</c> centres both axes when the scaled room is no bigger
        /// than the stage (<c>maxvx &lt;= 0</c> → <c>vx = -maxvx/2</c>, <c>maxvy &lt; 0</c> →
        /// <c>vy = -maxvy/2</c>; <c>Camera.as:230-249</c>): the arena's <c>maxvx</c> is exactly 0 at
        /// the oracle's stage and negative at a wider one, so the view is the room's centre, not the
        /// player's.
        /// </summary>
        public static Vector3 GetRoomFitCenter(RoomInstance room)
        {
            if (room == null) return Vector3.zero;
            Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
            float widthPx = room.width * WorldConstants.TILE_SIZE;
            float heightPx = room.height * WorldConstants.TILE_SIZE;
            return WorldCoordinates.PixelToUnity(new Vector2(
                origin.x + widthPx * 0.5f,
                origin.y + heightPx * 0.5f));
        }

        [Header("Target")]
        [Tooltip("The target to follow (usually the player)")]
        public Transform target;

        [Header("Follow Settings")]
        [Tooltip("How quickly the camera catches up to target movement")]
        [Range(0.1f, 10f)]
        public float smoothSpeed = 5f;

        [Tooltip("Offset from the target position")]
        public Vector3 offset = new Vector3(0, 0, -10);

        [Header("Pixel Snap")]
        [Tooltip("Snaps the camera to the world pixel grid to reduce sprite/background blur from subpixel movement.")]
        public bool snapToPixelGrid = true;

        [Tooltip("World pixels per Unity unit. Matches the map renderer's 100 px = 1 unit convention.")]
        [Min(1f)]
        public float pixelsPerUnit = 100f;

        [Header("Bounds (Optional)")]
        [Tooltip("Should the camera stay within bounds?")]
        public bool useBounds = false;

        [Tooltip("Minimum bounds for camera position")]
        public Vector2 minBounds;

        [Tooltip("Maximum bounds for camera position")]
        public Vector2 maxBounds;

        private Camera _camera;

        /// <summary>
        /// The orthographic size to restore once whole-room fit / static mode turns off — the scene's
        /// authored follow size (5). Captured in <see cref="Awake"/> from the camera so a room
        /// transition snap that runs before the first <c>LateUpdate</c> cannot poison the restore
        /// value; negative = not captured yet.
        /// </summary>
        private float _followOrthographicSize = -1f;

        private void Awake()
        {
            _camera = GetComponent<Camera>();
            if (_camera != null && _followOrthographicSize < 0f)
                _followOrthographicSize = _camera.orthographicSize;
        }

        /// <summary>
        /// The motor the current <see cref="target"/> carries — the live room source, read fresh
        /// every frame from <see cref="IMovementMotor.CurrentRoom"/>. That is the same room object
        /// <c>PlayerLocomotionController</c> reads its <c>levitoff</c>/<c>sky</c> flags from, so the
        /// camera cannot disagree with the movement about which room is current (transitions,
        /// restores, console teleports all update the motor).
        /// </summary>
        private IMovementMotor _roomMotor;
        private Transform _roomMotorTarget;

        private RoomInstance ResolveCurrentRoom()
        {
            if (target == null)
            {
                return null;
            }

            if (_roomMotorTarget != target)
            {
                _roomMotorTarget = target;
                _roomMotor = target.GetComponentInParent<IMovementMotor>();
            }

            return _roomMotor != null ? _roomMotor.CurrentRoom : null;
        }

        private RoomInstance ResolveFitRoom()
        {
            RoomInstance room = ResolveCurrentRoom();
            return NeedsWholeRoomFit(room) ? room : null;
        }

        private void LateUpdate()
        {
            using (PFE.Core.Profiling.PfeViewMarkers.CameraLateUpdate.Auto())
            {
            if (_camera == null)
                _camera = GetComponent<Camera>();
            Camera cam = _camera;

            Vector3 quakeOffset = ConsumeQuakeOffset();

            // Whole-room fit for an oversized room (the Thunder Head arena): AS3 `Land.as:1267-1272`
            // forces `cam.setZoom(2)` on entry to a sky room, which fits the whole 5760×3000 arena
            // onto one stage at `scaleV = min(1280/5760, 800/3000)` and centres it — the view never
            // scrolls. Without this the follow camera showed ~1/9 of the arena at 1:1 ("really narrow
            // screen"). It sits above the static branch because the oracle forces zoom 2 in a sky
            // room regardless of the player's zoom setting (`Camera.as:166-173`).
            RoomInstance fitRoom = ResolveFitRoom();
            if (fitRoom != null && cam != null)
            {
                Vector3 fitCenter = GetRoomFitCenter(fitRoom);
                Vector3 fitParked = fitCenter + new Vector3(0f, 0f, offset.z);
                if (snapToPixelGrid)
                    fitParked = SnapToPixelGrid(fitParked);
                transform.position = fitParked + quakeOffset;

                if (_followOrthographicSize < 0f)
                    _followOrthographicSize = cam.orthographicSize;
                float roomFit = GetRoomFitOrthoSize(fitRoom, cam.aspect);
                if (!Mathf.Approximately(cam.orthographicSize, roomFit))
                    cam.orthographicSize = roomFit;
                return;
            }

            // The static branch comes BEFORE the target null-guard: a room-static camera needs no
            // player to know where to sit, and the F2 tab must work in a scene with no player.
            // It fits the LIVE room when one is reachable, so a large non-sky procedural room
            // (RandomRooms 64×32 .. 500×250) shows whole instead of being framed at the standard
            // 48×25 land-cell rect; the land-cell helpers still cover a roomless scene.
            if (StaticRoomCamera)
            {
                RoomInstance staticRoom = ResolveCurrentRoom();
                Vector3 anchor = target != null ? target.position : transform.position;
                Vector3 center = staticRoom != null ? GetRoomFitCenter(staticRoom) : GetStaticRoomCenter(anchor);
                Vector3 parked = center + new Vector3(0f, 0f, offset.z);
                if (snapToPixelGrid)
                    parked = SnapToPixelGrid(parked);
                transform.position = parked + quakeOffset;

                if (cam != null)
                {
                    if (_followOrthographicSize < 0f)
                        _followOrthographicSize = cam.orthographicSize;
                    float fit = staticRoom != null
                        ? GetRoomFitOrthoSize(staticRoom, cam.aspect)
                        : GetStaticOrthoSize(cam.aspect);
                    if (!Mathf.Approximately(cam.orthographicSize, fit))
                        cam.orthographicSize = fit;
                }
                return;
            }

            // Leaving static mode: restore the framing the scene was authored with, exactly once.
            if (_followOrthographicSize >= 0f)
            {
                if (cam != null)
                    cam.orthographicSize = _followOrthographicSize;
                _followOrthographicSize = -1f;
            }

            // A scripted focus (`show` on a unit) takes over from the player follow until the pan
            // arrives. AS3's camera blends toward `showX/showY` while `showOn` is set
            // (`Camera.as:178-215`); this is the follow-camera equivalent.
            if (ShowOn)
            {
                Vector3 showPosition = new Vector3(ShowTarget.x, ShowTarget.y, 0f) + offset;
                Vector3 advanced = Vector3.Lerp(
                    transform.position, showPosition, smoothSpeed * UnityEngine.Time.deltaTime);
                if (snapToPixelGrid)
                    advanced = SnapToPixelGrid(advanced);
                transform.position = advanced + quakeOffset;

                Vector2 residual = new Vector2(
                    advanced.x - ShowTarget.x, advanced.y - ShowTarget.y);
                if (residual.sqrMagnitude <= 0.0025f)
                    ShowOn = false;
                return;
            }

            if (target == null)
            {
                transform.position += quakeOffset;
                return;
            }

            // Calculate desired position
            Vector3 desiredPosition = target.position + offset;

            // Apply bounds if enabled
            if (useBounds)
            {
                desiredPosition.x = Mathf.Clamp(desiredPosition.x, minBounds.x, maxBounds.x);
                desiredPosition.y = Mathf.Clamp(desiredPosition.y, minBounds.y, maxBounds.y);
            }

            // Smoothly interpolate to desired position
            Vector3 smoothedPosition = Vector3.Lerp(
                transform.position,
                desiredPosition,
                smoothSpeed * UnityEngine.Time.deltaTime
            );

            if (snapToPixelGrid)
            {
                smoothedPosition = SnapToPixelGrid(smoothedPosition);
            }

            transform.position = smoothedPosition + quakeOffset;
            }
        }

        /// <summary>
        /// Set the target to follow at runtime.
        /// </summary>
        public void SetTarget(Transform newTarget)
        {
            target = newTarget;
        }

        /// <summary>
        /// Set camera bounds based on room dimensions.
        /// </summary>
        public void SetBounds(Vector2 min, Vector2 max)
        {
            minBounds = min;
            maxBounds = max;
            useBounds = true;
        }

        /// <summary>
        /// Clear bounds and allow free camera movement.
        /// </summary>
        public void ClearBounds()
        {
            useBounds = false;
        }

        private Vector3 SnapToPixelGrid(Vector3 position)
        {
            float unitsPerPixel = 1f / Mathf.Max(1f, pixelsPerUnit);
            position.x = Mathf.Round(position.x / unitsPerPixel) * unitsPerPixel;
            position.y = Mathf.Round(position.y / unitsPerPixel) * unitsPerPixel;
            return position;
        }
    }
}
