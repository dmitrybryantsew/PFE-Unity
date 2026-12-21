using UnityEngine;
using VContainer;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Data.Definitions;
using PFE.Core;
using PFE.Core.Messages;
using MessagePipe;
using System;
using System.Collections.Generic;
using System.Text;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Telekinesis;
using PFE.Sim.State;
using EntityId = PFE.Core.Ids.EntityId;
namespace PFE.Entities.Weapons
{
    /// <summary>
    /// Runtime projectile / bullet.
    /// Replaces Bullet.as from ActionScript (1,037 lines).
    ///
    /// Physics model: always Kinematic Rigidbody2D.
    /// Velocity is integrated manually on the sim tick (AS3's 30 Hz frame step), matching AS3
    /// frame-by-frame simulation:
    ///   dx += ddx  (acceleration)
    ///   dy += ddy  (gravity / flame lift)
    ///   x  += dx
    ///   y  += dy
    /// rb.linearVelocity is set from the result so ContinuousCollisionDetection still fires triggers.
    ///
    /// Supported behaviors (all from AS3 Weapon.shoot()):
    ///   gravityScale > 0  → downward acceleration (grenades, thrown, heavy rounds)
    ///   accel        > 0  → forward thrust along aim dir (rockets)
    ///   flame == 1        → strong upward arc, short lifetime (flamer)
    ///   flame == 2        → weak upward arc (flame2 type)
    ///   navod        > 0  → homing: steers toward nearest IDamageable each tick
    ///   penetration  > 0  → penetrator: does NOT stop on a unit, spends damage and carries on
    ///                       (AS3 `probiv`, weapon/Bullet.as:533 + Unit.as:3684-3696)
    ///
    /// Handles three hit cases:
    ///   1. IDamageable  — enemies, player, destructible props.
    ///   2. IDestructibleTile — tilemap walls that can be blown apart.
    ///   3. Everything else — solid non-destructible surface; bullet stops.
    ///
    /// AoE (Explosive archetype): on any impact, additionally overlaps a circle and
    /// damages all IDamageable + IDestructibleTile within explRadius.
    ///
    /// <para><b>The tile-collision path is permanent since Stage D.</b> What Stage C introduced behind
    /// <c>PfeDebugSettings.ProjectilesUseLowLevelPhysics</c> is the only path now: the tile-hit
    /// <i>decision</i> comes from a swept query against the LowLevelPhysics2D chain mirror
    /// (single-sourced from <c>ITileQueryService</c>, so it cannot drift from the motor's notion of
    /// solid, and a chain has no seam to produce ghost collisions), and the integration runs on
    /// <see cref="SimLoop"/> at the clock's own tick rate — <c>SimClock.SimDt</c> per tick, which is
    /// exactly AS3's 1/30 s at the default canonical rate. The per-tile <c>BoxCollider2D</c> grid and
    /// the <c>FixedUpdate</c> integration left with the flag.</para>
    ///
    /// <para><b>Tile identity resolves from the grid, not from a collider.</b> The chain decides
    /// <i>whether</i> a tile was hit and <i>where</i>; the tile itself is read from the room's tile
    /// grid at the contact point — its <c>material</c> feeds the impact sound and its
    /// <see cref="TileData"/> feeds <see cref="TileDamageApplicator"/>. A door-stamped cell routes to
    /// the door prop, which still owns a collider carrying <c>IDestructibleTile</c>.</para>
    ///
    /// <para><b>What this deliberately does NOT change.</b> Entity hits. Enemies, the player and
    /// destructible props are still Unity colliders, so <c>IDamageable</c> resolution keeps coming
    /// from <see cref="OnTriggerEnter2D"/>. Moving entities into the Box2D world was never this
    /// path's job.</para>
    /// </summary>
    [RequireComponent(typeof(Rigidbody2D))]
    public class Projectile : MonoBehaviour, ISimTickable, PFE.Systems.Replication.ISimTransientStateSource
    {
        [Header("Visual")]
        [SerializeField] private SpriteRenderer _visualRenderer;

        /// <summary>
        /// The stretched beam child, for a <c>spring='2'</c> laser — AS3's <c>vis.laser</c>
        /// (<c>Bullet.as:213-215</c>). Left unassigned it is found by name under the visual renderer;
        /// see <see cref="BeamChildName"/>. Null is legal, and means "look for the named child, and
        /// failing that let the visual play the beam" — see <see cref="BeamTransform"/>.
        /// </summary>
        [Tooltip("Optional child stretched along the shot for spring='2' lasers. Auto-found as a " +
                 "child named 'laser' when left empty — AS3's vis.laser, Bullet.as:213.")]
        [SerializeField] private Transform _beamTransform;

        // ── Runtime state ────────────────────────────────────────────────────

        private bool          _hasDamageContext;
        private DamageContext _damageContext;

        /// <summary>
        /// The direction this shot was launched on, as a unit vector — AS3's <c>knockx</c>/<c>knocky</c>
        /// (<c>Weapon.as:1507-1508</c>). Stamped once in <see cref="Initialize"/> and never updated, so a
        /// round that curves, homes or falls still throws its target along the <i>launch</i> line rather
        /// than the arrival line. <see cref="SetDamageContext"/> writes it onto the damage context,
        /// because <c>DamageContext.FromWeapon</c> has the weapon but not the shot and therefore cannot
        /// know it.
        /// </summary>
        private Vector2 _spawnDirection = Vector2.right;

        private float      _damage;
        private float      _destroyTiles;
        private float      _explRadius;
        private float      _explDamage;
        private DamageType _damageType;

        /// <summary>
        /// AS3 <c>Bullet.explTip</c> (<c>weapon/Bullet.as:108</c>, from <c>&lt;char expltip&gt;</c>) —
        /// which blast shape this round's one pulse runs.
        /// </summary>
        /// <remarks>
        /// <para><b>The round fires one pulse, so only pulse 0's shape can occur here.</b> That is the
        /// <c>expl_t == 0</c> case, where <c>explTip 1</c> and <c>3</c> are a blast and <c>2</c> is
        /// gas. The distinction matters for the two things the shape owns: whether the radius widens by
        /// the target's width, and whether the blast throws. See
        /// <see cref="PendingDamage.IsBlastShape"/>.</para>
        ///
        /// <para><b>The <c>explKol</c> train is hosted by the round itself</b> — see
        /// <see cref="_explKol"/>. A detonation with more than one pulse keeps this instance registered
        /// on <c>SimLoop</c> (frozen and hidden) until the train finishes, so the four twelve-pulse
        /// monster rounds (<c>zombivenom</c>, <c>zombiacid</c>, <c>zombipink</c>, <c>robogas</c>) now
        /// fire every pulse instead of one.</para>
        /// </remarks>
        private int        _explTip = 1;

        /// <summary>
        /// AS3 <c>Bullet.explKol</c> (<c>weapon/Bullet.as:109</c>, from <c>&lt;char explkol&gt;</c>) —
        /// how many pulses this round's blast fires. Clamped to at least 1, so a definition with the
        /// attribute absent (0) behaves exactly as the single-pulse rounds always did.
        /// </summary>
        [Authoritative]
        private int        _explKol = 1;

        /// <summary>
        /// True while this round has already detonated and is hosting the rest of its pulse train at
        /// <see cref="_pulseCentre"/>. The round is frozen and hidden but stays registered on
        /// <c>SimLoop</c> until the train completes.
        /// </summary>
        [Authoritative]
        private bool       _pulseActive;

        /// <summary>
        /// Canonical 30 Hz frames left in the train. Starts at
        /// <see cref="ExplosionPulseRules.TotalTicks"/> - 1 (the tick of the last pulse) and is
        /// decremented once per canonical frame; <see cref="ExplosionPulseRules.IsPulseTick"/> selects
        /// the frames that fire one.
        /// </summary>
        [Authoritative]
        private int        _pulseTicksRemaining;

        /// <summary>
        /// Fractional canonical-frame carry while <see cref="_pulseActive"/>, so 60/90/120 Hz
        /// <c>SimClock</c> ticks fire the 10-frame train at AS3's 30 Hz cadence.
        /// </summary>
        [Authoritative]
        private float      _pulseFrameAccumulator;

        /// <summary>The impact/detonation point every later pulse of the train fires at.</summary>
        [Authoritative]
        private Vector3    _pulseCentre;

        /// <summary>
        /// Number of pulses fired so far, including pulse 0 — the index passed to
        /// <see cref="ExplosionPulseRules.ShapeFor"/> for the next one.
        /// </summary>
        [Authoritative]
        private int        _pulsesFired;

        /// <summary>
        /// AS3 <c>Bullet.inWater</c> (<c>weapon/Bullet.as:51</c>) — <b>-1</b> until the first flight
        /// step samples a tile (the AS3 declaration value), then <b>0</b> dry or <b>1</b> wet. Kept
        /// as the three-state int the oracle uses because the ballistics entry splash is gated on
        /// <c>== 0</c> rather than on "not wet", so a round whose first sample is already in water
        /// must not splash — see <see cref="ProjectilePhysicsMath.StepWater"/>.
        /// </summary>
        [Authoritative]
        private int        _inWater = -1;

        /// <summary>
        /// AS3 <c>Bullet.partEmit</c> (<c>weapon/Bullet.as:55</c>) — the one-shot latch that makes
        /// a round throw its water splash / steam at most once (<c>:445</c>, <c>:453</c>,
        /// <c>:471</c>). Presentation-only: clearing it changes no damage, trajectory or stop, so
        /// it is not replicated.
        /// </summary>
        [LocalOnly]
        private bool       _partEmit = true;

        /// <summary>
        /// AS3 <c>Bullet.tipDecal</c> — copied off the weapon by <c>setBullet</c>
        /// (<c>Weapon.as:1669-1670</c>) and handed to <c>Location.hitTile</c> as its fifth argument
        /// (<c>Bullet.as:489</c>). It is what decides <i>which</i> mark a wall takes, and it is
        /// deliberately independent of <see cref="_damageType"/>: a plasma pistol and a plasma cannon
        /// share a damage type and can author different decals, and <c>DecalType.Ram</c> is a marker
        /// rather than a mark.
        /// </summary>
        private DecalType  _decalType;

        /// <summary>
        /// The weapon's <c>vis.@visexpl</c> override, or null/empty for none — AS3
        /// <c>Bullet.explVis()</c>'s first branch (<c>weapon/Bullet.as:878-909</c>), which is the ONLY
        /// arm gated on it. Non-empty means the whole damage-type table below it is skipped, so this is
        /// the highest-precedence decision in the explosion's visuals. Held as a string rather than an
        /// enum because one of its five shipped values (<c>sparkle</c>) is a magic instruction and the
        /// other four are particle ids the data names directly.
        /// </summary>
        private string _visExpl;
        private float      _lifetimeTimer;

        /// <summary>
        /// AS3 <c>Weapon.distExpl</c> (<c>Weapon.as:172</c>, written from <c>phis.@distexpl</c> at
        /// <c>:767-770</c>) — the proximity-fuse flag. When true <c>Weapon.setBullet</c> snapshots the
        /// owner's aim target into <c>Bullet.celX/celY</c> (<c>Weapon.as:1509-1513</c>), and
        /// <c>Bullet.run()</c> detonates with 30% chance per step when the round passes within
        /// 50 px horizontally / 200 px vertically of it (<c>Bullet.as:597-603</c>).
        /// </summary>
        [Authoritative]
        private bool       _distExpl;

        /// <summary>
        /// Whether this shot carries a valid proximity-fuse target — the port's stand-in for AS3's
        /// <c>celX &gt; -10000 &amp;&amp; celY &gt; -10000</c> sentinel test (<c>Bullet.as:47-49</c>,
        /// <c>:597</c>). False for every non-<c>distExpl</c> shot.
        /// </summary>
        [Authoritative]
        private bool       _hasDistExplTarget;

        /// <summary>
        /// The owner's aim target at fire time (<c>owner.celX/celY</c>, <c>Weapon.as:1511-1512</c>),
        /// in Unity world units — the space the controller's <c>aimTarget</c> arrives in. Compared
        /// after converting both sides to world pixels.
        /// </summary>
        [Authoritative]
        private Vector2    _distExplTargetWorld;

        /// <summary>
        /// Whether <see cref="_roomBoundsPx"/> was captured from the room the round spawned in
        /// (<c>RoomTileQuery.WorldBoundsPx</c>, the port's <c>loc.spaceX * Tile.tileX</c> /
        /// <c>loc.limX</c>). False when there is no physics world or the spawn point is outside every
        /// mirrored room — an isolated test rig — in which case the round stays unbounded.
        /// </summary>
        [Authoritative]
        private bool       _hasRoomBounds;

        /// <summary>
        /// The room's world-pixel bounds, captured once at spawn — AS3 binds a <c>Bullet</c> to its
        /// <c>Location</c> for its whole life and removes it when it leaves
        /// (<c>Bullet.as:419-431</c>, <c>:256</c>).
        /// </summary>
        [Authoritative]
        private Rect       _roomBoundsPx;

        /// <summary>
        /// Cached combat RNG stream for the proximity-fuse roll (<c>Bullet.as:599</c>). Routed
        /// through <see cref="IRngService"/> rather than <c>UnityEngine.Random</c> so the tick path
        /// stays deterministic (see <c>RngSimLintTests</c>).
        /// </summary>
        [LocalOnly]
        private PFE.Core.Rng.IRngService _combatRng;

        /// <summary>
        /// AS3 <c>Bullet.probiv</c> — the round's penetration budget, <b>not</b> a probability.
        /// </summary>
        /// <remarks>
        /// <para>A round whose probiv is above zero does not stop on the unit it hits
        /// (<c>weapon/Bullet.as:533</c> gates the whole stop path on
        /// <c>!(probiv &gt; 0 &amp;&amp; damage &gt; 0)</c>) and <c>Unit.damage()</c> spends its damage
        /// down as it goes. See <see cref="SpendPenetration"/>.</para>
        ///
        /// <para><b>This used to be fed the weapon's <c>@pier</c></b> — a flat armour figure in the
        /// 5..70 range — and consumed as a 0..1 pass-through <i>chance</i>, which was an invented
        /// mechanic on top of a wrong quantity: <c>Clamp01</c> turned every one of the 29 weapons
        /// carrying <c>@pier</c> into a 100% penetrator. The two figures are separate fields now
        /// (<c>WeaponDefinition.piercing</c> vs <c>.penetration</c>).</para>
        /// </remarks>
        private float      _penetration;

        /// <summary>
        /// What is left of this round's damage, spent down by each target it passes through — AS3
        /// <c>Bullet.damage</c>, which <c>Unit.damage()</c> mutates in place (<c>Unit.as:3646-3648</c>,
        /// <c>:3684-3696</c>). Equal to <see cref="_damage"/> until the round penetrates something.
        /// </summary>
        private float      _remainingDamage;

        // ── Manual velocity integration (mirrors AS3 dx/dy/ddx/ddy) ──────────

        private Vector2 _velocity;          // current velocity (unity units/s)
        private float   _ddx;               // per-second X acceleration (accel along aim)
        private float   _ddy;               // per-second Y acceleration (gravity / flame lift)
        private float   _navod;             // homing strength (0=no homing)

        /// <summary>
        /// AS3 <c>Bullet.accel</c> (<c>weapon/Bullet.as:41</c>), raw px/frame² — the homing round's
        /// velocity-aligned thrust. <c>SmartBullet.step()</c> applies it as <c>vel += accel</c>
        /// (<c>SmartBullet.as:41-44</c>) and clamps the steered vector to the resulting scalar, rather
        /// than baking it into spawn-direction <c>ddx/ddy</c> (<c>Weapon.as:1536-1538</c>) where a
        /// turned round would drift sideways for the rest of its flight. Non-zero only for
        /// <c>navod &gt; 0</c>.
        /// </summary>
        [Authoritative]
        private float   _homingAccel;

        /// <summary>
        /// AS3 <c>Bullet.vel</c> (<c>weapon/Bullet.as:25</c>) — the homing round's scalar speed in
        /// Unity units/s. SmartBullet grows it by <c>accel</c> once per 30 Hz frame until
        /// <c>maxVel</c> (<c>SmartBullet.as:16,41-45</c>) and clamps its steered vector to this
        /// scalar, which can differ from <c>|_velocity|</c> while turning around.
        /// </summary>
        [Authoritative]
        private float   _homingSpeed;

        /// <summary>
        /// Growable broad-phase scratch for <see cref="ApplyHoming"/> — the same reusable-list
        /// pattern as <see cref="_unitBuffer"/>, replacing the per-tick array <c>OverlapCircleAll</c>
        /// returned. Grown on demand by the <c>List&lt;Collider2D&gt;</c> overload so a busy search
        /// area cannot silently truncate real targets. Only read within one call, so it is
        /// local-only scratch.
        /// </summary>
        [LocalOnly]
        private readonly List<Collider2D> _homingBuffer = new List<Collider2D>(32);

        /// <summary>
        /// Arc length flown since spawn, in <b>pixels</b> — AS3 <c>Bullet.dist</c>
        /// (<c>weapon/Bullet.as:416</c>, <c>this.dist += this.vel / param1</c>). Feeds
        /// <see cref="HitAvoidance.Accuracy"/>, where a weapon's <c>prec * 40</c> is divided by it.
        ///
        /// <para><b>Accumulated along the path, not measured start-to-target.</b> The two differ for
        /// anything that curves — a homing round, a grenade, a flame arc — and AS3 accumulates, so a
        /// straight-line measurement would make exactly those weapons <i>more</i> accurate than the
        /// oracle. Both integration paths add to it, because only one of them runs at a time.</para>
        /// </summary>
        private float   _traveledDistancePixels;

        /// <summary>
        /// AS3 <c>Bullet.brakeR</c> (<c>weapon/Bullet.as:43</c>) — the distance flown, in pixels, after
        /// which a flamer round starts decelerating by <c>dx *= 0.9</c> per frame
        /// (<c>Bullet.as:182-188</c>). Rolled once at spawn from <c>Weapon.as:1546</c> /
        /// <c>:1552</c> (180..220 for flame 1, 100..140 for flame 2). Zero for every non-flame round,
        /// and for a flamer before it rolls, which disables the brake entirely.
        /// </summary>
        [Authoritative]
        private float   _brakeRadiusPx;

        // Scaled to Unity units from AS3 pixel values where needed by caller.
        //
        // AS3's default is `liv = 100` FRAMES (`weapon/Bullet.as:27`), decremented once per step and
        // removed at zero (`:246`, `:256-262`) — i.e. 3.33 s at the canonical 30 Hz, never 30 seconds.
        // The old value here was an uncited `30f`, nine times the oracle's, and it is what the owner
        // saw as "a laser that flies into the void lives for too long": a beam is stretched from the
        // muzzle to the round, so every still-alive round keeps drawing a full-screen streak, and half
        // a minute of them stacks into a bundle of beams. The number itself lives in
        // ProjectilePhysicsMath with the other AS3 source values, so it can be pinned by a fixture.
        private const float DefaultLifetime = ProjectilePhysicsMath.DefaultLifetimeSeconds;
        // `Weapon.as:1543-1554` — a flame round rolls `brakeR` (180..220 for flame 1, 100..140 for
        // flame 2) at spawn and derives its lifetime from it (`liv = brakeR / 7`). Both the brake
        // radius and that lifetime now come from ProjectilePhysicsMath's pure flame rules, rolled off
        // the deterministic combat stream in Initialize — the old fixed 0.7 s / 1.2 s constants were
        // approximations that discarded the oracle's per-shot variation.
        // The parking spot comes from the template spec, which is where the old prefab's values now
        // live — one source for "where a released round sits", read by both the template's initial
        // placement and ResetProjectile below.
        private static readonly Vector2 PoolParkingPosition = ProjectileTemplateSpec.ParkingPosition;

        private Rigidbody2D   _rb;
        private Collider2D    _triggerCollider;   // cached trigger — disabled during impact anim
        private bool          _isInitialized;
        private bool          _hasDetonated;
        private bool          _isImpacting;       // true while playing impact frames before pool
        private bool          _hasTileImpactDecal;
        private Vector2       _tileImpactDecalWorldUnits;

        /// <summary>
        /// AS3's <c>liv</c> during the post-impact fade — see
        /// <see cref="ProjectilePhysicsMath.BeamFadeFrames"/>. Non-zero means "this instance is a
        /// stopped beam, drawing its last four frames", which is a state the pool release must not
        /// cut short. Zero for every other round.
        /// </summary>
        private int           _beamFadeFramesLeft;

        /// <summary>Seconds accumulated toward the next 30 Hz fade frame.</summary>
        private float         _beamFadeTimer;

        /// <summary>
        /// The visual's colour as it was at impact, so the fade multiplies the weapon's tint instead
        /// of replacing it (a laser can be tinted; writing a bare <c>new Color(1,1,1,a)</c> would
        /// bleach it on the way out).
        /// </summary>
        private Color         _beamFadeBaseColor = Color.white;

        /// <summary>
        /// Live world-space muzzle of the weapon that fired this round — the port's <c>weap.bulX/bulY</c>
        /// in AS3's <c>Bullet.as:235-237</c>. Pushed in by <see cref="PFE.Systems.Weapons.ProjectileSpawner"/>
        /// from the same <c>WeaponPresenter</c> the shot's own spawn point came from, so the two cannot
        /// disagree about where the barrel is.
        ///
        /// <para><b>Read only during the beam fade.</b> AS3 calls <c>getBulXY()</c> here and nowhere
        /// else after the shot is built, so a round in flight must not consult it — see
        /// <see cref="ProjectilePhysicsMath.BeamMuzzleShift"/>. Null is the normal state for a round
        /// with no gun behind it (an explosion's throwaway bullet, a test rig), and then the beam keeps
        /// the tail it was fired with, which is what AS3's <c>if(this.weap)</c> guard does.</para>
        /// </summary>
        private Func<Vector2?> _muzzleSource;

        /// <summary>
        /// The unit that fired this shot — AS3 <c>param1.owner</c> for the <c>retDamage</c> retaliation
        /// (<c>Unit.as:4081-4084</c>). Set per shot by <see cref="PFE.Systems.Weapons.ProjectileSpawner"/>,
        /// cleared on pool reset.
        /// </summary>
        [LocalOnly]
        private PFE.Entities.Units.UnitController _ownerUnit;

        // ── Unit collision — the sim's sub-stepped probe (Stage C) ──────────────────────────────
        // AS3's bullet keeps `parr`: the units it has already struck (`Bullet.as:69`, and `udar()` at
        // `:392-409` refuses a unit already in it), so one bullet hits each unit at most once. The port
        // got that for free from Unity's enter-only trigger semantics; an explicit probe does not, so
        // the list has to exist. Cleared per shot in ResetProjectile — a pooled instance would
        // otherwise carry the previous shot's victims into the next one.
        private readonly List<Collider2D> _struckUnits   = new List<Collider2D>(4);

        /// <summary>
        /// The held prop the bullet has already tried to deflect from — AS3's <c>parr</c> entry for
        /// <c>this.box</c> (<c>Bullet.as:587-589</c>). A failed shield roll is not retried on later
        /// ticks of the same overlap; a different held prop is tested afresh.
        /// </summary>
        [LocalOnly]
        private ObjectInstance _shieldTestedProp;

        /// <summary>Test seam for the local player's telekinesis controller; production resolves through <see cref="MapBridge.LocalPlayer"/>.</summary>
        public PFE.Entities.Player.PlayerTelekinesisController TelekinesisSource { get; set; }

        private PFE.Entities.Player.PlayerTelekinesisController _resolvedTelekinesis;
        private bool _telekinesisResolved;

        /// <summary>
        /// Scratch list for <see cref="EmitExplosionVisuals"/> — filled by
        /// <see cref="PFE.Systems.Particles.ExplosionVisualRules.Plan"/> and drained immediately, so it
        /// is reused rather than reallocated on a per-impact event.
        /// </summary>
        private readonly List<PFE.Systems.Particles.ParticleEmit> _explosionEmits =
            new List<PFE.Systems.Particles.ParticleEmit>(4);

        // Parallel lists, index-for-index: UnitSweepMath takes only the boxes, and the caller needs the
        // collider back to hand to HandleImpact. Reused rather than rebuilt so a held trigger does not
        // allocate per tick.
        private readonly List<UnitBoxPx>  _unitBoxes     = new List<UnitBoxPx>(8);
        private readonly List<Collider2D> _unitColliders = new List<Collider2D>(8);

        /// <summary>
        /// Broad-phase results, reused across calls and grown on demand by Unity's
        /// <c>OverlapArea(..., List&lt;Collider2D&gt;)</c> overload. A fixed array silently
        /// truncates real colliders past its capacity in a busy room of triggers, pickups, props and
        /// tiles, which looks exactly like the tunnelling this probe exists to fix.
        /// </summary>
        [LocalOnly]
        private readonly List<Collider2D> _unitBuffer    = new List<Collider2D>(32);

        private static ContactFilter2D    _unitFilter;
        private static bool               _unitFilterBuilt;

        // ── Sim-owned state ─────────────────────────────────────────────────
        // The simulation owns the position; the Transform is a *view* of it, written in LateUpdate.
        // ISimTickable's contract forbids a tick from reading Transform, so SimTick touches neither
        // transform nor _rb — everything it produces goes through the deferred write below.

        /// <summary>Authoritative position in world units while the flip is on.</summary>
        private Vector2 _simPosition;

        /// <summary>True while this instance is registered on SimLoop and must be unregistered.</summary>
        private bool _registeredOnSimLoop;

        /// <summary>Set by <see cref="SimTick"/>, consumed by <see cref="LateUpdate"/>.</summary>
        private bool _viewDirty;

        /// <summary>Set by <see cref="SimTick"/>, consumed by <see cref="LateUpdate"/> — a tick must
        /// not destroy a GameObject, and the pool's release path is a Unity-side operation.</summary>
        private bool _pendingReturnToPool;

        /// <summary>
        /// The projectile's collision capsule as (length, thickness) in pixels, read from the prefab's
        /// <c>CapsuleCollider2D</c> at <see cref="Awake"/>. Read rather than hardcoded so that editing
        /// the prefab cannot silently desync the tile query from the hitbox that damages entities.
        /// </summary>
        private Vector2 _shapeSizePx = new Vector2(93f, 6f);

        /// <summary>
        /// Contact latch. The legacy path is enter-only — Unity reports a surface once on entry — so a
        /// per-tick sweep would otherwise re-report the same surface every tick, and a piercing round
        /// that keeps flying while overlapping would re-roll its damage chance each time.
        /// </summary>
        private bool _tileContactActive;

        /// <summary>
        /// Normal of the most recent chain contact, in world units. Zero when the contact came from an
        /// initial overlap — <c>CastResult</c> documents the normal as degenerate in exactly that case.
        /// </summary>
        private Vector2 _lastContactNormal;

        /// <summary>
        /// AS3 <c>Bullet.inWall</c> (<c>weapon/Bullet.as:129</c>) — true while a <c>fromWall</c> round
        /// (<c>Weapon.as:1479-1491</c>) is still inside the solid cell it spawned in. While latched,
        /// the spawn wall must not detonate it (<c>Bullet.as:478-496</c>); the first tick whose centre
        /// is open air clears the latch so the next wall stops the round normally.
        /// </summary>
        [Authoritative]
        private bool _inWall;

        // ── Visual ───────────────────────────────────────────────────────────

        private ProjectileVisualDefinition _currentVisual;
        private Transform   _visualTransform;
        private Sprite      _defaultSprite;
        private Color       _defaultColor;
        private Vector3     _defaultLocalPosition;
        private Quaternion  _defaultLocalRotation;
        private Vector3     _defaultLocalScale;
        private int         _defaultSortingOrder;
        private bool        _defaultRendererEnabled;
        private bool        _visualDefaultsCached;
        private float       _visualFrameTimer;
        private int         _visualFrameIndex;
        private Vector3     _spawnPosition;
        private Quaternion  _spawnRotation = Quaternion.identity;

        // ── Injected dependencies ────────────────────────────────────────────

#pragma warning disable CS0649
        [Inject] private IPublisher<DamageDealtMessage> _damageDealtPublisher;
        [Inject] private PFE.Systems.Combat.DamageSystem _damageSystem;
        [Inject] private PFE.Core.PfeDebugSettings      _debugSettings;
        [Inject] private ISoundService                  _soundService;
        [Inject] private ImpactSoundTable               _impactSoundTable;

        // The particle side of an explosion. `RoomParticleEmitter` owns the Unity-world → AS3
        // room-local conversion — every emit site in the game needs the same one, so it is written
        // once there rather than here; `IParticleTileWater` answers the `inWater` question the D_EXPL
        // branch decides on. Both are null-tolerant: a scene without the particle registrations still
        // fires bullets, and the emit is skipped rather than placed at a wrong position.
        [Inject] private PFE.Systems.Particles.Adapters.RoomParticleEmitter _particles;
        [Inject] private PFE.Systems.Particles.IParticleTileWater            _particleTileWater;

        // The unseeded presentation stream. The only jitter the explosion visuals need is the acid
        // blast's `kol` — AS3's `Math.floor(Math.random() * 5 + 30)`. Null-tolerant on purpose: a
        // fixture that builds a projectile with `new` never injects one, and the acid arm then falls
        // back to the oracle's minimum of 30 rather than throwing.
        [Inject] private PFE.Core.Rng.IRngService _rng;
        private PFE.Core.Rng.IRngService _presentationRng;

        // Stage C. Fully qualified: this file is not in the PFE.Systems.Physics namespace, but being
        // explicit here keeps the "which IPhysicsWorldService" question answerable at a glance.
        [Inject] private PFE.Systems.Physics.IPhysicsWorldService _physicsWorld;
        [Inject] private SimLoop                        _simLoop;
        [Inject] private SimClock                       _simClock;
#pragma warning restore CS0649

        /// <summary>Called by GameObjectPool to return the instance after use.</summary>
        public Action<Projectile> OnReturnToPool { get; set; }

        // ── Identity (Phase 3.3, F-05 closure) ───────────────────────────────
        //
        // A projectile has no room record behind it — it is created by the factory, lives in the
        // scene and is pooled — so unlike a unit it IS the registered entity. The id is minted by the
        // factory at spawn (one place, so the low-level Create overload cannot forget) and dropped in
        // ResetProjectile, which is the pool's release hook.
        //
        // The pair (EntityId, EntityGeneration) is exactly what SimStalenessRules.AcceptProjectileProgress
        // orders on: the generation separates two shots that reused this pooled instance, and
        // ProgressSequence orders samples within one shot.

        /// <summary>Host-assigned id of this shot. Empty while parked in the pool.</summary>
        [LocalOnly(Note = "Mirror of the registry entry for this pooled object; never replicated as a value")]
        public EntityId EntityId { get; private set; }

        /// <summary>The lifetime generation this shot belongs to.</summary>
        public int EntityGeneration { get; private set; }

        /// <summary>
        /// How many times this shot has been sampled for a snapshot. Reset with the id, so a recycled
        /// instance never continues the previous shot's numbering — a wrap-safe compare against a
        /// higher inherited sequence would reject every sample of the new shot.
        /// </summary>
        public uint ProgressSequence { get; private set; }

        /// <summary>
        /// The interned weapon id (<see cref="PFE.Sim.Content.ContentInternTable"/>) this shot's wire
        /// record carries. <c>Uninterned</c> (0) until the factory stamps it, and 0 again after the
        /// round is released — a parked instance has no weapon.
        /// </summary>
        public ushort DefinitionId { get; private set; }

        /// <summary>
        /// Stamp the interned weapon id. Called by <c>ProjectileFactory.Create</c>, which is the only
        /// code that holds the <c>WeaponDefinition</c>.
        /// </summary>
        public void SetDefinitionId(ushort definitionId)
        {
            DefinitionId = definitionId;
        }

        /// <summary>
        /// Stamp this pooled instance with a freshly minted id and register it as a live entity.
        /// Called by <c>ProjectileFactory.Spawn</c>; re-assignment is the normal case here, not an error.
        /// </summary>
        public void AssignEntityId(EntityId id)
        {
            EntityId = id;
            ProgressSequence = 0;
            EntityGeneration = 0;

            if (!id.IsValid) return;

            PFE.Core.RuntimeEntityIdContext.TryReassign(this, id);
            PFE.Core.RuntimeEntityIdContext.TryGetLifetime(this, out int generation, out _);
            EntityGeneration = generation;
        }

        /// <summary>
        /// Take the next progress sample number. Called by the snapshot projector, which is the only
        /// thing that needs it — the sequence orders projections, not physics.
        /// </summary>
        /// <summary><see cref="PFE.Systems.Replication.ISimTransientStateSource.SimEntityHash"/> — the
        /// id hash the projector sorts and identifies by.</summary>
        public ulong SimEntityHash => EntityId.Hash;

        public uint NextProgressSequence()
        {
            ProgressSequence = unchecked(ProgressSequence + 1);
            return ProgressSequence;
        }

        /// <summary>
        /// Project this round's tick-mutated state into the wire record. The host-side half of F-05:
        /// the projector has a <c>Projectile</c> in hand and nothing else that knows these values.
        ///
        /// <para><b>Unit conversion is the point of this method.</b> <c>Projectile</c> stores Unity
        /// units (position, velocity, acceleration) because that is what the physics path integrates;
        /// <see cref="SimProjectileState"/> is in world pixels and pixels/second because that is PFE's
        /// canonical Sim space (<c>TileQueryConstants</c>). Converting at the projection boundary rather
        /// than at each field read is what keeps one conversion constant in one place.</para>
        ///
        /// <para><b>The captured position is <see cref="DrawnPosition"/>, never the raw sim
        /// field.</b> <c>_simPosition</c> is the integrated position of the only flight path there is;
        /// reading the raw field would replicate every round at its muzzle — or at (0,0) when the spawn
        /// pose was never staged — which is play-test #7's "every projectile clusters in the
        /// bottom-left on the client".</para>
        ///
        /// <para><b><paramref name="sequence"/> is passed in, not read from the instance.</b> The sample
        /// number belongs to the projection, so the projector owns the counter; a capture that
        /// incremented it as a side effect would make two calls for the same tick produce two different
        /// sequences and a receiver would drop the second as out of order.</para>
        ///
        /// <para><b><c>DefinitionId</c> is the interned weapon id</b> stamped by
        /// <c>ProjectileFactory.Create</c> through <see cref="SetDefinitionId"/>. It is
        /// <c>ContentInternTable.Uninterned</c> (0) for a round built through the low-level
        /// <c>Create(prefab, …)</c> overload, which has no definition — 0 means "not interned", and the
        /// projector counts those rather than pretending they are the first weapon.</para>
        /// </summary>
        public SimProjectileState CaptureSimState(uint sequence)
        {
            const float toPixels = TileQueryConstants.UnitToPixel;

            // DrawnPosition is the authority for the view: _simPosition, which the sim integrates and
            // LateUpdate writes to the transform. Once a round has impacted a tile and resolved a wall
            // decal, _simPosition has been pulled back along flight by VisualLeadingExtentPx() (up to
            // 57 px) so the flight tracer did not overhang the wall; emitting that parked centre would
            // stamp the client's impact decal in mid-air off the wall. Emitting the host's placed decal
            // point puts both the client's impact spark and its wall decal on the exact struck tile.
            Vector2 posUnits = (_hasTileImpactDecal && (_isImpacting || _hasDetonated))
                ? _tileImpactDecalWorldUnits
                : DrawnPosition;

            return new SimProjectileState
            {
                EntityHash   = EntityId.Hash,
                LauncherHash = _hasDamageContext ? _damageContext.OwnerId.Hash : 0UL,
                Generation   = EntityGeneration,
                Sequence     = sequence,
                DefinitionId = DefinitionId,
                Kind         = SimTransientKind.Projectile,

                Px = posUnits.x * toPixels,
                Py = posUnits.y * toPixels,
                Vx = _velocity.x * toPixels,
                Vy = _velocity.y * toPixels,

                AccelerationX  = _ddx * toPixels,
                AccelerationY  = _ddy * toPixels,
                HomingStrength = _navod,

                TraveledPixels    = _traveledDistancePixels,
                LifetimeRemaining = _lifetimeTimer,
                RemainingDamage   = _remainingDamage,

                HasDetonated = _hasDetonated,
                IsImpacting  = _isImpacting,
            };
        }

        // ── Initialization ───────────────────────────────────────────────────

        private void Awake()
        {
            EnsureVisualRenderer();
            CacheVisualDefaults();
            if (_rb == null)
                _rb = GetComponent<Rigidbody2D>();
            _triggerCollider = GetComponent<Collider2D>();
            CacheShapeSize();
        }

        /// <summary>
        /// Captures the collision capsule's local (length, thickness) in pixels. The prefab uses a
        /// <c>CapsuleCollider2D</c> with a horizontal axis, and the projectile rotates to face travel,
        /// so <c>size.x</c> is the length along the flight direction and <c>size.y</c> the thickness
        /// across it. Box colliders are accepted too so a future archetype cannot silently fall back
        /// to the default without the log telling someone.
        /// </summary>
        private void CacheShapeSize()
        {
            if (_triggerCollider == null) return;

            if (_triggerCollider is CapsuleCollider2D capsule)
            {
                _shapeSizePx = capsule.size * TileQueryConstants.UnitToPixel;
                return;
            }

            if (_triggerCollider is BoxCollider2D box)
            {
                _shapeSizePx = box.size * TileQueryConstants.UnitToPixel;
                return;
            }

            // Anything else (polygon, circle) has no local size to read. Fall back to the world AABB
            // rather than the built-in default, and say so — a silent mismatch here would look like a
            // collision bug much later.
            _shapeSizePx = (Vector2)_triggerCollider.bounds.size * TileQueryConstants.UnitToPixel;
            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.LogWarning(
                    $"[Projectile] '{name}' has a {_triggerCollider.GetType().Name} rather than a " +
                    $"Capsule/Box collider; the tile sweep is using its world AABB " +
                    $"({_shapeSizePx.x:F1}x{_shapeSizePx.y:F1} px), which is rotation-dependent.");
            }
        }

        /// <summary>
        /// Projectiles move in the <c>Projectiles</c> slot, after the player motor and units have
        /// finalised their positions for this tick.
        ///
        /// <para>That slot is shared with <c>PhysicsWorldService</c>, which is harmless: the chain
        /// mirror is <b>static</b> geometry, and a query against static geometry does not depend on
        /// whether <c>Simulate()</c> has run. That is measured, not assumed — Stage B1's
        /// <c>ChainMirror_AnswersQueries_BeforeTheFirstStep</c> asserts the mirror answers queries with
        /// no step ever taken. So no write/step/read split is needed here, contrary to what
        /// <c>PhysicsWorldService</c>'s "open for Stage C" note anticipated: that note was written for
        /// a consumer that would own <i>bodies</i>, and this consumer owns none.</para>
        /// </summary>
        public int TickOrder => SimTickOrder.Projectiles;

        // ── Stage C: sim registration and tick ───────────────────────────────────────────────

        /// <summary>
        /// True when this instance is registered on <see cref="SimLoop"/> and actually driven by it.
        ///
        /// <para>Keyed off the registration rather than assumed, because registration can fail (no
        /// SimLoop in the scene) — and an instance nothing drives is visibly broken rather than
        /// quietly wrong. The pool-return deferral and the entity-probe gating both read this.</para>
        /// </summary>
        private bool FlipActive => _registeredOnSimLoop;

        /// <summary>
        /// Registers this instance on <see cref="SimLoop"/> so <see cref="SimTick"/> drives it.
        ///
        /// <para>Called from <see cref="Initialize"/>, by which point injection has already happened:
        /// <c>ProjectileFactory.Spawn</c> runs <c>_resolver.Inject(p)</c> inside the pool's onGet
        /// callback, and <c>Initialize</c> only runs after that. Registering from <see cref="Awake"/>
        /// would be too early — the injected fields are still null there.</para>
        ///
        /// <para><c>SimLoop.Register</c> de-duplicates, so a pooled instance re-initialised without a
        /// matching reset cannot end up ticked twice.</para>
        /// </summary>
        private void RegisterOnSimLoop()
        {
            if (_simLoop == null || _simClock == null)
            {
                if (_debugSettings?.LogProjectileLifecycle == true)
                {
                    Debug.LogWarning(
                        "[Projectile] SimLoop/SimClock is unavailable; the sim is the only " +
                        "integration path, so this round will not move.");
                }
                return;
            }

            _simLoop.Register(this);
            _registeredOnSimLoop = true;
        }

        /// <summary>Releases the SimLoop registration. Idempotent, and safe before any registration.</summary>
        private void UnregisterFromSimLoop()
        {
            if (!_registeredOnSimLoop) return;

            _simLoop?.Unregister(this);
            _registeredOnSimLoop = false;
        }

        /// <summary>
        /// One AS3 frame of projectile flight: integrate, sweep for tiles, then advance or resolve.
        ///
        /// <para>Reads no <c>Time</c>, no <c>Transform</c> and no <c>Input</c> — the step comes from
        /// <c>SimClock.SimDt</c> and the position from <see cref="_simPosition"/>. The Transform write
        /// is deferred to <see cref="LateUpdate"/>, which is the "separate view pass" the
        /// <see cref="ISimTickable"/> contract describes.</para>
        /// </summary>
        public void SimTick(int tickIndex)
        {
            if (!_isInitialized) return;

            // A detonated round with a pulse train still to run is live but not flying: it is frozen at
            // the detonation point and its only job is to fire the remaining pulses. Checked before
            // `_isImpacting`, because StartImpactAnimation sets that flag for the train's lifetime.
            if (_pulseActive)
            {
                TickExplosionPulses();
                return;
            }

            if (_isImpacting) return;

            // The per-tick advance is SimDt (a duration in seconds), NOT StepScale, and the two are
            // NOT interchangeable here. StepScale converts a rate stored per canonical 30 Hz frame
            // into a per-tick advance; this file does not store rates that way. _velocity is Unity
            // units/s and _ddx/_ddy are units/s², because the view pass hands _velocity straight to
            // Rigidbody2D.linearVelocity, which is units/s. For a units/s rate the advance is simply
            // the tick's duration. Substituting StepScale would be a 30x error at the canonical rate
            // (SimDt is 1/30 where StepScale is 1) — the velocity-vs-acceleration confusion
            // TileQueryConstants warns about. ISimTickable's "derive the advance from StepScale" note
            // is written for the per-canonical-frame convention, not for this one.
            float dt = _simClock.SimDt;

            // AS3 SmartBullet.step() runs its homing block BEFORE `super.step()` (Bullet.as:176-177)
            // adds `ddy`/`ddx`. Keeping that order means a homing round steers first and only then
            // picks up any authored gravity/flame lift; for ttweap5/ttweap6 (no gravity, no flame)
            // `_ddx`/`_ddy` are zero, so the order is immaterial there.
            if (_navod > 0f)
            {
                ApplyHoming(dt, _simPosition);
            }

            // AS3: dx += ddx, dy += ddy, then x += dx, y += dy — once per 30 Hz frame.
            _velocity.x += _ddx * dt;
            _velocity.y += _ddy * dt;

            // AS3 `Bullet.as:176-192` — a flamer's brake engages AFTER the acceleration integration
            // and BEFORE `run()` advances the position: `if(brakeR && dist > brakeR) { dx *= 0.9;
            // dy *= 0.9; vel *= 0.9; }`. `_traveledDistancePixels` is the port's `Bullet.dist` and
            // has already been advanced by the previous tick's flight. A zero brake radius (any
            // non-flame round) makes this a no-op.
            _velocity = ProjectilePhysicsMath.ApplyFlameBrake(
                _velocity, _traveledDistancePixels, _brakeRadiusPx, dt);

            // Two unit systems meet here, and the conversion has to happen exactly once. The sim
            // integrates in UNITY UNITS because _velocity is units/s (the legacy path hands it
            // straight to Rigidbody2D.linearVelocity), but the tile seam takes WORLD PIXELS, because
            // that is the space ITileQueryService uses. Converting on the way out AND on the way back
            // is the whole of it — passing units straight through put every query at 1/100 scale near
            // the world origin, where no room has geometry, so every projectile flew through every
            // wall. See TileQueryConstants.UnitToPixel.
            Vector2 fromUnits  = _simPosition;
            Vector2 deltaUnits = _velocity * dt;

            Vector2 fromPx  = fromUnits  * TileQueryConstants.UnitToPixel;
            Vector2 deltaPx = deltaUnits * TileQueryConstants.UnitToPixel;

            // Both collision questions are asked over the SAME segment, and the nearer answer wins.
            // The tile side is one swept test over the whole segment; the unit side is AS3's sub-step
            // loop (UnitSweepMath). AS3 decides by testing both at each sub-step and acting on the
            // first that fires, which for a segment is the same thing as taking the nearer contact —
            // the two agree everywhere except within a single 9 px sub-step.
            //
            // Asking the tile question first and returning on its answer would be wrong, not merely
            // less accurate: a unit standing in front of a wall is the ordinary case in a room, the
            // sweep would report the wall, and the unit would never be hit. That is precisely the
            // "bullet went through the enemy" report this probe exists to fix.
            bool  tileHit        = TryTileContact(fromPx, deltaPx, out Vector2 contactPx);
            float tileDistancePx = tileHit ? (contactPx - fromPx).magnitude : float.PositiveInfinity;

            // AS3 `Bullet.as:432-475` — the water check sits inside run() right after the bounds
            // check and BEFORE the tile/unit collision at the same point, once per `World.maxdelta`
            // (9 px) sub-step. The port takes field contact from swept segments rather than
            // sub-steps, so the same sub-step grid is walked here and interleaved before each
            // contact: a round that crosses water before the obstacle is extinguished at the water
            // surface, and one that hits an obstacle first never samples the water behind it.
            float waterSampledPx = -1f;

            // Unit contacts are a LOOP, not a single test. AS3's sub-step loop carries on after a unit
            // it did not stop on: `udarBullet` returning -1 falls through to the next unit in
            // `loc.units` (`weapon/Bullet.as:535-553`), and the unit it just tested is already in
            // `parr`, so the next sub-step cannot test it again. The port asks that question once per
            // segment instead of once per sub-step, so the equivalent is to re-sweep the segment with
            // the tested unit excluded — which ResolveUnitImpact has already arranged by recording it.
            // Bounded, because every pass removes one candidate from GatherUnitBoxes.
            bool  unitHit            = false;
            float lastUnitDistancePx = 0f;

            while (TryUnitContact(fromPx, deltaPx, out Collider2D unit,
                                  out Vector2 unitHitPx, out float unitDistancePx)
                   && unitDistancePx < tileDistancePx)
            {
                if (StepWaterAlongSegment(fromPx, deltaPx, unitDistancePx,
                                          ref waterSampledPx, lastUnitDistancePx))
                    return;

                unitHit = true;

                // Accumulated up to each event, so the hit-avoidance distance term (AS3 Bullet.dist)
                // reads the distance to the hit being resolved rather than the segment end.
                _traveledDistancePixels += unitDistancePx - lastUnitDistancePx;
                lastUnitDistancePx       = unitDistancePx;

                _simPosition = ParkAtContactPx(unitHitPx);
                _viewDirty   = true;

                // Stopped: impact frames playing, or already handed back to the pool.
                if (ResolveUnitImpact(unit, unitHitPx)) return;

                // Survived — the round pierced through, the faction gate declined it (AS3's
                // `Bullet.as:515` fails for a same-faction unit), or the target evaded it and AS3's
                // `-1` left the round in flight. A wall further along the segment is deliberately NOT
                // resolved here: TryTileContact's enter-only latch is per-tick state, so re-running it
                // inside one tick would be told "already in contact" and skip the wall entirely. The
                // cost is bounded by one tick of travel, and the next tick's sweep starts from the far
                // side.
            }

            // The tile contact is resolved whether or not a unit was struck on the way to it.
            //
            // It was `if (unitHit) … else if (tileHit) …`, which meant a round that had flown on
            // through an evaded, pierced, or same-faction unit finished the *whole* segment —
            // crossing any wall between that unit and the segment end and landing on the far side
            // of it. The next tick then started outside the wall, so the round never registered it:
            // the reported "sometimes flies through geometry".
            //
            // AS3 stops on whichever event fires first: its sub-step loop
            // (`weapon/Bullet.as:199-205`) tests the tile under the tip *and* the units after every
            // sub-step and acts on the first that fires. Dropping a tile event because a unit event
            // came earlier is not that, and it is not the "bounded by one tick" trade the old comment
            // claimed — the round is advanced by the full segment length, and the enter-only latch
            // below can then hide the surface from the next tick's sweep as well.
            //
            // Note this is NOT the "re-run the tile sweep inside one tick" concern the old comment
            // raised: `contactPx` was computed once, at the head of this tick, from the segment
            // start. Nothing is re-asked, so the latch cannot suppress it.
            // AS3 checks water at the sub-step point before the tile collision at that same point,
            // so the walk covers the segment up to and including the nearest tile contact (or the
            // whole segment when nothing was hit).
            float waterLimitPx = tileHit ? tileDistancePx : deltaPx.magnitude;
            if (StepWaterAlongSegment(fromPx, deltaPx, waterLimitPx,
                                      ref waterSampledPx, lastUnitDistancePx))
                return;

            // AS3 Bullet.as:584-595 — a held shield Box overlapping the bullet point deflects it.
            // The segment is clipped at any nearer tile contact so a wall in front of the box still
            // wins, matching the oracle's tile check earlier in run().
            if (TryResolveHeldShieldDeflection(fromPx, deltaPx, tileHit, tileDistancePx, lastUnitDistancePx))
                return;

            if (tileHit)
            {
                // contactPx comes back in world pixels; the sim's own position is in units.
                //
                // Parked at the ART's leading edge, not at the contact point — see
                // ParkAtContactPx. The decal still uses `contactPx`, which is the wall face; only the
                // drawn centre moves.
                _simPosition = ParkAtContactPx(contactPx);
                _viewDirty   = true;
                _traveledDistancePixels += tileDistancePx;
                ResolveTileImpact(contactPx);
                return;
            }

            if (unitHit)
            {
                _traveledDistancePixels += deltaPx.magnitude - lastUnitDistancePx;
            }
            else
            {
                _traveledDistancePixels += deltaPx.magnitude;
            }

            _simPosition = fromUnits + deltaUnits;
            _viewDirty   = true;

            // AS3 `Bullet.as:419-431` — the first check in `run()` after the position advance: a round
            // that leaves its Location's bounds is popped (`popadalo(0)`), i.e. an explosive one
            // detonates and the round stops. The bounds were captured once at spawn; an isolated
            // test rig with no room answers `_hasRoomBounds == false` and stays unbounded.
            if (_hasRoomBounds &&
                ProjectilePhysicsMath.OutOfRoomBoundsPx(
                    _simPosition * TileQueryConstants.UnitToPixel, _roomBoundsPx))
            {
                // _spawnPosition.z rather than transform.position.z: this runs inside a tick, and a
                // tick may not read Transform.
                var boundsImpactWorld = new Vector3(_simPosition.x, _simPosition.y, _spawnPosition.z);
                if (_explRadius > 0f && !_hasDetonated)
                {
                    Detonate(boundsImpactWorld);
                    EmitExplosionVisuals(boundsImpactWorld);
                }
                StartImpactAnimation();
                return;
            }

            // AS3 `Bullet.as:597-603` — the `distExpl` proximity fuse: an explosive round within
            // 50 px horizontally / 200 px vertically of the aim target (`celX/celY`) detonates with
            // 30% chance per step (`popadalo(100)`). The roll is drawn only once the box test passes,
            // matching AS3's `&&` short-circuit so a round outside the box does not advance the RNG.
            if (_distExpl && !_hasDetonated &&
                ProjectilePhysicsMath.DistExplFuseEligible(
                    _hasDistExplTarget, _explRadius,
                    _simPosition * TileQueryConstants.UnitToPixel,
                    _distExplTargetWorld * TileQueryConstants.UnitToPixel) &&
                ProjectilePhysicsMath.DistExplFuseRollTriggers(FuseRng().NextFloat()))
            {
                var fuseImpactWorld = new Vector3(_simPosition.x, _simPosition.y, _spawnPosition.z);
                Detonate(fuseImpactWorld);
                EmitExplosionVisuals(fuseImpactWorld);
                StartImpactAnimation();
                return;
            }

            _lifetimeTimer -= dt;
            if (_lifetimeTimer <= 0f)
            {
                // AS3 `Bullet.as:252-255` — a round whose `liv` reaches zero detonates BEFORE it is
                // removed (`if(this.liv <= 0 && !this.vse && this.explRadius > 0) this.explosion();`),
                // and the same step then sets `vse` and removes it (`:256-262`). So an explosive round
                // that never hit anything still blasts where its timer ran out.
                if (_explRadius > 0f && !_hasDetonated)
                {
                    var expiryImpactWorld = new Vector3(_simPosition.x, _simPosition.y, _spawnPosition.z);
                    Detonate(expiryImpactWorld);
                    EmitExplosionVisuals(expiryImpactWorld);
                }

                // A round hosting a pulse train must survive its own expiry: StartImpactAnimation freezes
                // and hides it while SimTick keeps firing the remaining pulses. Only the single-pulse
                // path is released here, and that release is deferred for the reason below.
                if (_pulseActive) StartImpactAnimation();
                else
                {
                    // Not ReturnToPool() here: the pool release disables a GameObject, and a tick must
                    // not do that mid-iteration over the tickable list. LateUpdate performs it.
                    _pendingReturnToPool = true;
                }
            }
        }

        /// <summary>
        /// One corner of the sustained blast: advances the canonical 30 Hz frame accumulator and fires
        /// any pulse that falls due, then releases the round once the train ends.
        ///
        /// <para><b>Canonical frames, not port ticks.</b> The oracle's <c>explPeriod</c> is 10 <i>30 Hz
        /// frames</i> (<c>weapon/Bullet.as:121</c>), so running the countdown once per port tick would
        /// halve the train at 60 Hz and quarter it at 120 Hz. <see cref="ThrownObjectPhysics.ConsumeCanonicalFrames"/>
        /// is the same accumulator <c>ThrownObject</c> uses, so a fired round and a thrown grenade keep
        /// the identical cadence at every supported rate.</para>
        ///
        /// <para><b>The countdown is the schedule.</b> <see cref="_pulseTicksRemaining"/> starts at the
        /// last pulse's own tick (<see cref="ExplosionPulseRules.TotalTicks"/> - 1) and every canonical
        /// frame decrements it; <see cref="ExplosionPulseRules.IsPulseTick"/> is true on the multiples of
        /// the period, which is exactly ticks 9, 19 … since detonation. The pulse index increments so
        /// <see cref="ExplosionPulseRules.ShapeFor"/> can tell an <c>explTip 3</c> round's opening blast
        /// from its later gas clouds.</para>
        /// </summary>
        private void TickExplosionPulses()
        {
            float simDt = _simClock != null
                ? _simClock.SimDt
                : 1f / SimClock.CanonicalTicksPerSecond;
            int canonicalFrames =
                ThrownObjectPhysics.ConsumeCanonicalFrames(ref _pulseFrameAccumulator, simDt);

            for (int frame = 0; frame < canonicalFrames; frame++)
            {
                _pulseTicksRemaining--;

                if (ExplosionPulseRules.IsPulseTick(_pulseTicksRemaining) &&
                    _pulsesFired < ExplosionPulseRules.PulseCount(_explKol))
                {
                    int pulseIndex = _pulsesFired++;
                    RunExplosionPulse(_pulseCentre, pulseIndex);
                    EmitExplosionVisuals(_pulseCentre,
                                         isInitialPulse: ExplosionPulseRules.IsInitialPulse(pulseIndex));
                }

                // The last pulse's tick is the end of the train — the frame AS3 removes the object.
                if (_pulseTicksRemaining <= 0)
                {
                    _pulseActive         = false;
                    _pendingReturnToPool = true;
                    return;
                }
            }
        }

        /// <summary>
        /// Asks the chain mirror whether this step's sweep reaches a tile.
        ///
        /// <para><b>Coordinates here are WORLD PIXELS, not the sim's Unity units.</b> This method is
        /// the boundary, and <see cref="SimTick"/> does the conversion — keeping the seam's own unit
        /// at this edge means there is exactly one place to get it wrong, and the parameter names say
        /// which unit they want. They did not, once: units were passed to a pixel seam, every query
        /// landed at 1/100 scale near the world origin, and projectiles flew through walls.</para>
        ///
        /// <para>Applies the enter-only latch, so a surface is reported on the tick its contact begins
        /// rather than on every tick it persists — which is what <c>OnTriggerEnter2D</c> gives the
        /// legacy path. Without it, a piercing round overlapping a wall would re-roll its pass-through
        /// chance on every tick of the overlap.</para>
        /// </summary>
        /// <param name="fromPx">Sweep origin, world pixels.</param>
        /// <param name="deltaPx">Translation over this step, world pixels.</param>
        /// <param name="contactPx">Contact point in world pixels — the same unit the seam reports.</param>
        private bool TryTileContact(Vector2 fromPx, Vector2 deltaPx, out Vector2 contactPx)
        {
            contactPx          = default;
            _lastContactNormal = Vector2.zero;

            if (_physicsWorld == null || !_physicsWorld.IsWorldValid)
            {
                // No chain geometry to consult — an unbuilt room, or the world already torn down.
                // Answer "nothing in the way" rather than "hit": stopping at an invisible wall would
                // be a much louder failure than flying on.
                _tileContactActive = false;
                return false;
            }

            Vector2 facing = _velocity.sqrMagnitude > 0.0001f ? _velocity.normalized : Vector2.right;

            bool centreSolid = IsSolidBlockingPoint(fromPx, out _, out _);

            // AS3 weapon/Bullet.as:478-496 — a `fromWall` round spawned inside a solid tile keeps
            // `inWall` true and suppresses the tile hit while its centre remains inside that wall.
            // The first tick whose centre is open air clears the latch; the round then collides
            // normally with the next wall it enters.
            bool gateRejectsHit = !ProjectilePhysicsMath.StepInWallTileGate(ref _inWall, centreSolid);
            if (gateRejectsHit && centreSolid)
            {
                _tileContactActive = false;
                return false;
            }

            // AS3 Bullet.as:476 tests the bullet's point against the tile cell: a centre inside a
            // solid projectile-occluding tile ALWAYS hits that tile. The chain mirror only emits
            // hollow edge chains, so TrySweepTiles misses the interior of a multi-tile solid block
            // and a shot spawned inside one would otherwise fly out the far side.
            if (centreSolid)
            {
                if (_tileContactActive) return false;

                _tileContactActive = true;
                _lastContactNormal = Vector2.zero;
                contactPx          = fromPx;
                return true;
            }

            bool touching = _physicsWorld.TrySweepTiles(
                fromPx, deltaPx, _shapeSizePx, facing, out Vector2 point, out Vector2 normal);

            if (!touching)
            {
                _tileContactActive = false;
                return false;
            }

            if (_tileContactActive) return false;

            if (normal.sqrMagnitude <= 0f)
            {
                // Initial overlap: TrySweep reports the start position with a degenerate normal
                // (CastResult's contract). The 93 px capsule extends 46.5 px behind AND ahead of
                // `fromPx`, while AS3's bullet is a point at `fromPx`. Classify which end is at fault.
                bool forwardSolid = false;
                Vector2 forwardPx = default;
                if (!centreSolid)
                {
                    forwardSolid = TryFindSolidTileAlongForwardHalf(
                        fromPx, facing, out forwardPx, out _, out _);
                }

                ProjectilePhysicsMath.InitialOverlapOutcome outcome =
                    ProjectilePhysicsMath.ClassifyInitialOverlap(centreSolid, forwardSolid);

                if (outcome == ProjectilePhysicsMath.InitialOverlapOutcome.Ignore)
                {
                    // Rear-cap overlap only — the centre is in air and nothing solid lies along the
                    // forward half. The wall behind the muzzle must not detonate the shot at spawn.
                    _tileContactActive = false;
                    return false;
                }

                if (outcome == ProjectilePhysicsMath.InitialOverlapOutcome.HitForward)
                {
                    // The leading tip already reached a wall ahead; resolve that real wall tile.
                    point = forwardPx;
                }

                _tileContactActive = true;
                _lastContactNormal = normal;
                contactPx          = point;
                return true;
            }

            _tileContactActive = true;
            _lastContactNormal = normal;
            contactPx          = point;
            return true;
        }

        /// <summary>
        /// Pure testable piece of the held-shield rule — <c>Bullet.as:584</c>'s owner test
        /// (<c>owner != World.w.gg</c>) combined with <c>Box.as:757-759</c>'s <c>bulChance</c> roll.
        /// </summary>
        public static bool ShouldHeldPropDeflectBullet(FactionType shooterFaction, float bulChance, float chanceRoll)
        {
            if (shooterFaction == FactionType.Player)
            {
                return false;
            }

            return TelekinesisMath.ShieldBulletDeflects(bulChance, chanceRoll);
        }

        /// <summary>Pure knockback-scale half of <c>Box.as:761-766</c>.</summary>
        public static float HeldPropDeflectionKnockScale(float randomRoll, float massa)
            => TelekinesisMath.ShieldBulletKnockScale(randomRoll, massa);

        private PFE.Entities.Player.PlayerTelekinesisController ResolvePlayerTelekinesis()
        {
            if (TelekinesisSource != null)
            {
                return TelekinesisSource;
            }

            if (!_telekinesisResolved)
            {
                _telekinesisResolved = true;
                PFE.Entities.Player.PlayerController player = MapBridge.LocalPlayer;
                _resolvedTelekinesis = player != null ? player.Telekinesis : null;
            }

            return _resolvedTelekinesis;
        }

        /// <summary>
        /// AS3 <c>Bullet.as:584-595</c> + <c>Box.udarBullet(0)</c> — if the local player holds a shield
        /// prop whose AABB intersects this tick's bullet segment and the deflection roll succeeds,
        /// consume the round at the hit point. Returns <c>true</c> when the round stopped.
        /// </summary>
        private bool TryResolveHeldShieldDeflection(Vector2 fromPx, Vector2 deltaPx, bool tileHit,
                                                    float tileDistancePx, float distanceAccountedPx)
        {
            PFE.Entities.Player.PlayerTelekinesisController telekinesis = ResolvePlayerTelekinesis();
            if (telekinesis == null)
            {
                return false;
            }

            ObjectInstance held = telekinesis.HeldObject;
            if (held == null || ReferenceEquals(_shieldTestedProp, held) || OwnerFaction == FactionType.Player)
            {
                return false;
            }

            float segmentLength = deltaPx.magnitude;
            if (segmentLength <= 1e-4f)
            {
                return false;
            }

            Vector2 segmentDelta = deltaPx;
            float effectiveLength = segmentLength;
            if (tileHit && tileDistancePx < segmentLength)
            {
                effectiveLength = Mathf.Max(0f, tileDistancePx);
                segmentDelta = deltaPx * (effectiveLength / segmentLength);
            }

            Vector2 toPx = fromPx + segmentDelta;
            float knock = _hasDamageContext ? _damageContext.Knockback : 0f;
            bool deflected = telekinesis.TryDeflectBulletAlongSegment(
                fromPx, toPx, OwnerFaction, knock, _spawnDirection,
                () => FuseRng().NextFloat(),
                out float hitT, out int material);

            if (!deflected)
            {
                if (hitT >= 0f)
                {
                    _shieldTestedProp = held;
                }

                return false;
            }

            float hitDistance = hitT * effectiveLength;
            Vector2 hitPx = fromPx + segmentDelta * hitT;
            _simPosition = hitPx * TileQueryConstants.PixelToUnit;
            _viewDirty = true;
            _traveledDistancePixels += Mathf.Max(0f, hitDistance - distanceAccountedPx);

            var impactWorld = new Vector3(_simPosition.x, _simPosition.y, _spawnPosition.z);
            PlayImpactSound(TileSurface.FromAs3Material(material), impactWorld, surfaceSound: true);

            if (_explRadius > 0f && !_hasDetonated)
            {
                Detonate(impactWorld);
                EmitExplosionVisuals(impactWorld);
            }

            StartImpactAnimation();
            return true;
        }

        // ── Tile-grid lookups for the initial-overlap / in-wall cases ─────────────────────────

        // The grid tile at a world-pixel point, with the room that owns it. False when the point is
        // outside every mirrored room (no tile semantics to consult) or the cell is unbuilt.
        private bool TryRoomTileAt(Vector2 probePx, out TileData tile, out RoomInstance room)
            => TryRoomTileAt(probePx, out tile, out room, out _);

        private bool TryRoomTileAt(Vector2 probePx, out TileData tile, out RoomInstance room, out Vector2 localPx)
        {
            tile = null;
            room = null;
            localPx = probePx;

            if (_physicsWorld == null ||
                !_physicsWorld.TryGetRoomTileQueryAt(
                    probePx, out PFE.Systems.Physics.RoomTileQuery roomQuery) ||
                roomQuery.Service == null || roomQuery.Service.Room == null)
            {
                return false;
            }

            ITileQueryService query = roomQuery.Service;
            room = query.Room;
            localPx = probePx - query.OriginPixel;
            tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(localPx));
            return tile != null;
        }

        // Whether a world-pixel point is inside the solid part of a projectile-occluding tile.
        // AS3 Bullet.as:476 tests the bullet's point against the tile's phX1..phY2 bounds; a raised
        // tile's upper air must not read as solid.
        private bool IsSolidBlockingPoint(Vector2 worldPx, out TileData tile, out RoomInstance room)
        {
            if (!TryRoomTileAt(worldPx, out tile, out room, out Vector2 localPx))
            {
                return false;
            }

            if (!ProjectileOcclusionRule.BlocksProjectile(tile))
            {
                tile = null;
                room = null;
                return false;
            }

            Vector2Int coord = WorldCoordinates.PixelToTile(localPx);
            if (!ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                    coord.x, coord.y, tile.HeightScale, localPx))
            {
                tile = null;
                room = null;
                return false;
            }

            return true;
        }

        // Walks the forward half of the capsule from `fromPx` to `fromPx + facing * halfLength`,
        // returning the first projectile-occluding tile the leading tip reached. Used when the
        // capsule reports an initial overlap while its centre is in an Air cell: the hit must
        // resolve to the real wall ahead, never to the air cell at the centre.
        private bool TryFindSolidTileAlongForwardHalf(
            Vector2 fromPx, Vector2 facing, out Vector2 solidPx,
            out TileData solidTile, out RoomInstance solidRoom)
        {
            solidPx   = default;
            solidTile = null;
            solidRoom = null;

            float halfLengthPx = _shapeSizePx.x * 0.5f;
            if (halfLengthPx <= 0f) return false;

            Vector2 dir = facing.sqrMagnitude > 0.0001f ? facing.normalized : Vector2.right;
            float stepPx = ProjectilePhysicsMath.InitialOverlapProbeStepPx;
            int steps = Mathf.Max(1, Mathf.CeilToInt(halfLengthPx / stepPx));

            for (int i = 1; i <= steps; i++)
            {
                float distancePx = Mathf.Min(halfLengthPx, i * stepPx);
                Vector2 probePx  = fromPx + dir * distancePx;
                if (!IsSolidBlockingPoint(probePx, out TileData tile, out RoomInstance room)) continue;

                solidPx   = probePx;
                solidTile = tile;
                solidRoom = room;
                return true;
            }

            return false;
        }

        /// <summary>
        /// The sim position a round is <b>parked at</b> when it stops on <paramref name="contactPx"/>:
        /// the contact point pulled back along the flight by the sprite's own leading reach, so the
        /// <i>art</i> stops on the surface instead of the origin.
        ///
        /// <para><b>Why the collision was never the problem.</b> <c>TrySweepTiles</c> reports the
        /// tangency point on the wall face and this class used to write it straight into
        /// <c>_simPosition</c>, which is the round's <b>centre</b>. The art is centred on that transform
        /// (<c>ProjectileVisualDefinition.localOffset</c> is never authored — it is always zero), so half
        /// of it landed inside the wall: for <c>b/f001</c> that is 57 px of tracer against a 40 px tile.
        /// The impact decal was already correct because <see cref="ResolveTileImpact"/> takes
        /// <c>contactPx</c> separately.</para>
        ///
        /// <para><b>Applied to the unit-hit path too</b> — AS3's bullet stops on the target's box edge
        /// exactly as it stops on a wall face, and the same overhang is visible there.</para>
        /// </summary>
        private Vector2 ParkAtContactPx(Vector2 contactPx)
        {
            Vector2 facing = _velocity.sqrMagnitude > 0.0001f ? _velocity.normalized : Vector2.right;

            return ProjectilePhysicsMath.ContactParkPx(contactPx, facing, VisualLeadingExtentPx())
                   * TileQueryConstants.PixelToUnit;
        }

        /// <summary>
        /// How far this round's art reaches from its own origin toward its <b>front</b>, in world pixels.
        ///
        /// <para><b>Read off the sprite's own bounds, which are in sprite-local units and therefore
        /// <i>unscaled</i>.</b> That is deliberate: the view's <c>scaleX</c> is a motion-blur smear for
        /// <c>spring == 1</c> rounds above 100 px/frame (<c>Bullet.as:219</c>) and reaches 20× on a
        /// 2000 px/frame round. Parking by the <i>scaled</i> reach would stop such a round ~1150 px —
        /// 28 tiles — short of the wall, which is a far louder defect than the one being fixed.</para>
        ///
        /// <para><b>Symmetric max rather than the +X bound.</b> The pivot is meant to be centred, and the
        /// measured tracer is (±57 px); taking the larger of the two reaches is exact for a centred
        /// sprite and conservative for a lopsided one — it can leave a small gap, never a new
        /// overhang.</para>
        ///
        /// <para>Zero when there is no art yet (a pooled round before <see cref="ApplyVisual"/>), which
        /// leaves the old behaviour in place rather than guessing an extent.</para>
        /// </summary>
        private float VisualLeadingExtentPx()
        {
            Sprite sprite = _visualRenderer != null ? _visualRenderer.sprite : null;
            if (sprite == null) return 0f;

            Bounds bounds = sprite.bounds;
            float reachUnits = Mathf.Max(bounds.max.x, -bounds.min.x);

            return reachUnits > 0f ? reachUnits * TileQueryConstants.UnitToPixel : 0f;
        }

        /// <summary>
        /// Asks whether this tick's segment reaches a unit, using AS3's sub-step loop rather than an
        /// overlap sample.
        ///
        /// <para><b>Why the tile sweep's approach does not transfer.</b> <c>TrySweepTiles</c> can be a
        /// swept shape because a chain is zero-thickness and a sampled test would step over it. Units
        /// are the opposite problem: AS3's test <i>is</i> a point (<c>Bullet.as:515</c>), so what
        /// prevents tunnelling there is the advance per test, not the shape. AS3 advances at most
        /// <c>World.maxdelta</c> = 9 px (<c>World.as:52</c>, loop at <c>Bullet.as:199-205</c>) and
        /// tests the point against each unit's bounds after every sub-step. A tick here covers 40 px
        /// against a 12–24 px box, so one sample is a coin flip — the reported "sometimes".</para>
        ///
        /// <para>Candidates come from one broad-phase query over the segment's box; the sub-step
        /// arithmetic lives in <see cref="UnitSweepMath"/>, which has no Unity dependency and is
        /// exercised offline.</para>
        /// </summary>
        /// <param name="unit">First unit struck, in broad-phase order.</param>
        /// <param name="hitPx">Sub-step position that struck it, world pixels.</param>
        /// <param name="distancePx">How far along the segment that is, for the tile-versus-unit comparison.</param>
        private bool TryUnitContact(Vector2 fromPx, Vector2 deltaPx,
                                    out Collider2D unit, out Vector2 hitPx, out float distancePx)
        {
            unit       = null;
            hitPx      = default;
            distancePx = 0f;

            if (GatherUnitBoxes(fromPx, deltaPx) == 0) return false;

            if (!UnitSweepMath.TryFirstHit(
                    fromPx.x, fromPx.y, deltaPx.x, deltaPx.y, _unitBoxes,
                    UnitSweepMath.MaxDeltaPx, out int index, out float hitX, out float hitY))
            {
                return false;
            }

            unit       = _unitColliders[index];
            hitPx      = new Vector2(hitX, hitY);
            distancePx = (hitPx - fromPx).magnitude;
            return true;
        }

        /// <summary>
        /// Collects the units this tick's segment could reach into <see cref="_unitBoxes"/> /
        /// <see cref="_unitColliders"/>, index-for-index. Returns the count.
        ///
        /// <para>The filters mirror <see cref="OnTriggerEnter2D"/>'s so the probe sees the set the
        /// trigger would have seen: triggers are skipped (that callback returns on them), the tile grid
        /// is skipped (the chain sweep owns tiles whenever this probe runs), and units already struck
        /// are skipped — that last one is AS3's <c>parr</c>, and without it a piercing round would
        /// damage the same unit on every tick it spent inside the box.</para>
        ///
        /// <para>Bounds come from the collider's world AABB, the closest thing the port has to AS3's
        /// <c>X1..X2</c>/<c>Y1..Y2</c> logical box. That is a Unity read, like every entity lookup this
        /// probe makes — entity positions live outside the sim, so the probe must ask the physics
        /// scene rather than derive anything.</para>
        /// </summary>
        private int GatherUnitBoxes(Vector2 fromPx, Vector2 deltaPx)
        {
            _unitBoxes.Clear();
            _unitColliders.Clear();

            // The broad phase speaks world UNITS; everything else in this method is pixels.
            Vector2 endPx = fromPx + deltaPx;
            var minPx = new Vector2(Mathf.Min(fromPx.x, endPx.x), Mathf.Min(fromPx.y, endPx.y));
            var maxPx = new Vector2(Mathf.Max(fromPx.x, endPx.x), Mathf.Max(fromPx.y, endPx.y));

            _unitBuffer.Clear();
            int count = Physics2D.OverlapArea(
                minPx * TileQueryConstants.PixelToUnit,
                maxPx * TileQueryConstants.PixelToUnit,
                UnitFilter, _unitBuffer);

            for (int i = 0; i < count; i++)
            {
                Collider2D candidate = _unitBuffer[i];
                if (candidate == null) continue;
                if (candidate.isTrigger && candidate.GetComponent<MineObject>() == null) continue;
                if (candidate == _triggerCollider) continue;
                if (_struckUnits.Contains(candidate)) continue;

                Bounds bounds = candidate.bounds;
                _unitBoxes.Add(new UnitBoxPx(
                    bounds.min.x * TileQueryConstants.UnitToPixel,
                    bounds.max.x * TileQueryConstants.UnitToPixel,
                    bounds.min.y * TileQueryConstants.UnitToPixel,
                    bounds.max.y * TileQueryConstants.UnitToPixel));
                _unitColliders.Add(candidate);
            }

            return _unitBoxes.Count;
        }

        /// <summary>
        /// Resolves a unit contact found by the probe, reusing the legacy impact path verbatim so
        /// damage, armour, sound, AoE and the impact animation all behave as they do on the trigger
        /// path — the same single-sourcing <see cref="ResolveTileImpact"/> does for tiles.
        /// </summary>
        /// <returns><c>true</c> when the round stopped on this unit; <c>false</c> when it flew on.</returns>
        private bool ResolveUnitImpact(Collider2D unit, Vector2 hitPx)
        {
            // Recorded before the impact, matching AS3: `udar()` pushes the unit onto `parr` and only
            // then does the caller apply damage (`Bullet.as:519-521`), so a round that pierces is
            // already immune to re-hitting the unit it pierced.
            //
            // It is also what makes "fly on through an evaded unit" terminate: `udar()` runs *before*
            // `udarBullet()` in the oracle, so an evaded unit is in `parr` too and is never tested
            // again. GatherUnitBoxes skips this list, so each sweep of the remaining segment excludes
            // one more candidate and the loop in SimTick cannot spin.
            if (!_struckUnits.Contains(unit)) _struckUnits.Add(unit);

            // _spawnPosition.z rather than transform.position.z: this runs inside a tick, and a tick
            // may not read Transform.
            var impactWorld = new Vector3(
                hitPx.x * TileQueryConstants.PixelToUnit,
                hitPx.y * TileQueryConstants.PixelToUnit,
                _spawnPosition.z);

            return HandleImpact(unit, impactWorld);
        }

        /// <summary>
        /// The broad-phase filter for <see cref="GatherUnitBoxes"/>. Includes triggers so trigger-bodied
        /// <see cref="MineObject"/>s can be shot (AS3 <c>Mine</c> is a <c>Unit</c> with HP=10), while
        /// non-mine triggers are skipped in <see cref="GatherUnitBoxes"/>.
        /// </summary>
        private static ContactFilter2D UnitFilter
        {
            get
            {
                if (!_unitFilterBuilt)
                {
                    _unitFilter = new ContactFilter2D
                    {
                        useTriggers           = true,
                        useLayerMask          = false,
                        useDepth              = false,
                        useNormalAngle        = false,
                        useOutsideDepth       = false,
                        useOutsideNormalAngle = false,
                    };
                    _unitFilterBuilt = true;
                }

                return _unitFilter;
            }
        }

        /// <summary>
        /// Resolves a tile contact found by the chain sweep. Identity comes from the room's tile
        /// grid — a plain tile is damaged straight from its <see cref="TileData"/>; a door-stamped
        /// cell routes to the door prop, which still owns a collider carrying
        /// <c>IDestructibleTile</c>. Either way the impact path's order is reused so sound, damage,
        /// tile destruction, AoE and the impact animation all behave as they did when a per-tile
        /// collider brokered them.
        ///
        /// <para>If nothing can be identified the projectile still stops. Stopping is the safe
        /// failure; continuing would fly it through a wall it demonstrably hit.</para>
        /// </summary>
        private void ResolveTileImpact(Vector2 contactPx)
        {
            // _spawnPosition.z rather than transform.position.z: this runs inside a tick, and a tick
            // may not read Transform.
            var impactWorld = new Vector3(
                contactPx.x * TileQueryConstants.PixelToUnit,
                contactPx.y * TileQueryConstants.PixelToUnit,
                _spawnPosition.z);

            if (TryGridTileAt(contactPx, out TileData tile, out RoomInstance room))
            {
                if (tile.doorOcclusion == TileData.NoDoorOcclusion)
                {
                    // Only a projectile-occluding cell may be damaged. An Air / Platform / Stair
                    // cell is not a wall — AS3 tests phis == 1 (Bullet.as:476) — so it must never
                    // reach HandleGridTileImpact (which would stop the round on nothing and damage
                    // nothing). TryGridTileAt's forward probe resolves an air-centre initial overlap
                    // to the real solid wall ahead instead.
                    if (!ProjectileOcclusionRule.BlocksProjectile(tile))
                    {
                        return;
                    }

                    // A plain wall cell: damaged straight from its TileData — the same priority the
                    // TileCollider probe used to have, so an overlapping door collider can never
                    // move a wall hit.
                    HandleGridTileImpact(tile, room, impactWorld);
                    return;
                }

                // A door-stamped cell — but the stamp OUTLIVES the door's solidity: Box.setDoor and
                // Box.die write physicsType = Air while leaving doorOcclusion at 0 (the sentinel is
                // -1), so "stamped" names the doorway, not a surface. AS3's bullet test requires
                // phis >= 1 (Bullet.as:476) and an open or wrecked doorway has phis == 0 — the round
                // flies on through, silently, as if the chain were not there. Stopping here is what
                // sealed every doorway a shot had already opened.
                if (!ProjectileOcclusionRule.BlocksProjectile(tile))
                {
                    return;
                }

                // A closed door: the prop's own solid collider stands in for the cells AS3 stamped
                // and the shipped maps author as air.
                Collider2D door = FindDestructibleAt(contactPx);
                if (door != null)
                {
                    HandleImpact(door, impactWorld);
                    return;
                }

                if (_debugSettings?.LogProjectileLifecycle == true)
                {
                    Debug.LogWarning(
                        $"[Projectile] '{name}' chain contact at {contactPx} px landed on a closed " +
                        "door cell but no IDestructibleTile answered the probe; stopping without " +
                        "surface sound or door damage.");
                }

                StartImpactAnimation();
                return;
            }

            // A contact outside every mirrored room (one being streamed out mid-flight): the door
            // probe may still name a prop. If nothing answers, the round still stops — stopping is
            // the safe failure; continuing would fly it through a wall it demonstrably hit.
            Collider2D destructible = FindDestructibleAt(contactPx);
            if (destructible != null)
            {
                HandleImpact(destructible, impactWorld);
                return;
            }

            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.LogWarning(
                    $"[Projectile] '{name}' chain contact at {contactPx} px identified neither a " +
                    "plain tile nor any IDestructibleTile; stopping without surface sound or tile " +
                    "destruction. A closed door produces this if its solid collider is also disabled.");
            }

            StartImpactAnimation();
        }

        // The grid tile at a world-pixel contact, with the room that owns it. False when the contact
        // is outside every mirrored room — the chain can report a surface the query seam cannot
        // name (a room being streamed out mid-flight), and the caller's door probe / stop-safe
        // fallback covers that.
        private bool TryGridTileAt(Vector2 contactPx, out TileData tile, out RoomInstance room)
        {
            tile = null;
            room = null;

            // The sweep reports the touch point, which lies exactly ON a tile-face boundary, and a
            // raw floor() there names the air cell on the far side for half of the approach
            // directions — the round then resolves to nothing and the wall survives untouched (the
            // "plasma can't break walls" regression). Nudging the point 2 px into the surface along
            // the contact normal — the same convention FindDestructibleAt uses for its overlap
            // probe — names the solid cell that owns the face. No normal (the initial-overlap case)
            // means the contact IS the shape centre, already inside the solid.
            Vector2 probePx = _lastContactNormal.sqrMagnitude > 0f
                ? contactPx - _lastContactNormal * 2f
                : contactPx;

            if (!TryRoomTileAt(probePx, out tile, out room))
            {
                return false;
            }

            // An initial overlap reports the centre with a zero normal. If that cell is not a
            // projectile occluder (Air / Platform / Stair / level-2 grate), the 93 px capsule's
            // leading tip reached a solid tile ahead of the centre — probe the forward half so the
            // impact resolves to that real wall instead of the air cell at the centre.
            if (_lastContactNormal.sqrMagnitude <= 0f &&
                !ProjectileOcclusionRule.BlocksProjectile(tile))
            {
                Vector2 facing = _velocity.sqrMagnitude > 0.0001f ? _velocity.normalized : Vector2.right;
                if (TryFindSolidTileAlongForwardHalf(
                        probePx, facing, out _, out TileData forwardTile, out RoomInstance forwardRoom))
                {
                    tile = forwardTile;
                    room = forwardRoom;
                }
            }

            return tile != null;
        }

        /// <summary>
        /// A tile impact when the tile comes from the grid rather than a collider — the same order
        /// as <see cref="HandleImpact"/>'s tile arm: sound (the tile's own material), the hit itself,
        /// the AoE, then the stop.
        /// </summary>
        private void HandleGridTileImpact(TileData tile, RoomInstance room, Vector3 impactWorld)
        {
            if (tile == null || !ProjectileOcclusionRule.BlocksProjectile(tile))
            {
                return;
            }

            // AS3 Bullet.sound()'s tile arm passes the tile's own `mat` — the raw AS3 index stored
            // on TileData, converted exactly as the retired TileSurface component did.
            PlayImpactSound(TileSurface.FromAs3Material((int)tile.material), impactWorld, surfaceSound: true);

            // AS3 Bullet.as:489 hands `this.destroy` to hitTile unconditionally — a weapon that
            // cannot breach a wall still leaves a mark.
            TileDamageApplicator.ApplyHit(
                tile, _destroyTiles, _decalType, room, room?.Decals, impactWorld, _debugSettings,
                out bool stampedDecal, out Vector2 stampedDecalWorldUnits);
            if (stampedDecal)
            {
                _hasTileImpactDecal = true;
                _tileImpactDecalWorldUnits = stampedDecalWorldUnits;
            }

            if (_explRadius > 0f && !_hasDetonated)
            {
                Detonate(impactWorld);
                EmitExplosionVisuals(impactWorld);
            }

            StartImpactAnimation();
        }

        /// <summary>
        /// One overlap probe at a chain contact for any <see cref="IDestructibleTile"/> — today a
        /// door or barricade prop, which owns the collider the stamped cells cannot carry. Interface,
        /// not a concrete type, so a future destructible prop needs no edit here.
        ///
        /// <para>The probe is offset slightly <i>behind</i> the contact along the surface normal,
        /// because the contact point lies exactly on the chain — the boundary of the solid — where a
        /// point overlap is ambiguous. With no normal (the initial-overlap case) it probes the contact
        /// point itself. The probe box is 6 px, comfortably inside a 40 px tile and inside the 10 px
        /// one-way platform slab.</para>
        /// </summary>
        private Collider2D FindDestructibleAt(Vector2 contactPx)
        {
            Vector2 probePx = _lastContactNormal.sqrMagnitude > 0f
                ? contactPx - _lastContactNormal * 2f
                : contactPx;

            var centre = new Vector2(
                probePx.x * TileQueryConstants.PixelToUnit,
                probePx.y * TileQueryConstants.PixelToUnit);
            Collider2D[] hits = Physics2D.OverlapBoxAll(centre, new Vector2(0.06f, 0.06f), 0f);

            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null || hit.isTrigger) continue;

                if (hit.GetComponent<PFE.Systems.Combat.IDestructibleTile>() != null) return hit;
            }

            return null;
        }

        /// <summary>
        /// Prepare a pooled projectile for reuse before Initialize().
        /// Sets the Rigidbody2D pose directly so physics does not keep a stale
        /// body position from the previous lifetime.
        /// </summary>
        public void PrepareForSpawn(Vector3 position, Quaternion rotation)
        {
            _spawnPosition = position;
            _spawnRotation = rotation;

            if (_rb == null)
                _rb = GetComponent<Rigidbody2D>();

            // Set transform while still inactive (pool calls this before SetActive(true)).
            // Unity reads transform.position when re-adding the body to the simulation on
            // SetActive(true), so this is what determines the entry position — no CCD sweep.
            // Do NOT touch rb.simulated here: toggling simulated while inactive causes Box2D
            // to lose track of the body position, making Physics2D.SyncTransforms ineffective.
            transform.position = position;
            transform.rotation = rotation;
        }

        /// <summary>
        /// Full initialization from a WeaponDefinition.
        /// Called by ProjectileFactory after getting from pool.
        ///
        /// Parameters match AS3 Weapon.shoot() locals:
        ///   speed        → initial |velocity| in Unity units/s
        ///   gravityScale → AS3 `grav`, a MULTIPLIER on World.ddy (0 = no gravity, 1 = full).
        ///                  Pass the raw `phis.@grav`; the px/frame² → units/s² conversion happens here.
        ///   accel        → AS3 `phis.@accel`, forward thrust in px/frame² (rockets). Pass the raw
        ///                  data value, exactly like `gravityScale` — the px/frame² → units/s²
        ///                  conversion happens in `ProjectilePhysicsMath.BulletAcceleration`.
        ///   flame        → 0=none, 1=strong up arc, 2=weak up arc
        ///   navod        → homing strength per flash-frame
        ///   penetration  → AS3 probiv: the penetration budget. > 0 makes this a penetrator, which does
        ///                  not stop on a unit. NOT a probability, and not the weapon's `@pier`.
        ///   visExpl      → AS3 `weap.visexpl`: the per-weapon explosion-visual override, passed through
        ///                  untouched. Empty/null is the common case and selects the damage-type table.
        ///   distExpl     → AS3 `weap.distExpl` (`Weapon.as:172`, `:767-770`): enables the proximity fuse.
        ///   distExplTarget → the owner's aim target at fire time (`owner.celX/celY`,
        ///                  `Weapon.as:1509-1513`), in Unity world units. Null = no target.
        ///   fromWall     → AS3 `Weapon.fromWall` (`Weapon.as:232`, `:1479-1491`): when true and the
        ///                  spawn cell is solid, start with `Bullet.inWall` armed (`Bullet.as:478-496`).
        ///                  Default false keeps every existing caller source-compatible.
        /// </summary>
        public void Initialize(float damage, float speed, Vector2 direction,
                               float gravityScale = 0f,
                               float destroyTiles = 0f,
                               float explRadius   = 0f,
                               float explDamage   = 0f,
                               DamageType damageType = DamageType.PhysicalBullet,
                               float accel        = 0f,
                               int   flame        = 0,
                               float navod        = 0f,
                               float penetration  = 0f,
                               string visExpl     = null,
                               DecalType decal    = DecalType.None,
                               bool distExpl      = false,
                               Vector2? distExplTarget = null,
                               int   explTip      = 1,
                               bool  fromWall     = false,
                               // AS3 `Bullet.explKol`, from `<char explkol>` (`Weapon.as:154`, copied by
                               // `setBullet():1678`). Optional and defaulted to one pulse so every existing
                               // caller stays source-compatible; the factory passes the definition's value.
                               int   explKol      = 1,
                               // AS3 `b.liv` written after `Weapon.shoot()` — e.g. `WPunch.as:46`
                               // (`b.liv = 5`, five canonical 30 Hz frames). 0 keeps the normal lifetime.
                               int   lifetimeFramesOverride = 0)
        {
            _damage       = damage;
            _destroyTiles = destroyTiles;
            _explRadius   = explRadius;
            _explDamage   = explDamage;
            _damageType   = damageType;
            _explTip      = explTip;
            _explKol      = Mathf.Max(1, explKol);
            _decalType    = decal;
            _visExpl      = visExpl;
            _penetration  = Mathf.Clamp01(penetration);
            _remainingDamage = damage;
            _navod        = navod;
            // Homing (SmartBullet.as:14-55): `navod > 0` makes the round a SmartBullet whose
            // `accel` is stored separately and applied along the steered velocity, and whose `vel`
            // is the scalar SmartBullet grows toward `maxVel` (150 px/frame). Kept raw in AS3 units
            // for accel — the px/frame² → units/s² conversion happens in ProjectilePhysicsMath.
            _homingAccel  = navod > 0f ? accel : 0f;
            _homingSpeed  = navod > 0f ? speed : 0f;
            _distExpl     = distExpl;
            _hasDistExplTarget = distExpl && distExplTarget.HasValue;
            _distExplTargetWorld = distExplTarget.GetValueOrDefault();
            _isInitialized = true;
            _hasDetonated  = false;
            _traveledDistancePixels = 0f;

            // A fresh shot hosts no train until it detonates. ResetProjectile clears these too; this
            // is the belt-and-braces half for an instance that somehow reaches Initialize without one.
            _pulseActive           = false;
            _pulseTicksRemaining   = 0;
            _pulseFrameAccumulator = 0f;
            _pulseCentre           = Vector3.zero;
            _pulsesFired           = 0;

            // AS3 `Bullet.as:51` / `:55` — a fresh Bullet starts with inWater = -1 (unsampled, so a
            // round spawned already in water does not take the inWater == 0 entry-splash branch on
            // its first step) and partEmit = true.
            _inWater  = -1;
            _partEmit = true;

            if (_rb == null) _rb = GetComponent<Rigidbody2D>();

            // Adoption guard: a caller that positioned the transform directly without ever calling
            // PrepareForSpawn would otherwise be snapped back to (0,0,0) here — ResetProjectile
            // parked _spawnPosition at Vector3.zero and the reassert below trusts it. The pool
            // parking spot is excluded (a parked instance has no spawn pose) and so is the world
            // origin handled by the guard itself: only a transform that is ON STAGE is adopted.
            // Play-test #7: rounds captured at (0,0) on clients because Initialize zeroed a
            // directly-positioned body.
            if (_spawnPosition == Vector3.zero
                && (Vector2)transform.position != Vector2.zero
                && (Vector2)transform.position != PoolParkingPosition)
            {
                _spawnPosition = transform.position;
                _spawnRotation = transform.rotation;
            }

            // Reassert the intended spawn pose now that the object is active.
            // PrepareForSpawn sets transform.position before SetActive(true), so the body
            // already entered the simulation here at the correct position. We reassert
            // both the transform and rb.position, then call SyncTransforms as belt-and-
            // suspenders to make Box2D adopt this as the authoritative position before
            // we set linearVelocity (so CCD never sweeps from the old parking position).
            transform.position = _spawnPosition;
            transform.rotation = _spawnRotation;
            _rb.position       = _spawnPosition;
            _rb.rotation       = _spawnRotation.eulerAngles.z;
            Physics2D.SyncTransforms();

            // Always kinematic — we drive velocity manually.
            _rb.bodyType              = RigidbodyType2D.Kinematic;
            _rb.gravityScale          = 0f;
            _rb.collisionDetectionMode = CollisionDetectionMode2D.Continuous;

            Vector2 dir = direction.normalized;
            _velocity = dir * speed;

            // AS3 stamps the knock direction here and nowhere else: `Weapon.as:1507-1508` sets
            // `b.knockx = b.dx / b.vel; b.knocky = b.dy / b.vel` at fire time, and no later code updates
            // it — not `ApplyHoming`, not gravity. Held rather than re-derived at the hit, so the port
            // reproduces that instead of throwing along the direction the round happened to arrive on.
            _spawnDirection = dir;

            // ── Per-second acceleration ───────────────────────────────────────
            // AS3 `Weapon.as:1524` zeroes `b.ddx`/`b.ddy`, then 1536-1537 (thrust), 1545/1551
            // (flame lift) and 1558 (gravity) each `+=` into them. All three are px/frame²
            // accelerations and they ACCUMULATE — assigning instead of adding silently drops a
            // term (a flame weapon would lose gravity).
            //
            // The conversion lives in ProjectilePhysicsMath, which is a pure function so the numbers
            // can be pinned by tests. Do not reintroduce a local `* SimClock.FramesPerSecond` here:
            // that is the per-frame VELOCITY idiom, 3.33× too strong for a per-frame² acceleration.
            // For a homing round (`navod > 0`), AS3 also stuffed `cos(rot)*accel, sin(rot)*accel`
            // into `b.ddx/b.ddy` (Weapon.as:1536-1538) along the SPAWN direction, while SmartBullet's
            // own step applied `accel` along the steered velocity (`vel += accel`, SmartBullet.as:41-44).
            // The fixed spawn-direction term made a turned round drift sideways for the rest of its
            // flight, so it is withheld here: `accel` reaches the homing step via `_homingAccel`.
            // Gravity and flame lift are genuinely fixed-direction terms and stay in ddx/ddy.
            float spawnThrustPxPerFrame2 = navod > 0f ? 0f : accel;
            Vector2 acceleration = ProjectilePhysicsMath.BulletAcceleration(
                dir, gravityScale, spawnThrustPxPerFrame2, flame);
            _ddx = acceleration.x;
            _ddy = acceleration.y;

            // AS3 `Weapon.as:1540-1560` — a flame round rolls its brake radius, derives `liv = brakeR / 7`
            // from it, and adds a random upward lift on top of the fixed minimum BulletAcceleration
            // already wrote into `_ddy`. Both rolls come from the deterministic combat stream (never
            // UnityEngine.Random — see RngSimLintTests), so a replay is bit-exact.
            if (flame == 1 || flame == 2)
            {
                float brakeRoll = FuseRng().NextFloat();
                float liftRoll  = FuseRng().NextFloat();

                _brakeRadiusPx = ProjectilePhysicsMath.ResolveFlameBrakeRadiusPx(flame, brakeRoll);
                _lifetimeTimer = ProjectilePhysicsMath.ResolveFlameLifetimeSeconds(_brakeRadiusPx);

                // `BulletAcceleration` already added the deterministic minimum lift (0.8 / 0.2
                // px/frame²). Add only the rolled amount ABOVE that minimum, or the term doubles.
                float rolledLift  = ProjectilePhysicsMath.ResolveFlameLiftAcceleration(flame, liftRoll);
                float minimumLift = ProjectilePhysicsMath.ResolveFlameLiftAcceleration(flame, 0f);
                _ddy += rolledLift - minimumLift;
            }
            else
            {
                _brakeRadiusPx = 0f;
                _lifetimeTimer = DefaultLifetime;
            }

            if (lifetimeFramesOverride > 0)
            {
                // AS3 `b.liv` override — `WPunch.as:46` sets `b.liv = 5` after `shoot()`, i.e. five
                // canonical 30 Hz frames. Applied after the normal lifetime init so the override wins.
                _lifetimeTimer = lifetimeFramesOverride / SimClock.FramesPerSecond;
            }

            _rb.linearVelocity = _velocity;
            _rb.angularVelocity = 0f;
            _rb.simulated = true;
            _rb.WakeUp();

            float angle = Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg;
            transform.rotation = Quaternion.Euler(0f, 0f, angle);
            _rb.rotation       = angle;

            // ── Hand this flight to the sim ─────────────────────────────────────────────────────
            _tileContactActive   = false;
            _viewDirty           = false;
            _pendingReturnToPool = false;
            // A spawn always begins in flight, never mid-fade. ResetProjectile clears these too; this
            // is the belt to its braces, because an instance re-initialised without a pool return would
            // otherwise start its shot already transparent.
            _beamFadeFramesLeft  = 0;
            _beamFadeTimer       = 0f;
            _simPosition         = _spawnPosition;   // world units — the sim's origin for this flight

            // AS3 binds a Bullet to its Location for its whole life (`Bullet.as:141-147`) and pops it
            // when it leaves that room's bounds (`:419-431`). The port captures the same rectangle
            // once, here, from the room that owns the spawn point — `RoomTileQuery.WorldBoundsPx` is
            // the port's `loc.spaceX * Tile.tileX` / `loc.limX`. No physics world, or a spawn point
            // outside every mirrored room (an isolated test rig), leaves the round unbounded.
            _hasRoomBounds = false;
            _roomBoundsPx  = default;
            _inWall        = false;
            if (_physicsWorld != null)
            {
                Vector2 spawnPx = (Vector2)_spawnPosition * TileQueryConstants.UnitToPixel;
                if (_physicsWorld.TryGetRoomTileQueryAt(spawnPx, out PFE.Systems.Physics.RoomTileQuery room))
                {
                    _hasRoomBounds = true;
                    _roomBoundsPx  = room.WorldBoundsPx;

                    // AS3 Weapon.as:1479-1491 — `if(this.fromWall) { if(loc.getAbsTile(bulX,bulY).phis)
                    // this.b.inWall = true; }`. A round spawned inside solid geometry starts latched
                    // inside that wall and is not detonated by it (Bullet.as:478-496).
                    TileData spawnTile = null;
                    bool spawnSolid = false;
                    ITileQueryService spawnQuery = room.Service;
                    if (spawnQuery != null && spawnQuery.Room != null)
                    {
                        Vector2 localSpawnPx = spawnPx - spawnQuery.OriginPixel;
                        Vector2Int spawnCoord = WorldCoordinates.PixelToTile(localSpawnPx);
                        spawnTile = spawnQuery.Room.GetTileAtCoord(spawnCoord);
                        spawnSolid = ProjectileOcclusionRule.BlocksProjectile(spawnTile)
                                     && ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                                            spawnCoord.x, spawnCoord.y, spawnTile.HeightScale, localSpawnPx);
                    }

                    _inWall = ProjectilePhysicsMath.ShouldArmInWall(fromWall, spawnSolid);
                }
            }

            RegisterOnSimLoop();

            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.Log(
                    $"[Projectile] Initialize instance='{name}' activeSelf={gameObject.activeSelf} activeInHierarchy={gameObject.activeInHierarchy} " +
                    $"spawnPos={_spawnPosition} pos={transform.position} rbPos={(Vector3)_rb.position} vel={_velocity} gravity={gravityScale:0.###} accel={accel:0.###} " +
                    $"rendererEnabled={_visualRenderer != null && _visualRenderer.enabled}.");
            }
        }

        /// <summary>
        /// Attach a pre-computed DamageContext to this projectile.
        /// When set, impact damage is reported to DamageSystem instead of applied as raw _damage.
        /// Call after Initialize().
        /// </summary>
        public void SetDamageContext(DamageContext ctx)
        {
            if (!_isInitialized)
            {
                // Loud, because the failure would be silent and directional: an unstamped context keeps
                // DamageContext.FromWeapon's zero direction, so this shot would knock nothing back while
                // every other weapon did.
                Debug.LogWarning(
                    "[Projectile] SetDamageContext called before Initialize; this shot's knockback " +
                    "direction is unknown and will be left unstamped. Call Initialize first.");
            }

            // AS3's `knockx`/`knocky`, stamped onto the context. WithScaledDamage(1, 1, dir) leaves the
            // damage and the knock magnitude untouched and replaces only the direction.
            _damageContext    = ctx.WithScaledDamage(1f, 1f, _spawnDirection);
            _hasDamageContext = true;

            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.Log(
                    $"[Projectile] SetDamageContext instance='{name}' weapon='{ctx.Weapon?.weaponId ?? "null"}' " +
                    $"baseDamage={ctx.BaseDamage} damageType={ctx.DamageType} " +
                    $"knockback={_damageContext.Knockback} knockDir={_damageContext.KnockbackDir}.");
            }
        }

        /// <summary>
        /// Applies imported projectile art to the pooled projectile instance.
        /// </summary>
        public void ApplyVisual(ProjectileVisualDefinition visual)
        {
            EnsureVisualRenderer();
            CacheVisualDefaults();

            _currentVisual    = visual;
            _visualFrameTimer = 0f;
            _visualFrameIndex = 0;

            if (_visualRenderer == null) return;

            if (visual == null || visual.frames == null || visual.frames.Length == 0)
            {
                RestoreDefaultVisual();
                if (_debugSettings?.LogProjectileLifecycle == true)
                    Debug.Log($"[Projectile] ApplyVisual instance='{name}' using default visual.");
                return;
            }

            _visualRenderer.enabled      = true;
            _visualRenderer.sprite       = visual.frames[0];
            _visualRenderer.color        = visual.colorTint;
            _visualRenderer.sortingOrder = visual.sortingOrder;
            //_visualRenderer.sortingLayerName = "Foreground";
            if (_visualTransform != null)
            {
                _visualTransform.localPosition = visual.localOffset;
                _visualTransform.localRotation = Quaternion.Euler(0f, 0f, visual.localRotation);
                _visualTransform.localScale    = visual.localScale;
            }

            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.Log(
                    $"[Projectile] ApplyVisual instance='{name}' visual='{visual.name}' frames={visual.frames.Length} " +
                    $"sprite='{_visualRenderer.sprite?.name ?? "null"}' rendererEnabled={_visualRenderer.enabled}.");
            }
        }

        // ── Unity lifecycle ──────────────────────────────────────────────────

        // ── Unity lifecycle ──────────────────────────────────────────────────
        // Integration lives in SimTick — AS3's 30 Hz frame step — and the view write lives in
        // LateUpdate below. There is deliberately no FixedUpdate path: the per-tile collider grid it
        // integrated against is gone (Stage D), and a second driver would only be a second clock.

        /// <summary>
        /// The view pass: writes sim state out to the Transform and the Rigidbody, and
        /// performs the pool return that <see cref="SimTick"/> deferred.
        ///
        /// <para><b>Position is written and velocity is zeroed, never both set.</b> A kinematic body
        /// given both a velocity and an explicit position would advance twice — once from our own
        /// integration and once from Box2D sweeping the velocity we handed it. The Rigidbody still has
        /// to be moved, because Unity's trigger detection (which resolves <c>IDamageable</c> hits in
        /// <i>both</i> modes) reads the body's position, not the Transform.</para>
        /// </summary>
        private void LateUpdate()
        {
            if (!FlipActive) return;

            if (_pendingReturnToPool)
            {
                _pendingReturnToPool = false;
                ReturnToPool();
                return;
            }

            if (!_viewDirty) return;
            _viewDirty = false;

            transform.position = new Vector3(_simPosition.x, _simPosition.y, _spawnPosition.z);

            if (_rb != null)
            {
                _rb.position       = _simPosition;
                _rb.linearVelocity = Vector2.zero;
            }

            // Facing is a view concern, so it lives here rather than in the tick.
            if (!_isImpacting && _velocity.sqrMagnitude > 0.0001f)
            {
                float angle = Mathf.Atan2(_velocity.y, _velocity.x) * Mathf.Rad2Deg;
                transform.rotation = Quaternion.Euler(0f, 0f, angle);
                if (_rb != null) _rb.rotation = angle;
            }
        }

        private void Update()
        {
            if (!_isInitialized) return;
            UpdateVisualAnimation();
            UpdateBeamStretch();
            // After the stretch, because the fade's last step releases the instance: measuring the
            // beam one more time first is what keeps the final visible frame the full length.
            UpdateBeamFade();
        }

        /// <summary>
        /// The shot's <c>vis.@spring</c> — imported into <c>WeaponDefinition.springMode</c>. Set by the
        /// spawner rather than carried on the plan: see the "Where projectile physics went" note in
        /// <c>ShotPlan</c>, which removed the per-shot copy because the spawner already builds from the
        /// definition. Default 1 is AS3's own declaration default (<c>Bullet.as:57</c>,
        /// <c>Weapon.as:222</c>).
        /// </summary>
        public void SetSpringMode(int springMode) => _springMode = springMode;

        /// <summary>
        /// Hand the round a way to read the firing weapon's muzzle <i>now</i> — AS3's <c>this.weap</c>
        /// on a <c>Bullet</c>, which the beam fade dereferences (<c>Bullet.as:233-237</c>).
        ///
        /// <para>Called by the spawner immediately after the factory hands the instance over, so a
        /// pooled round never carries the previous shot's gun. The delegate is read at most once per
        /// rendered frame and only while the beam is fading.</para>
        /// </summary>
        public void SetMuzzleSource(Func<Vector2?> source) => _muzzleSource = source;

        /// <summary>
        /// The firing unit, carried so a <c>retDamage</c> target can retaliate against it — AS3
        /// <c>param1.owner.udarUnit(this)</c> (<c>Unit.as:4081-4084</c>). Cleared on pool reset.
        /// </summary>
        public void SetOwnerUnit(PFE.Entities.Units.UnitController ownerUnit) => _ownerUnit = ownerUnit;

        private int _springMode = 1;

        /// <summary>
        /// The port's mirror of AS3's whole view-stretch block — <c>Bullet.as:213-227</c>, all three
        /// branches, not just the beam.
        ///
        /// <para><b>Three arms, and they do not share a target.</b> A beam (<c>spring &gt;= 2</c> with a
        /// <c>laser</c> child) stretches the <i>child</i> by distance from the flight's origin; a fast
        /// round (<c>spring == 1 &amp;&amp; vel &gt; 100</c>) smears the <i>whole view</i> by its own
        /// speed; everything else resets the view to its natural size. AS3 assigns <c>scaleX</c>
        /// <b>absolutely</b> every frame, so there is no "base" to preserve — which is why writing the
        /// raw factor is right, and why the natural-size arm can be an unconditional <c>1</c> (every
        /// projectile visual definition in the project carries <c>localScale: {1,1,1}</c>, so the reset
        /// and the untouched default are the same picture).</para>
        ///
        /// <para><b>The branch choice lives in the rules type, not here.</b>
        /// <see cref="PFE.Systems.Weapons.ProjectilePhysicsMath.BulletViewScaleTarget"/> owns the order
        /// <i>and</i> the one arm that writes nothing, so both are pinned by fixtures instead of being
        /// reachable only through a private member of a <c>MonoBehaviour</c>. This method only converts
        /// units, picks the transform and writes.</para>
        ///
        /// <para><b>The beam arm was inert until 10-23.</b> It required a child named <c>laser</c>, and
        /// neither the code-built template nor any prefab had one — so every <c>spring='2'</c> laser
        /// fell through to the natural-size reset and drew a one-unit dash at the round's position.
        /// At 2000 px/frame that dash is up to 50 tiles ahead of the gun, which is the owner-reported
        /// "laser beams spawn far away from the character". The visual now plays the beam when no child
        /// exists (<see cref="BeamTransform"/>), and its centre-pivoted art is anchored back to the
        /// muzzle (<see cref="PlaceBeam"/>). The smear arm, by contrast, has been live all
        /// along: it applies to any <c>spring == 1</c> weapon whose round exceeds 100 px/frame, which is
        /// the owner's "rail — I am not sure but worth to check".</para>
        /// </summary>
        private void UpdateBeamStretch()
        {
            // AS3's `this.vel` is px/frame; `_velocity` is units/s. The conversion is the velocity
            // factor (×0.3), not the identity and not the acceleration one.
            float velocityPxPerFrame = _velocity.magnitude / ProjectilePhysicsMath.VelocityScale;

            Transform beamTransform = BeamTransform;

            ProjectilePhysicsMath.ViewScaleTarget target = ProjectilePhysicsMath.BulletViewScaleTarget(
                hasBeamChild:        beamTransform != null,
                spring:              _springMode,
                velocityPxPerFrame:  velocityPxPerFrame,
                hasDetonated:        _hasDetonated);

            // `babah` inside the smear arm: AS3 writes nothing, so neither do we. Returning rather than
            // writing 1 is the whole reason the target is a three-way choice.
            if (target == ProjectilePhysicsMath.ViewScaleTarget.None) return;

            bool beam = target == ProjectilePhysicsMath.ViewScaleTarget.BeamChild;
            Transform targetTransform = beam ? beamTransform : _visualTransform;
            if (targetTransform == null) return;

            // Only the beam arm measures distance, and only the smear arm measures speed — each is the
            // other's 0, because `BulletViewScaleTarget` has already decided which arm is live.
            float distancePx = beam
                ? Vector2.Distance(_spawnPosition, DrawnPosition) / TileQueryConstants.PixelToUnit
                : 0f;

            float scaleX = ProjectilePhysicsMath.BulletViewScaleX(
                hasBeamChild:         beam,
                spring:               _springMode,
                velocityPxPerFrame:   velocityPxPerFrame,
                distanceFromOriginPx: distancePx);

            Vector3 scale = targetTransform.localScale;
            scale.x = scaleX;
            targetTransform.localScale = scale;

            // …and the beam's art has to be pushed back so it grows toward the muzzle rather than
            // straddling the round. Only the centre-pivoted export needs this; a child authored the
            // way AS3's `vis.laser` is (far end on the registration point) is already anchored.
            if (beam)
                PlaceBeam(beamTransform, scaleX);
        }

        /// <summary>
        /// Anchors the beam between the muzzle it was fired from and the round, and — during the
        /// post-impact fade only — slides it onto the muzzle the gun has <i>now</i>.
        ///
        /// <para><b>Two separate things, one write.</b> The anchor is
        /// <see cref="ProjectilePhysicsMath.BeamAnchorOffsetX"/> and applies to the centre-pivoted
        /// export only. The slide is <see cref="ProjectilePhysicsMath.BeamMuzzleShift"/> and applies to
        /// the whole view, which is why it is written to <see cref="_visualTransform"/> in both beam
        /// shapes: when the beam <i>is</i> the visual that is the same object, and when a real
        /// <c>laser</c> child exists the parent is AS3's <c>vis</c> — the object whose <c>x/y</c> the
        /// oracle writes.</para>
        ///
        /// <para><b>Written absolutely, never accumulated.</b> The slide is derived from the current
        /// muzzle every frame, so adding it would compound over the four fade frames; both components
        /// are therefore recomputed from the authored <c>localOffset</c> each time. The world-space
        /// shift goes through <c>InverseTransformVector</c> because the round's own rotation is the
        /// flight direction, and the muzzle displacement is in world axes.</para>
        /// </summary>
        private void PlaceBeam(Transform beamTransform, float scaleX)
        {
            if (_visualTransform == null) return;

            bool beamIsVisual = beamTransform == _visualTransform;

            Vector2 shift = BeamMuzzleShiftNow();
            Vector3 localShift = shift.sqrMagnitude > 0f
                ? transform.InverseTransformVector(new Vector3(shift.x, shift.y, 0f))
                : Vector3.zero;

            // A real `laser` child carries its own anchor and is not slid unless the gun moved.
            if (!beamIsVisual && localShift.sqrMagnitude <= 0f) return;

            Sprite sprite = _visualRenderer != null ? _visualRenderer.sprite : null;
            float lengthUnits = sprite != null && sprite.pixelsPerUnit > 0f
                ? sprite.rect.width / sprite.pixelsPerUnit
                : ProjectilePhysicsMath.ViewStretchReferencePx / TileQueryConstants.UnitToPixel;

            float authoredX = _currentVisual != null ? _currentVisual.localOffset.x : 0f;
            float authoredY = _currentVisual != null ? _currentVisual.localOffset.y : _defaultLocalPosition.y;

            Vector3 local = _visualTransform.localPosition;
            local.x = authoredX + localShift.x
                      + (beamIsVisual
                          ? ProjectilePhysicsMath.BeamAnchorOffsetX(lengthUnits, scaleX)
                          : 0f);
            local.y = authoredY + localShift.y;
            _visualTransform.localPosition = local;
        }

        /// <summary>
        /// The muzzle slide for this frame, from the live source — <c>Vector2.zero</c> unless the beam
        /// is in its post-impact fade. AS3 <c>Bullet.as:232-238</c>; the gate lives in
        /// <see cref="ProjectilePhysicsMath.BeamMuzzleShift"/> so it can be asserted offline.
        ///
        /// <para><b>Known, accepted: the muzzle read is one rendered frame old.</b> The presenter
        /// publishes it from <c>LateUpdate</c> (it must run after the vis transform is written) and
        /// this runs from <c>Update</c>, so the slide uses the barrel position as of the previous
        /// frame. At 60 Hz that is ~3 px of player travel — 13 % of the error the slide removes, on a
        /// 4-frame fade. Closing it entirely would need a script-execution order between two unrelated
        /// components, which is a worse trade than 3 px on a beam that is already fading out.</para>
        /// </summary>
        private Vector2 BeamMuzzleShiftNow()
        {
            if (_beamFadeFramesLeft <= 0 || _muzzleSource == null) return Vector2.zero;

            Vector2? muzzle = _muzzleSource();
            return ProjectilePhysicsMath.BeamMuzzleShift(
                beamFadeFramesLeft: _beamFadeFramesLeft,
                hasMuzzleSource:    muzzle.HasValue,
                currentMuzzle:      muzzle.GetValueOrDefault(),
                spawnPosition:      _spawnPosition);
        }

        /// <summary>
        /// The transform that plays AS3's <c>vis.laser</c> — the serialized child if one was authored,
        /// otherwise the visual itself.
        ///
        /// <para><b>Why the visual itself is the beam here.</b> AS3's beam is a named child of the
        /// bullet symbol, and <see cref="BeamChildName"/> is how the port looks for it. But the SWF
        /// extraction flattened each bullet symbol to a single sprite, and for the <c>spring='2'</c>
        /// family that sprite <i>is</i> the beam: all ten <c>Art/Projectiles/laser*</c> textures are
        /// exactly 100 px wide — the length <c>Bullet.as:215</c> divides by — and nothing else is
        /// drawn. So "no child" cannot mean "no beam" for these weapons; it means the art was
        /// exported one level up. Without this the beam arm is unreachable and a laser draws a
        /// one-unit dash at the round's position, which on a 2000 px/frame round is up to 50 tiles
        /// from the gun.</para>
        ///
        /// <para>Gated on <c>spring &gt;= 2</c> as well, so an ordinary round's art is never stretched
        /// by distance — the rule AS3 encodes by testing <c>vis.laser</c>.</para>
        /// </summary>
        private Transform BeamTransform
        {
            get
            {
                if (_beamTransform != null) return _beamTransform;
                return _springMode >= 2 ? _visualTransform : null;
            }
        }

        /// <summary>
        /// The round's world position as it will be <i>drawn</i> this frame — the input to the beam's
        /// length.
        ///
        /// <para><b>Why not just <c>transform.position</c>.</b> The Transform is written in
        /// <see cref="LateUpdate"/> from <c>_simPosition</c>, i.e. <i>after</i> the <see cref="Update"/>
        /// that measures the beam. Reading the Transform there would size the beam from the previous
        /// tick while the round is drawn at the current one — one tick of lag, which at a laser's
        /// 20 units/tick is a beam that visibly misses its own gun.</para>
        /// </summary>
        private Vector2 DrawnPosition => _simPosition;

        private void OnTriggerEnter2D(Collider2D other)
        {
            if (!_isInitialized) return;

            // Tile contacts are the chain sweep's job (TryTileContact / ResolveTileImpact) — this
            // callback only ever resolves entity hits, which are still Unity colliders.

            if (other.isTrigger && other.GetComponent<MineObject>() == null)
            {
                if (_debugSettings?.LogProjectileLifecycle == true)
                {
                    Debug.Log(
                        $"[Projectile] Ignored trigger hit instance='{name}' " +
                        $"selfPos={transform.position} rbPos={(_rb != null ? (Vector3)_rb.position : transform.position)} " +
                        $"other={DescribeCollider(other)}.");
                }
                return;
            }

            // With the flip running, the sim's sub-stepped unit probe owns entity contacts — see
            // TryUnitContact and its call site in SimTick. Resolving them here as well would fire every
            // impact twice: two damage rolls, two impact sounds, two AoE detonations. Same argument as
            // the tile branch above, and safe for the same reason — FlipActive IS the SimLoop
            // registration, so the probe runs exactly when this returns, and the legacy path is
            // untouched when it does not.
            if (FlipActive) return;

            // The return is deliberately discarded. On this path a stop is expressed by
            // StartImpactAnimation zeroing the velocity and disabling the trigger, so `false` simply
            // means no stop was requested and the Rigidbody carries the round on through the unit —
            // which is exactly what AS3's `-1` does.
            HandleImpact(other, transform.position);
        }

        // ── Homing ───────────────────────────────────────────────────────────

        /// <summary>
        /// Room-sized homing search radius in world units — 20 u = 2000 px, wider than a 48-tile
        /// room (1920 px). AS3's <c>SmartBullet</c> references <c>World.w.gg</c> globally with no
        /// radius test, so the port's generous circle stands in for that.
        /// </summary>
        private const float HomingSearchRadius = 20f;

        /// <summary>
        /// One tick of <c>SmartBullet.step()</c> (<c>SmartBullet.as:32-55</c>): steers the velocity
        /// toward the target's body centre, grows the scalar speed along the steered velocity up to
        /// <c>maxVel</c> (150 px/frame = 45 units/s), and clamps the steered vector to that speed.
        ///
        /// <para><b>AS3 vs the port.</b> AS3 constructs a <c>SmartBullet</c> for any weapon with
        /// <c>navod</c> and calls <c>setCel(World.w.gg, navod)</c> (<c>Weapon.as:1465-1468</c>) — it
        /// tracks the player directly, with no radius or faction check, because the only shipping
        /// homing weapons (<c>ttweap5</c>, <c>ttweap6</c>) are enemy turrets. The port keeps a
        /// faction-respecting nearest-target search so a player- or otherwise-owned homing round
        /// never locks onto its own side (<see cref="FactionRule.CanHitDirectly"/>); an enemy-owned
        /// round prefers the player, mirroring <c>World.w.gg</c>. The search radius is room-sized
        /// (20 units = 2000 px), so it behaves like AS3's global reference inside a room.</para>
        ///
        /// <para><b>Aim point.</b> AS3 aims at <c>cel.X, (cel.Y1 + cel.Y2) / 2</c>
        /// (<c>SmartBullet.as:36-37</c>) — the unit's body centre. The port uses the target
        /// collider's <c>bounds.center</c> rather than <c>transform.position</c>, whose origin is
        /// the unit's feet in this port.</para>
        ///
        /// <para><b>Accepted Stage C divergence.</b> This is the one part of the tick that is not
        /// deterministic under <c>ISimTickable</c>'s contract: it reads other objects'
        /// <c>Transform</c>s, and targets (enemies, props) are Unity objects that the simulation does
        /// not own. The projectile's <i>own</i> position is passed in so at least this side of the
        /// calculation comes from sim state. Making homing deterministic needs targets in the sim,
        /// which is a later stage's problem — it is recorded here rather than quietly ignored.</para>
        /// </summary>
        /// <param name="selfPosition">This projectile's position in world units, from sim state.</param>
        private void ApplyHoming(float dt, Vector2 selfPosition)
        {
            // SmartBullet.as:34 — `!babah`: a detonated round no longer steers.
            if (_hasDetonated) return;

            // Non-allocating broadphase query over a reusable growable buffer (was
            // OverlapCircleAll's per-tick array, then a fixed array that could truncate in a busy
            // room). The radius matches the old 20-unit search — wider than a 48-tile room (19.2 u).
            _homingBuffer.Clear();
            int hitCount = Physics2D.OverlapCircle(
                selfPosition, HomingSearchRadius, UnitFilter, _homingBuffer);

            bool found = false;
            Vector2 bestCentre = default;
            float bestSqr = float.MaxValue;
            bool bestPreferred = false;
            bool preferPlayer = OwnerFaction != FactionType.Player;

            for (int i = 0; i < hitCount; i++)
            {
                Collider2D hit = _homingBuffer[i];
                if (hit == null) continue;
                if (hit.isTrigger) continue;
                if (hit == _triggerCollider) continue;

                var dmg = hit.GetComponent<IDamageable>();
                if (dmg == null || !dmg.IsAlive) continue;

                // Do not lock onto a unit the round could not damage anyway — otherwise a homing
                // round fired at close range picks its own shooter (or an ally) as the nearest
                // IDamageable and steers back into the muzzle. Same predicate as the hit test, so
                // "will not be hit" and "will not be tracked" cannot drift apart.
                var candidate = hit.GetComponentInParent<PFE.Entities.Units.UnitController>();
                if (candidate != null && !FactionRule.CanHitDirectly(OwnerFaction, candidate.Faction))
                    continue;

                // SmartBullet.as:36-37 aims at `cel.X, (cel.Y1 + cel.Y2) / 2` — the body centre.
                // Unity's transform.position is the feet, so use the collider's centre instead.
                Vector2 centre = (Vector2)hit.bounds.center;

                // AS3's `setCel(World.w.gg, navod)` points an enemy turret's round at the player
                // specifically. Keep that preference when it is a legal target, falling back to the
                // nearest hostile for any other owner.
                bool isPreferred = preferPlayer
                    && candidate != null
                    && candidate.Faction == FactionType.Player;

                float d = (centre - selfPosition).sqrMagnitude;
                bool better = !found
                    || (isPreferred && !bestPreferred)
                    || (isPreferred == bestPreferred && d < bestSqr);
                if (better)
                {
                    found         = true;
                    bestCentre    = centre;
                    bestSqr       = d;
                    bestPreferred = isPreferred;
                }
            }

            // SmartBullet.as:34 — `&& this.cel`: with no target the whole homing block is skipped
            // (velocity and scalar speed are left as they are).
            if (!found) return;

            // SmartBullet.as:38-47 — `norma(toCel, manevr)`, add velocity, grow the scalar speed
            // by `accel` toward `maxVel`, then `norma(p, vel)`. Pure math so every case is pinned
            // offline in ProjectilePhysicsMathTests.
            ProjectilePhysicsMath.SmartBulletStepResult homed = ProjectilePhysicsMath.SmartBulletStep(
                selfPosition,
                _velocity,
                _homingSpeed,
                bestCentre,
                _navod,
                _homingAccel,
                dt);
            _velocity    = homed.Velocity;
            _homingSpeed = homed.Speed;
        }

        // ── Impact handling ──────────────────────────────────────────────────

        // ── Faction (friendly fire) ──────────────────────────────────────────

        /// <summary>
        /// Faction of the unit that fired this projectile — the attacker side of
        /// <see cref="FactionRule"/>, carried in from the damage context.
        ///
        /// <para>Neutral when no context was set. That is AS3's own default (<c>Unit.as:454</c>) and
        /// it means an unowned projectile hits everyone — the same behaviour the port had
        /// unconditionally before this existed, so a caller that never sets a context is not silently
        /// given a side.</para>
        /// </summary>
        private FactionType OwnerFaction =>
            _hasDamageContext ? _damageContext.OwnerFaction : FactionType.Neutral;

        /// <summary>
        /// Whether the faction rule permits a <i>direct</i> hit on <paramref name="other"/>.
        ///
        /// <para>Non-unit damageables — crates and other destructible props — always pass: AS3's
        /// bullet faction test iterates <c>loc.units</c> only (<c>weapon/Bullet.as:505</c>), and a
        /// crate has no <c>fraction</c> to compare against.</para>
        ///
        /// <para>The guided-target exemption (AS3 <c>this.targetObj</c>) is not modelled: the port's
        /// homing re-picks its target every tick without storing one, so there is no <c>targetObj</c>
        /// to test. The behaviour that actually matters — a round not locking onto, or damaging, the
        /// side that fired it — is enforced by the faction comparison itself.</para>
        /// </summary>
        private bool FactionAllowsHit(Collider2D other)
        {
            var unit = other.GetComponentInParent<PFE.Entities.Units.UnitController>();
            if (unit == null) return true;
            return FactionRule.CanHitDirectly(OwnerFaction, unit.Faction);
        }

        /// <summary>
        /// Damage multiplier for an explosion of this projectile's faction hitting
        /// <paramref name="other"/>. AS3 <c>weapon/Bullet.as:764-786</c>; 1 for a non-unit, and 1 for
        /// a unit of a different faction.
        /// </summary>
        private float ExplosionMultiplierFor(Collider2D other)
        {
            var unit = other.GetComponentInParent<PFE.Entities.Units.UnitController>();
            if (unit == null) return 1f;
            return FactionRule.ExplosionMultiplier(
                OwnerFaction, unit.Faction, unit.IsPlayer,
                // The shooter's own-explosion scale, stamped at fire time because the round holds only
                // an OwnerId by now — see DamageContext.AutoExplosionMultiplier. Default 1 is AS3's
                // own value, so an unstamped shot behaves exactly as it did before.
                _hasDamageContext ? _damageContext.AutoExplosionMultiplier
                                  : FactionRule.DefaultAutoExplosionMultiplier);
        }

        /// <summary>
        /// The one impact path, shared by the trigger, the chain sweep and the unit probe.
        /// </summary>
        /// <returns>
        /// <c>true</c> when the round <b>stopped</b> here. <c>false</c> when it carried on and the
        /// caller should keep sweeping: the faction gate declined it, it pierced, or the target
        /// <b>evaded</b> it. A tile always stops.
        /// </returns>
        private bool HandleImpact(Collider2D other, Vector3 impactPos)
        {
            // AS3 `phis == 2` — a closed grate — is not a hit at all. `weapon/Bullet.as:476` tests
            // `phis == 1` (its `phis == 2` clause only fires for the cell the round spawned in, which
            // only the club's shock round sets, `WClub.as:627-628`), so a round fired at a grate flies
            // through it, deals it no damage and plays no impact. The tile half of that rule is
            // ProjectileOcclusionRule; this is the collider half, because a door's cells are air in the
            // shipped room maps and the surface a round actually meets is the door's own solid
            // collider — see IProjectilePassThrough.
            //
            // Before every effect on purpose: returning here means no faction gate, no damage roll, no
            // impact sound, no decal, no explosion. A grate that "hit with zero damage" would still
            // stop the round.
            var passThrough = other.GetComponent<IProjectilePassThrough>();
            if (passThrough != null && passThrough.PassesProjectiles) return false;

            // Faction gate, before any effect at all. AS3's bullet test (weapon/Bullet.as:515) simply
            // fails for a same-faction unit, so the bullet does not "hit with zero damage" — it does
            // not hit, plays no sound, triggers no explosion, and carries on through. Returning here
            // reproduces that pass-through rather than merely zeroing the damage.
            if (!FactionAllowsHit(other)) return false;

            if (_debugSettings?.LogProjectileLifecycle == true)
            {
                Debug.Log(
                    $"[Projectile] HandleImpact instance='{name}' impactPos={impactPos} " +
                    $"selfPos={transform.position} rbPos={(_rb != null ? (Vector3)_rb.position : transform.position)} " +
                    $"velocity={_velocity} other={DescribeCollider(other)}.");
            }

            // ── 1. IDamageable ───────────────────────────────────────────────
            var damageable = other.GetComponent<IDamageable>();
            bool evaded      = false;
            bool soundPlayed = false;

            // `CanBeHit`, not `IsAlive`. The oracle's bullet loop skips `sost == 4` only
            // (`weapon/Bullet.as:513`), so a corpse — `sost == 3` — is a normal target: the round
            // damages it, and the penetration gate below decides whether it stops. Gating on
            // `IsAlive` here skipped the damage AND the whole `_penetration` block, which is why a
            // body ate infinite rounds and a penetrator stopped dead on it.
            if (damageable != null && damageable.CanBeHit)
            {
                // AS3 `UnitDron.udarBullet()`'s override (UnitDron.as:319-354): a `dron3` can refuse
                // the shot and slip sideways off it, returning -1 without ever calling
                // `super.udarBullet()`. Asked BEFORE the damage report so no avoidance roll or damage
                // spread is spent, and treated as a miss for the round's own fate (`evaded` below):
                // no material impact sound, no sparks, no penetration spend, the round flies on (its
                // `_struckUnits` entry stops it being tested against the same drone again).
                if (damageable is IProjectileDeflector deflector)
                {
                    DamageContext directContext = EffectiveDamageContext();
                    if (deflector.TryDeflectProjectile(in directContext, _velocity))
                    {
                        PlayImpactSound(other, impactPos, surfaceSound: false);

                        // `if(sost < 3 && isVis && !invulner && param1.flame == 0) numbEmit(… txtMiss …)`
                        // (`UnitDron.as:339-347`).
                        if ((directContext.Weapon?.bulletFlame ?? 0) == 0)
                        {
                            _damageSystem?.PublishDeflectedMiss(damageable, other.transform.position);
                        }

                        return false;
                    }
                }

                // `impactPos`, not `other.transform.position`, is the bullet's own contact point — and
                // the two are deliberately different arguments. The second is the TARGET's position and
                // becomes the floating number's anchor; the first is AS3's `param3.X/Y`, which is what
                // the blood spray throws from. Passing the target's position as the bullet position
                // would spray from the unit's boots instead of the wound. Both callers of this branch
                // hand a genuine bullet position: ResolveUnitImpact passes the sub-step contact, and
                // OnTriggerEnter2D passes the projectile's own transform.
                DamageVerdict verdict = ApplyDirectDamage(
                    damageable, other.transform.position, bulletPosition: impactPos);
                evaded = verdict == DamageVerdict.Evaded;

                // AS3 calls `sound(_loc4_)` once, unconditionally, with whatever `udarBullet` returned
                // (`weapon/Bullet.as:532`) — and a miss returns -1 (`Unit.as:4109`), which matches none
                // of that method's material cases, so an evaded hit plays nothing. Playing one would
                // announce a hit the game just decided did not happen.
                PlayImpactSound(other, impactPos, surfaceSound: !evaded);
                soundPlayed = true;

                if (!evaded)
                {
                    EmitUnitImpactSparks(other, impactPos);
                }

                if (_penetration > 0f)
                {
                    // ── A penetrator does not stop here ─────────────────────────────────────────────
                    // AS3 gates the entire stop path on `!(this.probiv > 0 && this.damage > 0)`
                    // (`weapon/Bullet.as:533`), so a round carrying a penetration budget damages the
                    // unit, spends budget on it, and carries on to whatever stands behind — and it is
                    // the SPEND that eventually stops it, when the budget reaches zero.
                    //
                    // What used to be here was `ProjectileRng.Chance(_piercing)` — an invented
                    // pass-through roll fed by the weapon's `@pier`, which is a flat armour figure in
                    // the 5..70 range. `Clamp01` turned every one of the 29 weapons carrying `@pier`
                    // into a 100% penetrator, and the minigun (which carries no `@pier`) into a round
                    // that could never pass through anything.
                    //
                    // The AVOIDANCE roll still happens, and that is deliberate: `udarBullet` is called
                    // at `weapon/Bullet.as:531`, BEFORE the gate at `:533`, so a penetrator is evadable
                    // exactly like any other round. What the gate removes is only the STOP — and that
                    // is why the verdict above is computed for both kinds of round and used here.
                    //
                    // The SPEND lives inside `Unit.damage()` (`Unit.as:3684-3696`), which `udarBullet`
                    // reaches only on the landed path — a miss returns -1 at `:4109` without ever calling
                    // `damage()`. So an evaded hit must cost the round NO budget; spending
                    // unconditionally drains a penetrator on the units it missed, and it then stops
                    // sooner than the oracle's would. The rule lives in `PenetrationMath.SpendOnHit` so
                    // it can be guarded outside the editor.
                    SpendPenetration(damageable.MaxHealth, landed: !evaded);

                    // Budget left: fly on. AS3 reaches this by falling out of the `if` without ever
                    // calling `popadalo` — so no explosion, no decal, no impact frames.
                    if (PenetrationMath.KeepsFlying(_penetration, _remainingDamage)) return false;

                    // Exhausted on this unit: the oracle's gate now fails, so the round takes the stop
                    // path below — but only if it LANDED. `popadalo` is guarded by `if(_loc4_ >= 0)`
                    // (`weapon/Bullet.as:535`), so an exhausted round that was evaded still flies on,
                    // which the `if (evaded)` test below takes care of.
                }
            }

            // The sound for a unit impact was played in the block above, once, with the material code
            // `udarBullet` returned. This fallback therefore covers only an impact against something
            // that is not a live `IDamageable` — a tile, or a corpse — where AS3 reaches `popadalo`
            // through the tile/box arms instead.
            if (!soundPlayed)
                PlayImpactSound(other, impactPos, surfaceSound: !evaded);

            if (evaded)
            {
                // AS3's `-1` skips `popadalo` (`weapon/Bullet.as:535-553`), and `popadalo` owns the
                // explosion, the decal and `babah` — the stop flag the sub-step loop tests. So an
                // evaded round reaches no part of the stop path: no explosion, no tile destruction, no
                // impact frames. It simply flies on. The unit is already recorded (AS3's `parr`, here
                // <c>_struckUnits</c>), so it cannot be struck twice on the way through.
                return false;
            }

            // ── 2. IDestructibleTile ─────────────────────────────────────────
            // Called even when `_destroyTiles` is 0, because the oracle does: `Bullet.as:489` hands
            // `this.destroy` to `hitTile` unconditionally, and a weapon that cannot breach a wall still
            // leaves a hole in it. The old `_destroyTiles > 0` guard here is why pistols used to leave
            // concrete spotless — it turned "no breaking power" into "no mark either".
            var tile = other.GetComponent<IDestructibleTile>();
            if (tile != null)
                tile.ApplyDestruction(impactPos, _destroyTiles, _damageType, _decalType);

            // ── 3. AoE explosion ─────────────────────────────────────────────
            if (_explRadius > 0f && !_hasDetonated)
            {
                Detonate(impactPos);

                // The blast's visuals, as a SIBLING of Detonate rather than a line inside it. AS3 runs
                // them last within the same routine (`explRun` → `explVis`, Bullet.as:705-720), which is
                // exactly this position; keeping them out of Detonate means the damage AoE and the
                // presentation stay separable, so a change to one cannot silently move the other.
                EmitExplosionVisuals(impactPos);
            }

            // ── 4. Stop the round ────────────────────────────────────────────
            // OUTSIDE the explosion block and UNCONDITIONAL. `return true` only tells the caller to
            // stop sweeping for the rest of THIS tick; it does not stop the round. This call is what
            // does: it zeroes the velocity, disables the trigger, and either plays the impact frames or
            // hands the instance back to the pool.
            //
            // It was briefly folded into the `if` above while the explosion visuals were added, which
            // removed it from the path of every NON-explosive round — and from every tile hit, because
            // ResolveTileImpact routes a resolved collider through here too. The symptoms are exactly
            // what that predicts and all three were reported: a bullet passed through units while still
            // dealing damage (the damage is dealt above, the stop is not), then through the whole line
            // of them, then through the wall — TryTileContact's enter-only latch reads the next tick's
            // contact as "already in contact", so the round is never stopped and sails into the void.
            // It also delivers its knockback to every unit in the line instead of only the first, which
            // is why the pushback read as far stronger. Do not fold this into a branch.
            StartImpactAnimation();
            return true;
        }

        /// <summary>
        /// Both impact-sound layers for one contact. <paramref name="surfaceSound"/> is false only for
        /// an evaded hit, where AS3's material lookup finds nothing.
        /// </summary>
        private void PlayImpactSound(Collider2D other, Vector3 impactPos, bool surfaceSound)
        {
            ImpactSoundResolver.Resolve(other, _hasDamageContext, _damageContext,
                impactPos, _soundService, _impactSoundTable, surfaceSound);
        }

        /// <summary>
        /// The tile-arm flavour of <see cref="PlayImpactSound(Collider2D, Vector3, bool)"/> — the
        /// surface is a tile from the grid, which has no collider to read a material off, so the
        /// material arrives already resolved (the tile's raw AS3 <c>mat</c>).
        /// </summary>
        private void PlayImpactSound(SurfaceMaterial material, Vector3 impactPos, bool surfaceSound)
        {
            ImpactSoundResolver.Resolve(material, _hasDamageContext, _damageContext,
                impactPos, _soundService, _impactSoundTable, surfaceSound);
        }

        /// <summary>
        /// AS3 <c>Bullet.popadalo(mat)</c>'s spark arm (<c>weapon/Bullet.as:339-365</c>) for a round
        /// stopping on a <b>mechanical</b> unit. <c>Unit.udarBullet</c> returns <c>1</c> for
        /// <c>mat == 1</c> (<c>Unit.as:4096</c>), and <c>Bullet.popadalo(1)</c> emits <c>iskr_bul</c>
        /// with a count from the round's damage and the decal gate <c>1..6</c>. Non-mechanical unit
        /// hits return <c>10</c> (flesh) and throw blood, not sparks.
        /// </summary>
        private void EmitUnitImpactSparks(Collider2D other, Vector3 impactPos)
        {
            if (_particles == null || !_hasDamageContext) return;
            if (ImpactSoundResolver.DetectMaterial(other) != SurfaceMaterial.Metal) return;

            PFE.Core.Rng.IRngService rng = PresentationRng();
            float roll = rng != null ? rng.NextFloat() : 0f;

            PFE.Systems.Particles.ParticleEmit? plan = PFE.Systems.Particles.BulletImpactRules.PlanSparks(
                (int)_decalType,
                material: 1,
                damage: _remainingDamage,
                roll: roll,
                alicorn: false,
                // AS3's dx/dy are pixels/frame, Y down. The magnitude cancels inside the rule; only
                // the direction is read, so the Unity velocity's scale is irrelevant and Y is mirrored.
                as3DeltaX: _velocity.x,
                as3DeltaY: -_velocity.y);

            if (plan == null) return;

            _particles.Emit(plan.Value.Id, impactPos, plan.Value.Spec);
        }

        // The tile seam of the room holding a world-space point — what a blast sweeps. Null when the
        // point is outside every mirrored room; the sweep then finds no tiles, which is the oracle's
        // answer for a blast outside any Location.
        private ITileQueryService TileQueryNear(Vector3 world)
        {
            if (_physicsWorld == null) return null;

            Vector2 worldPx = (Vector2)world * TileQueryConstants.UnitToPixel;
            return _physicsWorld.TryGetRoomTileQueryAt(worldPx, out PFE.Systems.Physics.RoomTileQuery roomQuery)
                ? roomQuery.Service
                : null;
        }

        // ── Water entry / exit (Bullet.as:432-475) ──────────────────────────────────────────

        /// <summary>AS3 <see cref="PFE.Entities.Weapons.Projectile"/> water splash particle id (<c>Bullet.as:439/465</c>).</summary>
        private const string WaterSplashParticleId = "kap";

        /// <summary>AS3 steam particle emitted when an energy/fire round enters water (<c>Bullet.as:452</c>).</summary>
        private const string WaterSteamParticleId = "steam";

        /// <summary>
        /// AS3 <c>loc.getAbsTile(X, Y).water &gt; 0</c> — whether the room tile under a world-pixel
        /// point carries the water flag. <b>0</b> (dry) outside every mirrored room or with no
        /// physics world, which is the same honest "no tile to consult" answer the bounds capture
        /// uses. Coordinates go through the same world→room-local→tile conversion as
        /// <see cref="TryGridTileAt"/>: world pixels minus the room origin, then
        /// <see cref="WorldCoordinates.PixelToTile"/> (the port's Y-up room-local space).
        /// </summary>
        private int WaterAtPx(Vector2 worldPx)
        {
            if (_physicsWorld == null || !_physicsWorld.IsWorldValid) return 0;
            if (!_physicsWorld.TryGetRoomTileQueryAt(worldPx, out PFE.Systems.Physics.RoomTileQuery roomQuery))
                return 0;

            ITileQueryService query = roomQuery.Service;
            if (query == null || query.Room == null) return 0;

            Vector2 localPx  = worldPx - query.OriginPixel;
            Vector2Int coord = WorldCoordinates.PixelToTile(localPx);
            return (query.Classify(coord) & TileQueryFlags.Water) != 0 ? 1 : 0;
        }

        /// <summary>
        /// Walks this tick's flight segment in AS3's <c>World.maxdelta</c> sub-steps up to
        /// <paramref name="limitDistancePx"/>, applying <c>weapon/Bullet.as:432-475</c>'s water rule
        /// at every point not yet sampled this tick.
        /// </summary>
        /// <param name="sampledThroughPx">
        /// Distance along the segment already tested — starts at <c>-1</c> each tick and advances
        /// monotonically as the unit loop and the final tile/segment limit extend the reach.
        /// </param>
        /// <param name="distanceAccountedPx">
        /// Distance already added to <see cref="_traveledDistancePixels"/> (the last resolved unit
        /// contact), so an extinguish mid-segment adds only the travel past it.
        /// </param>
        /// <returns><c>true</c> when the round was extinguished in water and stopped.</returns>
        private bool StepWaterAlongSegment(Vector2 fromPx, Vector2 deltaPx, float limitDistancePx,
                                           ref float sampledThroughPx, float distanceAccountedPx)
        {
            float totalPx   = deltaPx.magnitude;
            float clampedPx = Mathf.Min(limitDistancePx, totalPx);

            if (totalPx <= 0.0001f)
            {
                // A stationary bullet still runs run() once per tick in AS3, so its current cell is
                // sampled once.
                if (sampledThroughPx >= 0f) return false;
                sampledThroughPx = 0f;
                return ApplyWaterSample(fromPx, 0f, distanceAccountedPx);
            }

            int steps = UnitSweepMath.StepsFor(deltaPx.x, deltaPx.y);
            for (int step = 1; step <= steps; step++)
            {
                float distancePx = totalPx * step / steps;
                if (distancePx > clampedPx + 0.001f) break;
                if (distancePx <= sampledThroughPx + 0.001f) continue;

                sampledThroughPx = distancePx;
                Vector2 samplePx = fromPx + deltaPx * step / (float)steps;
                if (ApplyWaterSample(samplePx, distancePx, distanceAccountedPx)) return true;
            }

            // Swept contacts can land between two sub-step samples (a wall face, a unit box edge).
            // AS3 tests the point it actually reached, so the limit point itself is sampled too.
            if (clampedPx > sampledThroughPx + 0.001f)
            {
                sampledThroughPx = clampedPx;
                Vector2 endPx = fromPx + deltaPx * (clampedPx / totalPx);
                if (ApplyWaterSample(endPx, clampedPx, distanceAccountedPx)) return true;
            }

            return false;
        }

        /// <summary>
        /// One water sample: runs the pure <see cref="ProjectilePhysicsMath.StepWater"/> rule and
        /// applies its side effects — splash/sound, steam, the one-shot latch, and for energy/fire
        /// the oracle's <c>popadalo(0)</c> (detonate when explosive, otherwise stop the round).
        /// </summary>
        private bool ApplyWaterSample(Vector2 samplePx, float distancePx, float distanceAccountedPx)
        {
            int water = WaterAtPx(samplePx);
            ProjectilePhysicsMath.WaterStepResult outcome =
                ProjectilePhysicsMath.StepWater(_inWater, water > 0, _partEmit, _damageType);

            int previousInWater = _inWater;

            if (outcome.Splash != ProjectilePhysicsMath.WaterSplashEdge.None)
                EmitWaterSplash(samplePx, outcome.Splash);

            if (outcome.EmitSteam)
                EmitWaterSteam(samplePx);

            if (outcome.ConsumePartEmit)
                _partEmit = false;

            _inWater = outcome.NextInWater;

            if (!outcome.Extinguish) return false;

            Vector2 stopUnits = samplePx * TileQueryConstants.PixelToUnit;
            _simPosition = stopUnits;
            _viewDirty   = true;
            _traveledDistancePixels += Mathf.Max(0f, distancePx - distanceAccountedPx);

            var impactWorld = new Vector3(stopUnits.x, stopUnits.y, _spawnPosition.z);

            // AS3 `Bullet.as:455` calls `popadalo(0)`: an explosive round detonates (`explosion()`
            // → `explRun` / `explVis`), every other round takes the stop path (`babah` + `liv`
            // capped at 4, i.e. the port's impact stop). The blast's visuals read the water latch
            // as it stood BEFORE this entry, because AS3 assigns `inWater = 1` at `:457` after
            // `popadalo` returns.
            if (_explRadius > 0f && !_hasDetonated)
            {
                Detonate(impactWorld);
                EmitExplosionVisuals(impactWorld, previousInWater > 0);
            }

            StartImpactAnimation();
            return true;
        }

        /// <summary>
        /// <c>Bullet.as:439-444</c> / <c>:465-470</c> — the ballistic <c>kap</c> splash and
        /// <c>sound(11)</c> (<c>hit_water</c>) on a water edge. Null-safe: with no particle emitter
        /// or sound table injected the round still flies/stop exactly the same.
        /// </summary>
        private void EmitWaterSplash(Vector2 samplePx, ProjectilePhysicsMath.WaterSplashEdge edge)
        {
            var worldPos = new Vector3(
                samplePx.x * TileQueryConstants.PixelToUnit,
                samplePx.y * TileQueryConstants.PixelToUnit,
                _spawnPosition.z);

            if (_particles != null && _particles.TryToAs3Local(worldPos, out Vector2 as3Local))
            {
                // `{"dx": ±dx/vel*10, "dy": ±dy/vel*10, "kol": Math.floor(random*5 + damage/5)}`
                PFE.Core.Rng.IRngService rng = PresentationRng();
                float roll = rng != null ? rng.NextFloat() : 0f;
                Vector2 velocityOverride =
                    ProjectilePhysicsMath.WaterSplashVelocityOverride(edge, _velocity);

                _particles.EmitAt(WaterSplashParticleId, as3Local, new PFE.Systems.Particles.ParticleSpec
                {
                    DX  = velocityOverride.x,
                    DY  = velocityOverride.y,
                    Kol = ProjectilePhysicsMath.WaterSplashParticleCount(roll, _remainingDamage),
                });
            }

            // `this.sound(11)` → the `hit_water` surface entry (SurfaceMaterial.Water / material 7),
            // through the same resolver the tile arm uses so the weapon's own hit sound and the
            // Snd.t_hit anti-spam cooldown stay identical.
            PlayImpactSound(PFE.Systems.Audio.SurfaceMaterial.Water, worldPos, surfaceSound: true);
        }

        /// <summary>
        /// <c>Bullet.as:452</c> — <c>Emitter.emit("steam", loc, X, Y)</c>, no overrides, when an
        /// energy/fire round meets water with <c>partEmit</c> still set.
        /// </summary>
        private void EmitWaterSteam(Vector2 samplePx)
        {
            if (_particles == null) return;

            var worldPos = new Vector3(
                samplePx.x * TileQueryConstants.PixelToUnit,
                samplePx.y * TileQueryConstants.PixelToUnit,
                _spawnPosition.z);

            if (_particles.TryToAs3Local(worldPos, out Vector2 as3Local))
                _particles.EmitAt(WaterSteamParticleId, as3Local);
        }

        /// <summary>
        /// The damage context carrying this round's <b>current</b> damage rather than its listed damage.
        /// </summary>
        /// <remarks>
        /// AS3 spends <c>Bullet.damage</c> in place as a round penetrates (<c>Unit.as:3646-3648</c> and
        /// <c>:3684-3696</c>), and that one field is both the stop condition and the damage of the next
        /// hit — so a penetrator that has already gone through a target hits the next one for less. The
        /// port's context is a readonly struct built once at fire time, so the spend is expressed as a
        /// scale through <see cref="DamageContext.WithScaledDamage"/> instead of a mutation.
        ///
        /// <para>The unscaled path is the ordinary one and returns the same struct, so a
        /// non-penetrating round is byte-for-byte unchanged.</para>
        /// </remarks>
        private DamageContext EffectiveDamageContext()
        {
            if (_damage <= 0f || _remainingDamage >= _damage)
                return _damageContext;

            return _damageContext.WithScaledDamage(_remainingDamage / _damage, 1f);
        }

        /// <summary>
        /// Spends this round's penetration budget on a unit it has just hit — AS3
        /// <c>Unit.damage():3684-3696</c>. The arithmetic, including the rule that an <i>evaded</i> hit
        /// spends nothing, lives in <see cref="PenetrationMath.SpendOnHit"/> so it can be executed
        /// outside the editor.
        /// </summary>
        /// <param name="landed"><c>false</c> when the target evaded this hit.</param>
        private void SpendPenetration(float targetMaxHealth, bool landed)
            => _remainingDamage = PenetrationMath.SpendOnHit(
                _remainingDamage, _penetration, targetMaxHealth, landed);

        /// <summary>
        /// If the visual definition has impact frames, freeze the projectile and play them.
        /// Otherwise return to pool immediately.
        /// </summary>
        private void StartImpactAnimation()
        {
            // A round that is hosting a pulse train must not be recycled: it has to survive its own
            // detonation to fire pulses 1..N-1. AS3's `PhisBullet` does the same by only decrementing
            // `liv` while `expl_t == 0` (`PhisBullet.as:108-115`). The sprite and collider are hidden
            // and the flight is stopped, exactly as the impact path does; the pool return waits for the
            // train's last pulse in TickExplosionPulses.
            if (_pulseActive)
            {
                _velocity          = Vector2.zero;
                if (_rb != null) _rb.linearVelocity = Vector2.zero;
                if (_triggerCollider != null) _triggerCollider.enabled = false;
                if (_visualRenderer != null) _visualRenderer.enabled = false;

                _isImpacting = true;
                return;
            }

            if (_currentVisual != null &&
                _currentVisual.flightFrameCount > 0 &&
                _currentVisual.frames != null &&
                _currentVisual.flightFrameCount < _currentVisual.frames.Length)
            {
                // Stop physics — projectile stays visible while impact frames play.
                _velocity          = Vector2.zero;
                _rb.linearVelocity = Vector2.zero;
                if (_triggerCollider != null) _triggerCollider.enabled = false;

                _isImpacting      = true;
                _visualFrameIndex = _currentVisual.flightFrameCount;   // first impact frame
                _visualFrameTimer = 0f;
                _visualRenderer.sprite = _currentVisual.frames[_visualFrameIndex];
            }
            else
            {
                // ── A beam gets its four post-impact frames before it is released ────────────
                // AS3 caps `liv` at 4 when the round detonates (`Bullet.as:385-388`) and fades the
                // beam over exactly that count (`Bullet.as:229-231`). The port recycled the instance
                // on the impact frame instead, which for a beam is *the only frame on which its
                // stretch is non-zero*: the stretch is measured in Update, after the tick that moved
                // the round, and a laser covers 20 units per tick — wider than any room. So inside a
                // room the beam was never drawn at all, while in the void the round never hits
                // anything and the beam draws for its whole flight. That is the owner's "works
                // outside the room, not in rooms".
                if (BeginBeamFade()) return;

                // A tick must not deactivate a GameObject — the tickable list is being iterated while
                // this runs. When registered on SimLoop the release defers to LateUpdate; an
                // unregistered instance (no SimLoop in the scene) can release immediately.
                if (FlipActive) _pendingReturnToPool = true;
                else            ReturnToPool();
            }
        }

        /// <summary>
        /// Stops a beam where it hit and hands the visual to the four-frame fade AS3 gives every
        /// impacted round. Returns <c>false</c> — leaving the caller to recycle as before — for every
        /// round that is not a beam.
        ///
        /// <para><b>Why the stop has to happen here.</b> The immediate-release branch above is the
        /// only place that stops a round whose visual has no impact frames, and every
        /// <c>spring='2'</c> visual is in that group (all of them are single-frame; <c>laser6</c>
        /// declares six but no <c>flightFrameCount</c>, so it loops in flight and still has no impact
        /// arm). So without this the round would be deactivated mid-flight the moment it touched a
        /// wall.</para>
        ///
        /// <para><b>Why <c>_isImpacting</c> rather than a new flag.</b> It is the port's existing
        /// "stopped" state: <see cref="SimTick"/> returns on it, the legacy path's rotation write is
        /// gated on it, and <see cref="UpdateBeamStretch"/> deliberately keeps running through it —
        /// which is the whole point, since the beam must be re-measured against the impact point it
        /// just stopped at.</para>
        /// </summary>
        private bool BeginBeamFade()
        {
            if (_springMode < 2 || _visualRenderer == null) return false;

            _velocity          = Vector2.zero;
            _rb.linearVelocity = Vector2.zero;
            if (_triggerCollider != null) _triggerCollider.enabled = false;

            _isImpacting         = true;
            _beamFadeFramesLeft  = ProjectilePhysicsMath.BeamFadeFrames;
            _beamFadeTimer       = 0f;
            _beamFadeBaseColor   = _visualRenderer.color;
            return true;
        }

        /// <summary>
        /// Counts the beam's post-impact frames down at AS3's 30 Hz and writes
        /// <c>vis.alpha = liv / 4</c>, releasing the instance when the count reaches zero.
        ///
        /// <para>Timed in <i>seconds</i> rather than render frames on purpose: AS3's four frames are
        /// 4/30 s, and the port renders at whatever rate the display runs. Decrementing per
        /// <see cref="Update"/> would make the fade 2× shorter on a 60 Hz display.</para>
        /// </summary>
        private void UpdateBeamFade()
        {
            if (_beamFadeFramesLeft <= 0) return;

            _beamFadeTimer += Time.deltaTime;
            float frameDuration = 1f / SimClock.FramesPerSecond;

            while (_beamFadeTimer >= frameDuration && _beamFadeFramesLeft > 0)
            {
                _beamFadeTimer -= frameDuration;
                _beamFadeFramesLeft--;
            }

            if (_beamFadeFramesLeft <= 0)
            {
                // Same deferral rule as the impact path: a tick may be iterating the tickable list.
                if (FlipActive) _pendingReturnToPool = true;
                else            ReturnToPool();
                return;
            }

            Color colour = _beamFadeBaseColor;
            colour.a *= ProjectilePhysicsMath.BeamFadeAlpha(_beamFadeFramesLeft);
            _visualRenderer.color = colour;
        }

        /// <summary>
        /// AoE: damages all IDamageable and destroys all IDestructibleTile in radius.
        /// </summary>
        /// <remarks>
        /// <para><b>This used to be the one explosion path in the port that bypassed the resolver, and
        /// it was wrong in three ways at once.</b> Recorded in
        /// <c>docs/AUDIT_throwable_and_explosive_2026-10-03.md</c>; <b>closed 10-04</b>. The three
        /// were:</para>
        /// <list type="number">
        /// <item><description><b>No distance falloff.</b> <c>aoeHitDamage * factionMult</c> was flat to
        ///     the rim. AS3 is <c>1</c> inside <c>r/2</c> then <c>2 − 2d/r</c>, and nothing at or
        ///     beyond <c>r</c> (<c>Bullet.explGas():768-773</c>).</description></item>
        /// <item><description><b>No damage spread.</b> AS3 gives a blast <c>×0.7..1.3</c> at
        ///     <c>:763</c>.</description></item>
        /// <item><description><b>It bypassed the resolver entirely</b> — <see cref="ApplyDirectDamage"/>
        ///     with an explicit override went straight to <c>IDamageable.TakeDamage</c>, a raw HP
        ///     subtraction. So a rocket blast applied no vulnerability, no skin, no armour and no crit,
        ///     where AS3's <c>unit.damage()</c> applies all four.</description></item>
        /// </list>
        ///
        /// <para><b>The third is also why the blast drew no damage number.</b> The live overlay
        /// (<c>FloatingDamageOverlay</c>) reads <c>DamageEventFeed</c>, and only the resolver writes
        /// that feed. A grenade launcher is a <c>&lt;vis phisbul='1'&gt;</c> weapon, so its round is a
        /// <see cref="Projectile"/> and its blast took the bypass — while a thrown grenade
        /// (<c>ThrownObject.Detonate</c>) and a mine (<c>MineObject</c>) already reported through
        /// <c>PendingDamage.Explosion</c> and therefore drew their numbers normally. That asymmetry is
        /// exactly the reported symptom, and routing here through the same factory is the fix: all
        /// three explosion paths now make the same call.</para>
        ///
        /// <para><b>The <c>_damage</c> fallback is gone with it.</b> AS3's two blast shapes
        /// (<c>explGas</c>, <c>explBlast</c>) both read <c>damageExpl</c> and nothing else, so a round
        /// that carries a radius and no blast damage deals <i>nothing</i> — it does not fall back to
        /// the direct-hit damage. That fallback was a port invention, and it is dead on the shipped
        /// data: of the 213 weapons, 44 carry <c>expl &gt; 0</c> and every one of those also carries
        /// <c>damexpl &gt; 0</c>, and no weapon has <c>damexpl &gt; 0</c> without <c>expl &gt; 0</c>.
        /// So dropping it changes no shipped weapon's numbers; it only stops the port inventing
        /// one.</para>
        ///
        /// <para><b>The full <c>explKol</c> train is now hosted by the round itself.</b>
        /// <c>explTip</c>/<c>explKol</c> are imported (<see cref="WeaponDefinition.explKol"/>) and a
        /// detonation with more than one pulse keeps this instance alive, frozen and hidden, until
        /// <see cref="TickExplosionPulses"/> has fired the rest. That closes the gap which made the four
        /// <c>explkol='12'</c> monster rounds — <c>zombivenom</c>, <c>zombiacid</c>, <c>zombipink</c>
        /// and <c>robogas</c> — deal one pulse instead of twelve.</para>
        /// </remarks>
        private void Detonate(Vector3 centre)
        {
            _hasDetonated = true;

            RunExplosionPulse(centre, 0);

            // AS3 `explosion()` (`Bullet.as:683-691`) runs one pulse immediately and, when `explKol`
            // is above zero, sets `expl_t = (explKol - 1) * explPeriod`. The object then lives on,
            // detonating every `explPeriod` frames until the countdown runs out; here that countdown is
            // TickExplosionPulses, driven by SimTick at the canonical 30 Hz cadence.
            if (ExplosionPulseRules.HasSustainedPhase(_explKol))
            {
                _pulseActive           = true;
                _pulseCentre           = centre;
                _pulsesFired           = 1;   // pulse 0 just ran
                _pulseTicksRemaining   = ExplosionPulseRules.TotalTicks(_explKol) - 1;
                _pulseFrameAccumulator = 0f;
            }
        }

        /// <summary>
        /// Runs one pulse of the blast — AS3 <c>explRun()</c> (<c>weapon/Bullet.as:705-720</c>): the tile
        /// sweep, then the shape's damage pass. Presentation stays at the caller (or, for a train, in
        /// <see cref="TickExplosionPulses"/>), exactly as it sat beside <see cref="Detonate"/> before.
        /// </summary>
        /// <param name="pulseIndex">
        /// 0-based pulse number — AS3's <c>expl_t == 0</c> test. It decides the shape
        /// (<see cref="ExplosionPulseRules.ShapeFor"/>), so an <c>explTip 3</c> round opens with a blast
        /// and continues as gas.
        /// </param>
        private void RunExplosionPulse(Vector3 centre, int pulseIndex)
        {
            // AS3 `explRun` opens with `if(this.destroy > 0) this.explDestroy()` (`Bullet.as:707-710`),
            // i.e. the tiles are swept *before* the bodies. It is the same call a thrown explosive and a
            // mine make, so all three blasts finally agree — see ExplosionTileDamage for why that had to
            // become one method.
            ExplosionTileDamage.Apply(
                TileQueryNear(centre), centre, _explRadius, _destroyTiles, _damageType, _decalType,
                _debugSettings);

            // AS3 `explRun()`'s shape multiplexer (`Bullet.as:711-717`). The shape decides the
            // per-target radius and whether the blast throws (see PendingDamage.IsBlastShape).
            ExplosionShape shape = ExplosionPulseRules.ShapeFor(_explTip, pulseIndex);
            bool isBlastShape = (shape & ExplosionShape.Blast) != 0;
            bool isGasShape   = (shape & ExplosionShape.Gas) != 0;

            // AS3 `explBlast()` catches a target within `explRadius + _loc3_.scX` (`Bullet.as:813`), so
            // the broadphase must reach at least as far or a wide body is filtered out before
            // DamageSystem can apply its exact per-target radius. Gas does not widen (`:768`). See
            // ProjectilePhysicsMath.BlastOverlapMarginUnits.
            float queryRadius = ProjectilePhysicsMath.BlastBroadphaseRadius(_explRadius, isBlastShape);

            Collider2D[] hits = Physics2D.OverlapCircleAll(centre, queryRadius);
            foreach (var hit in hits)
            {
                if (hit.isTrigger && hit.GetComponent<MineObject>() == null) continue;

                var damageable = hit.GetComponent<IDamageable>();

                // `CanBeHit` — AS3's blast loop tests `sost == 4` and nothing else (`Bullet.as:756`,
                // `:809`), so a blast damages a body exactly as it damages a live unit. See
                // HandleImpact for the corpse story.
                if (damageable != null && damageable.CanBeHit)
                {
                    // AS3 `explGas():758` — only an `explTip 3` cloud is floor-bound. Pulse 0 of such
                    // a round is a blast, so this fires on its later gas pulses; an `explTip 2` round
                    // is pure gas and catches airborne targets.
                    if (isGasShape && !ExplosionPulseRules.GasCatches(_explTip, damageable.IsGrounded))
                        continue;

                    if (_hasDamageContext && _damageSystem != null)
                    {
                        // Report, do not resolve — the identical call a thrown grenade and a mine make,
                        // so the three explosion paths finally agree. The per-target faction multiplier
                        // is computed here because it needs this collider; the falloff, the spread and
                        // the vulnerability/armour/crit terms all live in DamageSystem.
                        //
                        // AS3 Bullet.explGas (weapon/Bullet.as:763-789) scales the blast per target —
                        // ×0.25 when the target shares the firer's fraction (and is not the player),
                        // then ×pers.autoExpl when the firer is the player and the target is the
                        // player. The second gate multiplies *after* the first and the first excludes
                        // F_PLAYER entirely, so the player's own explosion is full damage by default
                        // (pers.autoExpl defaults to 1) — the oracle's behaviour, not a bug.
                        // The throw: a blast-shaped pulse spawns AS3's radial child bullet per unit and
                        // that bullet's `otbros` is the shot's own `@knock`
                        // (`Weapon.setBullet():1671`). A gas round carries none — `explGas()` never
                        // reaches `otbros` — and all four shipped gas rounds author no `@knock` either.
                        _damageSystem.Report(PendingDamage.Explosion(
                            _damageContext, damageable,
                            hit.transform.position, centre, _explRadius,
                            factionMultiplier: ExplosionMultiplierFor(hit),
                            blastKnockback: isBlastShape ? _damageContext.Knockback : 0f,
                            isBlastShape: isBlastShape));
                    }
                    else
                    {
                        // No damage context (the low-level factory overload) or no resolver injected.
                        // Still reads _explDamage, never _damage — see the remark above. _explDamage and
                        // _damageContext.ExplosionDamage are the same weapon attribute
                        // (ProjectileFactory passes weapon.explosionDamage to both), so the two branches
                        // cannot disagree about the number, only about how it is reduced.
                        ApplyDirectDamage(damageable, hit.transform.position,
                                          _explDamage * ExplosionMultiplierFor(hit));
                    }
                }
            }
        }

        /// <summary>
        /// The visuals an explosion throws — the port of AS3 <c>Bullet.explVis()</c>
        /// (<c>weapon/Bullet.as:876-1005</c>). This is the <i>thin</i> half: it converts the impact
        /// point, asks the tile query whether the blast landed in water, and forwards what
        /// <see cref="PFE.Systems.Particles.ExplosionVisualRules"/> decides. The decision table itself
        /// lives there, Unity-free, so all nine damage-type arms and the per-weapon override are pinned
        /// by fixtures rather than being reachable only through a private member of a MonoBehaviour.
        ///
        /// <para><b>Reached only when the round has a blast radius.</b> That is the call site's gate, and
        /// it is the oracle's: <c>explRun</c> is reached from <c>popadalo</c>, which AS3 gates on
        /// <c>if (this.explRadius)</c> (<c>Bullet.as:331</c>), and from the lifetime-expiry path, which
        /// gates the same way (<c>:252</c>). So a plain kinetic round never gets here — and when one did,
        /// the type table would give it nothing anyway.</para>
        ///
        /// <para><b><c>inWater</c> is derived here, not stored.</b> AS3's <c>Bullet.inWater</c> is a flag
        /// the bullet refreshes every tick from <c>loc.getAbsTile(X,Y).water &gt; 0</c>
        /// (<c>Bullet.as:433-474</c>) and reads at the moment of the blast. A ported projectile has no
        /// such flag, so the same tile query is asked once, at the impact point — the value the oracle
        /// would have been holding. It is asked in AS3 room-local pixels, the space
        /// <see cref="PFE.Systems.Particles.IParticleTileWater.WaterAt"/> documents, so the conversion
        /// comes from the emitter adapter rather than being repeated here.</para>
        ///
        /// <para><b>Position converted once.</b> <c>EmitAt</c> takes AS3 room-local pixels, which is
        /// exactly what <see cref="PFE.Systems.Particles.Adapters.RoomParticleEmitter.TryToAs3Local"/>
        /// already produced, so no further conversion happens here — only the per-emit offsets the
        /// table carries. Converting per emit is how the mirror gets applied twice.</para>
        /// </summary>
        /// <param name="inWaterOverride">
        /// AS3's <c>inWater</c> latch as it stood before the water entry, where the value matters.
        /// </param>
        /// <param name="isInitialPulse">
        /// AS3's <c>expl_t == 0</c>. True for pulse 0, false for every later pulse of a train — the
        /// venom/pink sounds, the acid arm and the fire arm are gated on it, exactly as they are for a
        /// thrown object (<c>Bullet.as:711-719</c>).
        /// </param>
        private void EmitExplosionVisuals(Vector3 centre, bool? inWaterOverride = null,
                                          bool isInitialPulse = true)
        {
            if (_particles == null) return;

            // No room pushed ⇒ no origin and no height ⇒ no correct position. Refusing is the whole
            // point of the adapter's contract: emitting anyway would place the blast somewhere
            // plausible and wrong, which is the failure this seam exists to remove.
            if (!_particles.TryToAs3Local(centre, out Vector2 as3Local)) return;

            int water = _particleTileWater != null
                ? _particleTileWater.WaterAt(as3Local.x, as3Local.y)
                : 0;

            // AS3's `explVis` reads `this.inWater` as it stands at the moment of the blast. For
            // every ordinary impact that is the current tile's flag, queried above; the water
            // entry extinguish is the one exception because `popadalo(0)` runs BEFORE `inWater = 1`
            // (`Bullet.as:455` vs `:457`), so the caller passes the pre-entry latch explicitly.
            bool inWater = inWaterOverride ?? (water > 0);

            if (!PFE.Systems.Particles.ExplosionVisualRules.Plan(
                    _visExpl, _damageType, inWater,
                    isInitialPulse: isInitialPulse,
                    PresentationRng(), _explosionEmits,
                    out string soundId))
            {
                return;
            }

            foreach (PFE.Systems.Particles.ParticleEmit emit in _explosionEmits)
            {
                _particles.EmitAt(emit.Id,
                    new Vector2(as3Local.x + emit.OffsetX, as3Local.y + emit.OffsetY),
                    emit.Spec);
            }

            if (soundId != null) _soundService?.Play(soundId, centre);
        }

        /// <summary>
        /// The unseeded presentation stream, resolved once — the only jitter these visuals need is the
        /// acid arm's <c>kol</c>. Null when nothing injected an <see cref="PFE.Core.Rng.IRngService"/>
        /// (an offline fixture built with <c>new</c>), which the rules treat as "use the oracle's
        /// minimum" rather than an error.
        /// </summary>
        private PFE.Core.Rng.IRngService PresentationRng()
        {
            if (_presentationRng == null && _rng != null)
                _presentationRng = _rng.GetStream(PFE.Core.Rng.RngStream.Presentation);
            return _presentationRng;
        }

        /// <summary>
        /// The seeded combat stream for the <c>distExpl</c> proximity-fuse roll (<c>Bullet.as:599</c>
        /// <c>Math.random() &lt; 0.3</c>). Unlike <see cref="PresentationRng"/> this is a gameplay
        /// draw and must be deterministic, so a fixture with no injected
        /// <see cref="PFE.Core.Rng.IRngService"/> falls back to a fixed-seed
        /// <see cref="PFE.Core.Rng.PcgRngService"/> rather than to a null stream. Cached, like the
        /// presentation one.
        /// </summary>
        private PFE.Core.Rng.IRngService FuseRng()
        {
            if (_combatRng == null)
            {
                _combatRng = (_rng ?? new PFE.Core.Rng.PcgRngService())
                    .GetStream(PFE.Core.Rng.RngStream.Combat);
            }
            return _combatRng;
        }

        /// <summary>
        /// Hands one hit to the damage pipeline and reports what became of it.
        ///
        /// <para><b>The return is the whole point.</b> AS3's bullet reads its fate off
        /// <c>udarBullet</c>'s return (<c>weapon/Bullet.as:535</c>) and only stops when it is
        /// <c>&gt;= 0</c>. The port resolves damage in <see cref="PFE.Systems.Combat.DamageSystem"/>
        /// instead, so this is the one place that can carry that answer back to the projectile — and
        /// it carries it rather than recomputing it, so the avoidance roll still happens exactly once.
        /// See <see cref="PFE.Systems.Combat.DamageVerdict"/>.</para>
        /// </summary>
        /// <param name="bulletPosition">
        /// This round's own contact point, when the hit came off a bullet — AS3's <c>param3.X/Y</c>,
        /// which the blood spray anchors on. It is deliberately separate from
        /// <paramref name="targetPos"/>: that one is the <i>target's</i> position and feeds the
        /// floating number, and for a unit the two differ by the target's half-height. Null means "no
        /// bullet object", which is the truth for the AoE override below.
        /// </param>
        private DamageVerdict ApplyDirectDamage(IDamageable target, Vector3 targetPos,
                                                float overrideDamage = -1f,
                                                Vector3? bulletPosition = null)
        {
            if (_hasDamageContext && overrideDamage < 0f && _damageSystem != null)
            {
                // Report, do not resolve. DamageSystem owns the formula, and owns the tick that runs
                // it when PfeDebugSettings.SimTickDamage is on. A source that resolved its own hit
                // would make the result depend on the order the physics engine reported contacts.
                //
                // The travel distance goes with it: it is the one input the hit-avoidance roll needs
                // that is a property of this hit rather than of the shot (AS3 Bullet.dist). Melee and
                // hitscan pass nothing, because their branch of the oracle has no distance term.
                //
                // EffectiveDamageContext, not _damageContext: a penetrator that has already passed
                // through one target hits the next one for less — AS3 spends `Bullet.damage` in place.
                return _damageSystem.Report(PendingDamage.Direct(
                    EffectiveDamageContext(), target, targetPos, _traveledDistancePixels,
                    bulletPosition, attacker: _ownerUnit));
            }

            if (_hasDamageContext && overrideDamage < 0f)
            {
                // Injection failed. Loud on purpose: falling through silently would drop armour and
                // crit from every hit and look like a balance change rather than a wiring fault.
                Debug.LogWarning(
                    "[Projectile] DamageSystem was never injected; applying raw damage with no " +
                    "armour, crit or durability terms.");
            }

            float finalDamage = overrideDamage >= 0f ? overrideDamage : _remainingDamage;
            if (target is PFE.Entities.Units.UnitController unit)
            {
                unit.TakeDamage(finalDamage,
                    _hasDamageContext ? _damageContext.DamageType : DamageType.PhysicalBullet);
            }
            else
            {
                target.TakeDamage(finalDamage);
            }

            _damageDealtPublisher?.Publish(new DamageDealtMessage
            {
                damage    = finalDamage,
                position  = targetPos,
                isCritical = false,
                isMiss    = false
            });

            // Either an explicit override (the AoE path, which AS3 resolves with a direct
            // `unit.damage()` and never rolls avoidance at all — see PendingDamage.Explosion) or the
            // degraded no-injection path. Both applied damage, so the round is spent.
            return DamageVerdict.Landed;
        }

        // ── Pool support ─────────────────────────────────────────────────────

        private void ReturnToPool()
        {
            if (_debugSettings?.LogProjectileLifecycle == true)
                Debug.Log($"[Projectile] ReturnToPool instance='{name}' pos={transform.position} initialized={_isInitialized}.");
            if (OnReturnToPool != null) OnReturnToPool(this);
            else Destroy(gameObject);
        }

        public void ResetProjectile()
        {
            if (_debugSettings?.LogProjectileLifecycle == true)
                Debug.Log($"[Projectile] ResetProjectile instance='{name}'.");
            _isInitialized    = false;
            _hasDetonated     = false;
            _hasDamageContext = false;
            _isImpacting      = false;
            _hasTileImpactDecal = false;
            _tileImpactDecalWorldUnits = Vector2.zero;
            // A recycled instance must not inherit the previous shot's fade, or the next laser would
            // be released four frames early (or start already faded). The colour itself is restored by
            // RestoreDefaultVisual at the end of this method.
            _beamFadeFramesLeft = 0;
            _beamFadeTimer      = 0f;

            // Same reason: the muzzle source belongs to the gun that fired the last shot. A pooled
            // round that kept it would slide its beam toward whatever weapon happened to be equipped
            // when it is reused, and a test that spawns through the low-level factory overload would
            // silently inherit a live one. The spawner re-sets it on every shot.
            _muzzleSource       = null;
            _ownerUnit          = null;

            // Stage C: a pooled instance must not stay registered after release. SimLoop.Register
            // de-duplicates, so leaving it registered would not double-register — it would keep the
            // released instance ticked, which is worse: a parked projectile at the pool position
            // would still integrate and could report tile contacts from inside the parking corner.
            UnregisterFromSimLoop();

            // Same rule for the identity registry: a parked instance is not a live entity. Leaving it
            // registered would let a snapshot project the previous shot from the pool's parking corner,
            // and — worse — would make the *next* shot's TryReassign a no-op that kept the old id.
            // The id itself is cleared so `HasLiveId` cannot answer true for a parked round.
            if (EntityId.IsValid) PFE.Core.RuntimeEntityIdContext.Unregister(this);
            // Fully qualified: inside this class the unqualified `EntityId` is the property, so
            // `EntityId.Empty` would be a static member read off an instance (CS0176).
            EntityId = PFE.Core.Ids.EntityId.Empty;
            ProgressSequence = 0;

            // A parked round has no weapon. Leaving the last shot's key here would make the next
            // low-level `Create(prefab, …)` round — which never stamps one — inherit a plasma id.
            DefinitionId = PFE.Sim.Content.ContentInternTable.Uninterned;
            _viewDirty           = false;
            _pendingReturnToPool = false;
            _tileContactActive   = false;
            // AS3's `parr` dies with the bullet because AS3 allocates a new one per shot. This instance
            // is pooled, so the equivalent list has to be cleared explicitly or a recycled bullet
            // inherits the previous shot's victims and flies through them.
            _struckUnits.Clear();
            _shieldTestedProp = null;
            _resolvedTelekinesis = null;
            _telekinesisResolved = false;
            _lastContactNormal   = Vector2.zero;
            _simPosition         = Vector2.zero;
            // The proximity fuse and the captured room bounds belong to the shot that just ended — a
            // recycled round must not inherit the previous target (and roll the fuse against it) or
            // the previous room's rectangle.
            _distExpl            = false;
            _hasDistExplTarget   = false;
            _distExplTargetWorld = Vector2.zero;
            _hasRoomBounds       = false;
            _roomBoundsPx        = default;
            _combatRng           = null;
            // AS3 allocates a fresh Bullet per shot, so the water latch and the one-shot splash
            // latch start clean. A pooled instance must not carry the previous shot's wet state or
            // its already-spent splash.
            _inWater             = -1;
            _partEmit            = true;
            _inWall              = false;

            if (_triggerCollider != null) _triggerCollider.enabled = true;
            _lifetimeTimer    = DefaultLifetime;
            _damage = _destroyTiles = _explRadius = _explDamage = _penetration = _remainingDamage = 0f;
            _velocity = Vector2.zero;
            _ddx      = 0f;
            _ddy      = 0f;
            _navod    = 0f;
            // Same for the homing state: a recycled round must not inherit the previous shot's
            // SmartBullet thrust or scalar speed.
            _homingAccel  = 0f;
            _homingSpeed  = 0f;
            // And for the flame brake: a recycled round must not inherit the previous shot's brake
            // radius and start decelerating mid-flight at the wrong distance.
            _brakeRadiusPx       = 0f;
            _damageType    = DamageType.PhysicalBullet;
            // Same reasoning as `_visExpl` below: a recycled bullet must not inherit the previous
            // shot's decal, or a plasma round would make the next pistol leave plasma burns.
            _decalType     = DecalType.None;
            // Same again for the blast shape: a recycled round that kept `explTip 2` would resolve its
            // next blast as gas — no per-target radius, no throw.
            _explTip       = 1;

            // And for the train: a recycled instance that kept `explKol` would run a phantom
            // multi-pulse blast on its next shot, and one that kept `_pulseActive` would never leave
            // the impact state at all.
            _explKol               = 1;
            _pulseActive           = false;
            _pulseTicksRemaining   = 0;
            _pulseFrameAccumulator = 0f;
            _pulseCentre           = Vector3.zero;
            _pulsesFired           = 0;
            // A recycled bullet must not inherit the previous shot's weapon override, or a sparkle
            // rocket would make the next plain grenade emit sparkle visuals.
            _visExpl       = null;
            _currentVisual = null;
            _visualFrameTimer = 0f;
            _visualFrameIndex = 0;
            _spawnPosition = Vector3.zero;
            _spawnRotation = Quaternion.identity;

            if (_rb != null)
            {
                _rb.linearVelocity  = Vector2.zero;
                _rb.angularVelocity = 0f;
                _rb.bodyType        = RigidbodyType2D.Kinematic;
                _rb.gravityScale    = 0f;
                _rb.rotation        = 0f;
                // Do NOT set simulated=false — SetActive(false) already removes the body
                // from Box2D. Toggling simulated explicitly corrupts Box2D's position
                // tracking and causes phantom CCD sweeps on the next spawn.
            }

            // Park the transform so that if the object is somehow activated without
            // PrepareForSpawn it appears far from the map, not at scene origin.
            transform.position = new Vector3(PoolParkingPosition.x, PoolParkingPosition.y, 0f);
            transform.rotation = Quaternion.identity;
            RestoreDefaultVisual();
        }

        // ── Debug ────────────────────────────────────────────────────────────

        private void OnDrawGizmos()
        {
            if (_rb == null || !_isInitialized) return;
            Gizmos.color = Color.yellow;
            Gizmos.DrawRay(transform.position, _velocity.normalized * 2f);
            if (_explRadius > 0f)
            {
                Gizmos.color = new Color(1f, 0.4f, 0f, 0.3f);
                Gizmos.DrawWireSphere(transform.position, _explRadius);
            }
            if (_navod > 0f)
            {
                Gizmos.color = new Color(0f, 1f, 1f, 0.2f);
                Gizmos.DrawWireSphere(transform.position, 20f);
            }
        }

        // ── Visual helpers ───────────────────────────────────────────────────

        private void EnsureVisualRenderer()
        {
            if (_visualRenderer != null)
            {
                if (_visualTransform == null)
                    _visualTransform = _visualRenderer.transform;
                return;
            }
            _visualRenderer  = GetComponentInChildren<SpriteRenderer>();
            _visualTransform = _visualRenderer != null ? _visualRenderer.transform : null;

            // AS3's beam is a CHILD of the bullet view (`vis.laser`, `Bullet.as:213`), so the port
            // looks for the same child by name. No prefab in the project has one and the code-built
            // template creates none — the extraction flattened the child into the visual — so a
            // `spring='2'` weapon falls back to the visual itself as the beam; see BeamTransform.
            // The lookup is by name rather than a serialized field so an art change that re-authors
            // the child activates it without a code change — but a serialized override still wins,
            // for prefabs that name it differently.
            if (_beamTransform == null && _visualTransform != null)
            {
                _beamTransform = _visualTransform.Find(BeamChildName);
            }
        }

        /// <summary>
        /// The name of the beam child AS3 stretches — <c>vis.laser</c> (<c>Bullet.as:213</c>).
        /// </summary>
        public const string BeamChildName = "laser";

        private void CacheVisualDefaults()
        {
            if (_visualDefaultsCached) return;
            EnsureVisualRenderer();
            if (_visualRenderer == null) return;

            _defaultSprite          = _visualRenderer.sprite;
            _defaultColor           = _visualRenderer.color;
            _defaultSortingOrder    = _visualRenderer.sortingOrder;
            _defaultRendererEnabled = _visualRenderer.enabled;

            if (_visualTransform != null)
            {
                _defaultLocalPosition = _visualTransform.localPosition;
                _defaultLocalRotation = _visualTransform.localRotation;
                _defaultLocalScale    = _visualTransform.localScale;
            }

            _visualDefaultsCached = true;
        }

        private void RestoreDefaultVisual()
        {
            CacheVisualDefaults();
            if (!_visualDefaultsCached || _visualRenderer == null) return;

            _visualRenderer.enabled      = _defaultRendererEnabled;
            _visualRenderer.sprite       = _defaultSprite;
            _visualRenderer.color        = _defaultColor;
            _visualRenderer.sortingOrder = _defaultSortingOrder;

            if (_visualTransform != null)
            {
                _visualTransform.localPosition = _defaultLocalPosition;
                _visualTransform.localRotation = _defaultLocalRotation;
                _visualTransform.localScale    = _defaultLocalScale;
            }
        }

        private void UpdateVisualAnimation()
        {
            // A fading beam owns the visual for its last four frames. Without this the impact branch
            // below would see `_isImpacting` with the frame index already at the last frame and release
            // the instance on the very next 30 Hz step — undoing the fade in the frame it began.
            if (_beamFadeFramesLeft > 0) return;

            // A pulse-train host is frozen and hidden; the impact-frame arm below would otherwise treat
            // it as a finished animation and release it before the train had fired its later pulses.
            if (_pulseActive) return;

            if (_currentVisual == null || _visualRenderer == null ||
                _currentVisual.frames == null || _currentVisual.frameRate <= 0f)
                return;

            var    frames        = _currentVisual.frames;
            int    flightCount   = _currentVisual.flightFrameCount;
            bool   splitAnim     = flightCount > 0 && flightCount < frames.Length;

            _visualFrameTimer += Time.deltaTime;
            float frameDuration = 1f / _currentVisual.frameRate;

            while (_visualFrameTimer >= frameDuration)
            {
                _visualFrameTimer -= frameDuration;

                if (_isImpacting)
                {
                    // ── Impact frames: play once then return to pool ───────────
                    int lastImpact = frames.Length - 1;
                    if (_visualFrameIndex < lastImpact)
                    {
                        _visualFrameIndex++;
                        _visualRenderer.sprite = frames[_visualFrameIndex];
                    }
                    else
                    {
                        // Last impact frame shown — done.
                        ReturnToPool();
                        return;
                    }
                }
                else
                {
                    // ── Flight frames: loop within [0 .. flightCount-1] ───────
                    int rangeEnd = splitAnim ? flightCount - 1 : frames.Length - 1;
                    if (rangeEnd <= 0) break;   // single flight frame, nothing to advance

                    if (_visualFrameIndex < rangeEnd)
                        _visualFrameIndex++;
                    else if (_currentVisual.loop)
                        _visualFrameIndex = 0;

                    _visualRenderer.sprite = frames[_visualFrameIndex];
                }
            }
        }

        private static string DescribeCollider(Collider2D collider)
        {
            if (collider == null) return "null";

            var go = collider.gameObject;
            var attachedBody = collider.attachedRigidbody;

            var sb = new StringBuilder(192);
            sb.Append("name='").Append(go.name).Append('\'');
            sb.Append(" path='").Append(GetHierarchyPath(go.transform)).Append('\'');
            sb.Append(" type=").Append(collider.GetType().Name);
            sb.Append(" layer=").Append(LayerMask.LayerToName(go.layer)).Append('(').Append(go.layer).Append(')');
            sb.Append(" tag='").Append(go.tag).Append('\'');
            sb.Append(" isTrigger=").Append(collider.isTrigger);
            sb.Append(" pos=").Append(go.transform.position);

            if (attachedBody != null)
            {
                sb.Append(" bodyType=").Append(attachedBody.bodyType);
                sb.Append(" rbPos=").Append(attachedBody.position);
                sb.Append(" simulated=").Append(attachedBody.simulated);
            }

            return sb.ToString();
        }

        private static string GetHierarchyPath(Transform transform)
        {
            if (transform == null) return string.Empty;

            var sb = new StringBuilder(transform.name);
            var current = transform.parent;

            while (current != null)
            {
                sb.Insert(0, '/');
                sb.Insert(0, current.name);
                current = current.parent;
            }

            return sb.ToString();
        }
    }
}
