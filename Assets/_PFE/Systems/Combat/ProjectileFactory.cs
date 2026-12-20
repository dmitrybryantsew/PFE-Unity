using UnityEngine;
using VContainer;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Weapons;
using PFE.Core.Pooling;
using System.Collections.Generic;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// Creates and pools projectiles.
    ///
    /// <para>The template is built in code (<see cref="ProjectileTemplateBuilder"/>) rather than loaded
    /// from a prefab. It used to resolve one through <c>ProjectilePrefabRegistry</c>, but that registry
    /// mapped <b>all nine archetypes to a single prefab</b> — so it selected nothing, and its only
    /// observable behaviour was a <c>LogError</c> path when an entry was missing. Both are gone.</para>
    ///
    /// <para>One template, not one per archetype, is faithful to that: every archetype already resolved
    /// to the same asset. Per-archetype templates are the natural extension if the <c>Laser</c> beam
    /// child or a dynamic <c>Explosive</c> body is ever wanted — see
    /// <see cref="ProjectileTemplateBuilder"/>.</para>
    /// </summary>
    public class ProjectileFactory : IProjectileFactory
    {
        private readonly IObjectResolver          _resolver;
        private readonly Dictionary<Projectile, GameObjectPool<Projectile>> _pools;
        private readonly PfeDebugSettings _debugSettings;
        private Transform  _poolRoot;
        private Projectile _template;

        private ProjectileVisualDefinition _defaultVisual;
        private bool                       _defaultVisualLoaded;

        private const int DefaultPoolSize = 20;
        private const int MaxPoolSize     = 100;

        public ProjectileFactory(IObjectResolver resolver, PfeDebugSettings debugSettings = null)
        {
            _resolver      = resolver;
            _debugSettings = debugSettings;
            _pools         = new Dictionary<Projectile, GameObjectPool<Projectile>>();
        }

        // ── IProjectileFactory ───────────────────────────────────────────────

        /// <summary>
        /// Primary path: spawn and fully initialize from a WeaponDefinition.
        /// Builds the template on first use, converts AS3 speeds, passes all hit data.
        /// </summary>
        public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
                                 float? penetrationOverride = null,
                                 float explRadiusMultiplier = 1f,
                                 Vector2? distExplTarget = null,
                                 bool fromWall = false,
                                 int lifetimeFramesOverride = 0)
        {
            if (weapon == null)
            {
                Debug.LogError("[ProjectileFactory] weapon is null.");
                return null;
            }

            Projectile template = GetOrCreateTemplate();
            if (template == null)
            {
                Debug.LogError($"[ProjectileFactory] Could not build a projectile template " +
                               $"(weapon '{weapon.weaponId}').");
                return null;
            }

            // AS3 pixel-speed → Unity units/s  (PPU=100, 30fps source)
            // Formula: speed_u_per_s = speed_px_per_frame * SimClock.FramesPerSecond / PPU
            // Example: sniper speed=500 px/frame → 500 * 30 / 100 = 150 u/s
            //
            // Speed and radius convert here because they are a per-frame VELOCITY and a LENGTH.
            // `bulletAccel` is deliberately NOT converted here: it is a per-frame² ACCELERATION, which
            // needs a different factor (× fps²/PPU, not × fps/PPU). Converting it in the wrong place
            // is how thrust ended up 30× too weak — see ProjectilePhysicsMath. Pass it raw, like
            // `bulletGravity`, and let Projectile do the one conversion.
            float unitySpeed = Mathf.Max(weapon.projectileSpeed * SimClock.FramesPerSecond / 100f, 2f);
            // AS3 `Weapon.as:1677` — `param1.explRadius = this.explRadius * this.explRadMult`, i.e. the
            // shooter's radius scale is applied to the LENGTH, after the pixel→unit conversion. The
            // `bigsize` perk sets 1.25; the default 1 leaves the definition's radius alone.
            float unityExplRad = weapon.explRadius / 100f * explRadiusMultiplier;

            var proj = Spawn(template, position, Quaternion.identity);
            if (proj == null) return null;

            // Phase 3.3 follow-up: the interned weapon id the wire record carries. Resolved here
            // because the factory is the only place that has the definition — `Projectile` is told
            // damage and speed, never which weapon fired it, so it cannot answer for itself.
            //
            // `GetKeyOrDefault` returns Uninterned (0) when the table has no such weapon, which is a
            // visible "not interned" rather than a plausible-looking wrong key. A session that reports
            // non-zero unresolved counts means the table was built from the wrong content set.
            proj.SetDefinitionId(PFE.Core.ContentInternContext.Weapons.GetKeyOrDefault(weapon.weaponId));

            proj.Initialize(
                weapon.baseDamage,
                unitySpeed,
                direction,
                weapon.bulletGravity,
                weapon.destroyTiles,
                unityExplRad,
                weapon.explosionDamage,
                weapon.damageType,
                accel:    weapon.bulletAccel,
                flame:    weapon.bulletFlame,
                navod:    weapon.bulletNavod,
                // AS3 probiv, NOT `pier`. `pier` is flat armour points and is consumed by the damage
                // formula (DamageContext.Piercing); feeding it here made Clamp01 turn every weapon
                // carrying @pier into a 100% penetrator.
                //
                // `penetrationOverride` is the shot's already-summed, already-clamped budget
                // (weapon.probiv + ammo.probiv, Weapon.as:1681-1684) — passed by the spawner from the
                // DamageContext so a round that carries its own probiv (AP/sabot) actually penetrates.
                // Falling back to the definition keeps editor and test callers working unchanged.
                penetration: penetrationOverride ?? weapon.penetration,
                // vis.@visexpl — the per-weapon explosion-visual override `Bullet.explVis()` reads first
                // (Weapon.as:623-625). A string, so it rides along rather than becoming another
                // positional primitive the factory would have to unpack.
                visExpl:   weapon.visExpl,
                // weapon/vis `tipdec` — AS3 `Bullet.tipDecal`, the fifth argument of `hitTile`. This is
                // what decides which mark a wall takes; without it every hit would be decal-less.
                decal:     weapon.decalType,
                // AS3 `Weapon.as:1509-1513` — `if(owner && this.distExpl) { b.celX = owner.celX;
                // b.celY = owner.celY; }`. The flag comes off the definition; the target off the
                // plan (the spawner's aim snapshot), null for every non-distExpl shot so the bullet
                // keeps the `-100000` sentinel (`Bullet.as:47-49`) and the fuse never fires.
                distExpl:       weapon.distExpl,
                distExplTarget: distExplTarget,
                // AS3 `Bullet.explTip`, from `<char expltip>` (`Weapon.as:152`, copied by
                // `setBullet():1676`). One of the three values the blast's *shape* owns — the
                // per-target radius and the throw — and therefore a fact about the round, not about
                // the definition the resolver could read back later.
                explTip:        weapon.explTip,
                // AS3 `Bullet.explKol`, from `<char explkol>` (`Weapon.as:154`, copied by
                // `setBullet():1678`). This is the pulse COUNT: a round with 12 fires the full train
                // from its own detonation instead of one burst. `Projectile` clamps it to at least 1.
                explKol:        weapon.explKol,
                // AS3 `Weapon.as:1479-1491` — the per-weapon `fromWall` flag (set by its owner on
                // `alilight`, `UnitAlicorn.as:150`) arms `Bullet.inWall` when the spawn cell is solid.
                fromWall:       fromWall,
                // AS3 `b.liv` written after `Weapon.shoot()` — e.g. `WPunch.as:46` (`b.liv = 5`).
                // 0 keeps the normal lifetime; the punch passes its five-frame count.
                lifetimeFramesOverride: lifetimeFramesOverride);

            // AS3 gives every weapon with no `vbul` the `visualBullet` default (Weapon.as:521-525) —
            // see ProjectileVisualDefaults. Without this a null definition reaches ApplyVisual, which
            // restores the template's own (sprite-less) defaults and draws an invisible round.
            proj.ApplyVisual(ResolveVisual(weapon.projectileVisual));

            if (_debugSettings?.LogProjectileSpawning == true)
            {
                Debug.Log(
                    $"[ProjectileFactory] Created projectile instance='{proj.name}' weapon='{weapon.weaponId}' " +
                    $"archetype={weapon.projectileArchetype} pos={position} dir={direction.normalized} speed={unitySpeed:0.###} " +
                    $"activeSelf={proj.gameObject.activeSelf} activeInHierarchy={proj.gameObject.activeInHierarchy}.");
            }

            // OnReturnToPool is bound ONCE per pooled instance in GetOrCreatePool's onCreate — see
            // the note there. Re-assigning it per shot allocated a closure and did a dictionary
            // lookup on every round fired, for a delegate that never changes.
            return proj;
        }

        /// <summary>
        /// Low-level overload: explicit template. Used by tests and editor tooling where no
        /// WeaponDefinition is available.
        /// </summary>
        public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
                                 float damage, float speed, Vector2 direction,
                                 float gravityScale = 0f)
        {
            if (prefab == null)
            {
                Debug.LogError("[ProjectileFactory] prefab is null.");
                return null;
            }

            var proj = Spawn(prefab, position, rotation);
            if (proj == null) return null;

            proj.Initialize(damage, speed, direction, gravityScale);
            return proj;
        }

        // ── Boot prewarm ─────────────────────────────────────────────────────

        /// <summary>
        /// Pay the one-time costs at boot instead of on the first shot fired in combat.
        ///
        /// <para><b>What it used to cost, and when.</b> The template build
        /// (<see cref="ProjectileTemplateBuilder.Build"/>), the first
        /// <see cref="GameObjectPool{T}"/> construction — which <b>instantiates 20
        /// <see cref="Projectile"/> GameObjects synchronously</b> — and
        /// <c>Resources.Load&lt;ProjectileVisualDefinition&gt;</c> for the <c>visualBullet</c>
        /// fallback all ran lazily inside <see cref="Create"/>. Measured: the first shot of a run
        /// spiked a frame to <c>wall=40.44 ms</c> with <c>UnitBrainDriveSystem max=24.956 ms</c>,
        /// because an enemy's first round is fired from inside the brain tick.</para>
        ///
        /// <para>Idempotent, and safe to call when nothing has been built yet: every step is already
        /// memoised by the methods it calls. The lazy paths stay for tests, editor tooling and any
        /// caller that fires before boot reaches this point.</para>
        /// </summary>
        public void Prewarm()
        {
            Projectile template = GetOrCreateTemplate();
            if (template == null) return;

            GetOrCreatePool(template);

            // Resolve the fallback visual unconditionally. Weapons with no `vbul` would otherwise
            // Resources.Load it on the spawn path of their first shot.
            ResolveVisual(null);
        }

        // ── Template + default visual ────────────────────────────────────────

        /// <summary>
        /// The shared template, built once. Parented under the pool root so a teardown disposes of it
        /// with the instances; <see cref="ClearAllPools"/> drops the reference with the root.
        /// </summary>
        private Projectile GetOrCreateTemplate()
        {
            if (_template != null)
                return _template;

            GameObject built = ProjectileTemplateBuilder.Build(GetOrCreatePoolRoot());
            _template = built != null ? built.GetComponent<Projectile>() : null;
            return _template;
        }

        /// <summary>
        /// The weapon's own bullet art, or AS3's <c>visualBullet</c> stand-in when it has none. Loaded
        /// once and cached: this is on the spawn path, and <c>Resources.Load</c> is not.
        /// </summary>
        private ProjectileVisualDefinition ResolveVisual(ProjectileVisualDefinition weaponVisual)
        {
            if (!ProjectileVisualDefaults.NeedsFallback(weaponVisual))
                return weaponVisual;

            if (!_defaultVisualLoaded)
            {
                _defaultVisual       = Resources.Load<ProjectileVisualDefinition>(
                                           ProjectileVisualDefaults.ResourcePath);
                _defaultVisualLoaded = true;

                if (_defaultVisual == null)
                    Debug.LogWarning(
                        $"[ProjectileFactory] No default projectile visual at " +
                        $"Resources/{ProjectileVisualDefaults.ResourcePath} — weapons with no `vbul` " +
                        $"will draw an invisible round (AS3 would use `visualBullet`).");
            }

            return ProjectileVisualDefaults.Resolve(weaponVisual, _defaultVisual);
        }

        // ── Internal helpers ─────────────────────────────────────────────────

        /// <summary>
        /// A spawn pose, passed by value into <see cref="GameObjectPool{T}.Get{TState}"/> so the
        /// positioning callback can be a <c>static</c> lambda. A struct here is the difference
        /// between zero allocation per shot and a closure per shot.
        /// </summary>
        private readonly struct SpawnPose
        {
            public readonly Vector3 Position;
            public readonly Quaternion Rotation;

            public SpawnPose(Vector3 position, Quaternion rotation)
            {
                Position = position;
                Rotation = rotation;
            }
        }

        /// <summary>
        /// Gets a pooled instance, positions it while it is still inactive, and mints its id.
        /// Does NOT call Initialize — callers do that immediately after.
        /// </summary>
        private Projectile Spawn(Projectile prefab, Vector3 position, Quaternion rotation)
        {
            var pool = GetOrCreatePool(prefab);
            int activeBefore = pool.ActiveCount;
            int inactiveBefore = pool.InactiveCount;

            // State by value, so the callback can be a static lambda: the `Get(Action)` form closed
            // over `position`/`rotation` and allocated a closure on every shot fired.
            var proj = pool.Get(new SpawnPose(position, rotation),
                static (p, pose) => p.PrepareForSpawn(pose.Position, pose.Rotation));

            // The return path is bound once, here, and only when the instance has none. Binding it in
            // Create() allocated a closure and a GetOrCreatePool dictionary lookup per shot for a
            // delegate that never changes; doing it in onCreate is not possible because the pool's
            // own constructor runs onCreate (during Prewarm) before the local can be assigned.
            if (proj.OnReturnToPool == null) proj.OnReturnToPool = pool.Release;

            // Phase 3.3 (F-05 closure): every projectile is created here — both Create overloads and
            // every caller — so this is the one place an id has to be minted. Doing it in
            // ProjectileSpawner instead would leave the low-level `Create(prefab, …)` overload (used by
            // tests, tools and the spell path) producing anonymous projectiles.
            //
            // Minted after the pool fetch, because the pooled instance is the entity: the id belongs to
            // the *shot*, and TryReassign inside AssignEntityId drops the previous shot's box. Minting
            // before the fetch would stamp an id onto an instance that might be a different one.
            proj.AssignEntityId(PFE.Core.RuntimeEntityIdContext.AllocateRuntimeId());

            if (_debugSettings?.LogProjectileSpawning == true)
            {
                Debug.Log(
                    $"[ProjectileFactory] Pool fetch template='{prefab.name}' instance='{proj.name}' " +
                    $"active {activeBefore}->{pool.ActiveCount} inactive {inactiveBefore}->{pool.InactiveCount} " +
                    $"pos={position}.");
            }
            return proj;
        }

        private GameObjectPool<Projectile> GetOrCreatePool(Projectile prefab)
        {
            if (!_pools.TryGetValue(prefab, out var pool))
            {
                Transform poolRoot = GetOrCreatePoolRoot();
                pool = new GameObjectPool<Projectile>(
                    prefab,
                    initialSize: DefaultPoolSize,
                    maxSize:     MaxPoolSize,
                    parent:      poolRoot,
                    onGet:       null,
                    onRelease:   p => p.ResetProjectile(),
                    // onCreate runs ONCE per instance — during the pool's own Prewarm, and for any
                    // instance created later when the pool runs dry. That is the right place for the
                    // two costs that used to be paid per shot:
                    //
                    //   * VContainer injection. `_resolver.Inject(p)` ran inside Spawn's
                    //     beforeActivate callback, i.e. full reflection over an already-pooled
                    //     component on every round fired. ResetProjectile clears shot state only and
                    //     never touches an [Inject] field, so one injection per instance is enough.
                    //   * OnReturnToPool. Bound in Spawn instead (not here) because this callback
                    //     runs from the pool's constructor, before the local `pool` can be assigned.
                    onCreate:    p =>
                    {
                        p.ResetProjectile();
                        _resolver.Inject(p);
                    });
                _pools[prefab] = pool;
            }
            return pool;
        }

        public void ClearAllPools()
        {
            foreach (var pool in _pools.Values) pool.Clear();
            _pools.Clear();

            if (_poolRoot != null)
            {
                #if UNITY_EDITOR
                if (!Application.isPlaying)
                {
                    Object.DestroyImmediate(_poolRoot.gameObject);
                }
                else
                {
                    Object.Destroy(_poolRoot.gameObject);
                }
                #else
                Object.Destroy(_poolRoot.gameObject);
                #endif
                _poolRoot = null;
            }

            // The template is a child of the pool root and has just been destroyed with it. Dropping
            // the reference is what makes the next Create rebuild both rather than hand out a
            // destroyed component.
            _template = null;
        }

        private Transform GetOrCreatePoolRoot()
        {
            if (_poolRoot != null)
                return _poolRoot;

            var poolRootObject = new GameObject("ProjectilePool");
            _poolRoot = poolRootObject.transform;
            return _poolRoot;
        }
    }
}
