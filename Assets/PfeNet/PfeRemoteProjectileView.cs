using PFE.Data.Definitions;
using PFE.Sim.State;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// One host-replicated transient drawn on a client — the display-only stand-in for
    /// <see cref="PFE.Entities.Weapons.Projectile"/> / <c>ThrownObject</c> / <c>MineObject</c>. It is
    /// the consumer half of slice 3: the host already projects every live transient as a
    /// <see cref="SimProjectileState"/> in <c>SimRoomDelta.Projectiles</c>; this class turns a record
    /// into a sprite and keeps it there until the reconciler drops it.
    ///
    /// <para><b>Display-only, for the same reason the remote body is.</b> The host simulates every
    /// round; a client-side <c>Projectile</c> would integrate its own velocity against the position
    /// the host just replicated, run its own hit sweep and spend damage the host already spent. The
    /// view never touches physics: no rigidbody, no collider, no damage system, no registry id. It
    /// writes the root transform from the record and plays the flight/impact frames.</para>
    ///
    /// <para><b>What it draws, per <see cref="SimTransientKind"/>.</b> A fired round uses the weapon's
    /// <c>projectileVisual</c> with the same <c>default_ballistic</c> fallback
    /// <c>ProjectileFactory.ResolveVisual</c> applies (so a pistol round never renders as nothing);
    /// a thrown object or a mine uses the weapon's own <c>weaponVisual</c> art, exactly the
    /// <c>vis&lt;weaponId&gt;</c> family the spawner hands those entities. Animation cadence is the
    /// visual's frame rate for a round (AS3 <c>vis</c> timeline) and the sim clock's 30 Hz for a
    /// thrown strip, matching <c>ThrownObject.UpdateThrownAnimation</c>.</para>
    ///
    /// <para><b>What it deliberately does not draw.</b> Beam stretch (<c>vis.@spring</c>) — that needs
    /// the live muzzle, which is not on the wire, so a laser draws as its round sprite. Thrown spin
    /// (<c>PhisBullet.dr</c>) — the spin rate is not captured, so a grenade does not tumble. Explosion
    /// particles remain host-side truth. These are presentation gaps, not desyncs: position, facing
    /// and lifetime are the host's.</para>
    ///
    /// <para><b>The one impact visual that IS replicated: the wall mark.</b> A round's
    /// <see cref="SimProjectileState.IsImpacting"/> / <c>HasDetonated</c> latch is the host's own
    /// arrival event, so a client can stamp one cosmetic decal at the replicated position without a
    /// second event on the wire. The weapon's <c>decalType</c> picks the art, and
    /// <see cref="PfeRemoteProjectileRules.DecalFrameRoll"/> picks the frame from the entity hash so
    /// every client shows the same crack. Material and the host's blocked/damage verdict are not
    /// replicated, so the mark resolves against a neutral concrete wall with the full (unblocked)
    /// variant. <c>_decalStamped</c> keeps it to at most one mark per round.</para>
    ///
    /// <para><b>Built disabled, then activated</b> — the same convention as <see cref="PfeRemoteBody"/>:
    /// every <c>Awake</c> in this repo resolves siblings with one non-retrying <c>GetComponent</c>, so
    /// the renderer child must exist before anything runs.</para>
    /// </summary>
    public sealed class PfeRemoteProjectileView : MonoBehaviour
    {
        private SpriteRenderer _renderer;
        private Sprite[] _frames;
        private float _frameRate;
        private bool _loop;
        private int _flightFrameCount;
        private bool _impacting;
        private uint _lastSequence;
        private float _frameTimer;
        private int _frameIndex;

        private byte _kind;
        private DecalType _decalType;
        private float _destroyTiles;
        private bool _decalStamped;
        private RoomInstance _localRoom;

        // Display-only interpolation buffer (F-12 Wave 2A): same discipline as PfeRemoteBody —
        // samples re-aim the buffer, Update() eases toward the target and owns the transform
        // write every render frame.
        private bool _hasInterpTarget;
        private float _prevPx, _prevPy;
        private float _targetPx, _targetPy;
        private float _interpElapsed;
        private float _vx, _vy;
        private float _ax, _ay;
        private long _lastTick;
        private float _sampleWindowSeconds = PfeRemoteProjectileRules.DefaultSampleWindowSeconds;
        private bool _hasMultipleSamples;

        /// <summary>How many motion samples this view applied. The play-test readback for "projectile
        /// state reached the wire": a firefight in view must move this on the client.</summary>
        public int SampledStates { get; private set; }

        /// <summary>The record hash this view was built for — the reconciler sweeps by it.</summary>
        public ulong EntityHash { get; private set; }

        /// <summary>
        /// Build one view for <paramref name="kind"/>, drawing <paramref name="weapon"/>'s art (null
        /// weapon: the renderer stays disabled — an honest empty state, never a white box). The view
        /// is positioned from the record's first sample BEFORE it can draw; creation only builds.
        ///
        /// <para><b>The order here is the fix, not a style.</b> The renderer used to be enabled by
        /// <see cref="Bind"/> and the transform written only by the next <c>Update</c>, so any view
        /// whose first sample was refused (<see cref="ApplyState"/>'s ordering gate) or whose
        /// <c>Update</c> never ran stayed <i>visible at the world origin</i> for the whole life of the
        /// record — which is exactly "the host fires and the client sees bullets at 0,0" in the
        /// play-test, with every counter reading normally. Three separate guarantees replace that:</para>
        /// <list type="number">
        /// <item><description><see cref="Bind"/> never enables the renderer.</description></item>
        /// <item><description>The first sample is adopted unconditionally — a view that has never
        /// drawn anything has no ordering to protect, so the wrap-safe gate must not be what decides
        /// whether a brand-new round has a position.</description></item>
        /// <item><description>The transform is written here, synchronously, rather than waiting for
        /// the first <c>Update</c>: activation and the first <c>Update</c> are not guaranteed to be
        /// the same frame, and the gap was a frame of sprite at (0,0).</description></item>
        /// </list>
        /// </summary>
        public static PfeRemoteProjectileView Create(
            ulong entityHash, byte kind, WeaponDefinition weapon, in SimProjectileState firstState,
            RoomInstance localRoom = null, long snapshotTick = 0)
        {
            var go = new GameObject("PfeRemote" + SimTransientKind.NameOf(kind));
            go.SetActive(false);

            var visualChild = new GameObject("Visual");
            visualChild.transform.SetParent(go.transform, false);
            var renderer = visualChild.AddComponent<SpriteRenderer>();
            renderer.sortingLayerName = ProjectileTemplateSpec.SortingLayerName;
            renderer.sortingOrder = ProjectileTemplateSpec.SortingOrder;
            renderer.enabled = false;

            var view = go.AddComponent<PfeRemoteProjectileView>();
            view.EntityHash = entityHash;
            view._localRoom = localRoom;
            view.Bind(renderer, kind, weapon);
            view._lastTick = snapshotTick;
            view.PlaceFromFirstSample(in firstState);

            go.SetActive(true);
            return view;
        }

        /// <summary>Normalize the two art families into the frame strip this view plays.</summary>
        private void Bind(SpriteRenderer renderer, byte kind, WeaponDefinition weapon)
        {
            _renderer = renderer;
            _kind = kind;
            _decalType = weapon != null ? weapon.decalType : DecalType.None;
            _destroyTiles = weapon != null ? weapon.destroyTiles : 0f;

            if (kind == SimTransientKind.Projectile)
            {
                // The round family: visbul art. Same fallback as ProjectileFactory.ResolveVisual — a
                // weapon with no vbul fires the oracle's visualBullet, and a remote viewer must agree.
                ProjectileVisualDefinition visual = ProjectileVisualDefaults.Resolve(
                    weapon != null ? weapon.projectileVisual : null, LoadDefaultVisual());
                if (visual == null || !visual.HasFrames)
                {
                    // No art at all (definition missing or import gap): draw nothing, track everything.
                    _frames = null;
                    return;
                }

                _frames = visual.frames;
                _frameRate = visual.frameRate;
                _loop = visual.loop;
                _flightFrameCount = visual.flightFrameCount;

                // Enabled by PlaceFromFirstSample, never here: a sprite that is on screen before the
                // transform is written is a round drawn at the world origin. See Create.
                renderer.sprite = visual.FirstFrame;
                renderer.color = visual.colorTint;
                renderer.sortingOrder = visual.sortingOrder;
                visualChildTransform.localPosition = visual.localOffset;
                visualChildTransform.localRotation = Quaternion.Euler(0f, 0f, visual.localRotation);
                visualChildTransform.localScale = visual.localScale;
            }
            else
            {
                // Thrown object / mine: the weapon's own vis<weaponId> art (WThrow.as:38 vBullet =
                // vWeapon). The whole strip loops at the sim cadence, exactly ThrownObject's update.
                WeaponVisualDefinition visual = weapon != null ? weapon.weaponVisual : null;
                if (visual == null || !visual.HasFrames)
                {
                    _frames = null;
                    return;
                }

                _frames = visual.frames;
                _frameRate = PFE.Core.SimClock.FramesPerSecond;
                _loop = true;
                _flightFrameCount = 0;

                // Same rule as the round arm: the renderer is switched on after the position exists.
                renderer.sprite = visual.frames[0];
            }
        }

        private Transform visualChildTransform => _renderer != null ? _renderer.transform : null;

        /// <summary>The oracle's <c>visualBullet</c>, loaded once for every view that needs it.</summary>
        private static ProjectileVisualDefinition _defaultVisual;
        private static bool _defaultVisualLoaded;

        private static ProjectileVisualDefinition LoadDefaultVisual()
        {
            if (!_defaultVisualLoaded)
            {
                _defaultVisual = Resources.Load<ProjectileVisualDefinition>(
                    ProjectileVisualDefaults.ResourcePath);
                _defaultVisualLoaded = true;
            }
            return _defaultVisual;
        }

        /// <summary>
        /// Client: feed the view one host motion sample. The position does NOT go to the transform
        /// here — it re-aims the interpolation buffer (<see cref="PushInterpTarget"/>), and the
        /// per-render-frame <see cref="TickVisual"/> owns the single transform write. Samples
        /// arrive on the network's clock; transform writes happen on the display's clock. A sample
        /// that is not newer than the last applied one is refused (out-of-order unreliable
        /// delivery), so a view never steps backward.
        /// </summary>
        public bool ApplyState(in SimProjectileState state, long snapshotTick = 0)
        {
            if (!PfeRemoteProjectileRules.AcceptsSample(state.Sequence, _lastSequence)) return false;
            ApplySample(in state, snapshotTick);
            return true;
        }

        /// <summary>
        /// Adopt the record a view was created for: position, facing, impact latch, and — only now —
        /// the renderer. Runs once, from <see cref="Create"/>, and deliberately does not consult
        /// <see cref="PfeRemoteProjectileRules.AcceptsSample"/>: that gate exists to stop a *later*
        /// sample from stepping a drawn round backwards, and a view that has never drawn anything has
        /// no history to protect. Refusing the first sample used to leave the sprite enabled at the
        /// origin for the record's whole life (see <see cref="Create"/>).
        /// </summary>
        private void PlaceFromFirstSample(in SimProjectileState state)
        {
            ApplySample(in state, _lastTick);

            // Synchronously, not on the next Update: activation and the first Update are not
            // guaranteed to be the same frame, and the difference is a frame of sprite at (0,0).
            TickVisual(0f);

            if (_renderer != null && _frames != null) _renderer.enabled = true;
        }

        /// <summary>The half of <see cref="ApplyState"/> that both entry points share: everything
        /// after the ordering gate.</summary>
        private void ApplySample(in SimProjectileState state, long snapshotTick)
        {
            _lastSequence = state.Sequence;

            PushInterpTarget(in state, snapshotTick);

            // Facing along travel — the same test Projectile's view pass uses (velocity in px/s here,
            // so the epsilon is a pixel fraction, not the host's Unity-unit one).
            float speedSq = state.Vx * state.Vx + state.Vy * state.Vy;
            if (speedSq > 1f)
            {
                float angle = Mathf.Atan2(state.Vy, state.Vx) * Mathf.Rad2Deg;
                transform.rotation = Quaternion.Euler(0f, 0f, angle);
            }

            // Entering impact: jump into the impact strip if the art has one, then let Update play it
            // out. The view never despawns itself on the last impact frame — the reconciler owns the
            // lifetime, or a record the host still lists would respawn next snapshot and flicker.
            if (state.IsImpacting && !_impacting)
            {
                _impacting = true;
                if (_frames != null && _flightFrameCount > 0 && _flightFrameCount < _frames.Length)
                {
                    _frameIndex = _flightFrameCount;
                    _renderer.sprite = _frames[_frameIndex];
                }
            }

            if (PfeRemoteProjectileRules.ShouldStampImpactDecal(
                    _kind, state.IsImpacting, state.HasDetonated, _decalStamped))
            {
                _decalStamped = true;
                StampImpactDecal(in state);
            }

            SampledStates++;
        }

        private void StampImpactDecal(in SimProjectileState state)
        {
            if (_localRoom == null || _decalType == DecalType.None) return;
            TileDecalLayer decals = _localRoom.Decals;
            if (decals == null) return;

            Vector2 worldPx = new Vector2(state.Px, state.Py);
            TileData tile = FindSolidTileAtWorldPixel(_localRoom, worldPx);
            if (tile == null) return;

            bool destroyOn = _localRoom.environment == null || _localRoom.environment.destroyOn;
            TileHitDecision decision = TileHitRules.Resolve(
                tile,
                _destroyTiles,
                (int)_decalType,
                destroyOn: destroyOn,
                roomActive: true);
            if (!decision.DrawDecal) return;

            float roll = PfeRemoteProjectileRules.DecalFrameRoll(EntityHash);
            TileDecalResult decal = TileDecalRules.Resolve(
                decision.DecalType,
                (int)tile.material,
                decision.DecalBlocked,
                decision.DecalRatio,
                scaleRoll: roll,
                rotationRoll: roll,
                gateRoll: roll);

            decals.Stamp(
                decal,
                WorldCoordinates.PixelToUnity(worldPx),
                roll);
        }

        private static TileData FindSolidTileAtWorldPixel(RoomInstance room, Vector2 worldPx)
        {
            Vector2 localPx = worldPx - WorldCoordinates.RoomOriginPixel(room);
            TileData tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(localPx));
            if (tile != null && tile.IsSolid()) return tile;

            // When host depth roll is 0, PlaceInsideTile can leave the point on the tile's upper
            // right/top boundary where FloorToInt lands in the adjacent air cell; a 1-px probe
            // recovers the struck face without ever matching a mid-air unit hit.
            tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(new Vector2(localPx.x - 1f, localPx.y)));
            if (tile != null && tile.IsSolid()) return tile;

            tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(new Vector2(localPx.x + 1f, localPx.y)));
            if (tile != null && tile.IsSolid()) return tile;

            tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(new Vector2(localPx.x, localPx.y - 1f)));
            if (tile != null && tile.IsSolid()) return tile;

            tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(new Vector2(localPx.x, localPx.y + 1f)));
            if (tile != null && tile.IsSolid()) return tile;

            return null;
        }

        /// <summary>
        /// Client: re-aim the display interpolation at the newest host sample. Teleport-sized
        /// displacement snaps (a room transition, a fresh muzzle far from the old target); anything
        /// shorter opens a new window from the position the viewer actually sees, so a late sample
        /// eases instead of jumping.
        /// </summary>
        private void PushInterpTarget(in SimProjectileState state, long snapshotTick)
        {
            if (_hasInterpTarget)
            {
                PfeRemoteProjectileRules.EvaluatePosition(
                    _prevPx, _prevPy, _targetPx, _targetPy,
                    _vx, _vy, _ax, _ay,
                    _interpElapsed, _sampleWindowSeconds,
                    _impacting, _hasMultipleSamples,
                    out float currentPx, out float currentPy);

                if (PfeRemoteInterpolationRules.ShouldSnap(true, currentPx, currentPy, state.Px, state.Py))
                {
                    _prevPx = state.Px;
                    _prevPy = state.Py;
                }
                else
                {
                    _prevPx = currentPx;
                    _prevPy = currentPy;
                }

                _sampleWindowSeconds = PfeRemoteProjectileRules.ComputeSampleWindowSeconds(
                    _lastTick, snapshotTick, 1f / PFE.Core.SimClock.FramesPerSecond);
                _hasMultipleSamples = true;
            }
            else
            {
                _prevPx = state.Px;
                _prevPy = state.Py;
                _sampleWindowSeconds = PfeRemoteProjectileRules.DefaultSampleWindowSeconds;
                _hasMultipleSamples = false;
            }

            _targetPx = state.Px;
            _targetPy = state.Py;
            _vx = state.Vx;
            _vy = state.Vy;
            _ax = state.AccelerationX;
            _ay = state.AccelerationY;
            _lastTick = snapshotTick;
            _interpElapsed = 0f;
            _hasInterpTarget = true;
        }

        /// <summary>
        /// Client: advance the display interpolation one render frame and write the transform. Runs
        /// before the art guard so a view with unresolved art still moves — its counters say it did.
        /// </summary>
        private void TickVisual(float dt)
        {
            if (!_hasInterpTarget) return;

            _interpElapsed += dt;
            PfeRemoteProjectileRules.EvaluatePosition(
                _prevPx, _prevPy, _targetPx, _targetPy,
                _vx, _vy, _ax, _ay,
                _interpElapsed, _sampleWindowSeconds,
                _impacting, _hasMultipleSamples,
                out float px, out float py);
            transform.position = WorldCoordinates.PixelToUnity(new Vector2(px, py));
        }

        private void Update()
        {
            TickVisual(Time.deltaTime);
            if (_renderer == null || _frames == null || _frames.Length < 2 || _frameRate <= 0f) return;

            _frameTimer += Time.deltaTime;
            float frameDuration = 1f / _frameRate;
            int next;
            while (_frameTimer >= frameDuration)
            {
                _frameTimer -= frameDuration;
                if (!PfeRemoteProjectileRules.TryAdvanceFrame(
                        _frames.Length, _flightFrameCount, _loop, _impacting, _frameIndex, out next))
                {
                    break;
                }
                _frameIndex = next;
                _renderer.sprite = _frames[_frameIndex];
            }
        }

        /// <summary>Tear one view down. Called by the reconciler's sweep and by
        /// <see cref="PfeRemoteProjectileDisplay.Clear"/>.</summary>
        public void DestroyView()
        {
            Destroy(gameObject);
        }
    }
}
