using System.Collections.Generic;
using PFE.Core;
using PFE.Entities.Player;
using PFE.Systems.Map.Scripting;
using UnityEngine;

namespace PFE.Systems.Map.Rendering
{
    public enum AreaTriggerType
    {
        Event,      // Purple - Tutorial tips, scripts, story/quest triggers
        Passage,    // Cyan - Room-to-room passage, ladder shaft, transition zone
        Teleport,   // Emerald Green - Level exit / teleport to new map
        Hazard      // Orange - Environmental hazard, radiation, trap
    }

    /// <summary>
    /// Presenter component attached to area trigger GameObjects.
    /// Polls the player's body rectangle against the area and routes enter/exit edges to
    /// <see cref="AreaTriggerSystem"/>, and renders debug overlays for 4 area types matching Flash AS3
    /// <c>World.w.showArea</c> / <c>visArea</c>.
    ///
    /// <para><b>There is no collider and no physics callback, and that is the fix.</b> AS3's
    /// <c>Area.step</c> compares its own rectangle against the player once per step
    /// (<c>Area.as:310-315</c>) — there is no physics event in the oracle at all. The port substituted
    /// a <c>BoxCollider2D</c> + <c>OnTriggerEnter2D</c>, and that substitution caused three separate
    /// reports of "the same dialog fired several times": the player rig carries two colliders (root box
    /// and <c>WeaponHitVolume</c>), so one entry arrived twice; the melee volume toggles its collider on
    /// every swing, so attacking inside an area re-fired it; and a room rebuild destroys the collider
    /// and creates a new one around a player who never moved, which Unity reports as a fresh enter.
    /// Polling has one activator by construction and no lifecycle to lose.</para>
    ///
    /// <para><b>The latch lives on the record, not here.</b> AS3 keeps <c>preactive</c> on the
    /// <c>Area</c>; a presenter is destroyed on every rebuild, so
    /// <see cref="ObjectInstance.areaOccupantMask"/> and
    /// <see cref="ObjectInstance.areaPortWasActive"/> hold the edges. This component is only the
    /// per-frame poller and the F8 debug overlay.</para>
    /// </summary>
    public sealed class AreaTriggerPresenter : MonoBehaviour
    {
        private static readonly List<AreaTriggerPresenter> _activePresenters = new List<AreaTriggerPresenter>();
        private static Sprite _whiteDebugSprite;
        private static bool? _debugOverride;

        private GameObject _debugVisualGo;
        private SpriteRenderer _debugSpriteRenderer;

        public ObjectInstance TriggerObject { get; private set; }
        public RoomInstance Room { get; private set; }
        public AreaTriggerSystem TriggerSystem { get; set; }
        public AreaTriggerType ResolvedType { get; private set; } = AreaTriggerType.Event;

        public static Color GetFillColor(AreaTriggerType type)
        {
            return type switch
            {
                AreaTriggerType.Event => new Color(0.65f, 0.1f, 0.85f, 0.35f),    // Purple / Violet
                AreaTriggerType.Passage => new Color(0.0f, 0.75f, 1.0f, 0.35f),   // Cyan / Sky Blue
                AreaTriggerType.Teleport => new Color(0.1f, 0.85f, 0.3f, 0.35f),  // Emerald Green
                AreaTriggerType.Hazard => new Color(1.0f, 0.45f, 0.0f, 0.35f),    // Orange
                _ => new Color(0.65f, 0.1f, 0.85f, 0.35f)
            };
        }

        public static Color GetWireColor(AreaTriggerType type)
        {
            return type switch
            {
                AreaTriggerType.Event => new Color(0.85f, 0.2f, 1.0f, 0.9f),
                AreaTriggerType.Passage => new Color(0.3f, 0.9f, 1.0f, 0.9f),
                AreaTriggerType.Teleport => new Color(0.3f, 1.0f, 0.5f, 0.9f),
                AreaTriggerType.Hazard => new Color(1.0f, 0.65f, 0.1f, 0.9f),
                _ => new Color(0.85f, 0.2f, 1.0f, 0.9f)
            };
        }

        public static AreaTriggerType ResolveAreaType(ObjectInstance trigger)
        {
            if (trigger == null) return AreaTriggerType.Event;

            // 1. Explicit attribute override
            string typeAttr = trigger.GetAttribute("areaType", trigger.GetAttribute("type", string.Empty));
            if (!string.IsNullOrEmpty(typeAttr))
            {
                if (typeAttr.Equals("passage", System.StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("pass", System.StringComparison.OrdinalIgnoreCase))
                    return AreaTriggerType.Passage;
                if (typeAttr.Equals("teleport", System.StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("tele", System.StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("exit", System.StringComparison.OrdinalIgnoreCase))
                    return AreaTriggerType.Teleport;
                if (typeAttr.Equals("hazard", System.StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("rad", System.StringComparison.OrdinalIgnoreCase) ||
                    typeAttr.Equals("trap", System.StringComparison.OrdinalIgnoreCase))
                    return AreaTriggerType.Hazard;
                if (typeAttr.Equals("event", System.StringComparison.OrdinalIgnoreCase))
                    return AreaTriggerType.Event;
            }

            // 2. Check if scripts contain gotoland actions (level transition / teleport)
            if (trigger.scripts != null)
            {
                for (int s = 0; s < trigger.scripts.Count; s++)
                {
                    var script = trigger.scripts[s];
                    if (script?.actions == null) continue;
                    for (int a = 0; a < script.actions.Count; a++)
                    {
                        if (string.Equals(script.actions[a].act, "gotoland", System.StringComparison.OrdinalIgnoreCase))
                        {
                            return AreaTriggerType.Teleport;
                        }
                    }
                }
            }

            // 3. Identify by uid, mess, or objectId
            string uid = trigger.uid ?? string.Empty;
            string mess = trigger.GetAttribute("mess", string.Empty);
            string id = trigger.objectId ?? string.Empty;

            if (mess.StartsWith("trTele", System.StringComparison.OrdinalIgnoreCase) ||
                uid.StartsWith("trTele", System.StringComparison.OrdinalIgnoreCase) ||
                uid.IndexOf("exit", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("portal", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                mess.IndexOf("portal", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return AreaTriggerType.Teleport;
            }

            if (mess.IndexOf("pass", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("pass", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("shaft", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("ladder", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("door", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("pass", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return AreaTriggerType.Passage;
            }

            if (uid.IndexOf("rad", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("hazard", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                uid.IndexOf("trap", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("rad", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                mess.IndexOf("rad", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return AreaTriggerType.Hazard;
            }

            return AreaTriggerType.Event;
        }

        public static bool ShowDebugVisuals
        {
            get
            {
                if (_debugOverride.HasValue) return _debugOverride.Value;
                var settings = Resources.Load<PfeDebugSettings>("PfeDebugSettings");
                return settings != null && settings.ShowAreaTriggerDebug;
            }
            set
            {
                _debugOverride = value;
                var settings = Resources.Load<PfeDebugSettings>("PfeDebugSettings");
                if (settings != null)
                {
                    settings.ShowAreaTriggerDebug = value;
                }
                UpdateAllDebugVisuals();
            }
        }

        public static void SetDebugOverride(bool? overrideValue)
        {
            _debugOverride = overrideValue;
            UpdateAllDebugVisuals();
        }

        public static void UpdateAllDebugVisuals()
        {
            for (int i = _activePresenters.Count - 1; i >= 0; i--)
            {
                if (_activePresenters[i] != null)
                {
                    _activePresenters[i].UpdateDebugVisual();
                }
                else
                {
                    _activePresenters.RemoveAt(i);
                }
            }
        }

        private void Awake()
        {
            // No collider to build. The trigger is a poll — see the class remarks for the three
            // defects the physics substitution caused.
        }

        private void OnEnable()
        {
            if (!_activePresenters.Contains(this))
            {
                _activePresenters.Add(this);
            }
            UpdateDebugVisual();
        }

        private void OnDisable()
        {
            _activePresenters.Remove(this);
            if (_debugVisualGo != null)
            {
                _debugVisualGo.SetActive(false);
            }
        }

        private void Update()
        {
            // A script can flip `isActive` at any time (`<s act="on" targ="nioLift1"/>`), and that
            // flag is what decides whether the area's own `<scr>`/`mess` may fire. Nothing subscribes
            // to `AreaTriggerSystem.OnObjectStateChanged`, so before this poll a scripted `off` left
            // the area live — and a scripted `on` on an area that started with `off="1"` changed
            // nothing, i.e. the button appeared to do nothing to the area itself.
            SyncActiveState();

            // The player-overlap half of `Area.step()` — AS3 `this.active = areaTest(loc.gg)`.
            TickAreaOverlap();

            // `@port` is a second, independent rectangle test in the oracle (`Area.as:346-350`), and
            // its activator may be an enemy rather than the player. See `TryTickAreaPort`.
            TickAreaPort();

            // Hotkey F8 to toggle area trigger debug visuals at runtime
            bool f8Pressed = Input.GetKeyDown(KeyCode.F8) ||
                (UnityEngine.InputSystem.Keyboard.current != null && UnityEngine.InputSystem.Keyboard.current.f8Key.wasPressedThisFrame);

            if (f8Pressed)
            {
                ShowDebugVisuals = !ShowDebugVisuals;
                Debug.Log($"[AreaTriggerPresenter] Area Trigger debug overlay: {(ShowDebugVisuals ? "ENABLED" : "DISABLED")}");
            }
        }

        /// <summary>
        /// One poll of the player-overlap rectangle, and the enter/exit edge it produces.
        ///
        /// <para><b>The latch is read from and written to the <see cref="ObjectInstance"/>, not this
        /// component.</b> A presenter is destroyed and rebuilt by <c>RoomVisualController.ClearVisuals</c>
        /// on every room rebuild, and a latch kept here reset to "outside" — which manufactured an enter
        /// for a player who had not moved, replaying the room's story script. The record survives the
        /// rebuild, so this is the object's own memory of "he is already in here", which is exactly what
        /// AS3's <c>preactive</c> is.</para>
        ///
        /// <para>Bit 0 is the local player, the only activator a single-player session has. The mask
        /// exists so host-authoritative co-op can add a bit per peer slot without changing this shape.</para>
        /// </summary>
        private void TickAreaOverlap()
        {
            if (TriggerObject == null || TriggerSystem == null || Room == null) return;

            int mask = TriggerObject.areaOccupantMask;
            bool wasInside = (mask & AreaOccupantLocalPlayerBit) != 0;

            if (!TriggerSystem.TryTickAreaOverlap(Room, TriggerObject, wasInside, out bool isInside))
            {
                // No live room or no player body yet. Leave the latch alone: an absent player is
                // transient (the room is presented before he spawns), not "he walked out".
                return;
            }

            // Both edges, tested separately: `ShouldExit` is NOT `!ShouldEnter` — see its remarks.
            bool entering = AreaTriggerSystem.ShouldEnter(wasInside, isInside);
            bool leaving = AreaTriggerSystem.ShouldExit(wasInside, isInside);
            if (!entering && !leaving) return;

            TriggerObject.areaOccupantMask = isInside
                ? (mask | AreaOccupantLocalPlayerBit)
                : (mask & ~AreaOccupantLocalPlayerBit);

            if (entering) TriggerSystem.OnPlayerEnter(Room, TriggerObject);
            else TriggerSystem.OnPlayerExit(Room, TriggerObject);
        }

        /// <summary>Bit 0 of <see cref="ObjectInstance.areaOccupantMask"/> — the local player.</summary>
        private const int AreaOccupantLocalPlayerBit = 1;

        /// <summary>
        /// Re-applies the record's <see cref="ObjectInstance.isActive"/> to the debug overlay when it
        /// changed since the last frame.
        ///
        /// <para>There is no collider to enable any more. The overlap test reads
        /// <c>isActive</c> itself (see <c>AreaTriggerSystem.TryTickAreaOverlap</c>), so an inactive
        /// area simply reports "no overlap" — the same thing a disabled collider used to mean, minus
        /// the physics callback.</para>
        /// </summary>
        private void SyncActiveState()
        {
            if (TriggerObject == null) return;

            bool active = TriggerObject.isActive;
            if (active == _lastActiveState) return;

            UpdateActiveState();
        }

        private bool _lastActiveState;

        /// <summary>
        /// Whether this area authored a usable <c>@port</c>, resolved once in <see cref="Initialize"/>.
        /// </summary>
        private bool _hasPort;

        /// <summary>
        /// The previous poll's answer — AS3 <c>preactive</c> (<c>Area.as:25</c>), which is what makes a
        /// teleport fire on the rising edge only.
        ///
        /// <para><b>Mirrored onto the record, not just held here.</b> A presenter is destroyed by
        /// <c>RoomVisualController.ClearVisuals</c> on every room rebuild; a latch that lived only on
        /// the component reset to "outside" and re-teleported the player who was still standing in the
        /// portal — the reported "the room I just entered throws me back". <c>ObjectInstance</c>
        /// survives the rebuild, so the latch lives there and this field is only its per-frame
        /// cache.</para>
        /// </summary>
        private bool _portActiveLast;

        /// <summary>
        /// One poll of this area's <c>@port</c>. Stops asking after the first frame only when the area
        /// authored no port at all — both activator halves (enemy and player) answer <c>true</c>.
        /// </summary>
        private void TickAreaPort()
        {
            if (!_hasPort || TriggerObject == null || TriggerSystem == null)
            {
                return;
            }

            bool stillPortable = TriggerSystem.TryTickAreaPort(Room, TriggerObject, _portActiveLast, out bool active);
            _portActiveLast = active;
            TriggerObject.areaPortWasActive = active;

            if (!stillPortable)
            {
                _hasPort = false;
            }
        }

        public void Initialize(RoomInstance room, ObjectInstance trigger, AreaTriggerSystem triggerSystem = null)
        {
            Room = room;
            TriggerObject = trigger;
            TriggerSystem = triggerSystem;
            ResolvedType = ResolveAreaType(trigger);

            EnsureColliderless();
            _lastActiveState = trigger != null && trigger.isActive;
            _hasPort = trigger != null &&
                       AreaPortRules.TryParsePort(trigger.GetAttribute("port", string.Empty), out _, out _);
            _portActiveLast = trigger != null && trigger.areaPortWasActive;
            UpdateDebugVisual();
        }

        /// <summary>
        /// Drops any <c>BoxCollider2D</c> left behind by an older build or a scene that still carries
        /// one.
        ///
        /// <para>A stray trigger collider would re-introduce the exact defect this rewrite removed:
        /// <c>MeleeHitVolume.SetActive</c> toggles a second player collider on every swing, so a
        /// leftover area collider would keep firing enter/exit pairs mid-fight. Presenters are created
        /// at runtime and never serialised, but the destroy is cheap and it makes the invariant local
        /// rather than a convention.</para>
        /// </summary>
        private void EnsureColliderless()
        {
            BoxCollider2D stray = GetComponent<BoxCollider2D>();
            if (stray == null) return;

            if (Application.isPlaying) Destroy(stray);
            else DestroyImmediate(stray);
        }

        /// <summary>
        /// Public refresh entry point, still called by <c>RoomObjectVisualManager</c> after it flips an
        /// object's <c>isActive</c>.
        /// </summary>
        public void UpdateActiveState()
        {
            _lastActiveState = TriggerObject != null && TriggerObject.isActive;
            UpdateDebugVisual();
        }

        public void UpdateDebugVisual()
        {
            bool shouldShow = ShowDebugVisuals && (TriggerObject == null || TriggerObject.isActive);

            if (!shouldShow)
            {
                if (_debugVisualGo != null)
                {
                    _debugVisualGo.SetActive(false);
                }
                return;
            }

            EnsureDebugVisual();
            if (_debugVisualGo != null)
            {
                _debugVisualGo.SetActive(true);
                if (_debugSpriteRenderer != null)
                {
                    _debugSpriteRenderer.color = GetFillColor(ResolvedType);
                }
            }
        }

        private void EnsureDebugVisual()
        {
            if (_debugVisualGo != null) return;

            _debugVisualGo = new GameObject("__AreaDebugVisual");
            _debugVisualGo.transform.SetParent(transform, false);
            // Centered on the collider offset (0.5, 0.5) so that centered sprite aligns perfectly
            _debugVisualGo.transform.localPosition = new Vector3(0.5f, 0.5f, 0f);
            _debugVisualGo.transform.localScale = Vector3.one;

            _debugSpriteRenderer = _debugVisualGo.AddComponent<SpriteRenderer>();
            _debugSpriteRenderer.sprite = GetWhiteDebugSprite();
            _debugSpriteRenderer.color = GetFillColor(ResolvedType);
            _debugSpriteRenderer.sortingLayerName = MapSortingLayers.Foreground;
            _debugSpriteRenderer.sortingOrder = 999;
        }

        private static Sprite GetWhiteDebugSprite()
        {
            if (_whiteDebugSprite == null)
            {
                var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                tex.SetPixel(0, 0, Color.white);
                tex.Apply();
                _whiteDebugSprite = Sprite.Create(tex, new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f), 1f);
            }
            return _whiteDebugSprite;
        }

        private void OnDrawGizmos()
        {
            if (!ShowDebugVisuals) return;

            Vector3 center = transform.TransformPoint(new Vector3(0.5f, 0.5f, 0f));
            Vector3 size = new Vector3(Mathf.Abs(transform.lossyScale.x), Mathf.Abs(transform.lossyScale.y), 0.05f);

            Gizmos.color = GetFillColor(ResolvedType);
            Gizmos.DrawCube(center, size);

            Gizmos.color = GetWireColor(ResolvedType);
            Gizmos.DrawWireCube(center, size);

#if UNITY_EDITOR
            string idLabel = !string.IsNullOrEmpty(TriggerObject?.uid)
                ? TriggerObject.uid
                : (!string.IsNullOrEmpty(TriggerObject?.GetAttribute("mess")) ? TriggerObject.GetAttribute("mess") : "Area");
            string label = $"[{ResolvedType}] {idLabel}";
            UnityEditor.Handles.Label(center, label);
#endif
        }

    }
}
