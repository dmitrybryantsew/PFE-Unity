using System;
using System.Collections.Generic;
using UnityEngine;
using VContainer;
using PFE.Core;
using PFE.Systems.Combat;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// Reads ShotPlans produced by the active IWeaponController each tick and
    /// spawns the corresponding scene objects.
    ///
    /// Routing:
    ///   Projectile   → IProjectileFactory (pooled Projectile MonoBehaviour)
    ///   ThrownObject → ThrownObjectPrefab (pooled ThrownObject MonoBehaviour)
    ///   Mine         → MinePrefab (pooled MineObject MonoBehaviour)
    ///                  Special case: FuseFrames==0 && IsMine==false → radio detonation signal
    ///   MeleeSweep   → ignored here (handled by MeleeHitVolume trigger)
    ///
    /// Called explicitly by PlayerWeaponLoadout.FixedUpdate — not via Unity messages.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ProjectileSpawner : MonoBehaviour
    {
        // ── Inspector ─────────────────────────────────────────────────────────

        [Header("Thrown / Mine Prefabs")]
        [SerializeField]
        [Tooltip("Prefab with ThrownObject component. Required for throwTip==0/2 weapons.")]
        private ThrownObject _thrownObjectPrefab;

        [SerializeField]
        [Tooltip("Prefab with MineObject component. Required for throwTip==1 weapons.")]
        private MineObject _minePrefab;

        // ── Dependencies ──────────────────────────────────────────────────────

        private IProjectileFactory _factory;
        private IObjectResolver    _resolver;
        private WeaponDefinition   _currentDef;
        private PfeDebugSettings   _debugSettings;

        /// <summary>
        /// The land, for the mine placement retry — <c>WThrow.as:163-172</c> needs the room's tile
        /// grid, which is reached through the live <c>currentRoom</c> rather than captured once (a
        /// door moves the player between rooms without re-running the wiring).
        ///
        /// <para>Resolved from the container in <see cref="Initialize"/>. Null is legal — a test or a
        /// scene with no map — and then a placed mine simply keeps the "no room" reduced answer: no
        /// retry, no pin, and <see cref="MineObject"/> never falls.</para>
        /// </summary>
        private LandMap _landMap;

        /// <summary>Cache for <see cref="ResolveTileQuery"/>, keyed on the room it was built for.</summary>
        private ITileQueryService _tileQuery;

        /// <summary>
        /// The room's particle emitter, used to draw a shot's muzzle flare.
        ///
        /// <para><b>Why this is resolved here rather than injected.</b> The same reason
        /// <see cref="_landMap"/> is: the spawner is constructed with <c>new</c> by
        /// <c>PlayerWeaponLoadout</c>, which is a scene component, so nothing runs
        /// <c>[Inject]</c> on it. Null is legal — a bare test, or a scene with no particle world — and
        /// then a shot simply has no flare, which is the state every weapon in the game was in before
        /// this was wired.</para>
        /// </summary>
        private PFE.Systems.Particles.Adapters.RoomParticleEmitter _particleEmitter;

        /// <summary>Cache for <see cref="ResolveOwnerUnit"/>, invalidated when <see cref="Owner"/> changes.</summary>
        private UnitController _ownerUnit;

        /// <summary>
        /// Live world-space muzzle of the weapon this spawner fires, or null when there is none (a
        /// test rig, a mount whose presenter has not drawn yet).
        ///
        /// <para><b>Why the spawner carries it at all.</b> The shot's own spawn point is a value — it
        /// is correct for the instant the round was created and wrong one frame later, which is fine
        /// for a bullet and not for a beam: a laser's view is stretched from that point for as long as
        /// it is drawn. AS3 hands the <c>Bullet</c> a reference to the <c>Weapon</c> (<c>this.weap</c>,
        /// <c>Bullet.as:233-237</c>) and re-reads the muzzle during the fade; the port's equivalent of
        /// "the weapon" is the presenter that draws it, and this is the delegate that reaches it. Same
        /// publisher as <c>RangedWeaponController.MuzzleWorldPoint</c>, so the spawn point and the
        /// re-anchor cannot disagree about where the barrel is.</para>
        /// </summary>
        private Func<Vector2?> _muzzleSource;

        // ── Scene-wide throwable defaults ─────────────────────────────────────
        //
        // The two prefabs above are assigned in the Inspector on the PLAYER's ProjectileSpawner (the
        // scene's only one), and until this seam existed there was no way for any other spawner to get
        // them. That was invisible while the player was the only weapon consumer, and became a real gap
        // the moment an enemy could carry a thrown weapon: an NPC's `grenade`/`molotov`/`hgren` produced
        // `SpawnThrownObject` → "ThrownObject prefab not assigned" → no grenade, while every ranged
        // enemy fired normally.
        //
        // Publishing them process-wide rather than threading a provider through the container is the
        // small honest answer here: the prefabs are presentation-only, identical for every wielder, and
        // already authored exactly once. Nothing registers a service that does not exist yet, and the
        // failure mode stays loud (the existing warning) if no spawner ever had them assigned.

        /// <summary>
        /// The scene's <c>Throwable.prefab</c>, published by whichever <see cref="ProjectileSpawner"/>
        /// had one assigned. Null until then — a bare test rig, or a scene whose player spawner was never
        /// authored — in which case a thrown weapon still logs the existing "prefab not assigned".
        /// </summary>
        public static ThrownObject DefaultThrownObjectPrefab { get; private set; }

        /// <summary>The scene's <c>Mine.prefab</c>, published the same way as the throwable.</summary>
        public static MineObject DefaultMinePrefab { get; private set; }

        /// <summary>
        /// Publish this spawner's assigned prefabs as the scene-wide defaults. Guarded on non-null, so a
        /// spawner that has none (every enemy mount) cannot erase what the player's spawner published.
        /// </summary>
        public void PublishThrowablePrefabsAsDefaults()
        {
            if (_thrownObjectPrefab != null) DefaultThrownObjectPrefab = _thrownObjectPrefab;
            if (_minePrefab        != null) DefaultMinePrefab        = _minePrefab;
        }

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>
        /// AS3's <c>owner</c> — the unit that fired, whose position the mine placement retry falls
        /// back to (<c>setPos(owner.X, owner.Y)</c>, <c>WThrow.as:165</c>). Set by
        /// <see cref="PlayerWeaponLoadout"/>; null for a spawner with no owner, which skips the retry
        /// and leaves the mine to be pinned instead.
        /// </summary>
        public Transform Owner { get; set; }

        /// <summary>
        /// Refuse to create the ranged <see cref="Projectile"/> objects for the plans this spawner is
        /// handed, while still spending every other part of the shot.
        ///
        /// <para><b>Only the local player's spawner ever sets this, and only on a joined client.</b>
        /// The round that exists is the host's: a client's trigger reaches the host as a command, the
        /// host re-simulates the shot from the peer's own weapon state and replicates the resulting
        /// <c>SimProjectileState</c> back. Before this flag the client ALSO fired locally, from its own
        /// RNG stream, so one trigger produced two rounds at two deviations — the "my bullets land
        /// somewhere else" report. The cues are untouched: <see cref="SpawnFromPlans"/> announces the
        /// noise, raises the shooter's reveal and emits the muzzle flare before it reaches
        /// <see cref="SpawnProjectile"/>, so the player still sees and hears their own shot.</para>
        ///
        /// <para>This flag currently gates only <see cref="SpawnProjectile"/> (<see cref="ShotKind.Projectile"/>).
        /// Thrown objects and mines are NOT gated here: <see cref="SpawnThrownObject"/> and
        /// <see cref="SpawnMineOrDetonate"/> remain un-suppressed on clients even though
        /// <c>PlayerCommand.Button.GrenadePressed</c> + <c>ThrowWeaponKey</c> now drive the host-side
        /// throw mount in <c>PfeRemoteBody</c>.</para>
        /// </summary>
        public bool SuppressPhysicsProjectiles { get; set; }

        /// <summary>Rounds refused by <see cref="SuppressPhysicsProjectiles"/>. Zero on a host, and
        /// non-zero on a client that fired — the readback that separates "the flag is wrong" from
        /// "the trigger never reached the spawner".</summary>
        public int SuppressedRounds { get; private set; }

        /// <summary>Initialize with DI dependencies. Called by PlayerWeaponLoadout.Start().</summary>
        public void Initialize(IProjectileFactory factory, IObjectResolver resolver = null, PfeDebugSettings debugSettings = null)
        {
            _factory  = factory;
            _resolver = resolver;
            _debugSettings = debugSettings;

            // The player's spawner is the one the prefabs are authored on; publish them so an enemy
            // mount's spawner — which is built at runtime and can never carry an Inspector reference —
            // can reach the same two assets. Read at SPAWN time (see SpawnThrownObject), so the order in
            // which the two spawners are initialised does not matter.
            PublishThrowablePrefabsAsDefaults();

            // Only for the mine placement retry. A resolver that cannot supply the land (a bare test
            // container) must not take the spawner down with it — the mine path degrades to "no room",
            // which is a documented state rather than a crash.
            if (_resolver != null && _landMap == null)
            {
                try { _landMap = _resolver.Resolve<LandMap>(); }
                catch { _landMap = null; }
            }

            // ...and the muzzle-flare emitter, on the same terms: optional, resolved rather than
            // injected, and null is a legitimate "no flare" state rather than a wiring failure.
            if (_resolver != null && _particleEmitter == null)
            {
                try { _particleEmitter = _resolver.Resolve<PFE.Systems.Particles.Adapters.RoomParticleEmitter>(); }
                catch { _particleEmitter = null; }
            }
        }

        /// <summary>Called by PlayerWeaponLoadout after Equip().</summary>
        public void SetWeapon(WeaponDefinition def)
        {
            _currentDef = def;
            if (_debugSettings?.LogProjectileSpawning == true && def != null)
                Debug.Log($"[ProjectileSpawner] SetWeapon('{def.weaponId}') archetype={def.projectileArchetype} visual='{def.projectileVisual?.name ?? "null"}'.");
        }

        /// <summary>
        /// Publish the live muzzle reader — the port's <c>this.weap</c> for a beam's post-impact fade
        /// (<see cref="PFE.Entities.Weapons.Projectile.SetMuzzleSource"/>). Set once by the owner of
        /// this spawner (the player's loadout, or an enemy mount) from the presenter that draws the
        /// gun, and handed to every round it spawns.
        ///
        /// <para>Optional: leaving it unset is the AS3 state of a bullet with no weapon behind it, and
        /// a beam then keeps the tail it was fired with instead of following a gun that is not there.
        /// </para>
        /// </summary>
        public void SetMuzzleSource(Func<Vector2?> source) => _muzzleSource = source;

        /// <summary>
        /// Spawn objects for all plans. Called from PlayerWeaponLoadout.FixedUpdate.
        /// </summary>
        public void SpawnFromPlans(IReadOnlyList<ShotPlan> plans)
        {
            if (plans.Count == 0) return;

            if (_debugSettings?.LogProjectileSpawning == true)
                Debug.Log($"[ProjectileSpawner] SpawnFromPlans weapon='{ResolvePlanWeapon(plans[0])?.weaponId ?? _currentDef?.weaponId}' count={plans.Count}.");

            foreach (var plan in plans)
            {
                AnnounceShot(plan);
                RevealShot(plan);
                SpawnMuzzleFlare(plan);
                SpawnOne(plan);
            }
        }

        /// <summary>
        /// Draw the shot's muzzle flare — AS3 <c>vis.@flare</c>, emitted at the bullet's spawn point.
        ///
        /// <para><b><see cref="ShotCues.SpawnMuzzleFlash"/> was written by all five weapon controllers
        /// and read by nobody</b>, so no weapon in the game — the player's included — drew a flare even
        /// though every definition carries a <c>muzzleFlareId</c> and the emitter table has the id
        /// (<c>alilight</c>'s <c>flare='spark'</c> resolves to the <c>spark</c> particle →
        /// <c>flSpark</c>). This is that cue's reader.</para>
        ///
        /// <para>The id comes from the <b>definition</b>, not the plan, for the same reason
        /// <see cref="SpawnProjectile"/> reads the definition: the plan carries no flare field, and
        /// adding one would be a second copy of a value the spawner already owns.</para>
        /// </summary>
        private void SpawnMuzzleFlare(ShotPlan plan)
        {
            if (!plan.Cues.SpawnMuzzleFlash) return;
            if (_particleEmitter == null) return;
            WeaponDefinition def = ResolvePlanDefinition(plan);
            if (def == null || string.IsNullOrEmpty(def.muzzleFlareId)) return;

            _particleEmitter.Emit(
                def.muzzleFlareId,
                new Vector3(plan.WorldPosition.x, plan.WorldPosition.y, 0f));
        }

        /// <summary>
        /// The weapon that produced this plan. A throw-slot plan carries the throwable's own
        /// definition on <see cref="DamageContext.Weapon"/> while the spawner's <c>_currentDef</c> is
        /// still the gun in hand — reading <c>_currentDef</c> for a throwable gave the grenade the
        /// gun's radius/visual/flags and, with a typical gun's zero radius, a silent detonation.
        /// </summary>
        public static IWeaponStats ResolvePlanWeapon(ShotPlan plan, IWeaponStats fallback)
            => plan.Damage.Weapon ?? fallback;

        private IWeaponStats ResolvePlanWeapon(ShotPlan plan) => ResolvePlanWeapon(plan, _currentDef);

        private WeaponDefinition ResolvePlanDefinition(ShotPlan plan)
            => plan.Damage.Weapon as WeaponDefinition ?? _currentDef;

        /// <summary>
        /// Spend the shot's noise — AS3 <c>Unit.makeNoise(weap.noise, true)</c>, reached from
        /// <c>Unit.crash(bullet)</c> when a round goes off and from the melee/throw paths directly.
        ///
        /// <para><b>This is the loudest thing in the game and it was being computed and thrown
        /// away.</b> Every weapon controller already fills <see cref="ShotCues.MakeNoise"/> and
        /// <see cref="ShotCues.NoiseRadius"/> from the weapon's <c>&lt;snd noise='…'/&gt;</c> — 400 for a
        /// punch, 700 for a 10 mm, up to 1300 for a minigun (<c>actionscript_project_context.txt:3713</c>)
        /// — and <c>ShotCues</c>'s fields had no reader anywhere. In the oracle a punch (400) carries
        /// twice as far as a sprint (200), which is the entire shape of the stealth design: you can run
        /// past a guard but you cannot shoot past one.</para>
        ///
        /// <para><b>The plan's value is used, not the definition's</b>, for the reason the projectile
        /// path already documents for penetration: a debug-swapped or ammo-fed round has to be as loud
        /// as the round that actually left the barrel, and the definition is shared by every wielder of
        /// that weapon. <c>ShotCues.NoiseRadius</c> is carried in Unity units — every controller divides
        /// the AS3 px value by <c>PpuScale</c> = 100 — so it is multiplied back here, the one place that
        /// needs it in the oracle's own units. Dividing on the way in and multiplying on the way out is
        /// deliberate rather than a round trip to nowhere: the plan is consumed by Unity-space code
        /// (the projectile, the presenter), and only the acoustic model speaks pixels.</para>
        ///
        /// <para><c>isEvent: true</c> because a shot is a discrete event: two rounds in quick succession
        /// should draw two ripples, where footsteps draw one per cooldown.</para>
        /// </summary>
        private void AnnounceShot(ShotPlan plan)
        {
            if (!plan.Cues.MakeNoise || plan.Cues.NoiseRadius <= 0f)
            {
                return;
            }

            UnitController shooter = ResolveOwnerUnit();
            if (shooter == null)
            {
                return;
            }

            int noisePixels = Mathf.RoundToInt(plan.Cues.NoiseRadius * TileQueryConstants.UnitToPixel);
            if (noisePixels > 0)
            {
                shooter.MakeNoise(noisePixels, isEvent: true);
            }
        }

        /// <summary>
        /// Stamp the shot's reveal — AS3 <c>Weapon.as:1575-1578</c>, the line immediately above the
        /// <c>makeNoise</c> call <see cref="AnnounceShot"/> ports:
        /// <c>if(this.owner.demask &lt; this.shine) this.owner.demask = this.shine;</c>.
        ///
        /// <para><b>The data was already wired; only the reader was missing.</b> Every ranged and magic
        /// controller has filled <see cref="ShotCues.ShineRadius"/> from the weapon's own
        /// <c>&lt;vis shine='…'/&gt;</c> since the cue struct was written
        /// (<c>RangedWeaponController</c>, <c>MagicWeaponController</c>), and nothing read it — the same
        /// shape as <see cref="ShotCues.SpawnMuzzleFlash"/> and <see cref="ShotCues.MakeNoise"/> before
        /// their readers existed. The value defaults to the oracle's own <c>500</c>
        /// (<c>Weapon.as:216</c>), so even an un-authored weapon reveals: a shot is the loudest thing in
        /// the game, and the whole stealth design is that you can run past a guard but not shoot past
        /// one.</para>
        ///
        /// <para><b>The value is already in AS3 pixels — do NOT divide by <c>PpuScale</c>.</b> This is
        /// the one cue that differs from <see cref="ShotCues.NoiseRadius"/>, and the difference is not an
        /// oversight: <c>demask</c> lives in the oracle's pixel domain
        /// (<c>DemaskMax = 200</c>, <c>shine = 500</c>), and the controllers pass
        /// <c>_def.shineRadius</c> raw where they pass <c>_def.noiseRadius / PpuScale</c>. A "helpful"
        /// conversion here would silently shrink the reveal by 100×.</para>
        ///
        /// <para><b>Melee, thrown and unarmed plans carry <c>shineRadius = 0</c>, and that is the
        /// oracle's behaviour, not a gap.</b> <c>WClub.shoot()</c>, <c>WThrow.shoot()</c> and the unarmed
        /// overrides replace <c>Weapon.shoot()</c> wholesale <i>without</i> calling <c>super</c>, so the
        /// <c>shine</c> write is never reached on those paths — only the base ranged path and
        /// <c>WMagic.shoot()</c> (which does call <c>super.shoot()</c>) run it. A swing is silent in this
        /// channel, which is why a <c>shine &lt;= 0</c> plan is a no-op rather than a bug.</para>
        ///
        /// <para><b>Raise-only.</b> <see cref="UnitController.RaiseDemask"/> keeps the maximum, so a
        /// second shot in the same tick cannot lower the first, and a pellet plan
        /// (<see cref="ShotCues.None"/>, <c>shineRadius = 0</c>) cannot erase the first pellet's
        /// reveal.</para>
        /// </summary>
        private void RevealShot(ShotPlan plan)
        {
            int shine = plan.Cues.ShineRadius;
            if (shine <= 0)
            {
                return;
            }

            UnitController shooter = ResolveOwnerUnit();
            if (shooter == null)
            {
                return;
            }

            shooter.RaiseDemask(shine);
        }

        /// <summary>
        /// The firing unit — <see cref="Owner"/> resolved to a <see cref="UnitController"/>, cached
        /// because this runs once per shot and <c>GetComponent</c> per shot per round is exactly the
        /// kind of cost a minigun makes visible.
        /// </summary>
        private UnitController ResolveOwnerUnit()
        {
            if (_ownerUnit != null && Owner != null && _ownerUnit.transform == Owner)
            {
                return _ownerUnit;
            }

            _ownerUnit = Owner != null ? Owner.GetComponentInParent<UnitController>() : null;
            return _ownerUnit;
        }

        /// <summary>
        /// The shooter's explosion-radius scale — AS3 <c>Weapon.explRadMult</c>, which
        /// <c>setPers</c> copies off the player (<c>Weapon.as:1049</c>) and <c>setBullet</c> applies to
        /// every blast (<c>:1677</c>); <c>WThrow</c> applies it to a placed mine too
        /// (<c>WThrow.as:156</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>One read for three spawn paths.</b> A fired round, a thrown grenade and a placed
        /// mine all take their radius from the same definition and all three get the same scale, so
        /// this is a method rather than three inline expressions — the third site is exactly where an
        /// inline copy would be forgotten.</para>
        ///
        /// <para><b>Applied to the radius, never to the damage.</b> The <c>bigsize</c> perk
        /// (<c>&lt;sk id='explRadMult' v0='1' v1='1.25'/&gt;</c>) widens the blast; it does not make it
        /// hit harder. A unit with no <c>Pers</c> answers 1, so every NPC blast is unchanged.</para>
        /// </remarks>
        private float OwnerExplosionRadiusMultiplier()
        {
            UnitController shooter = ResolveOwnerUnit();
            return shooter != null && shooter.PersStats != null ? shooter.PersStats.explRadMult : 1f;
        }

        /// <summary>
        /// The placer's mine-damage scale — AS3 <c>Pers.sapper</c> (<c>Pers.as:211</c>, default
        /// <b>1</b>), read at <c>WThrow.as:169-173</c> and applied to a placed mine's
        /// <c>damage1</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Mines only.</b> The oracle's branch is inside <c>if(throwTip == 1)</c> — the placed
        /// mine — so a thrown grenade is unaffected even though both go through <c>WThrow.shoot()</c>.
        /// The <c>sapper</c> perk sets <c>1.25</c>.</para>
        /// </remarks>
        private float OwnerMineDamageMultiplier()
        {
            UnitController shooter = ResolveOwnerUnit();
            return shooter != null && shooter.PersStats != null ? shooter.PersStats.sapper : 1f;
        }

        /// <summary>
        /// Whether this throw becomes a proximity detonator — AS3 <c>WThrow.as:199-203</c>:
        /// <code>
        /// if(owner.player)
        ///    if(Boolean(World.w.pers.grenader) &amp;&amp; !World.w.ctr.keyRun)
        ///       (b as PhisBullet).isSensor = true;
        /// </code>
        /// </summary>
        /// <remarks>
        /// <para><b>All three terms are required.</b> <c>owner.player</c> is
        /// <see cref="UnitController.PersStats"/> being non-null (only the player has a <c>Pers</c>
        /// block); <c>pers.grenader</c> is the perk's int flag
        /// (<c>&lt;sk id='grenader' v0='0' v1='1'/&gt;</c>); and <c>!keyRun</c> is the <b>raw run key</b>,
        /// not <c>IsRunning</c> — the oracle tests the key, so a player holding Shift while out of
        /// stamina still suppresses the sensor. <see cref="PlayerController.IsRunning"/> would have
        /// added a stamina term the oracle does not have.</para>
        ///
        /// <para><b>Why the run-key exemption exists.</b> Without it, a grenade thrown while running
        /// would detonate the moment it left your own body — the same frame it spawns, inside your
        /// hitbox. AS3 makes the perk opt out at speed so a moving player can still throw.</para>
        /// </remarks>
        private bool OwnerGrenadeSensor()
        {
            UnitController shooter = ResolveOwnerUnit();
            if (shooter == null || shooter.PersStats == null) return false;
            if (shooter.PersStats.grenader == 0) return false;

            // `!World.w.ctr.keyRun`. A player with no command buffered yet (the very first tick of a
            // session) answers "not running", which is the oracle's state before any key is pressed.
            if (shooter is PFE.Entities.Player.PlayerController player
                && player.CommandBuffer.TryGetLatest(out PFE.Core.Input.PlayerCommand command)
                && command.RunHeld)
            {
                return false;
            }

            return true;
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private void SpawnOne(ShotPlan plan)
        {
            switch (plan.Kind)
            {
                case ShotKind.Projectile:
                    SpawnProjectile(plan);
                    break;

                case ShotKind.ThrownObject:
                    SpawnThrownObject(plan);
                    break;

                case ShotKind.Mine:
                    SpawnMineOrDetonate(plan);
                    break;

                case ShotKind.MeleeSweep:
                    // MeleeHitVolume handles its own trigger — nothing to spawn here.
                    break;
            }
        }

        private void SpawnProjectile(ShotPlan plan)
        {
            if (_factory == null)
            {
                Debug.LogWarning("[ProjectileSpawner] SpawnProjectile aborted because IProjectileFactory is null.");
                return;
            }

            WeaponDefinition def = ResolvePlanDefinition(plan);
            if (def == null)
            {
                Debug.LogWarning("[ProjectileSpawner] SpawnProjectile aborted because the plan carries no weapon definition.");
                return;
            }

            // ── A client does not fire its own bullets ────────────────────────────────────────────
            //
            // Both machines run this whole stack, so a joined client's trigger used to produce a local
            // round — with its own `RangedWeaponController.CalculateDeviation` roll from the local
            // combat RNG — while the host, re-simulating the same trigger from the peer's command,
            // produced a second one from ITS stream. Two rounds left one muzzle at two angles, and the
            // client's copy could damage something the host never hit. Authority is the host's, so the
            // only round that exists is the host's, drawn on the client from the replicated
            // `SimProjectileState` set (`PfeRemoteProjectileDisplay`).
            //
            // Set by `PlayerWeaponLoadout` — the LOCAL PLAYER's spawner only. An NPC's mount leaves it
            // false on both machines, because an NPC's rounds are simulated identically everywhere and
            // its detonations carry the impact and explosion visuals this client would otherwise lose.
            // Thrown objects and mines are not gated by it here: `SpawnThrownObject` and `SpawnMineOrDetonate`
            // stay un-suppressed on clients even though `PlayerCommand.Button.GrenadePressed` +
            // `ThrowWeaponKey` now drive the host-side throw mount in `PfeRemoteBody`.
            if (SuppressPhysicsProjectiles)
            {
                SuppressedRounds++;
                return;
            }

            Vector2 dir        = new Vector2(Mathf.Cos(plan.AngleRad), Mathf.Sin(plan.AngleRad));
            Vector2 spawnUnits = plan.WorldPosition;

            // A long weapon barrel can poke completely through a one-tile wall so its muzzle lands
            // in open air on the far side, where the trailing wall is classified as a rear-cap
            // overlap and ignored. Clamp a non-fromWall shot to the first solid tile the barrel
            // crosses so its centre spawns inside that wall and resolves the hit (Bullet.as:476).
            if (!plan.FromWall)
            {
                UnitController ownerUnit = ResolveOwnerUnit();
                ITileQueryService tileQuery = ownerUnit != null && ownerUnit.TileQuery != null
                    ? ownerUnit.TileQuery
                    : ResolveTileQuery();
                if (ownerUnit != null && tileQuery != null && tileQuery.Room != null)
                {
                    UnitDefinition stats = ownerUnit.Stats;
                    float bodyHeight = stats != null && stats.Height > 0f ? stats.Height : 0.7f;

                    // AS3 UnitPlayer.as:3542 — the barrel starts at the owner's torso.
                    Vector2 torsoUnits = new Vector2(
                        ownerUnit.transform.position.x,
                        ownerUnit.FeetWorldY + bodyHeight * 0.7f);
                    Vector2 torsoPx = torsoUnits * TileQueryConstants.UnitToPixel;
                    Vector2 muzzlePx = spawnUnits * TileQueryConstants.UnitToPixel;
                    Vector2 originPx = tileQuery.OriginPixel;
                    RoomInstance room = tileQuery.Room;

                    bool IsSolidAtPx(Vector2 px)
                    {
                        Vector2 localPx = px - originPx;
                        Vector2Int coord = WorldCoordinates.PixelToTile(localPx);
                        if (tileQuery.ClassifySurface(coord) != SurfaceKind.Solid) return false;

                        TileData tile = room.GetTileAtCoord(coord);
                        return tile != null && ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                            coord.x, coord.y, tile.HeightScale, localPx);
                    }

                    if (ProjectilePhysicsMath.TryClampBarrelToFirstSolid(
                            torsoPx, muzzlePx, IsSolidAtPx, out Vector2 clampedPx))
                    {
                        spawnUnits = clampedPx * TileQueryConstants.PixelToUnit;
                    }
                }
            }

            Vector3 spawnPos = new Vector3(spawnUnits.x, spawnUnits.y, 0f);

            if (_debugSettings?.LogProjectileSpawning == true)
            {
                // Log the raw AS3 speed (px/frame) rather than a converted value: the one
                // conversion lives in ProjectileFactory, and repeating it here is how the
                // `* fps/PPU` vs `/PPU` idiom got mixed up in the first place.
                Debug.Log(
                    $"[ProjectileSpawner] Spawning projectile weapon='{def.weaponId}' " +
                    $"origin={plan.Origin} kind={plan.Kind} pos={spawnPos} dir={dir} " +
                    $"speedPxPerFrame={def.projectileSpeed:0.###}.");
            }

            // Pass the shot's own penetration budget (weapon probiv + ammo probiv, clamped) rather
            // than letting the factory read the definition's: a debug-swapped or ammo-fed round has to
            // penetrate at the value the shot actually carries, and the definition is shared by every
            // wielder of that weapon. See DamageContext.PenetrationChance.
            //
            // A plan-level override wins: `WPunch.as:62` writes `b.probiv = 1` on the punch bullet
            // after `shoot()`, independently of the definition's `penetration`.
            float? shotPenetration = plan.PenetrationOverride >= 0f
                ? plan.PenetrationOverride
                : plan.Damage.PenetrationChance;

            Projectile proj = _factory.Create(def, spawnPos, dir,
                penetrationOverride: shotPenetration,
                explRadiusMultiplier: OwnerExplosionRadiusMultiplier(),
                // AS3 `Weapon.as:1509-1513` — only a `distExpl` weapon snapshots the owner's aim
                // target onto the bullet (`celX/celY`). The plan carries the controller's aim
                // target; any other shot passes null (the sentinel) so its fuse stays disarmed.
                distExplTarget: plan.DistExpl ? plan.DistExplTarget : (Vector2?)null,
                // AS3 `Weapon.as:1479-1491` — a `fromWall` weapon (`UnitAlicorn.as:150`) arms
                // `Bullet.inWall` when its round spawns inside solid geometry.
                fromWall: plan.FromWall,
                // AS3 `b.liv` override — `WPunch.as:46` (`b.liv = 5`). 0 keeps the normal lifetime.
                lifetimeFramesOverride: plan.LifetimeFramesOverride);
            if (proj == null)
            {
                if (_debugSettings?.LogProjectileSpawning == true)
                    Debug.LogWarning($"[ProjectileSpawner] Factory returned null for weapon '{def.weaponId}'.");
                return;
            }

            proj.SetDamageContext(StampOwner(plan.Damage));
            proj.SetOwnerUnit(ResolveOwnerUnit());

            // `vis.@spring`, for the stretched-beam view — read off the definition here for the same
            // reason the rest of the shot is (see ShotPlan's "Where projectile physics went"): the
            // spawner owns the definition, and a per-shot copy would be a second place to get it wrong.
            proj.SetSpringMode(def.springMode);

            // …and the way back to the gun, for the beam's post-impact re-anchor (`Bullet.as:233-237`).
            // Handed over on every shot rather than at construction, because the presenter it reads is
            // the one the weapon is currently drawn by and a pooled round must not keep an old one.
            proj.SetMuzzleSource(_muzzleSource);
        }

        private DamageContext StampOwner(DamageContext damage)
        {
            UnitController shooter = ResolveOwnerUnit();

            if (!damage.OwnerId.IsValid && shooter != null && shooter.EntityId.IsValid)
            {
                damage = damage.WithOwner(shooter.EntityId);
            }

            // AS3 `weapon/Bullet.as:784` / `:825` read `World.w.pers.autoExpl` at detonation, but the
            // value belongs to the SHOOTER and the projectile only carries an OwnerId — there is no way
            // back to a Pers block from there. This is the one place that holds both the shot and the
            // firing unit, so it is where the stamp goes. A unit with no Pers (every NPC) answers 1,
            // which is AS3's default and leaves their explosions unchanged.
            return damage.WithAutoExplosionMultiplier(
                shooter != null && shooter.PersStats != null ? shooter.PersStats.autoExpl : 1f);
        }

        private void SpawnThrownObject(ShotPlan plan)
        {
            WeaponDefinition def = ResolvePlanDefinition(plan);
            if (def == null)
            {
                Debug.LogWarning("[ProjectileSpawner] SpawnThrownObject aborted because the plan carries no weapon definition.");
                return;
            }

            // The scene-wide default is the fallback, not a second source of truth: a spawner that has
            // its own prefab (the player's) always wins. See DefaultThrownObjectPrefab for why an enemy
            // mount can only ever reach the published one.
            ThrownObject prefab = _thrownObjectPrefab != null ? _thrownObjectPrefab : DefaultThrownObjectPrefab;
            if (prefab == null)
            {
                Debug.LogWarning("[ProjectileSpawner] ThrownObject prefab not assigned.");
                return;
            }

            Vector3 spawnPos = new Vector3(plan.WorldPosition.x, plan.WorldPosition.y, 0f);
            ThrownObject obj = Instantiate(prefab, spawnPos, Quaternion.identity);

            _resolver?.Inject(obj);

            // Phase 3.3 (F-05 closure): a thrown object is a live entity, and the spawner is where it
            // enters the world. Minted before Initialize for the same reason the unit spawner stamps
            // its controller before Initialize — the object's first tick must not project an
            // anonymous id, and `Initialize` is where the throw starts moving.
            EntityId thrownEntityId = RuntimeEntityIdContext.AllocateRuntimeId();
            obj.AssignEntityId(thrownEntityId);

            // The interned weapon id, so the record says which grenade this is. A thrown object's art
            // is the weapon's own (`WThrow.as:38 vBullet = vWeapon`), so it resolves against the weapon
            // table — the same table `ProjectileFactory` stamps a fired round from.
            obj.SetDefinitionId(ContentInternContext.Weapons.GetKeyOrDefault(def.weaponId));

            // A spawn point at a doorway or room edge can sit outside the mirrored room rectangle even
            // though the owner has a valid room; hand over the same room query the mine path uses so
            // the throw still joins the sim instead of free-flying with no gravity, tile probe or fuse.
            obj.SetTileQuery(ResolveTileQuery());

            obj.Initialize(
                initialVelocity: plan.ThrowVelocity,
                fuseFrames:      plan.FuseFrames,
                explRadius:      def.explRadius / 100f * OwnerExplosionRadiusMultiplier(),
                // `bumc`, i.e. <phis bumc> — NOT isPhysBullet. Those are different attributes on
                // different nodes (vis@phisbul selects the archetype; phis@bumc decides contact
                // detonation) and their weapon sets do not overlap, so reading the wrong one meant
                // acidgr and molotov never detonated on contact.
                bumc:            def.bumc,
                // AS3's thrown-object constants come from WThrow, not from the bullet class's own
                // defaults. Passed explicitly rather than left to Initialize's defaults so the
                // source is visible at the call site.
                skok:            ProjectilePhysicsMath.ThrowBounceRetention,
                tormoz:          ProjectilePhysicsMath.ThrowFloorDamping,
                brake:           ProjectilePhysicsMath.BrakePxPerFrame2,
                // `lip` — throwTip == 2 latches on the first tile contact instead of bouncing.
                sticky:          plan.Sticky,
                // AS3 `WThrow.as:199-203` — the `grenader` perk turns every throwable the player
                // throws into a proximity detonator, but only while the run key is UP. The oracle's
                // condition is `owner.player && pers.grenader && !World.w.ctr.keyRun`, so a player who
                // is sprinting does not get it — a grenade that went off the instant it cleared your
                // own body would be unusable at speed.
                sensor:          OwnerGrenadeSensor(),
                // The blast's presentation — the same two inputs ProjectileFactory passes. `visexpl` is
                // the per-weapon override `Bullet.explVis()` reads first (Weapon.as:623-625); the damage
                // type selects the fallback arm of the table. Omitting them made every throwable detonate
                // silently: the damage landed, the visual and the sound did not.
                damageType:      def.damageType,
                visExpl:         def.visExpl,
                // AS3 `WThrow.as:196 (b as PhisBullet).sndHit = this.sndFall` — the weapon's
                // `<snd fall>`, played on every tile contact. Omitting it made every grenade land
                // silently; the mines carry the same attribute (`fall='fall_metal_small'`).
                soundFall:       def.soundFall,
                // The blast's SHAPE and PULSE COUNT — `char.@expltip` / `char.@explkol`, copied to the
                // bullet by `Weapon.setBullet` (`Weapon.as:1676/:1678`). `explKol` above 1 is the
                // sustained damage area: fgren/molotov (10), gasgr/acidgr (12). Omitting both left every
                // blast a single pulse of the default shape, which is the owner-reported "no damage
                // area".
                explTip:         def.explTip,
                explKol:         def.explKol,
                // The blast's tile half. `setBullet` copies `destroy` and `tipDecal` onto the bullet for
                // every weapon kind (`Weapon.as:1676`), so a thrown grenade carries them exactly as a
                // fired round does — without them it detonated for unit damage only and left the wall
                // untouched, which is the whole visible half of the blast.
                destroyTiles:    def.destroyTiles,
                decalType:       def.decalType);

            obj.SetDamageContext(StampOwner(plan.Damage));

            // The weapon's OWN art, not `projectileVisual`. AS3's WThrow overwrites the bullet class
            // with the weapon class (`WThrow.as:38 vBullet = vWeapon`), so a thrown grenade is drawn
            // with `vis<weaponId>` — the same symbol the weapon has in hand. Every throwable's
            // <vis> block is `tipdec`/`icomult` only, with no `vbul`, so `projectileVisual` is the
            // wrong family for all of them.
            obj.ApplyVisual(def.weaponVisual);
        }

        private void SpawnMineOrDetonate(ShotPlan plan)
        {
            WeaponDefinition def = ResolvePlanDefinition(plan);
            if (def == null)
            {
                Debug.LogWarning("[ProjectileSpawner] SpawnMineOrDetonate aborted because the plan carries no weapon definition.");
                return;
            }

            // Radio detonation signal: FuseFrames==0 && IsMine==false.
            if (plan.FuseFrames == 0 && !plan.IsMine)
            {
                // AS3 `WThrow.detonator()` (`WThrow.as:297-312`) iterates `loc.units` — current room only.
                MineObject.DetonateAll(def.weaponId, ResolveTileQuery()?.Room);
                return;
            }

            // New mine placement. Same published-default fallback as the thrown object, and the same
            // reason: a mine placed by an NPC has no Inspector reference to reach.
            MineObject prefab = _minePrefab != null ? _minePrefab : DefaultMinePrefab;
            if (prefab == null)
            {
                Debug.LogWarning("[ProjectileSpawner] Mine prefab not assigned.");
                return;
            }

            Vector3 spawnPos = new Vector3(plan.WorldPosition.x, plan.WorldPosition.y, 0f);
            MineObject mine  = Instantiate(prefab, spawnPos, Quaternion.identity);

            _resolver?.Inject(mine);

            // Same reasoning as the throwable above: a placed mine is a live entity and the placement
            // is its spawn. Radio detonation (`DetonateAll`) needs no id of its own — it addresses
            // mines by weapon id, not by entity.
            EntityId mineEntityId = RuntimeEntityIdContext.AllocateRuntimeId();
            mine.AssignEntityId(mineEntityId);

            // Same stamp, same table, same reason as the throwable above.
            mine.SetDefinitionId(ContentInternContext.Weapons.GetKeyOrDefault(def.weaponId));

            mine.Initialize(
                weaponId:     def.weaponId,
                explRadius:   def.explRadius / 100f * OwnerExplosionRadiusMultiplier(),
                fuseFrames:   plan.FuseFrames,
                armingFrames: 75,                 // AS3 WThrow.as:157 — hardcoded, not data
                sensPx:       def.sens,           // AS3 Mine.sens; 0 = radio-only (x37)
                maxHp:        def.maxDurability,
                // The blast's presentation. AS3 `Unit.explosion()` sets `weapId = this.id` on a throwaway
                // Bullet, so the mine's blast reads the PLACING weapon's `visexpl` and damage type — the
                // same pair the projectile and thrown-object paths carry.
                damageType:   def.damageType,
                visExpl:      def.visExpl,
                // AS3 `Mine.as:118 this.sndSens = node.snd.@sens` — the arming beep, played every
                // 5 ticks while counting down (`:340-343`). Only the eight mine rows carry it.
                soundSens:    def.soundSens,
                // The blast's tile half — `destroy`/`tipdec` of the placing weapon, the same pair the
                // throwable carries. A mine detonates through a throwaway Bullet, so it sweeps tiles too.
                destroyTiles: def.destroyTiles,
                decalType:    def.decalType);

            // AS3 `WThrow.as:160` — player-placed mines always have `inter.mine = 1`.
            mine.ConfigureDisarm(1, def.displayName);

            // AS3 `WThrow.as:169-173`, the `sapper` perk, and it is ONE branch with two halves:
            //
            //    if(owner && owner.player && World.w.pers.sapper > 1)
            //    {
            //       _loc5_.damage1 *= World.w.pers.sapper;                      // harder blast
            //       _loc5_.vulner[Unit.D_EXPL] = _loc5_.vulner[Unit.D_PLASMA] = 0;  // cannot be chained
            //    }
            //
            // Both halves are gated on `> 1`, not on "the perk is owned", which is why this reads the
            // multiplier rather than a bool: at rank 0 `sapper` is exactly 1 and neither write happens.
            // `damage1` is the row's `damexpl`, i.e. the context's ExplosionDamage — scaling BaseDamage
            // would have changed nothing a mine ever deals.
            DamageContext mineDamage = StampOwner(plan.Damage);
            float sapper = OwnerMineDamageMultiplier();
            if (sapper > 1f)
            {
                mineDamage = mineDamage.WithScaledExplosionDamage(sapper);
                mine.SetExplosionProof(true);
            }

            mine.SetDamageContext(mineDamage);

            // `Mine.as:98` resolves the view as `Res.getVis("vis" + id, vismine)` — the placing
            // weapon's own symbol again, so the mine is drawn with the same art family as the
            // throwable that placed it.
            mine.ApplyVisual(def.weaponVisual);

            // The mine is a Unit in AS3, so it needs the room's tile grid: to fall (`isLaz`,
            // Unit.as:1962) and to answer the placement retry's `collisionAll()` (Unit.as:2541).
            mine.SetTileQuery(ResolveTileQuery());

            ResolveMinePlacement(mine);
        }

        /// <summary>
        /// AS3 <c>WThrow.as:163-172</c> — the placement retry and the pin, in the oracle's order:
        ///
        /// <code>
        /// if(_loc5_.collisionAll()) { _loc5_.setPos(owner.X, owner.Y); }   // retry at the owner's feet
        /// if(_loc5_.collisionAll()) { _loc5_.fixed = true; }               // still stuck ⇒ freeze it
        /// </code>
        ///
        /// <para><b>Both tests re-run against the CURRENT position</b>, which is why this cannot be
        /// collapsed into one branch: the second <c>collisionAll()</c> asks about the position the
        /// first one just moved the mine to.</para>
        ///
        /// <para>The retry is skipped when there is no owner — AS3 would dereference null there, so
        /// the port chooses the recoverable half: leave the mine where it is and let the pin catch
        /// it, rather than dropping a mine that can never be placed.</para>
        /// </summary>
        private void ResolveMinePlacement(MineObject mine)
        {
            bool collidesAtHand = mine.CollidesWithTiles();
            if (!collidesAtHand) return;                       // legal at the weapon's position

            bool canRetry = Owner != null;
            if (canRetry)
            {
                mine.PlaceAt(Owner.position);                  // AS3 `setPos(owner.X, owner.Y)`
            }

            bool collidesAfterRetry = canRetry && mine.CollidesWithTiles();

            // The decision itself is a pure rule (`MineBodyMath`) so the two-question ordering is
            // asserted offline rather than only here.
            if (MineBodyMath.ResolvePlacement(collidesAtHand, canRetry, collidesAfterRetry)
                == MinePlacement.Pin)
            {
                mine.PinInPlace();
            }
        }

        /// <summary>
        /// The room's tile query, rebuilt when the room changes. Lazily resolves <see cref="_landMap"/>
        /// and falls back to the owner unit's live <see cref="UnitController.TileQuery"/> so a thrown
        /// mine never spawns with a null query and freezes in mid-air.
        /// </summary>
        private ITileQueryService ResolveTileQuery()
        {
            if (_landMap == null && _resolver != null)
            {
                try { _landMap = _resolver.Resolve<LandMap>(); }
                catch { _landMap = null; }
            }

            RoomInstance room = _landMap != null ? _landMap.currentRoom : null;
            if (room != null)
            {
                if (_tileQuery != null && ReferenceEquals(_tileQuery.Room, room)) return _tileQuery;

                _tileQuery = new UnifiedTileQueryService(room);
                return _tileQuery;
            }

            if (Owner != null)
            {
                UnitController ownerUnit = Owner.GetComponent<UnitController>() ?? Owner.GetComponentInParent<UnitController>();
                if (ownerUnit != null && ownerUnit.TileQuery != null)
                {
                    return ownerUnit.TileQuery;
                }
            }

            return null;
        }
    }
}
