using UnityEngine;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// Describes one discrete shot event emitted by an IWeaponController during a Tick().
    ///
    /// Controllers accumulate ShotPlans into an internal list during Tick() and expose
    /// them via FlushShotPlans(). Consumers (ProjectileSpawner, WeaponPresenter,
    /// MeleeHitVolume) read the list once per FixedUpdate and then it is cleared.
    ///
    /// One ShotPlan per pellet — a shotgun with kol=6 emits 6 ShotPlans in one tick,
    /// each with a different AngleRad and PelletIndex.
    ///
    /// AS3 equivalent: the data assembled in Weapon.shoot() / WClub.shoot() /
    /// WThrow.shoot() before spawning the Bullet / PhisBullet / Mine.
    /// </summary>
    public readonly struct ShotPlan
    {
        // ── Origin ────────────────────────────────────────────────────────────

        /// <summary>Which mount point the shot originates from.</summary>
        public readonly ShotOrigin Origin;

        /// <summary>Exact world-space spawn position for this pellet/projectile.</summary>
        public readonly Vector2 WorldPosition;

        // ── Direction ─────────────────────────────────────────────────────────

        /// <summary>Shot direction in radians (world space). Deviation already applied.</summary>
        public readonly float AngleRad;

        // ── Kind ─────────────────────────────────────────────────────────────

        /// <summary>What runtime object this plan should produce.</summary>
        public readonly ShotKind Kind;

        // ── Damage ────────────────────────────────────────────────────────────

        /// <summary>Full damage payload — carry through to DamageSystem on impact.</summary>
        public readonly DamageContext Damage;

        // ── Spread / burst metadata ───────────────────────────────────────────

        /// <summary>0-based pellet index within a single shot (0..(kol-1)). Single-shot weapons = 0.</summary>
        public readonly int PelletIndex;

        /// <summary>Total pellets in this shot (kol). 1 for single-projectile weapons.</summary>
        public readonly int TotalPellets;

        // ── Where projectile physics went ─────────────────────────────────────
        //
        // This struct used to carry Speed / Gravity / Accel / Flame / Navod / SpringMode /
        // BulletAnimated, "baked from weapon def at fire time". Those fields were written by two
        // controllers and read by nobody: ProjectileSpawner.SpawnProjectile builds the projectile
        // from the WeaponDefinition, so only the Speed field reached anything, and only inside a
        // Debug.Log string. They are gone rather than wired up, for three reasons:
        //
        //   1. They duplicated WeaponDefinition. ProjectileFactory already derives speed, gravity,
        //      accel, flame and navod from the definition in ONE place, with the conversion
        //      documented at the call site. A second copy in the plan is a second place to get the
        //      idiom wrong, and both copies were wrong: MagicWeaponController passed
        //      `projectileSpeed / PpuScale` (a velocity scaled as a length — 30x slow) and both
        //      ranged controllers passed `bulletAccel / PpuScale` (a length scale applied to an
        //      acceleration). Those errors were latent only because nothing read the fields.
        //
        //   2. AS3 does vary velocity per shot, but not from here. Weapon.as:1499 computes
        //      `b.vel = speed * speedMult`, and speedMult is perk-driven (Weapon.as:1018,
        //      `speedMult *= perk[...+"Speed"]`). This port does not model speedMult yet, so a
        //      per-shot velocity field could only ever hold a copy of the definition's value. When
        //      speedMult is ported, the right move is to add a *consumed* field then — with the
        //      consumer written in the same change — not to keep an unread one now.
        //
        //   3. The plan still reaches the physics. DamageContext.Weapon is carried on every plan,
        //      so a consumer that needs a physics value can read it from the definition.
        //
        // If you are tempted to re-add one of these fields: grep for a reader first. A field that
        // is written and never read is how the 30x magic-speed error stayed invisible.

        // ── Cues ─────────────────────────────────────────────────────────────

        /// <summary>Feedback events that should fire in response to this shot.</summary>
        public readonly ShotCues Cues;

        // ── Melee-specific ────────────────────────────────────────────────────

        /// <summary>
        /// Previous tip world position (for melee sweep BindMove).
        /// Only meaningful when Kind == MeleeSweep.
        /// </summary>
        public readonly Vector2 MeleePrevTip;

        /// <summary>
        /// Current tip world position (for melee sweep BindMove).
        /// Only meaningful when Kind == MeleeSweep.
        /// </summary>
        public readonly Vector2 MeleeCurrTip;

        // ── Thrown-specific ───────────────────────────────────────────────────

        /// <summary>
        /// Initial velocity for physics-based thrown objects (grenade arc).
        /// Only meaningful when Kind == ThrownObject.
        /// </summary>
        public readonly Vector2 ThrowVelocity;

        /// <summary>Fuse time in frames before detonation (detTime in AS3).</summary>
        public readonly int FuseFrames;

        /// <summary>True when this is a mine placement rather than an arc throw.</summary>
        public readonly bool IsMine;

        /// <summary>
        /// AS3 <c>Weapon.distExpl</c> — the proximity fuse flag (<c>Weapon.as:172</c>,
        /// <c>:767-770</c>). Carried on the plan because the spawner wires the shot from the plan
        /// while the factory reads the definition; only a ranged shot whose weapon authored
        /// <c>phis@distexpl</c> sets this (<c>ttweap4</c>).
        /// </summary>
        public readonly bool DistExpl;

        /// <summary>
        /// The owner's aim target at fire time — AS3 <c>owner.celX/celY</c>, snapshotted into
        /// <c>Bullet.celX/celY</c> by <c>Weapon.setBullet</c> (<c>Weapon.as:1509-1513</c>). In Unity
        /// world units (the space the controller's <c>aimTarget</c> argument arrives in); the
        /// projectile converts both it and its own position to world pixels before comparing
        /// (<c>Bullet.as:597-603</c>). Meaningful only when <see cref="DistExpl"/> is true.
        /// </summary>
        public readonly Vector2 DistExplTarget;

        /// <summary>
        /// AS3 <c>PhisBullet.lip</c> — the object latches on its first tile contact instead of
        /// bouncing. Set from <c>WThrow.as:193</c> (<c>lip = throwTip == 2</c>), so it is true for the
        /// five <c>throwtip='2'</c> weapons (<c>mercgr</c>, <c>drongr</c>, <c>dbomb</c>, <c>bomb</c>,
        /// <c>exc4</c>).
        ///
        /// <para>Only meaningful when <see cref="Kind"/> is <see cref="ShotKind.ThrownObject"/>. The
        /// oracle's crate-latching half (<c>prilip</c> onto a <c>Box</c> with <c>explcrack</c>,
        /// <c>PhisBullet.as:214-222</c>) is not modelled — see <c>ThrownObjectPhysics</c>.</para>
        /// </summary>
        public readonly bool Sticky;

        /// <summary>
        /// AS3 <c>Weapon.fromWall</c> (<c>Weapon.as:232</c>, <c>:1479-1491</c>) — the per-weapon flag
        /// an owner sets on a weapon that may fire from inside a wall (<c>UnitAlicorn.as:150</c> on
        /// <c>alilight</c>). Carried on the plan so the factory can arm <c>Bullet.inWall</c> at
        /// spawn and suppress the spawn tile's hit (<c>Bullet.as:478-496</c>).
        /// </summary>
        public readonly bool FromWall;

        /// <summary>
        /// Per-shot lifetime override, in canonical 30 Hz frames — AS3 <c>b.liv</c> written after
        /// <c>Weapon.shoot()</c>, e.g. <c>WPunch.as:46</c> (<c>b.liv = 5</c>). <c>0</c> keeps the
        /// projectile's normal lifetime (<see cref="ProjectilePhysicsMath.DefaultLifetimeSeconds"/>).
        /// </summary>
        public readonly int LifetimeFramesOverride;

        /// <summary>
        /// Per-shot penetration budget override — AS3 <c>b.probiv</c> written after
        /// <c>Weapon.shoot()</c>, e.g. <c>WPunch.as:62</c> (<c>b.probiv = 1</c>). A value
        /// <c>&gt;= 0f</c> replaces the weapon definition's <c>penetration</c>; the default
        /// <c>-1f</c> leaves every existing caller on the definition's value.
        /// </summary>
        public readonly float PenetrationOverride;

        // ── Constructor ───────────────────────────────────────────────────────

        public ShotPlan(
            ShotOrigin origin,
            Vector2 worldPosition,
            float angleRad,
            ShotKind kind,
            DamageContext damage,
            int pelletIndex,
            int totalPellets,
            ShotCues cues,
            Vector2 meleePrevTip  = default,
            Vector2 meleeCurrTip  = default,
            Vector2 throwVelocity = default,
            int fuseFrames        = 75,
            bool isMine           = false,
            bool sticky           = false,
            bool distExpl         = false,
            Vector2 distExplTarget = default,
            bool fromWall         = false,
            int lifetimeFramesOverride = 0,
            float penetrationOverride  = -1f)
        {
            Origin         = origin;
            WorldPosition  = worldPosition;
            AngleRad       = angleRad;
            Kind           = kind;
            Damage         = damage;
            PelletIndex    = pelletIndex;
            TotalPellets   = totalPellets;
            Cues           = cues;
            MeleePrevTip   = meleePrevTip;
            MeleeCurrTip   = meleeCurrTip;
            ThrowVelocity  = throwVelocity;
            FuseFrames     = fuseFrames;
            IsMine         = isMine;
            Sticky         = sticky;
            DistExpl       = distExpl;
            DistExplTarget = distExplTarget;
            FromWall       = fromWall;
            LifetimeFramesOverride = lifetimeFramesOverride;
            PenetrationOverride    = penetrationOverride;
        }
    }

    // ── Supporting enums ──────────────────────────────────────────────────────

    /// <summary>Which mount point the shot/effect originates from.</summary>
    public enum ShotOrigin
    {
        /// <summary>Normal held weapon — mouth/magic-grip hold point (weaponX/Y in AS3).</summary>
        HoldPoint,

        /// <summary>Muzzle child transform, offset from hold point by vis.emit (getBulXY in AS3).</summary>
        MuzzlePoint,

        /// <summary>Horn tip — magic weapons (magicX/Y in AS3). WMagic only.</summary>
        HornPoint,

        /// <summary>Throw origin — wrist or held position. WThrow only.</summary>
        ThrowPoint,
    }

    /// <summary>What runtime object this ShotPlan should cause to be created.</summary>
    public enum ShotKind
    {
        /// <summary>Standard kinematic projectile (Bullet in AS3).</summary>
        Projectile,

        /// <summary>Melee strike — MeleeHitVolume sweeps between MeleePrevTip and MeleeCurrTip.</summary>
        MeleeSweep,

        /// <summary>Arcing physics object (grenade, bottle — PhisBullet in AS3).</summary>
        ThrownObject,

        /// <summary>Placed arming object (mine — Mine in AS3). IsMine = true.</summary>
        Mine,
    }

    /// <summary>Feedback cues that should fire alongside this ShotPlan.</summary>
    public readonly struct ShotCues
    {
        public readonly bool PlayShootSound;
        public readonly bool SpawnShellCasing;
        public readonly bool SpawnMuzzleFlash;
        public readonly bool MakeNoise;
        public readonly float NoiseRadius;
        public readonly int ShineRadius;

        public ShotCues(
            bool playShootSound,
            bool spawnShellCasing,
            bool spawnMuzzleFlash,
            bool makeNoise,
            float noiseRadius,
            int shineRadius)
        {
            PlayShootSound   = playShootSound;
            SpawnShellCasing = spawnShellCasing;
            SpawnMuzzleFlash = spawnMuzzleFlash;
            MakeNoise        = makeNoise;
            NoiseRadius      = noiseRadius;
            ShineRadius      = shineRadius;
        }

        public static ShotCues None => new ShotCues(false, false, false, false, 0f, 0);
    }
}
