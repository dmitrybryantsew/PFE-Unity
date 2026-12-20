using System.Collections.Generic;
using UnityEngine;
using VContainer;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.Weapons;
using PFE.Core;
using PFE.Core.Messages;
using MessagePipe;

namespace PFE.Entities.Weapons
{
    /// <summary>
    /// Trigger collider that moves between two world positions each flash frame
    /// during a melee weapon's strike window.
    ///
    /// MeleeWeaponController calls BindMove(prevTip, currTip) each flash frame
    /// while the strike is active. This moves the collider to the midpoint and
    /// scales it to cover the swept arc, so Unity trigger detection fires for
    /// anything the blade passes through.
    ///
    /// Outside the strike window SetActive(false) disables the collider entirely.
    ///
    /// On trigger enter: reads DamageContext from the controller's last ShotPlan
    /// and reports the hit to DamageSystem — same path as projectile hits.
    ///
    /// Setup:
    ///   1. Add to a child GameObject of the player's weapon object.
    ///   2. Add a CapsuleCollider2D (trigger, small size — BindMove resizes it).
    ///   3. MeleeWeaponController.HitVolume = this  (assigned by PlayerWeaponLoadout).
    ///
    /// AS3 equivalent: the vzz array sweep in WClub.actions() that updates hit
    /// points from mindlina to dlina along the weapon arc each frame.
    /// </summary>
    [RequireComponent(typeof(CapsuleCollider2D))]
    public sealed class MeleeHitVolume : MonoBehaviour, IMeleeHitVolume
    {
        // ── State ─────────────────────────────────────────────────────────────

        // Current damage context — set by PlayerWeaponLoadout from the latest ShotPlan.
        private bool          _hasDamageContext;
        private DamageContext _damageContext;

        /// <summary>
        /// AS3's <c>Bullet.tilehit</c> (<c>Bullet.as:73</c>). Set on the first tile the blade enters,
        /// and read by the tile branch's own guard (<c>:476</c>) — so a swing damages <b>one</b> tile
        /// and then stops looking, however many tiles the blade passes through afterwards.
        ///
        /// <para>Cleared on the hit volume's enable edge (<see cref="SetActive"/>), which is the
        /// port's stand-in for AS3's <c>WClub.shoot()</c> reset (<c>WClub.as:596</c>) — one clear per
        /// strike window, i.e. one per swing.</para>
        /// </summary>
        private bool _tileHitThisSwing;

        /// <summary>
        /// AS3's <c>Bullet.parr</c> (<c>Bullet.as:392-409</c>; cleared by <c>WKick.as:45</c>): the set
        /// of targets already struck by this swing, so multiple sweep lines crossing one unit hit it
        /// at most once. Cleared on the enable edge with the tile latch.
        /// </summary>
        [LocalOnly]
        private readonly HashSet<IDamageable> _hitTargetsThisSwing = new HashSet<IDamageable>();

        /// <summary>Reusable buffer for <see cref="Physics2D.OverlapCapsule"/> in the synchronous sweep.</summary>
        [LocalOnly]
        private readonly List<Collider2D> _sweepUnitBuffer = new List<Collider2D>(16);

        /// <summary>
        /// Thickness of the swept capsule, in world units. Club swings keep the fat 0.2 default; the
        /// dedicated hoof volume narrows it to 8 px (<c>0.08f</c>) so its sweep approximates AS3's
        /// point/bullet sweep instead of a wide box.
        /// </summary>
        [LocalOnly]
        public float SweepThickness { get; set; } = 0.2f;

        private CapsuleCollider2D _collider;
        private bool _isActive;

        // ── Injected ─────────────────────────────────────────────────────────

#pragma warning disable CS0649
        [Inject] private PFE.Systems.Combat.DamageSystem _damageSystem;
        [Inject] private ISoundService                  _soundService;
        [Inject] private ImpactSoundTable               _impactSoundTable;
        [Inject] private PFE.Systems.Particles.Adapters.RoomParticleEmitter _particles;
#pragma warning restore CS0649

        // ── Owner ─────────────────────────────────────────────────────────────

        /// <summary>
        /// The unit swinging this volume, resolved from the hierarchy — the volume is a child of the
        /// wielder's weapon object on both paths (<c>PlayerWeaponLoadout</c>'s scene child, and the
        /// child <c>EnemyWeaponMount</c> builds).
        /// </summary>
        private UnitController _ownerUnit;

        /// <summary>Whether the hierarchy has been walked. Cached, because a miss would otherwise re-walk every trigger.</summary>
        private bool _ownerResolved;

        // ── Initialization ────────────────────────────────────────────────────

        private void Awake()
        {
            // Before SetActive(false): the owner walk is a hierarchy query, and it is clearer to do it
            // while this object is still active.
            ResolveOwner();

            _collider = GetComponent<CapsuleCollider2D>();
            _collider.isTrigger = true;
            SetActive(false);
        }

        private void ResolveOwner()
        {
            if (_ownerResolved) return;
            _ownerResolved = true;
            _ownerUnit = GetComponentInParent<UnitController>();
        }

        /// <summary>
        /// Update the damage payload for this hit. Call from PlayerWeaponLoadout / EnemyWeaponMount
        /// whenever a MeleeSweep ShotPlan is received.
        ///
        /// <para><b>This is a payload write, not a swing boundary.</b> It used to clear
        /// <see cref="_tileHitThisSwing"/> too, reasoning that a swing emits exactly one plan. That
        /// stopped being true when the power charge landed: AS3 rewrites the bullet's damage on every
        /// charging frame (<c>WClub.as:352</c>), so the controller re-arms the plan once on the
        /// release frame — and a clear arriving then would let a single swing break <i>two</i> tiles.
        /// The latch is cleared by <see cref="SetActive"/> now (the window-open edge, which really is
        /// one per swing), so this method can be called any number of times inside one swing.</para>
        /// </summary>
        public void SetDamageContext(DamageContext ctx)
        {
            _damageContext    = ctx;
            _hasDamageContext = true;
        }

        // ── BindMove API ──────────────────────────────────────────────────────

        /// <summary>
        /// Move the hit volume to sweep between prevTip and currTip.
        /// AS3 equivalent: updating vzz[] positions from mindlina to dlina each frame.
        ///
        /// Positions the collider at the midpoint and sets its size to cover the arc.
        /// </summary>
        public void BindMove(Vector2 prevTip, Vector2 currTip)
        {
            Vector2 mid    = (prevTip + currTip) * 0.5f;
            float   length = Vector2.Distance(prevTip, currTip);
            float   angle  = Mathf.Atan2(currTip.y - prevTip.y, currTip.x - prevTip.x) * Mathf.Rad2Deg;
            float   thickness = SweepThickness > 0f ? SweepThickness : 0.2f;

            transform.position = new Vector3(mid.x, mid.y, transform.position.z);
            transform.rotation = Quaternion.Euler(0f, 0f, angle);

            // Resize capsule to span the swept distance at the configured sweep thickness.
            _collider.size      = new Vector2(Mathf.Max(length, thickness), thickness);
            _collider.direction = CapsuleDirection2D.Horizontal;

            // Tiles are resolved separately: a tile is not an IDamageable, so the trigger above can
            // never see one. See SweepTilesForImpact.
            SweepTilesForImpact(prevTip, currTip);

            // Resolve unit contacts synchronously on the same frame as the bind, matching AS3
            // Bullet.bindMove (Bullet.as:280-309), which calls run() immediately in a sub-step loop.
            // This is what lets a hoof strike bind all of its lines and close on the single fire frame
            // without losing the earlier lines to a physics step that never sees them. The
            // per-swing dedup in TryApplyUnitHit still lets a long-lived club window fire
            // OnTriggerEnter2D afterwards without double-hitting.
            SweepUnitsAlongSegment(prevTip, currTip);
        }

        /// <summary>
        /// Ask Unity's physics world for the colliders along the swept capsule and apply unit hits
        /// immediately. Runs right after the capsule has been positioned for this segment.
        /// </summary>
        private void SweepUnitsAlongSegment(Vector2 prevTip, Vector2 currTip)
        {
            if (!_isActive) return;

            Vector2 mid    = (prevTip + currTip) * 0.5f;
            float   length = Vector2.Distance(prevTip, currTip);
            float   angle  = Mathf.Atan2(currTip.y - prevTip.y, currTip.x - prevTip.x) * Mathf.Rad2Deg;
            float   thickness = SweepThickness > 0f ? SweepThickness : 0.2f;

            var filter = new ContactFilter2D { useTriggers = true };
            int hitCount = Physics2D.OverlapCapsule(
                mid,
                new Vector2(Mathf.Max(length, thickness), thickness),
                CapsuleDirection2D.Horizontal,
                angle,
                filter,
                _sweepUnitBuffer);

            for (int i = 0; i < hitCount; i++)
            {
                Collider2D hit = _sweepUnitBuffer[i];
                if (hit == null || hit == _collider) continue;
                TryApplyUnitHit(hit);
            }
        }

        // ── Tile destruction ──────────────────────────────────────────────────

        /// <summary>
        /// AS3's <b>bullet-versus-tile</b> half of the swing — the part that makes a club, sword or
        /// sledge break the wall it is swung into.
        ///
        /// <para><b>The divergence this closes.</b> In AS3 a melee swing <i>is</i> a bullet
        /// (<c>WClub.as:148-156</c>), and <c>Bullet.run()</c> tests the bullet's point against the tile
        /// under it on every sub-step (<c>Bullet.as:432</c>, <c>:476-493</c>). On the first tile it
        /// overlaps it calls <c>loc.hitTile(tile, this.destroy, X, Y, this.tipDecal)</c> — which is
        /// <c>Tile.udar(destroy)</c>, the same damage the projectile path applies. The port mapped the
        /// swing onto a <b>trigger capsule</b> instead, and a trigger capsule only ever reports
        /// <see cref="IDamageable"/>: tiles implement <see cref="IDestructibleTile"/> and not
        /// <c>IDamageable</c>, so <b>no melee or unarmed hit in the port had ever destroyed a tile</b>.
        /// The damage amount was already being computed and carried here — <c>DamageContext.DestroyTiles</c>
        /// is imported from <c>&lt;char destroy&gt;</c> and rode the melee plan the whole time; only the
        /// consumer was missing.</para>
        ///
        /// <para><b>Why the sweep is the segment and not the capsule.</b> The capsule is a fat
        /// approximation of the arc, sized to cover the frame's motion. AS3 asks a <i>point</i>
        /// question about where the blade tip is. Sub-stepping the tip's own path
        /// (<see cref="MeleeTileSweepMath"/>) is the oracle's geometry, and it is what makes "the first
        /// tile entered" mean the same thing on both sides. A capsule overlap would report every tile
        /// the arc grazed, in an order Unity does not guarantee.</para>
        ///
        /// <para><b>One tile per swing</b>, via <see cref="_tileHitThisSwing"/> — AS3's
        /// <c>tilehit</c> latch.</para>
        /// </summary>
        private void SweepTilesForImpact(Vector2 prevTip, Vector2 currTip)
        {
            if (_tileHitThisSwing) return;
            if (!_hasDamageContext) return;

            // AS3's `run()` is in AS3 pixels; the tips arrive in world units.
            Vector2 prevPx  = prevTip * TileQueryConstants.UnitToPixel;
            Vector2 deltaPx = (currTip - prevTip) * TileQueryConstants.UnitToPixel;

            if (!MeleeTileSweepMath.TryFirstTileHit(
                    prevPx.x, prevPx.y, deltaPx.x, deltaPx.y,
                    IsSurfaceAtPixel, out float hitPx, out float hitPy))
                return;

            // Latch BEFORE applying: AS3 sets `tilehit = true` (Bullet.as:491) in the same block that
            // calls hitTile, so a tile that refuses the damage (indestructible, or below its `thre`)
            // still consumes the swing's one tile — which is exactly the oracle's behaviour, and the
            // reason this is not inside the destructible guard.
            _tileHitThisSwing = true;

            // The surface is one of two things: a door or barricade prop (which still owns a
            // collider carrying IDestructibleTile), or a plain tile read from the room's grid —
            // tiles have had no colliders since Stage D, so the grid is their identity.
            Collider2D doorProp = DoorPropAtPixel(hitPx, hitPy);
            TileData tile = doorProp == null ? GridTileAtPixel(hitPx, hitPy) : null;

            Vector2 hitWorld = new Vector2(hitPx, hitPy) * TileQueryConstants.PixelToUnit;

            // AS3's order inside the tile arm is `popadalo(mat)` → `sound(mat)` → `weap.crash()` →
            // `loc.hitTile(...)` (`weapon/Bullet.as:480-491`), so the impact sound lands <b>before</b>
            // the damage and <b>whatever the damage does</b> — a wall too tough for this blade still
            // rings. The tile arm passes `_loc3_.mat`, i.e. the tile's own material, which is the
            // grid tile's raw `mat` on this path and the prop's TileSurface on the door's.
            //
            // The sparks come first, in the same order: `popadalo` is the burst that makes the contact
            // visible, and the port had no equivalent at all until now — a crowbar into a wall drew a
            // decal and a sound and nothing else. See BulletImpactRules.
            EmitImpactSparks(tile, hitWorld, deltaPx);

            // Placed after the latch and before the damage, because both of those are part of
            // "was there a surface here at all": the latch is the oracle's own
            // `if(!this.tilehit ...)`, and a solid surface AS3 would have sounded is still this sweep's
            // answer even when no damage lands.
            PlaySurfaceImpactSound(doorProp, tile, hitWorld);

            // AS3 tile arm order: popadalo(mat) → sound(mat) → weap.crash() → owner.crash(this) →
            // loc.hitTile(...) (Bullet.as:480-491). owner.crash(bullet) is makeNoise(weap.noise, true)
            // (Unit.as:3281-3286), and it is reached only from this tile/door arm — an empty swing
            // never goes through Weapon.shoot(), so it never shouts.
            float noiseRadius = _damageContext.Weapon != null
                ? _damageContext.Weapon.noiseRadius / TileQueryConstants.UnitToPixel
                : 0f;
            if (noiseRadius > 0f)
            {
                ResolveOwner();
                int noisePixels = Mathf.RoundToInt(noiseRadius * TileQueryConstants.UnitToPixel);
                if (_ownerUnit != null && noisePixels > 0)
                    _ownerUnit.MakeNoise(noisePixels, isEvent: true);
            }

            DecalType decal = _hasDamageContext && _damageContext.Weapon != null
                ? _damageContext.Weapon.decalType
                : DecalType.None;

            if (doorProp != null)
            {
                // TileCollider.ApplyDestruction was AS3 Tile.udar() — routing doors through the
                // interface keeps melee and projectiles on ONE destruction path rather than two that
                // can drift. The decal is the WEAPON's, not the damage type's: `setBullet` copies
                // `Weapon.tipDecal` onto the bullet (Weapon.as:1669-1670) and a swing *is* a bullet.
                doorProp.GetComponent<IDestructibleTile>()?.ApplyDestruction(
                    hitWorld, _damageContext.DestroyTiles, _damageContext.DamageType, decal);
            }
            else if (tile != null)
            {
                TileDamageApplicator.ApplyHit(
                    tile, _damageContext.DestroyTiles, decal, OwnerRoom,
                    OwnerRoom?.Decals, hitWorld, debugSettings: null);
            }
        }

        /// <summary>
        /// "Is a solid surface here?" — the predicate <see cref="MeleeTileSweepMath"/> sub-steps over.
        /// AS3 asks <c>loc.getAbsTile(X, Y)</c> and then tests <c>phis == 1 || phis == 2</c> with the
        /// point inside the tile's physical bounds (<c>Bullet.as:476</c>).
        ///
        /// <para><b>A door box answers this too, and that is the oracle's own answer.</b> A closed
        /// door's cells <i>are</i> <c>phis == 1</c> in AS3 — <c>Box.initDoor</c> put them there
        /// (<c>Box.as:666</c>) — so the swing stops on the door's surface and damages it. The port has
        /// no tile on those cells (they are <c>_</c> in the shipped room maps), so the door box's own
        /// surface stands in for them — without that the swing passed straight through a closed
        /// door, exactly as a bullet did.</para>
        ///
        /// <para><b>Plain tiles answer from the grid.</b> The wielder's room binding
        /// (<see cref="UnitController.TileQuery"/>) is the seam — a swing with no room (a bare test
        /// spawn) finds no tiles, the same reduced answer the unit's own motor gives.</para>
        /// </summary>
        private bool IsSurfaceAtPixel(float px, float py)
        {
            if (DoorPropAtPixel(px, py) != null) return true;

            ITileQueryService query = OwnerQuery;
            if (query == null || query.Room == null) return false;

            Vector2 localPx = new Vector2(px, py) - query.OriginPixel;
            Vector2Int coord = WorldCoordinates.PixelToTile(localPx);
            TileData tile = query.Room.GetTileAtCoord(coord);

            // Wall covers phis == 1 and phis == 2 (a closed grate is level-2 solid: a blade stops on
            // it exactly as the oracle's phis == 2 says, where a bullet flies through). Platforms and
            // ladders are phis == 0 — never a surface for a swing.
            if (tile == null || tile.physicsType != TilePhysicsType.Wall)
            {
                return false;
            }

            // Raised (heightLevel) tiles are solid only in their lower part; the hollow upper air is
            // not a surface a blade can hit, matching AS3's phX1..phY2 bounds test.
            return ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                coord.x, coord.y, tile.HeightScale, localPx);
        }

        // The grid tile containing a world-pixel position, through the wielder's room binding —
        // null with no room, which is the honest "no tiles here" answer for a bare test spawn.
        private TileData GridTileAtPixel(float px, float py)
        {
            ITileQueryService query = OwnerQuery;
            if (query == null || query.Room == null) return null;

            return query.Room.GetTileAtCoord(
                WorldCoordinates.PixelToTile(LocalPixel(px, py, out _)));
        }

        private Vector2 LocalPixel(float px, float py, out ITileQueryService query)
        {
            query = OwnerQuery;
            return query != null
                ? new Vector2(px, py) - query.OriginPixel
                : new Vector2(px, py);
        }

        // ── The isLine gate (AS3 WClub.as:161-162 → Bullet.as:515-519 → Location.as:2368-2388) ──

        /// <summary>
        /// Would a wall stop this swing before it reaches <paramref name="target"/>? AS3 asks exactly
        /// this question inside <c>Bullet.run()</c>'s unit loop and, on a "yes", sets
        /// <c>this.off = true; return</c> — the swing is cancelled outright, not merely deflected.
        ///
        /// <para><b>The segment's origin and its two ends.</b> AS3 walks
        /// <c>Weapon.isLine(X, Y)</c> → <c>owner.loc.isLine(weaponX, weaponY, bulletX, bulletY)</c>
        /// (<c>Weapon.as:1658-1665</c>), i.e. from the <i>weapon's sprung position</i> to the point the
        /// blade has reached. This volume is never told the weapon's position — <see cref="BindMove"/>
        /// carries the two tips and nothing else — so the check walks:
        /// (a) the wielder's <b>upper torso</b> (<see cref="MeleeLineOfSightMath.InteractionEyePointPx"/>,
        /// matching AS3's upper-body origin rather than the unit's feet) to the
        /// <b>target's collider centre</b>, and (b) the same torso point to the blade's
        /// <c>transform.position</c> (the swept midpoint this volume was moved to). If either segment
        /// crosses a solid wall or closed door the swing is blocked.</para>
        ///
        /// <para><b>A closed door counts, and that is the oracle's answer.</b> AS3's <c>Box.initDoor</c>
        /// stamps a door's cells <c>phis == 1</c> (<c>Box.as:666</c>), so <c>isLine</c> stops on a closed
        /// door. The port has no tile on those cells (they are <c>_</c> in the shipped room maps), so the
        /// door box's own surface stands in for them — the same substitution
        /// <see cref="IsSurfaceAtPixel"/> already makes for the tile sweep, and for the same reason:
        /// without it the swing passes through a shut door exactly as a bullet did. A swing aimed at
        /// the door itself still damages it through <see cref="SweepTilesForImpact"/>, which runs on
        /// the swept tip path independently of this unit-hit gate.</para>
        /// </summary>
        private bool IsLineBlockedTo(Collider2D target)
        {
            ResolveOwner();
            if (_ownerUnit == null || OwnerQuery == null || OwnerQuery.Room == null) return false;

            UnitDefinition stats = _ownerUnit.Stats;
            float bodyHeight = stats != null && stats.Height > 0f ? stats.Height : 0.7f;
            Vector2 ownerFeetPx = new Vector2(_ownerUnit.transform.position.x, _ownerUnit.FeetWorldY)
                                  * TileQueryConstants.UnitToPixel;
            Vector2 fromPx = MeleeLineOfSightMath.InteractionEyePointPx(
                ownerFeetPx, bodyHeight * TileQueryConstants.UnitToPixel);

            Vector2 toPx = (Vector2)target.bounds.center * TileQueryConstants.UnitToPixel;
            if (MeleeLineOfSightMath.IsBlocked(fromPx.x, fromPx.y, toPx.x, toPx.y, IsLineBlockingAtPixel))
            {
                return true;
            }

            Vector2 bladePosPx = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            return MeleeLineOfSightMath.IsBlocked(
                fromPx.x, fromPx.y, bladePosPx.x, bladePosPx.y, IsLineBlockingAtPixel);
        }

        /// <summary>
        /// "Is there a <c>phis == 1</c> surface at this world-pixel position?" — the predicate
        /// <see cref="MeleeLineOfSightMath"/> samples over.
        ///
        /// <para><b><see cref="SurfaceKind.Solid"/> and nothing else.</b> The classification already
        /// splits AS3's <c>phis</c> correctly — <c>Solid</c> is <c>phis == 1</c>, a closed grate is
        /// <see cref="SurfaceKind.LevelTwoSolid"/> (<c>phis == 2</c>), a shelf and a ramp are neither —
        /// so this must not be written as a <see cref="TilePhysicsType"/> test. That enum collapses
        /// <c>phis == 2</c> into <see cref="TilePhysicsType.Wall"/>, which would make a club bounce off
        /// a grate the oracle swings straight through.</para>
        /// </summary>
        private bool IsLineBlockingAtPixel(float px, float py)
        {
            ITileQueryService query = OwnerQuery;
            if (query != null && query.Room != null)
            {
                Vector2 localPx = new Vector2(px, py) - query.OriginPixel;
                Vector2Int coord = WorldCoordinates.PixelToTile(localPx);

                if (query.ClassifySurface(coord) == SurfaceKind.Solid)
                {
                    TileData tile = query.Room.GetTileAtCoord(coord);

                    // AS3 tests the sample against the tile's physical bounds (phX1..phX2), not
                    // against its cell. For a full wall they coincide; the test is kept because a
                    // `Solid` cell that is not a full box exists (a form row), and the oracle's
                    // answer there is "the point missed the shape". Raised heightLevel tiles are
                    // also handled here so their hollow upper air does not block a swing.
                    if (tile != null && ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                            coord.x, coord.y, tile.HeightScale, localPx))
                    {
                        return true;
                    }
                }
            }

            return DoorPropAtPixel(px, py) != null;
        }

        private ITileQueryService OwnerQuery =>
            _ownerUnit != null ? _ownerUnit.TileQuery : null;

        private RoomInstance OwnerRoom => _ownerUnit != null ? _ownerUnit.Room : null;

        /// <summary>
        /// A door or barricade prop at a world-pixel position — identified by the
        /// <see cref="IDestructibleTile"/> its own collider carries, the same idiom (and the same
        /// reason) as <c>Projectile.FindDestructibleAt</c>: component, not layer number, so a
        /// renumbering cannot silently present as "melee no longer breaks doors".
        ///
        /// <para><b>Tiles are not asked here.</b> They have had no colliders since Stage D; the grid
        /// answers for them (<see cref="GridTileAtPixel"/>), and this probe is what keeps a door on
        /// the same path a wall takes.</para>
        ///
        /// <para>The probe is a 2 px box rather than a true point. <c>Physics2D</c> has no point-overlap
        /// query that is both non-allocating and not deprecated on this engine version, and 2 px is well
        /// inside a 40 px tile — AS3's own test is a point against bounds it has already resolved.</para>
        /// </summary>
        private static Collider2D DoorPropAtPixel(float px, float py)
        {
            var centre = new Vector2(
                px * TileQueryConstants.PixelToUnit,
                py * TileQueryConstants.PixelToUnit);

            Collider2D[] hits = Physics2D.OverlapBoxAll(centre, new Vector2(0.02f, 0.02f), 0f);

            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null || hit.isTrigger) continue;
                if (hit.GetComponent<IDestructibleTile>() == null) continue;
                return hit;
            }

            return null;
        }

        /// <summary>
        /// Enable or disable the hit volume.
        ///
        /// <para><b>The enable edge is where AS3's <c>b.tilehit = false</c> lives in the port.</b> AS3
        /// clears the latch in <c>shoot()</c> (<c>WClub.as:596</c>), once per attack, when the bullet is
        /// armed. The port clears it here instead because the enable edge is exactly "the blade starts
        /// a new pass", and the two are observationally identical: the latch can only ever be set from
        /// <see cref="SweepTilesForImpact"/>, which only runs from <see cref="BindMove"/>, which the
        /// controller only calls inside an open strike window — so nothing can reach a tile between
        /// attack start and the window opening. Clearing here rather than on the plan is also what
        /// makes the power charge's mid-swing plan re-arm safe (see
        /// <see cref="SetDamageContext"/>).</para>
        /// </summary>
        public void SetActive(bool active)
        {
            if (active)
            {
                _tileHitThisSwing = false;
                _hitTargetsThisSwing.Clear();
            }

            _isActive              = active;
            _collider.enabled      = active;
            gameObject.SetActive(active);
        }

        // ── Trigger detection ─────────────────────────────────────────────────

        /// <summary>
        /// Applies melee damage to anything the volume overlaps, <b>except units of the wielder's own
        /// faction</b>.
        ///
        /// <para><b>The faction filter is the oracle's, and this class used to say the opposite.</b>
        /// The old comment reasoned from <c>Unit.udarUnit</c> (<c>Unit.as:4125-4167</c>) and its caller
        /// <c>Unit.udar</c> (<c>:3277</c>) — both of which really do apply damage with no <c>fraction</c>
        /// test — and concluded that melee is faction-blind in AS3. But those are the <i>pair-level</i>
        /// functions; the thing that decides <i>which pairs are tested at all</i> is the loop in
        /// <c>Bullet.run()</c>, and melee goes through it: <c>WClub.as:161-162</c> sets
        /// <c>checkLine = true; b.checkLine = checkLine;</c> on its bullet, and the very next thing that
        /// loop does (<c>Bullet.as:515</c>) is</para>
        /// <code>
        /// if((this.targetObj || _loc2_.fraction != this.owner.fraction) &amp;&amp; X &gt;= _loc2_.X1 &amp;&amp; …)
        /// </code>
        /// <para>A swing carries no <c>targetObj</c>, so the fraction test is the whole rule — the same
        /// predicate <see cref="FactionRule.CanHitDirectly"/> already encodes for projectiles. Confirmed
        /// by <c>WClub.as:517</c>'s <c>this.weap.isLine(X,Y)</c>, which only a weapon (never a plain
        /// bullet) has.</para>
        ///
        /// <para><b>What the missing filter cost.</b> Two things, and the second is why this was fixed
        /// now: a player's swing damaged friendly NPCs, and — once enemy melee was enabled, since every
        /// ArmedShooter that rolls a <c>tip == 1</c> weapon now swings one — <b>an enemy damaged itself
        /// and its allies</b>. AS3's <c>weaponX = X; weaponY = Y - scY * 0.5</c> puts the muzzle inside
        /// the owner's own body, so the volume genuinely overlaps its wielder.</para>
        ///
        /// <para><b>Non-units stay unfiltered.</b> A crate or a barrel is not a <c>Unit</c> and has no
        /// <c>fraction</c> in AS3 either — those are handled by <c>udarBox</c> — so only a
        /// <see cref="UnitController"/> target is tested.</para>
        /// </summary>
        private void OnTriggerEnter2D(Collider2D other)
        {
            if (!_isActive) return;

            var damageable = other.GetComponent<IDamageable>();
            // `CanBeHit` — AS3's contact attack reaches `Unit.udarUnit` (`:4125`) with no state test
            // at all, so a blade damages a corpse exactly as it damages a live unit. `IsAlive` here
            // made corpses immune to melee while bullets were merely stopped by them.
            if (damageable == null || !damageable.CanBeHit) return;

            TryApplyUnitHit(other);
        }

        /// <summary>
        /// The shared unit-hit path for both the Unity trigger callback and the synchronous segment
        /// sweep. Applies the mine/trigger filter, <c>CanBeHit</c> gate, faction filter, wall LoS
        /// gate and per-swing target dedup (<c>Bullet.parr</c>).
        /// </summary>
        private void TryApplyUnitHit(Collider2D other)
        {
            if (!_isActive || other == null) return;
            if (other.isTrigger && other.GetComponent<MineObject>() == null) return;

            var damageable = other.GetComponent<IDamageable>();
            // `CanBeHit` — AS3's contact attack reaches `Unit.udarUnit` (`:4125`) with no state test
            // at all, so a blade damages a corpse exactly as it damages a live unit. `IsAlive` here
            // made corpses immune to melee while bullets were merely stopped by them.
            if (damageable == null || !damageable.CanBeHit) return;

            ResolveOwner();

            if (_ownerUnit != null)
            {
                UnitController targetUnit = other.GetComponentInParent<UnitController>();
                if (targetUnit == _ownerUnit) return;
                if (targetUnit != null
                    && !FactionRule.CanHitDirectly(_ownerUnit.Faction, targetUnit.Faction))
                {
                    return;
                }
            }

            // AS3's `isLine` gate — a swing cannot reach through a wall. See
            // <see cref="IsLineBlockedTo"/> for the oracle and for why the segment starts at the
            // wielder's body rather than at the blade.
            if (IsLineBlockedTo(other)) return;

            // AS3's `b.parr` (Bullet.as:392-409, cleared at WKick.as:45): a unit is hit at most once
            // per swing even when several sweep lines cross it. Checked after the LoS gate so a
            // blocked corner segment cannot consume the target's one hit before a clear segment
            // reaches it.
            if (!_hitTargetsThisSwing.Add(damageable)) return;

            if (_hasDamageContext && _damageSystem != null)
            {
                // AS3 `UnitDron.udarBullet(UnitDron.as:319-354)` sees melee swings too — a swing is
                // a `Bullet` with `tipBullet == 1` in the oracle (WClub). A `dron3` can refuse it,
                // returning -1; the melee bypass roll is `6 / weapon.rapid` and the perpendicular
                // slip is zero because WClub's bullet has `dx = dy = vel = 0` (`WClub.as:156`).
                if (damageable is IProjectileDeflector deflector
                    && deflector.TryDeflectProjectile(in _damageContext, Vector2.zero))
                {
                    PlayImpactSound(other, transform.position, surfaceSound: false);
                    if ((_damageContext.Weapon?.bulletFlame ?? 0) == 0)
                    {
                        _damageSystem.PublishDeflectedMiss(damageable, other.transform.position);
                    }

                    return;
                }

                // Report, do not resolve — DamageSystem owns the formula and the tick that runs it.
                // The verdict is read only for the impact sound: AS3 passes `udarBullet`'s return
                // straight into `sound()` (`weapon/Bullet.as:531-532`), and a miss returns `-1`,
                // which matches none of that method's material cases.
                DamageVerdict verdict = _damageSystem.Report(PendingDamage.Direct(
                    _damageContext, damageable, other.transform.position,
                    attacker: _ownerUnit));

                // AS3's sound fires on the miss too — only the <b>material</b> half is suppressed by
                // the `-1`, and the weapon's own `<snd hit>` is above that test in `Bullet.sound()`
                // (`:606-611`). So an evaded swing still rings if the weapon authors a hit sample.
                //
                // `Ignored` is folded in with `Landed` rather than special-cased: it means the target
                // stopped being hittable between the `CanBeHit` test three lines above and this call,
                // which AS3 would have resolved by skipping the unit in its loop entirely. One sound
                // in a race the test above already closes is not worth a branch that can never be
                // exercised on purpose.
                PlayImpactSound(other, transform.position, surfaceSound: verdict != DamageVerdict.Evaded);
            }
            else
            {
                damageable.TakeDamage(1f);

                // No context and no DamageSystem: there is no verdict to read, so the material half
                // is played as if the hit landed. Silence here would be a second, invisible failure
                // stacked on the missing-damage one.
                PlayImpactSound(other, transform.position, surfaceSound: true);
            }
        }

        /// <summary>
        /// Both impact-sound layers for one melee contact — AS3 <c>Bullet.sound()</c>
        /// (<c>weapon/Bullet.as:606-663</c>), which a swing reaches exactly like a bullet does
        /// because a swing <b>is</b> a <c>Bullet</c> in the oracle (<c>WClub.as:148-156</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>This is the gap this method closes.</b> Before it, a melee or unarmed hit played
        /// <i>no</i> impact sound at all: the swing sample (<c>&lt;snd shoot&gt;</c>, carried on the
        /// plan's <see cref="ShotCues"/>) played, and then the blade hit a body or a wall in silence.
        /// The projectile path had both layers since <c>Projectile.HandleImpact</c> was written; the
        /// swing path never called the resolver, because it does not go through a projectile — it goes
        /// through this trigger volume, and the volume only knew how to report damage.</para>
        ///
        /// <para><b>Two gates, and they are not the same gate.</b> <c>surfaceSound</c> is the evasion
        /// verdict, which the caller knows; the <b>decal</b> gate is a property of the weapon and is
        /// applied here through <see cref="ImpactSoundResolver.PlaysMaterialSound"/>. AS3 tests both
        /// before it reaches a material case: the verdict by falling through every <c>if(param1 ==
        /// …)</c> arm, the decal by an early <c>return</c> at <c>:612</c>.</para>
        ///
        /// <para><b>Null-tolerant on purpose.</b> <see cref="ISoundService"/> and
        /// <see cref="ImpactSoundTable"/> are both optional scene references on
        /// <c>GameLifetimeScope</c>, and this volume is built by <c>AddComponent</c> on two different
        /// paths (the player rig and <c>EnemyWeaponMount</c>). A missing one must degrade to silence,
        /// not throw out of a physics callback.</para>
        /// </remarks>
        private void PlayImpactSound(Collider2D hitCollider, Vector2 worldPos, bool surfaceSound)
        {
            if (_soundService == null) return;

            // The decal is the WEAPON's (`setBullet` copies `Weapon.tipDecal` onto the bullet,
            // `Weapon.as:1669-1670`), so it is read off the context rather than off the target. With
            // no context there is no decal to test — `DecalType.None` fails the gate, which leaves
            // only the weapon layer, and that layer has no weapon either.
            DecalType decal = _hasDamageContext && _damageContext.Weapon != null
                ? _damageContext.Weapon.decalType
                : DecalType.None;

            ImpactSoundResolver.Resolve(
                hitCollider,
                _hasDamageContext,
                _damageContext,
                worldPos,
                _soundService,
                _impactSoundTable,
                surfaceSound && ImpactSoundResolver.PlaysMaterialSound(decal));
        }

        /// <summary>
        /// Both impact-sound layers for one melee tile contact — the sweep's flavour of
        /// <see cref="PlayImpactSound(Collider2D, Vector2, bool)"/>. A door prop resolves its material
        /// off its own collider (it carries a <c>TileSurface</c>); a grid tile arrives with its raw
        /// AS3 <c>mat</c> already resolved, since it has no collider to read.
        /// </summary>
        private void PlaySurfaceImpactSound(Collider2D doorProp, TileData tile, Vector2 worldPos)
        {
            if (_soundService == null) return;

            // The decal is the WEAPON's (`setBullet` copies `Weapon.tipDecal` onto the bullet,
            // `Weapon.as:1669-1670`), so it is read off the context rather than off the target. With
            // no context there is no decal to test — `DecalType.None` fails the gate, which leaves
            // only the weapon layer, and that layer has no weapon either.
            DecalType decal = _hasDamageContext && _damageContext.Weapon != null
                ? _damageContext.Weapon.decalType
                : DecalType.None;

            bool materialAllowed = ImpactSoundResolver.PlaysMaterialSound(decal);

            if (doorProp != null)
            {
                ImpactSoundResolver.Resolve(
                    doorProp, _hasDamageContext, _damageContext, worldPos,
                    _soundService, _impactSoundTable, materialAllowed);
            }
            else if (tile != null)
            {
                ImpactSoundResolver.Resolve(
                    TileSurface.FromAs3Material((int)tile.material),
                    _hasDamageContext, _damageContext, worldPos,
                    _soundService, _impactSoundTable, materialAllowed);
            }
        }

        /// <summary>
        /// AS3 <c>Bullet.popadalo(mat)</c>'s spark arm (<c>weapon/Bullet.as:339-365</c>) at a tile
        /// contact — the burst of <c>iskr_bul</c> a blade throws off the surface it stops on.
        ///
        /// <para><b>Why the swing needs this and the decal path did not supply it.</b> A swing
        /// <i>is</i> a bullet in the oracle (<c>WClub.as:148-156</c>), and a bullet calls
        /// <c>popadalo(mat)</c> the moment it enters a solid tile — before the damage, and whether or
        /// not the tile survives. The port's only contact visual was <c>Grafon.dyrka</c>'s decal, which
        /// is a <i>different</i> function and only marks a tile that was actually struck; a wall too
        /// tough to break, or one that is merely indestructible, produced no visual at all. Reported as
        /// "no particle effect of hitting".</para>
        ///
        /// <para><b>Two inputs are read from the surface, and both have a trap.</b> The material must be
        /// the tile's <b>raw AS3 <c>mat</c></b> — <c>TileData.material</c> holds it verbatim — because
        /// the port's <c>SurfaceMaterial</c> collapses AS3 2/4/6 into one value and only 2 of those
        /// three sparks. A door or barricade box has no tile behind it, so it answers 0 and stays
        /// silent; AS3 stamped those cells with the door's own material, which the port never imported,
        /// and inventing one here would be a guess.</para>
        ///
        /// <para><b>The alicorn count reduction reads the wielder.</b> AS3's test is
        /// <c>World.w.alicorn</c> (<c>Bullet.as:348-351</c>), which is set by exactly one thing —
        /// the player donning the Alicorn Armor — so asking the swing's own unit is the same question
        /// and the only one this component can answer. It used to be hard-coded <c>false</c> on the
        /// grounds that no playable alicorn existed; <c>PlayerController.SetAlicornForm</c> is now the
        /// producer, so <c>false</c> there would have meant a full spark budget through the endgame
        /// sequence. Note this scales the <i>count</i> only — the velocity is untouched, which is why
        /// the oracle applies it before the emit rather than in it.</para>
        /// </summary>
        /// <param name="tileData">The grid tile the swing stopped on, or null for a door prop (a door
        /// answers material 0 and stays silent, exactly as before — AS3 never imported the material
        /// it stamped those cells with).</param>
        /// <param name="hitWorld">The contact point, in world units.</param>
        /// <param name="deltaPx">The blade tip's travel this frame in <b>Unity</b> pixels (Y up) — the
        /// sparks are thrown back along it, so the mirror to AS3 space happens here, once.</param>
        private void EmitImpactSparks(TileData tileData, Vector2 hitWorld, Vector2 deltaPx)
        {
            if (_particles == null || !_hasDamageContext) return;

            int as3Material = tileData != null ? (int)tileData.material : 0;

            int decal = _damageContext.Weapon != null ? (int)_damageContext.Weapon.decalType : 0;

            ParticleEmit? plan = BulletImpactRules.PlanSparks(
                decal,
                as3Material,
                _damageContext.BaseDamage,
                UnityEngine.Random.value,
                // `World.w.alicorn` — the wielder is the only unit whose state can set it.
                alicorn: _ownerUnit != null && _ownerUnit.SuppressesBloodSpray,
                // AS3 Y runs down; the port's does not. This is the one conversion the rule cannot do,
                // because it also serves callers that already hold an AS3-space delta.
                as3DeltaX: deltaPx.x,
                as3DeltaY: -deltaPx.y);

            if (plan == null) return;

            // Null-tolerant like the sound path: the emitter refuses (and counts the refusal) until a
            // room pushes a tile query, and a physics callback must not throw over a missing one.
            _particles.Emit(plan.Value.Id, new Vector3(hitWorld.x, hitWorld.y, 0f), plan.Value.Spec);
        }

        // ── Debug ─────────────────────────────────────────────────────────────

        private void OnDrawGizmos()
        {
            if (!_isActive) return;
            Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.4f);
            Gizmos.DrawWireCube(transform.position, _collider.size);
        }
    }
}
