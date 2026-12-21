using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Inventory;

namespace PFE.Systems.Weapons.Controllers
{
    /// <summary>
    /// Full AS3-parity implementation of Weapon.as for tip 0/2/3 ranged weapons.
    ///
    /// Mirrors three key methods from AS3:
    ///   attack()  — called when fire input is held; manages prep charge and sets t_attack
    ///   actions() — runs every flash frame; advances all timers, fires shoot() when due
    ///   shoot()   — builds ShotPlan(s) for this shot (pellets, deviation, recoil)
    ///
    /// Frame cadence: AS3 runs at 30fps. We accumulate Unity dt into flash frames so
    /// the timer values match the original regardless of Unity's FixedUpdate rate.
    ///
    /// Position: lerps toward holdPoint at 1/5 per frame (AS3: X += (weaponX-X)/5).
    /// Rotation: smoothly closes on aim angle at drot radians/frame (State.Ready when aligned).
    /// </summary>
    public sealed class RangedWeaponController : IWeaponController
    {
        // ── Constants ─────────────────────────────────────────────────────────

        private const float PpuScale   = 100f;   // Flash pixels → Unity units

        // ── State ─────────────────────────────────────────────────────────────

        public WeaponRuntimeState State { get; }
        public Action<string> Log { get; set; }
        private readonly IWeaponStats _def;
        private readonly IWeaponDiagnosticSettings _debugSettings;

        // Flash-frame accumulator — fractional frames carry over between Tick() calls.
        private float _frameAccum;

        // Input state latched per Tick (set by BeginAttack/EndAttack before Tick).
        private bool _attackHeld;
        private bool _attackJustPressed; // edge: fire button pressed this tick

        // Previous aim point for rot2 calculation (needed for ready check).
        private Vector2 _lastAimTarget;

        /// <summary>
        /// AS3 <c>Weapon.krep &gt; 0</c> — the weapon is <b>rigidly mounted</b>, so its position
        /// <b>snaps</b> to the owner's hold point every frame instead of easing toward it.
        ///
        /// <para><b>Oracle</b> — <c>Weapon.actions()</c> (<c>Weapon.as:1076-1086</c>), an
        /// <c>if/else if/else</c> whose <i>first</i> arm is the rigid one:</para>
        /// <code>
        /// if(tip == 5)                 { X = magicX; Y = magicY; rot2 = atan2(celY-Y, celX-X); }
        /// else if(krep > 0 || !X)      { X = owner.weaponX; Y = owner.weaponY;          // SNAP
        ///                                rot2 = atan2(celY-Y, abs(celX-X) * owner.storona); }
        /// else                         { X += (owner.weaponX - X) / 5; Y += …;         // LERP
        ///                                rot2 = atan2(celY-Y, celX-X); }
        /// </code>
        /// <para><c>Weapon.krep</c> is <c>owner.weaponKrep</c> (<c>Weapon.as:499-501</c>), which is
        /// <b>1 by default</b> (<c>Unit.as:332</c>) and 0 only for the player (<c>UnitPlayer.as:368</c>)
        /// and the 14 rows that author <c>krep='0'</c>. So the lerp is the <i>player's</i> rule, not the
        /// NPC's — the port applied it to everyone, which made a moving enemy's gun trail `4·v` pixels
        /// behind its body (0.6 u on the mega dron). See
        /// <c>docs/EnemyImplementationGuides/AUDIT_robot_weapon_attachment_2026-10-19.md</c> §R1.</para>
        ///
        /// <para><b>Defaults to false so the player path is byte-identical.</b> Only
        /// <c>EnemyWeaponMount</c> sets it, from <see cref="PFE.Data.Definitions.UnitDefinition.weaponKrep"/>.</para>
        /// </summary>
        public bool SnapToHoldPoint { get; set; }

        /// <summary>
        /// AS3 <c>owner.storona</c> — the owner's facing, <c>+1</c> right / <c>-1</c> left, as the
        /// <b>rigid</b> arm's aim formula reads it.
        ///
        /// <para><b>Why the rigid arm needs it and the lerp arm does not.</b> The lerp arm aims at the
        /// cursor outright (<c>atan2(dy, dx)</c>). The rigid arm aims at
        /// <c>atan2(dy, |dx| * storona)</c> — i.e. the barrel always points along the <i>body's</i>
        /// facing and only the <i>elevation</i> follows the cursor, because a shoulder-mounted gun
        /// cannot swing through its own torso. Dropping the term (aiming at the cursor) makes a robot
        /// whose target is behind it snap its barrel 180° round, which is the visible half of the same
        /// bug. Defaults to <c>+1</c>, the harmless value for a caller that never sets it.</para>
        /// </summary>
        public float OwnerFacingSign { get; set; } = 1f;

        /// <summary>
        /// AS3 <c>Weapon.drot</c> — the per-frame barrel rotation step, in <b>radians</b>
        /// (<c>Weapon.as:1087-1145</c>).
        ///
        /// <para><b><c>0</c> means "snap", and that is the default.</b> The oracle's
        /// <c>if(rdrot == 0) { rot = rot2; ready = true; }</c> is a real branch, not an optimisation, so
        /// a caller that never sets this gets the instantaneous aim the port has always had — the player,
        /// every raider and every robot are unchanged. Only a unit whose owner writes
        /// <c>currentWeapon.drot</c> eases: the turret family, which sets it per <c>aiState</c> in
        /// <c>UnitTurret.control()</c> (<c>:661</c> hidden 0.5, <c>:673</c> watching
        /// <c>watchDrot</c>, <c>:702</c> committed <c>actDrot</c>).</para>
        ///
        /// <para><b>Why it lives on the controller and not on the definition.</b> <c>drot</c> is not a
        /// <c>&lt;phis&gt;</c> attribute for these weapons — it is written by the <i>owner's AI</i> every
        /// perception tick, so it changes during the unit's life and differs between two mounts holding
        /// the same <c>turret3</c> row. Putting it on the shared <c>ScriptableObject</c> would let one
        /// turret's state leak into every other turret's barrel.</para>
        /// </summary>
        public float Drot { get; set; }

        /// <summary>
        /// AS3 <c>Weapon.drotMult</c> — a multiplier on <see cref="Drot"/> (<c>Weapon.as:1094-1145</c>
        /// multiplies every step by it). Defaults to <b>1</b>, the value <c>Weapon.as</c> declares, so a
        /// caller that never sets it gets the oracle's own step size.
        /// </summary>
        public float DrotMultiplier { get; set; } = 1f;

        /// <summary>
        /// AS3 <c>Weapon.fixRot</c> — the mechanical elevation limit (<c>Weapon.as:1146-1178</c>),
        /// applied to <c>rot</c> after the easing. <c>0</c> is no limit.
        ///
        /// <para><b>The turret mounts are the only author.</b> <c>UnitTurret.putLoc</c> sets 1 for the
        /// floor and combat mounts (<c>:188</c>, <c>:193</c>) and 2/3 for the arm mount depending on its
        /// facing (<c>:237</c>, <c>:241</c>). Without it a floor turret can elevate to vertical, which is
        /// the one direction its barrel physically cannot go. See
        /// <see cref="TurretSweepMath.FixRot"/>/<see cref="TurretSweepMath.ClampRot"/>.</para>
        /// </summary>
        public int FixRot { get; set; }

        /// <summary>
        /// AS3 <c>Weapon.forceRot</c> combined with <c>Weapon.findCel</c> — when this is non-null the
        /// weapon is <b>not</b> aiming at a target and takes this angle instead.
        ///
        /// <para><b>Oracle</b> — <c>Weapon.actions()</c> (<c>Weapon.as:1087-1092</c>):</para>
        /// <code>
        /// if(this.findCel) { ... rot2 = atan2(celY - Y, |celX - X| * owner.storona); }
        /// else             { X = owner.weaponX; Y = owner.weaponY; rot2 = this.forceRot; }
        /// </code>
        ///
        /// <para>The turret family is the reason this exists. In <c>aiState 1</c> it clears
        /// <c>findCel</c> and feeds <c>forceRot = aRot[nRot]</c> (<c>UnitTurret.as:671-675</c>), so the
        /// barrel walks the mount's watch table; in <c>aiState 3</c> it sets <c>findCel = true</c> and the
        /// same barrel turns onto the player. <b>Null means "aim at the target"</b>, which is every other
        /// unit in the game and therefore the safe default.</para>
        /// </summary>
        public float? ForceRot { get; set; }

        // Ammo source (player inventory). Null = training/infinite mode.
        private readonly IAmmoSource _ammoSource;

        /// <summary>
        /// The owner's RPG multipliers. Null means "no owner stats" — see
        /// <see cref="IWeaponStatSource"/> — in which case every accessor below falls back to the
        /// AS3 <c>Pers</c> declaration default rather than to 0.
        /// </summary>
        private readonly IWeaponStatSource _statSource;

        /// <summary>
        /// Turns the weapon's live ammo <b>id</b> into its ballistics row — the port's stand-in for
        /// AS3's <c>World.w.invent.items[this.ammo].xml</c> lookup inside <c>Weapon.setAmmo</c>
        /// (<c>Weapon.as:1746-1809</c>). Null (tests, headless loadouts) means every shot resolves no
        /// round, which is AS3's "неправильный патрон" branch: every ammo multiplier stays at its
        /// identity and the round contributes nothing. See <see cref="IAmmoResolver"/>.
        /// </summary>
        private readonly IAmmoResolver _ammoResolver;

        // AS3 copies these four onto the weapon in setPers (Weapon.as:973-977) and the weapon then
        // reads its own copy. The port reads the live source instead, so a perk taken mid-fight
        // applies to the next shot without re-equipping.
        private float ReloadMult => (_statSource != null ? _statSource.ReloadMult : 1f) * ReloadMultOverride;
        // AS3 declares `recoilMult:int` (Weapon.as:190), but the port keeps it float so the `hardness`
        // perk's v1='0.2' (AllData.as:5444) scales recoil instead of truncating the multiplier to 0.
        private float RecoilMult => _statSource != null ? _statSource.RecoilMult : 1f;
        private float JammedMult => _statSource != null ? _statSource.JammedMult : 1f;

        /// <summary>
        /// AS3 <c>World.w.alicorn</c> — the Alicorn Armor is on, so <c>Weapon.attack()</c> drops the
        /// single-shot tap debounce (<c>Weapon.as:1299</c>: <c>!param1 &amp;&amp; !World.w.alicorn &amp;&amp;
        /// !this.auto &amp;&amp; this.t_auto &gt; 0</c>). Without this term a held trigger on any of the
        /// armour's non-<c>auto</c> weapons fired once per click.
        /// </summary>
        private bool AlicornForm => _statSource != null && _statSource.AlicornForm;

        /// <summary>
        /// A per-weapon reload multiplier that is <b>not</b> an owner stat — AS3's
        /// <c>weapon.reloadMult</c> written directly by a unit that owns the weapon rather than by
        /// <c>Pers</c>.
        ///
        /// <para><b>Who writes it.</b> Thunder Head's bound turrets:
        /// <c>UnitThunderTurret.control</c> sets <c>currentWeapon.reloadMult = 1 / head.reloadDiv</c>
        /// every tick (<c>:88</c>). An enemy has no <c>Pers</c> at all, so <c>_statSource</c> is null and
        /// the owner-stat channel cannot carry it — but <c>Weapon.as:1939</c> reads
        /// <c>t_reload = round(reload * reloadMult)</c> from the same field either way. This is that
        /// field, and it composes with the stat source rather than replacing it (multiply, never
        /// assign, so a weapon could carry both).</para>
        ///
        /// <para><b>Read at reload start, like the oracle.</b> AS3 computes <c>t_reload</c> once when
        /// the reload begins; changing <c>reloadMult</c> mid-reload does not retime the reload already
        /// in flight. <see cref="ReloadMult"/> is only consumed by <c>_reloadTotal</c>'s computation,
        /// so that falls out for free.</para>
        /// </summary>
        public float ReloadMultOverride { get; set; } = 1f;

        /// <summary>
        /// The owner's weapon-skill <b>tier</b> for this weapon's skill code — AS3
        /// <c>pers.getWeapLevel(this.skill)</c> (<c>Pers.as:1073-1104</c>, a 0..5 tier, not a point
        /// total). <see cref="HitAvoidance.UnknownOwnerSkillLevel"/> when there is no stat source.
        ///
        /// <para>Both consumers read it: <see cref="CheckAvail"/> measures the gap that can refuse the
        /// shot, and <c>Shoot()</c> hands it to <see cref="DamageContext.FromWeapon"/> for the miss
        /// term. Deriving it twice would be two copies of the same rule — the shape of bug this
        /// change is closing.</para>
        /// </summary>
        private int OwnerWeaponSkillLevel => _statSource != null
            ? _statSource.OwnerWeaponSkillLevel(_def.skillLevel)
            : HitAvoidance.UnknownOwnerSkillLevel;

        /// <summary>
        /// The owner's weapon-skill <b>multiplier</b> for this weapon's skill code — AS3 <c>_loc1_</c>
        /// in <c>Weapon.shoot</c> (<c>Weapon.as:1451-1459</c>), <c>Pers.weaponSkills[skill]</c>, read
        /// through <c>IWeaponStatSource.WeaponSkillMultiplier</c>. <c>1</c> (the identity) when there is
        /// no stat source.
        ///
        /// <para>AS3 reads it twice per shot: as <c>p2</c> of <c>resultDamage</c> (folded into damage by
        /// <c>DamageContext.FromWeapon</c>) and as the spread divisor <c>(_loc1_ + 0.01)</c> in
        /// <c>shoot</c>'s deviation term (<c>:1460</c>). One accessor, so the two cannot disagree about
        /// which code they asked about.</para>
        /// </summary>
        private float WeaponSkillMultiplier => _statSource != null
            ? _statSource.WeaponSkillMultiplier(_def.skillLevel)
            : 1f;

        /// <summary>
        /// AS3 <c>damMult</c> from <c>Weapon.setPers</c> (<c>Weapon.as:979-983</c>):
        /// <c>Pers.allDamMult</c>, times <c>Pers.gunsDamMult</c> for the three gun skill codes
        /// (2 small guns / 3 repair / 4 energy). 1 for a rig with no owner stats.
        ///
        /// <para><b>Nothing read this before.</b> The attack skill's +5 %/tier, the damage perks and
        /// effects, and the Alicorn Armor's x5 all land in <c>allDamMult</c>; the weapon controllers
        /// had no accessor for it, so a shot's damage was the row's number scaled only by the weapon
        /// skill. See <see cref="IWeaponStatSource.AllDamMult"/>.</para>
        /// </summary>
        private float OwnerDamageMultiplier
        {
            get
            {
                if (_statSource == null) return 1f;
                bool gunSkill = _def.skillLevel == 2 || _def.skillLevel == 3 || _def.skillLevel == 4;
                return _statSource.AllDamMult * (gunSkill ? _statSource.GunsDamMult : 1f);
            }
        }

        // Total frames at reload start — used to compute ReloadProgress each tick.
        private int _reloadTotal;

        // Shot plan accumulator — filled during flash frames, flushed by FlushShotPlans.
        private readonly List<ShotPlan> _plans = new();
        private readonly PFE.Core.Rng.IRngService _rng;

        /// <summary>
        /// World-space barrel tip, pushed in by <see cref="PlayerWeaponLoadout"/> from the
        /// <see cref="WeaponPresenter"/> that actually draws the gun. Null = the vis has not been
        /// drawn yet (or there is no presenter), and the shot falls back to the weapon's own
        /// position — which is what AS3 does when <c>vis.emit</c> is missing.
        ///
        /// <para><b>Why the presenter owns this and not the controller.</b> The muzzle has to go
        /// through the vis's flip and rotation, and only the presenter knows the vis transform it
        /// just wrote. Re-deriving the same transform here would be a second copy of the flip rule
        /// — the exact shape of bug this change is fixing.</para>
        /// </summary>
        public Vector2? MuzzleWorldPoint { get; set; }

        // ── Constructor ───────────────────────────────────────────────────────

        public RangedWeaponController(WeaponRuntimeState state, IWeaponDiagnosticSettings debugSettings = null,
                                      IAmmoSource ammoSource = null, PFE.Core.Rng.IRngService rng = null,
                                      IWeaponStatSource statSource = null, IAmmoResolver ammoResolver = null)
        {
            State          = state;
            _def           = state.Def;
            _debugSettings = debugSettings;
            _ammoSource    = ammoSource;
            _statSource    = statSource;
            _ammoResolver  = ammoResolver;
            _rng           = rng != null ? rng.GetStream(PFE.Core.Rng.RngStream.Combat) : new PFE.Core.Rng.PcgRngService().GetStream(PFE.Core.Rng.RngStream.Combat);

            // AS3 `Weapon.as:727-730` — `<phis drot>` is authored in DEGREES and converted once, here,
            // to the radians-per-frame the ease below works in. 0 is AS3's "snap" branch, which is what
            // every weapon did before the attribute was imported, so an un-authored row is unchanged.
            //
            // Seeded rather than read live because the turret family OVERWRITES `Drot` per aiState
            // (`UnitTurret.control():661/673/702`), which is exactly the oracle's relationship: the
            // definition is the default and the AI is the override.
            Drot = _def.drot * Mathf.PI / 180f;

            // AS3 `Weapon.setPers:973` — `this.drotMult = param2.drotMult`, read live here for the same
            // reason the spread's skill terms are (see CalculateDeviation): a point spent mid-fight
            // should take effect on the next frame rather than at the next re-equip.
            DrotMultiplier = _statSource != null ? _statSource.WeaponRotationMultiplier : 1f;

            // Weapons with rechargeFrames start with a full magazine.
            if (_def.rechargeFrames > 0)
                State.CurrentAmmo = _def.magazineSize;

            State.TRech = _def.rechargeFrames;
        }

        // ── IWeaponController ─────────────────────────────────────────────────

        public void BeginAttack()
        {
            _attackHeld        = true;
            _attackJustPressed = true;

            if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                Log?.Invoke($"[RangedWeaponController] BeginAttack weapon='{_def.weaponId}' ammo={State.CurrentAmmo}.");
        }

        public void EndAttack()
        {
            _attackHeld = false;

            if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                Log?.Invoke($"[RangedWeaponController] EndAttack weapon='{_def.weaponId}' ammo={State.CurrentAmmo}.");
        }

        /// <summary>
        /// The R key — AS3 <c>UnitPlayer.as:2362-2371</c>, the tap half of <c>keyReload</c>:
        /// <c>if(currentWeapon &amp;&amp; this.t_reload &gt; 0 &amp;&amp; this.t_reload &lt; 10)
        /// currentWeapon.initReload();</c>.
        ///
        /// <para><b>An EMPTY magazine is exactly the case this must accept.</b> The guard used to read
        /// <c>&amp;&amp; !State.NeedsReload</c>, which refused the reload precisely when
        /// <c>CurrentAmmo &lt; ammoPerShot</c> — i.e. the gun the player most needs to load. AS3's
        /// <c>initReload</c> refuses only a <b>full</b> magazine (<c>Weapon.as:1899</c>:
        /// <c>hold == holder</c>), and that is what <c>CurrentAmmo &lt; magazineSize</c> already
        /// says. The consequence was reported as "weapons arrive empty and unreloadable": a gun born
        /// with <c>hold = 0</c> (which is what <c>Invent.addWeapon</c> produces —
        /// <c>Weapon.as:88</c>) could never be loaded by hand.</para>
        /// </summary>
        public void StartReload()
        {
            if (State.TReload <= 0 && State.CurrentAmmo < _def.magazineSize)
                InitReload();
        }

        public void Tick(float dt, Vector2 holdPoint, Vector2 hornPoint, Vector2 aimTarget)
        {
            _lastAimTarget = aimTarget;

            // Accumulate flash frames.
            _frameAccum += dt * SimClock.FramesPerSecond;
            int frames = Mathf.FloorToInt(_frameAccum);
            _frameAccum -= frames;

            if (_debugSettings?.LogWeaponControllerDiagnostics == true &&
                (_attackJustPressed || _attackHeld || State.TAttack > 0 || State.TReload > 0 || State.TPrep > 0))
            {
                Log?.Invoke(
                    $"[RangedWeaponController] Tick weapon='{_def.weaponId}' dt={dt:0.###} frames={frames} accum={_frameAccum:0.###} " +
                    $"attackHeld={_attackHeld} justPressed={_attackJustPressed} ammo={State.CurrentAmmo} " +
                    $"tAttack={State.TAttack} tReload={State.TReload} tPrep={State.TPrep}.");
            }

            for (int i = 0; i < frames; i++)
                TickOneFlashFrame(holdPoint, aimTarget);

            // Reset per-Tick edge flags.
            _attackJustPressed = false;

            // Sync reactive props to current state.
            State.NotifyChanged();
        }

        public IReadOnlyList<ShotPlan> FlushShotPlans()
        {
            if (_plans.Count == 0) return System.Array.Empty<ShotPlan>();
            var result = new List<ShotPlan>(_plans);
            _plans.Clear();
            return result;
        }

        /// <summary>
        /// <see cref="FlushShotPlans()"/> without the per-call allocation — appends into
        /// <paramref name="destination"/> and clears the accumulator.
        ///
        /// <para><b>Why the interface method allocates and this one does not.</b>
        /// <see cref="IWeaponController.FlushShotPlans"/> returns a list, so a caller that wants to keep
        /// the plans has to copy them somewhere. A caller that already owns a list — the enemy mount,
        /// which reuses one buffer per mount — can hand it over instead. The allocating overload stays
        /// for the player path and the tests, which read the result once and drop it.</para>
        /// </summary>
        public void FlushShotPlans(List<ShotPlan> destination)
        {
            if (destination == null)
            {
                _plans.Clear();
                return;
            }

            destination.AddRange(_plans);
            _plans.Clear();
        }

        public void Dispose() => State.Dispose();

        // ── Core per-flash-frame logic ────────────────────────────────────────

        /// <summary>
        /// One 30fps flash frame. Mirrors Weapon.actions() + Weapon.attack() combined.
        /// attack() is called first (if input held), then actions() runs unconditionally.
        /// </summary>
        private void TickOneFlashFrame(Vector2 holdPoint, Vector2 aimTarget)
        {
            // ── Position: snap for a rigid mount, lerp for a carried weapon ──────────────
            //
            // AS3 `Weapon.actions()` (Weapon.as:1076-1086). The two arms are NOT interchangeable
            // tuning: `krep > 0` means the weapon is bolted to the body, so the oracle assigns
            // `X/Y` outright. The 1/5 easing is the *player's* branch (`UnitPlayer.as:368` forces
            // weaponKrep to 0) and the 14 rows that author `krep='0'`.
            //
            // The port used to test "is this the first frame" and lerp for everybody, so every
            // moving enemy dragged its gun 4·v px behind its own body — 0.6 u on the mega dron,
            // 0.32 u on a dron3 — while `EnemyWeaponMount` fired from the *unlagged* hold point,
            // so the barrel and the round disagreed by that lag.
            //
            // `rot2` differs between the arms too, and that is the oracle's own asymmetry: the rigid
            // arm aims along the body's facing (`|dx| * owner.storona`) and lets only the elevation
            // follow the cursor; the lerp arm aims at the cursor outright.
            float rot2;
            if (ForceRot.HasValue)
            {
                // ── AS3's `!findCel` arm (Weapon.as:1087-1092) ─────────────────────────────────────
                //
                // The weapon still snaps to the hold point — the oracle assigns `X = owner.weaponX`
                // unconditionally in this branch, for every `krep` — and then takes `rot2 = forceRot`
                // instead of aiming. This is the turret's watch sweep: the brain publishes the next
                // table entry as the force angle and the easing in AdvanceRotation turns the drift
                // between them into motion.
                State.X = holdPoint.x;
                State.Y = holdPoint.y;
                rot2 = ForceRot.Value;
            }
            else if (SnapToHoldPoint)
            {
                State.X = holdPoint.x;
                State.Y = holdPoint.y;
                rot2 = Mathf.Atan2(aimTarget.y - State.Y,
                                   Mathf.Abs(aimTarget.x - State.X) * FacingSign());
            }
            else if (State.X == 0f && State.Y == 0f)
            {
                // AS3's `!X` half of the same arm, kept as an explicit first-frame initialiser so the
                // player path is unchanged: from frame 2 on a krep == 0 owner takes the easing arm.
                State.X = holdPoint.x;
                State.Y = holdPoint.y;
                rot2 = Mathf.Atan2(aimTarget.y - State.Y, aimTarget.x - State.X);
            }
            else
            {
                State.X += (holdPoint.x - State.X) / 5f;
                State.Y += (holdPoint.y - State.Y) / 5f;
                rot2 = Mathf.Atan2(aimTarget.y - State.Y, aimTarget.x - State.X);
            }
            AdvanceRotation(rot2);

            // ── Input: attack() ───────────────────────────────────────────────
            if (_attackHeld)
                RunAttack();

            // ── actions() timers and shoot triggers ────────────────────────────
            RunActions();

            // Clear per-frame shoot flag after actions.
            State.IsShoot = false;
        }

        /// <summary>
        /// Mirrors Weapon.attack() — manages prep and triggers t_attack.
        /// </summary>
        private void RunAttack()
        {
            // Broken weapon.
            if (State.IsBroken) return;

            // Single-shot debounce (auto=false && t_auto > 0 → increment pow, skip fire).
            //
            // `AutomaticTrigger` is AS3's `attack(true)` — a trigger with no click edge, which is what
            // an NPC's is (`UnitNPC.control()` calls `attack()` every frame). Without it the branch is
            // taken on every frame after the first shot and the weapon fires once per engagement; see
            // WeaponRuntimeState.AutomaticTrigger for the full trace and the divergence it records.
            //
            // `AlicornForm` is the third exemption and the one the port used to be missing entirely:
            // `Weapon.as:1299` reads `!param1 && !World.w.alicorn && !this.auto && this.t_auto > 0`, so
            // the armour turns every weapon in hand into a streaming one. Leaving the term out made a
            // held trigger on `a_fire`-style rows (no `auto`, but `rapid='2'` → IsAuto true) fine and
            // the genuinely slow ones click-only — the reported "I have to click to fire it".
            bool isAuto = _def.IsAuto;
            if (!isAuto && !AlicornForm && State.TAuto > 0 && !State.AutomaticTrigger)
            {
                State.TAuto = 3; // refresh debounce window
                State.Pow++;
                return;
            }

            // ── Skill gate: AS3 checkAvail() (Weapon.as:1304-1310, :1366-1388) ─────────────
            // Sits here, between the debounce and the ammo check, because that is where the oracle
            // puts it (:1306 before :1311) — an under-skilled owner with an empty magazine gets the
            // refusal, not a reload. Refusing here means t_attack is never armed, so Shoot() is never
            // reached and the round is never built: exactly AS3's "attack() returns false".
            //
            // Gated on the stat source, which is the port's stand-in for AS3's `if(this.owner.player)`.
            // PlayerWeaponLoadout is the only production path that supplies one (it reads the owner's
            // CharacterStats), so an NPC weapon — and every training rig — skips the gate as AS3 does.
            if (!CheckAvail())
            {
                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                    Log?.Invoke($"[RangedWeaponController] RunAttack weapon='{_def.weaponId}' refused: " +
                              $"requiredLevel={_def.weaponLevel} ownerSkillTier={OwnerWeaponSkillLevel}.");
                return;
            }

            // If magazine-fed and empty — trigger reload.
            if (_def.magazineSize > 0 && State.CurrentAmmo < _def.ammoPerShot)
            {
                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                    Log?.Invoke($"[RangedWeaponController] RunAttack weapon='{_def.weaponId}' blocked by ammo. CurrentAmmo={State.CurrentAmmo}, ammoPerShot={_def.ammoPerShot}.");
                InitReload();
                return;
            }

            // Jammed — handled inside weaponAttack/shoot, not here.
            // (AS3 calls weaponAttack() which checks jammed first.)

            State.IsAttack = true;

            // Prep charge (minigun, railgun, etc.).
            if (State.TPrep < _def.prepFrames + 10)
                State.TPrep += 2;

            // Once prep is satisfied and no pending attack/reload, arm t_attack.
            if (State.TPrep >= _def.prepFrames && State.TAttack <= 0 && State.TReload <= 0)
            {
                int burstFrames = _def.burstCount <= 0
                    ? Mathf.RoundToInt(_def.rapid)
                    : Mathf.RoundToInt(_def.rapid) * (_def.burstCount + 1);

                State.TAttack = burstFrames;

                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                {
                    Log?.Invoke(
                        $"[RangedWeaponController] RunAttack armed tAttack={State.TAttack} weapon='{_def.weaponId}' " +
                        $"prep={State.TPrep}/{_def.prepFrames} burstCount={_def.burstCount}.");
                }

                // Single-shot weapons reload immediately after firing.
                if (_def.magazineSize == 1)
                    InitReload();
            }
        }

        /// <summary>
        /// AS3 <c>Weapon.checkAvail()</c> (<c>Weapon.as:1366-1388</c>) — may this owner fire?
        ///
        /// <para>The oracle splits into three answers on <c>gap = this.lvl - pers.getWeapLevel(skill)</c>:
        /// gap 1 → <c>skillConf 0.8</c>, gap 2 → <c>0.6</c>, gap &gt; 2 → <b>refuse</b>. The first two are
        /// penalties, not refusals, and the port already applies them where the oracle does — as the
        /// round's miss term, through <see cref="HitAvoidance.MissChance"/> inside
        /// <see cref="DamageContext.FromWeapon"/>. Only the third is a gate, so only the third is here.
        /// Reading both halves out of one place keeps the 0.8/0.6 constants single-sourced.</para>
        ///
        /// <para><b>Scope.</b> This is the <i>base</i> <c>attack()</c> path — the ranged types this
        /// controller serves. <c>WMagic</c> also reaches <c>checkAvail()</c> and will need the same
        /// call; <c>WThrow</c> has its own 0.75/0.5 copy; <c>WKick</c>/<c>WPunch</c>/<c>WPaint</c> have
        /// no gate. See <see cref="HitAvoidance.CanFire"/>.</para>
        ///
        /// <para><b>Divergence, behaviour-equivalent (recorded, not ported).</b> The oracle's caller
        /// acts on the <c>false</c>: <c>UnitPlayer.as:2342-2345</c> does
        /// <c>if(!currentWeapon.attack()) this.ctr.keyAttack = false;</c> — a refused shot releases the
        /// trigger latch. The port has no <c>keyAttack</c>; the trigger lives in the input layer and
        /// this controller only sees <c>_attackHeld</c>. The outcome is the same because the gate is a
        /// deterministic function of the weapon's requirement and the owner's tier, neither of which
        /// changes while the trigger is held: every subsequent frame re-runs <c>RunAttack</c>, refuses
        /// again, and returns before <c>State.IsAttack</c> and the prep charge — the two things
        /// <c>weaponAttack()</c> would have touched. A held trigger on a refused weapon therefore
        /// behaves identically whether or not the latch is cleared.</para>
        /// </summary>
        private bool CheckAvail() => HitAvoidance.CanFire(_def.weaponLevel, OwnerWeaponSkillLevel);

        /// <summary>
        /// Mirrors the timer-management + shoot-trigger block of Weapon.actions().
        /// </summary>
        private void RunActions()
        {
            // ── Shoot trigger ─────────────────────────────────────────────────
            // Single fire: shoot when t_attack == rapid.
            // Burst fire:  shoot when t_attack > rapid AND t_attack % rapid == 0.
            if (State.TAttack > 0)
            {
                bool isBurst = _def.burstCount > 0;
                if (!isBurst && State.TAttack == _def.rapid)
                {
                    if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                        Log?.Invoke($"[RangedWeaponController] RunActions triggering Shoot() weapon='{_def.weaponId}' tAttack={State.TAttack}.");
                    Shoot();
                }
                else if (isBurst && State.TAttack > _def.rapid && State.TAttack % _def.rapid == 0)
                {
                    if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                        Log?.Invoke($"[RangedWeaponController] RunActions triggering burst Shoot() weapon='{_def.weaponId}' tAttack={State.TAttack}.");
                    Shoot();
                }
            }

            // ── Countdown timers ──────────────────────────────────────────────
            if (State.TAttack > 0) State.TAttack--;
            if (State.TRel   > 0) State.TRel--;
            if (State.TRet   > 0) State.TRet--;
            if (State.TShoot > 0) State.TShoot--;

            // ── RotUp decay (AS3: rotUp *= 0.9 if > 5, else -= 0.5, else 0) ───
            if (State.RotUp > 5f)       State.RotUp *= 0.9f;
            else if (State.RotUp > 0.5f) State.RotUp -= 0.5f;
            else                          State.RotUp  = 0f;

            // ── Prep decay (decrement when not firing) ─────────────────────────
            if (State.TPrep > 0) State.TPrep--;
            else                 State.KolShoot = 0;

            // ── Auto debounce timer ───────────────────────────────────────────
            if (State.TAuto > 0) State.TAuto--;
            else                 State.Pow = 0;

            // ── Self-recharge (recharg weapons) ───────────────────────────────
            if (_def.rechargeFrames > 0 && State.CurrentAmmo < _def.magazineSize && State.TAttack == 0)
            {
                State.TRech--;
                if (State.TRech <= 0)
                {
                    State.CurrentAmmo++;
                    State.TRech = _def.rechargeFrames;
                }
            }

            // ── Reload countdown ──────────────────────────────────────────────
            if (State.TAttack == 0 && State.TReload > 0)
            {
                State.TReload--;
                // Update progress 0→1 over the reload duration so WeaponPresenter
                // can map to the correct reload animation frame.
                if (_reloadTotal > 0)
                    State.SetReloadProgress(1f - (float)State.TReload / _reloadTotal);
            }

            // Reload completes at 10 frames remaining (AS3: t_reload == round(10 * reloadMult)).
            if (State.TReload == Mathf.RoundToInt(10 * ReloadMult))
                CompleteReload();

            // ── Reset input flag at end of frame ─────────────────────────────
            State.WasAttack = State.IsAttack;
            State.IsAttack  = false;
        }

        /// <summary>
        /// Mirrors Weapon.shoot() — jam check, pellet loop, emit ShotPlan(s).
        /// </summary>
        private void Shoot()
        {
            if (_debugSettings?.LogWeaponControllerDiagnostics == true)
            {
                Log?.Invoke(
                    $"[RangedWeaponController] Shoot() entered weapon='{_def.weaponId}' ammo={State.CurrentAmmo} " +
                    $"durability={State.CurrentDurability} rot={State.Rot:0.###} aim={_lastAimTarget}.");
            }

            // ── Jam / misfire check ───────────────────────────────────────────
            // AS3 Weapon.as:1426-1446 guards this whole block with `this.owner && this.owner.player`,
            // so enemy weapons never jam or misfire. `State.OwnerIsPlayer` mirrors owner.player — the
            // stat source cannot stand in for it, because enemy mounts carry an EnemyWeaponStatSource.
            float breaking = State.Breaking();
            if (State.OwnerIsPlayer && breaking > 0f)
            {
                float rnd = _rng.NextFloat();
                int   holderSafe = Mathf.Max(20, _def.magazineSize);
                // jammedMult scales BOTH probabilities (AS3 reads pers.jammedMult into _loc5_ once
                // and multiplies each threshold by it). It is a drawback multiplier: a perk that
                // grants it makes the weapon jam more, not less.
                float jamMult = JammedMult;

                // Jam: weapon gets stuck, must reload to clear.
                if (rnd < breaking / holderSafe * jamMult)
                {
                    State.TRet = 2;
                    State.Jammed = true;
                    InitReload();
                    if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                        Log?.Invoke($"[RangedWeaponController] Shoot() jammed weapon='{_def.weaponId}' breaking={breaking:0.###} rnd={rnd:0.###} jammedMult={jamMult:0.###}.");
                    return;
                }

                // Misfire: click, no damage.
                if (rnd < breaking / 5f * jamMult)
                {
                    State.TRet = 2;
                    if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                        Log?.Invoke($"[RangedWeaponController] Shoot() misfire weapon='{_def.weaponId}' breaking={breaking:0.###} rnd={rnd:0.###} jammedMult={jamMult:0.###}.");
                    return;
                }
            }

            // ── Ammo check ────────────────────────────────────────────────────
            if (_def.magazineSize > 0 && State.CurrentAmmo < _def.ammoPerShot)
            {
                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                    Log?.Invoke($"[RangedWeaponController] Shoot() aborted by ammo weapon='{_def.weaponId}' currentAmmo={State.CurrentAmmo}.");
                return;
            }

            // ── Get muzzle position ────────────────────────────────────────────
            // AS3 Weapon.shoot() calls getBulXY() (:1461) before building the bullets, and that
            // reads `vis.emit` through vis.localToGlobal — so the round leaves the barrel tip and
            // follows the vis's flip and rotation. The presenter publishes exactly that point each
            // frame; falling back to the weapon origin reproduces AS3's own `else { bulX = X; }`.
            //
            // This used to be the weapon origin unconditionally, with a comment claiming the
            // spawner would apply WeaponVisualDefinition.muzzleLocalOffset. No spawner ever read
            // that field — so every shot left the gun's registration point, i.e. its rear. Facing
            // right the rear sits behind the character and the error is invisible; facing left it is
            // on screen, which is the reported "turned left and it fires from the back".
            //
            // **The "it was 0 in all 129 weapon visuals" half of that note is stale (2026-10-19).**
            // Measured over the 174 visual assets on disk: 30 carry {x:0,y:0} and **144 carry a
            // non-zero offset** (robolaser 0.15 u, robospark 0.17 u, the mega dron's ttweap1 0.875 u).
            // So the field is populated and the fallback below is the *exception*, not the norm —
            // which is why every caller must pass MuzzleWorldPoint. The NPC mount did not (it passed
            // the hold point) until the same date; see
            // docs/EnemyImplementationGuides/AUDIT_robot_weapon_attachment_2026-10-19.md §R2.
            Vector2 muzzleWorld = MuzzleWorldPoint ?? new Vector2(State.X, State.Y);

            // ── Resolve the round this shot fires ──────────────────────────────
            // AS3 resolves the ammo node inside setAmmo and copies nine attributes off it onto the
            // weapon, where the shot then reads them. The port resolves through IAmmoResolver at fire
            // time instead of caching on the definition, for the same reason the ammo-type override
            // lives on the state: a cached copy on the shared ScriptableObject would leak a debug swap
            // to every wielder and past play-mode exit. One lookup per shot is a dictionary hit, not
            // an allocation — the registry path builds no strings.
            //
            // ResolvedAmmoType (not _def.ammoType) so the debug ammo swap actually changes what is
            // fired: reading the definition's own field here would leave a swapped weapon shooting its
            // original ballistics — the half-applied-swap shape the state's own comment warns about.
            IAmmoStats ammo = _ammoResolver?.Resolve(State.ResolvedAmmoType);

            // ── Shared damage context (same for all pellets in this shot) ─────
            // The two attacker-side hit procs ride on the shot exactly as AS3 stamps them on the
            // bullet at fire time: critInvis straight off the owner (Weapon.as:1697), desintegr
            // through the weapon's cached Pers copy (:1525-1527). `_statSource` is the port's Pers
            // bridge; a null source answers 0 for both, which disables the procs and consumes no
            // random number — AS3's state for a unit with no Pers.
            DamageContext damCtx = DamageContext.FromWeapon(
                _def, State.OwnerFaction,
                // ── The weapon-skill channel (AS3 `_loc1_`, Weapon.as:1451-1459) ──────────────
                //
                // This is the base `Weapon.shoot()` path, so both halves apply here:
                //   :1454  `_loc1_ = this.weaponSkill` for the player (owner.weaponSkill for an NPC)
                //   :1516  `b.damage  = resultDamage(damage, _loc1_) * ammoDamage`
                //   :1531  `b.precision = resultPrec(owner.precMult, _loc1_)`
                //   :1523  `b.miss    = 1 - skillConf`  (skillConf set by checkAvail, :1366-1388)
                //
                // Read LIVE off the owner's skill levels rather than from a snapshot taken at equip
                // time, so spending a point moves the very next shot — AS3 re-derives both in
                // setParameters and re-copies them in Weapon.setPers on every recalc.
                //
                // A null `_statSource` is an enemy with no Pers: the unknown sentinel leaves the miss
                // chance at 0 and the multiplier at 1, which is exactly AS3's state for a unit whose
                // Pers was never set up (and the state these fixtures assert).
                //
                // `_def.skillLevel` is the numeric skill CODE (`<weapon skill='2'>`), not the required
                // level — that is `_def.weaponLevel`, which FromWeapon already uses for the miss term.
                // The same accessor backs CheckAvail(), so the gate and the penalty cannot drift apart.
                ownerWeaponSkillLevel: OwnerWeaponSkillLevel,
                weaponSkillMultiplier: WeaponSkillMultiplier,
                critInvisChance: _statSource != null ? _statSource.CritInvis : 0f,
                desintegrChance: _statSource != null ? _statSource.Desintegr : 0f,
                // AS3 stamps the bullet with resultPrec(owner.precMult, …) at fire time
                // (Weapon.as:1531, :1634), so the round's precision already carries the owner's
                // situational multiplier. 1 leaves the weapon's own value untouched — the state for a
                // shooter with no Pers, or an enemy.
                precisionMultiplier: _statSource != null ? _statSource.PrecisionMultiplier : 1f,
                // The round itself. FromWeapon folds its six fire-time terms (damage, pier, armor,
                // knock, prec, probiv) and its damage-type override into the context; the row also
                // rides along on DamageContext.Ammo so a later consumer (the burning effect, when a
                // status system exists) can still reach it without re-resolving the id.
                ammo: ammo,
                // `damMult` — Pers.allDamMult x gunsDamMult (Weapon.setPers:979-983). Without it a
                // shot ignored the attack skill, the damage perks and the Alicorn Armor entirely.
                ownerDamageMultiplier: OwnerDamageMultiplier,
                // `b.critCh = weapon.critCh + owner.critCh + critchAdd` and
                // `b.critDamMult = owner.critDamMult + critDamPlus` (Weapon.setBullet:1696-1698).
                // The owner's half was missing, so a player rolled the row's 10 % where the Pip-Boy
                // printed 15 %.
                ownerCritChance:     _statSource != null ? _statSource.CritCh : 0f,
                ownerCritMultiplier: _statSource != null ? _statSource.CritDamMult : (float?)null,
                // The weapon's perk family — `opt[node.@perk]` (Weapon.as:427) and the ten-family
                // pass that follows (:999-1041). The family is not on the definition; the factory
                // stamps it onto the state from AllData. Without these two arguments the `Dam`,
                // `Det`, `Critch`, `Pier`, `Knock` and `Stun` stats of the 86 perk-bearing weapons
                // stayed inert while the Pip-Boy printed them.
                ownerStats: _statSource,
                perkFamily: State.PerkFamily);

            // ── Wear penalty on damage (AS3 Weapon.resultDamage, :1629) ────────
            // `(1 - breaking*0.3)` is the last factor of the base resultDamage and had no consumer
            // anywhere: `breaking` was spent on the jam chance above and the spread divisor below,
            // but never on damage, so a weapon one hit from destruction hit exactly as hard as a new
            // one. `breaking` is already in scope (computed at the top of this method) and AS3 folds
            // it into `b.damage = resultDamage(damage, _loc1_) * ammoDamage` — i.e. on the whole
            // damage product, which is what BaseDamage already is. Damage only: the knockback is
            // `otbros * otbrosMult` with no breaking term (:1671), so the knock scale stays 1.
            //
            // `State.DamageScale` rides on the same call because AS3 applies the two at the same point
            // and in the same shape — a plain multiply on the finished damage product. The only writer
            // today is the gutsy variant's `dopWeapon.damage *= 2` (UnitGutsy.as:30-33), which needs a
            // per-instance factor because the port's WeaponDefinition is shared.
            damCtx = damCtx.WithScaledDamage(
                WeaponWearMath.BaseDamageMultiplier(breaking) * State.DamageScale, 1f);

            // `damageExpl *= …` — the explosion half has its own per-instance factor so a boss's
            // setLevel can scale `robomlau2`/`robogas` blast damage without scaling the direct-only
            // `dronmlau` rule (see WeaponRuntimeState.ExplosionDamageScale).
            if (!Mathf.Approximately(State.ExplosionDamageScale, 1f))
            {
                damCtx = damCtx.WithScaledExplosionDamage(State.ExplosionDamageScale);
            }

            // ── Cues (same for all pellets) ───────────────────────────────────
            bool playSound = State.KolShoot % Mathf.Max(1, _def.magazineSize > 0 ? 1 : 1) == 0;
            // sndShoot_n is not currently a field on WeaponDefinition — default to 1.
            ShotCues cues = new ShotCues(
                playShootSound:   !string.IsNullOrEmpty(_def.soundShoot),
                spawnShellCasing: _def.hasShell,
                spawnMuzzleFlash: !string.IsNullOrEmpty(_def.muzzleFlareId),
                makeNoise:        _def.noiseRadius > 0f,
                noiseRadius:      _def.noiseRadius / PpuScale,
                shineRadius:      _def.shineRadius);

            // ── Pellet loop (kol in AS3) ───────────────────────────────────────
            // The deviation is drawn ONCE for the whole shot, before the loop opens — AS3 computes
            // `_loc2_` at :1460 and the loop only starts at :1463. Every pellet then shares the same
            // random offset; only the symmetric spread term below differs per pellet.
            float baseDevRad = CalculateDeviation();

            int pellets = Mathf.Max(1, _def.projectilesPerShot);
            for (int i = 0; i < pellets; i++)
            {
                // AS3 :1496's symmetric fan — the RAW `deviation` (not the breaking-scaled one the
                // shared term above uses). See WeaponSpreadMath.PelletSpread.
                float spreadOffset = WeaponSpreadMath.PelletSpread(i, pellets, _def.deviation);

                // AS3 :1496: `b.rot = rot - rotUp*storona/50 + ...`. `storona` (Weapon.as:1060-1067)
                // is +1 when the muzzle is left of the aim point (facing right) and -1 otherwise
                // (including a straight-vertical aim). In Unity's Y-up space the lift is
                // `+rotUp*storona/50`: facing right adds rotUp/50 (CCW = muzzle UP), facing left
                // subtracts it from pi (also UP).
                float facingSign = State.X < _lastAimTarget.x ? 1f : -1f;
                float pelletAngle = State.Rot + baseDevRad + State.RotUp * facingSign / 50f + spreadOffset;

                _plans.Add(new ShotPlan(
                    origin:         ShotOrigin.MuzzlePoint,
                    worldPosition:  muzzleWorld,
                    angleRad:       pelletAngle,
                    kind:           ShotKind.Projectile,
                    damage:         damCtx,
                    pelletIndex:    i,
                    totalPellets:   pellets,
                    cues:           i == 0 ? cues : ShotCues.None,  // sound/shell only on first pellet
                    // AS3 `Weapon.as:1509-1513` — when the weapon is `distExpl`, `Weapon.setBullet`
                    // copies the owner's aim target into `b.celX/celY`; `_lastAimTarget` is the
                    // port's `aimTarget` (the owner's cursor/target in world units). Every other
                    // weapon leaves the plan's defaults (`false`, zero), which is AS3's `-100000`
                    // sentinel and never triggers the fuse.
                    distExpl:       _def.distExpl,
                    distExplTarget: _lastAimTarget,
                    // AS3 `Weapon.as:1479-1491` — `fromWall` is a per-weapon flag the owner sets
                    // (`UnitAlicorn.as:150` on `alilight`), carried per shot so the projectile can
                    // arm `Bullet.inWall` when spawned inside a solid tile.
                    fromWall:       State.FromWall));

                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                {
                    Log?.Invoke(
                        $"[RangedWeaponController] Added ShotPlan weapon='{_def.weaponId}' pellet={i + 1}/{pellets} " +
                        $"pos={muzzleWorld} angle={pelletAngle:0.###} speedPxPerFrame={_def.projectileSpeed:0.###}.");
                }
            }

            // ── Post-shot state updates ────────────────────────────────────────
            // Consume ammo — unless the owner recycles the round (AS3 Weapon.as:1584-1595).
            //
            // **`"not"` is NOT an exemption here.** The oracle's deplete block guards only
            // `holder > 0 && hold > 0`; the ammo type appears inside it solely on the *training
            // refund* (`:1590` `loc.train && ammo != "recharg" && ammo != "not"`) and outside it on
            // `status()` (`:1837`) and `avail()` (`:1875`), which merely stop reporting a suit-fed
            // weapon as out-of-ammo. So `hold` really does burn down: after `holder` shots
            // `hold < rashod`, `attack()` calls `initReload()` (`:1311-1314`) and `reloadWeapon()`'s
            // else branch refills it for free (`:1738-1743`).
            //
            // That is what makes the Alicorn Armor's `a_fire`/`a_energ`/`a_expl` unlimited *and*
            // still a real weapon: `holder` rounds, then a reload pause. Exempting `"not"` from the
            // deplete instead froze the magazine, so the reload could never trigger and the guns were
            // simply free — the reported "they have reload but can't be depleted, just infinite ammo".
            if (_def.magazineSize > 0 && !RoundIsRecycled())
                State.CurrentAmmo = Mathf.Max(0, State.CurrentAmmo - _def.ammoPerShot);

            State.SetReloadState(false, State.ReloadProgress); // not reloading if just fired

            // Consume durability (AS3: hp -= 1 + ammoHP).
            //
            // `ammoHP` is the `det` attribute — the round's extra wear, imported into
            // AmmoDefinition.extraDurabilityCost (Weapon.as:1598 `this.hp -= 1 + this.ammoHP`). It is
            // a bool in the port because no row carries a value other than 1, so a round either costs
            // one extra point or none. An unresolved round (null) adds nothing, matching AS3's
            // ammoHP = 0 default on the "неправильный патрон" branch.
            //
            // AS3 Weapon.as:1596-1599 gates the whole hit on
            // `this.owner.player && this.tip < 4 && this.tip != 0 && !(loc.train || World.w.alicorn)`:
            // enemies never wear out, tip 0 and tip 4/5+ are exempt, and the Alicorn Armor is exempt.
            // `loc.train` is a land type the campaign does not model in this port. `State.OwnerIsPlayer`
            // mirrors owner.player — an enemy mount still carries an EnemyWeaponStatSource.
            int tip = (int)_def.weaponType;
            bool wearBearingType = tip > 0 && tip < 4;
            if (State.OwnerIsPlayer && !AlicornForm && wearBearingType)
            {
                int durabilityCost = 1 + (ammo != null && ammo.extraDurabilityCost ? 1 : 0);
                State.CurrentDurability = Mathf.Max(0, State.CurrentDurability - durabilityCost);
            }

            // Recoil (AS3 Weapon.as:1612-1617): the frame count is scaled, and a weapon that
            // recoils for more than 3 frames never drops below 3.
            State.TRet = Mathf.RoundToInt(_def.recoilFrames * RecoilMult);
            if (_def.recoilFrames > 3 && State.TRet < 3)
                State.TRet = 3;
            // AS3 Weapon.as:570-573 scales recoilUp by 0.2 for any non-player owner, and AS3's
            // `recoilUp` is an int (Weapon.as:188) so that scale truncates toward zero.
            float baseLift = State.OwnerFaction == FactionType.Player
                ? _def.recoilLift
                : (int)(_def.recoilLift * 0.2f);
            State.RotUp += baseLift * RecoilMult;
            // Recorded divergence, not ported: UnitEncl.addVisual() (UnitEncl.as:61-65) also zeroes
            // `recoil` and quarters `recoilUp` (`*= 0.25`, int truncation) for Enclave units, so AS3
            // gives an Enclave weapon no recoil window and no lift. The port has no per-unit recoil
            // seam (`recoilFrames` lives on the shared definition and `usesEnclaveWeapons` is never
            // imported), so an Enclave mount keeps its authored TRet — 1..3 for the 14 weapons
            // `encl1..4` roll and 10 for rail. TRet only drives the WeaponPresenter vis push-back
            // (Weapon.as:1973), never aim or damage. Lift is already 0 for every Enclave roll except
            // rail (recoil 10 -> lift 5 -> enemy 0.2 truncates to 1); AS3's 0.25 then truncates that
            // 1 to 0, so rail alone carries a 1/50 rad port lift AS3 does not.

            // Animation trigger.
            if (_def.weaponVisual != null && _def.weaponVisual.shootFrameStart >= 0 && State.TShoot <= 1)
                State.TShoot = 3;

            State.KolShoot++;
            State.TAuto    = 3;
            State.NoteShot();

            if (_debugSettings?.LogWeaponControllerDiagnostics == true)
            {
                Log?.Invoke(
                    $"[RangedWeaponController] Shoot() completed weapon='{_def.weaponId}' ammoNow={State.CurrentAmmo} " +
                    $"plansBuffered={_plans.Count} tAuto={State.TAuto}.");
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// Rotation smoothing. Mirrors the drot block in Weapon.actions().
        /// Increments State.Rot toward rot2 by at most drot radians per frame.
        /// Sets State.Ready = true when aligned.
        /// </summary>
        /// <summary>
        /// <see cref="OwnerFacingSign"/> as a strict <c>±1</c>. AS3's <c>storona</c> is only ever
        /// <c>±1</c>; a caller that left the default or handed over a <c>0</c> must not silently
        /// produce a 90° barrel (<c>atan2(dy, 0)</c>), so the sign is normalised here rather than at
        /// every assignment.
        /// </summary>
        private float FacingSign() => OwnerFacingSign >= 0f ? 1f : -1f;

        private void AdvanceRotation(float rot2)
        {
            // AS3 Weapon.actions()'s drot block (Weapon.as:1087-1145) plus the fixRot clamp
            // (:1146-1178). Both live in WeaponRotationMath so the three tricky branches — the
            // |Δ| > π wrap, the nearly-a-full-turn snap, and the post-ease clamp — are a pure
            // function that can be exercised offline.
            //
            // `Drot == 0` snaps, and that is the default: the player, every raider and every robot
            // keep the instantaneous aim the port has always had. Only a turret's owner writes drot
            // (UnitTurret.control(), :661/:673/:702).
            WeaponRotationMath.Advance(State.Rot, rot2, Drot, DrotMultiplier,
                                       out float rot, out bool ready);

            // AS3 applies fixRot AFTER the easing and outside it, so the clamp still holds when the
            // eased value was already in range.
            if (FixRot != 0)
            {
                rot = WeaponRotationMath.ClampFixRot(rot, FixRot);
            }

            State.Rot   = rot;
            State.Ready = ready;
        }

        /// <summary>
        /// The shot's muzzle-angle deviation, in radians — AS3 <c>_loc2_</c> in <c>Weapon.shoot</c>
        /// (<c>Weapon.as:1460</c>). The formula itself is <see cref="WeaponSpreadMath.Deviation"/>; this
        /// method is the composition — which live value feeds which argument.
        ///
        /// <para><b>Called once per shot, not once per pellet.</b> AS3 computes <c>_loc2_</c> at
        /// <c>:1460</c>, before the <c>kol</c> loop opens at <c>:1463</c>, and the loop adds it to
        /// every pellet's angle unchanged (<c>:1496</c>). Only the symmetric spread term differs per
        /// pellet. This method used to be called inside the loop, which drew a fresh random per pellet
        /// <i>and</i> consumed N numbers from the shared combat RNG stream where the oracle consumes
        /// one — the stream position matters here for the same reason it does in
        /// <see cref="RoundIsRecycled"/>.</para>
        ///
        /// <para><b>The three skill terms are all read live.</b> <c>_loc1_</c> comes off the same
        /// accessor the damage path uses, <c>skillConf</c> off the same <c>checkAvail</c> rule the fire
        /// gate uses, and <c>mazil</c> off the stat source. AS3 snapshots all three in <c>setPers</c>;
        /// reading them live means a point spent mid-fight tightens the very next shot instead of
        /// waiting for a re-equip.</para>
        /// </summary>
        private float CalculateDeviation()
        {
            return WeaponSpreadMath.Deviation(
                random01:              _rng.NextFloat(),
                deviation:             _def.deviation,
                breaking:              State.Breaking(),
                skillConfidence:       HitAvoidance.SkillConfidence(_def.weaponLevel, OwnerWeaponSkillLevel),
                weaponSkillMultiplier: WeaponSkillMultiplier,
                mazil:                 _statSource != null ? _statSource.MazilAdd : 0f,
                // The perk family's `Dev` (Weapon.as:1038) — `perfDev` is authored in the data, so
                // four `perf` weapons were firing a wider cone than the oracle's.
                devMult:               WeaponSpreadMath.PerkDevMult(_statSource, State.PerkFamily));
        }

        /// <summary>
        /// Whether this shot leaves the magazine alone because the owner recycled the round.
        /// Mirrors AS3 <c>Weapon.as:1586</c>:
        /// <code>
        /// if(!(this.owner.player &amp;&amp; pers.recyc > 0
        ///      &amp;&amp; (this.ammo == "batt" || this.ammo == "energ" || this.ammo == "crystal")
        ///      &amp;&amp; Math.random() &lt; pers.recyc))
        ///    this.hold -= this.rashod;
        /// </code>
        ///
        /// <para><b>The short-circuit order is load-bearing.</b> AS3 only rolls <c>Math.random()</c>
        /// once the first three conditions hold, and the combat RNG is a shared stream — drawing a
        /// number here for a weapon that could never recycle would shift every later roll. So the
        /// guard clauses must stay ahead of <c>NextFloat()</c>.</para>
        ///
        /// <para>Recycling is limited to energy ammo on purpose: a recycling ballistic weapon would
        /// refill its magazine from nothing.</para>
        /// </summary>
        private bool RoundIsRecycled()
        {
            if (_statSource == null) return false;
            float chance = _statSource.Recyc;
            if (chance <= 0f) return false;
            // ResolvedAmmoType, not _def.ammoType: the debug ammo swap sets a per-instance override, and a
            // read that skipped it would let a weapon recycle on its original energy type after being
            // switched to ballistic.
            string ammoType = State.ResolvedAmmoType;
            if (ammoType != "batt" && ammoType != "energ" && ammoType != "crystal")
                return false;
            return _rng.NextFloat() < chance;
        }

        /// <summary>
        /// Start reload sequence. Mirrors Weapon.initReload().
        /// </summary>
        private void InitReload()
        {
            if (State.TReload > 0) return; // already reloading
            if (_def.magazineSize <= 0)    return; // no magazine (melee, unarmed)

            // ── "not" ammo is NOT a reason to refuse ─────────────────────────────────────────────
            //
            // This used to `return` on `ResolvedAmmoType == "not"`, on the theory that a suit-fed
            // weapon has nothing to load. The oracle does the opposite: `initReload`'s only guards are
            // `holder <= 0`, a FULL magazine and `recharg` (Weapon.as:1899) — `ammo` is not consulted —
            // and `reloadWeapon()`'s `else` branch then fills the magazine for free when the ammo is
            // `"not"` (Weapon.as:1738-1743: `this.hold = this.holder`). That is the whole mechanism
            // behind the Alicorn Armor's five built-ins: `alicornOn` adds them with `hold = 0`
            // (`Invent.as:760-790`, `param3` defaulted to 0), and the first trigger pull fills them.
            //
            // Refusing here left `a_fire`/`a_energ`/`a_expl` permanently empty — they cannot fire
            // (`hold < rashod`) and cannot load — which is the reported "the armour's weapons can't
            // load". `CompleteReload` already fills unconditionally for `"not"`, so the refusal was
            // the only thing standing in the way.

            // NOTE: State.Jammed is deliberately NOT cleared here. AS3 clears it in
            // reloadWeapon() (Weapon.as:1710) — the function that FILLS the magazine, which this
            // class models as CompleteReload(). Clearing it at reload START made the flag dead:
            // Shoot() sets Jammed = true and then calls InitReload() in the same frame, so no
            // reader could ever observe a jam. CompleteReload() still clears it.

            if (_def.reloadTime > 0)
            {
                _reloadTotal                 = Mathf.RoundToInt(_def.reloadTime * ReloadMult);
                State.TReload                = _reloadTotal;
                State.SetReloadState(true, 0f);
                // Presenter will play reload animation from TReload > 0 check.
            }
            else
            {
                // Instant reload (no reload time).
                CompleteReload();
            }
        }

        /// <summary>
        /// Fill magazine from inventory. Mirrors Weapon.reloadWeapon() in AS3.
        ///
        /// Three cases:
        ///   "recharg"/"not" ammo — self-regenerating or suit-fed; just fill, no inventory deduction.
        ///   _ammoSource null — training / no-inventory mode; fill unconditionally.
        ///   otherwise       — pull (magazineSize - CurrentAmmo) rounds from IAmmoSource.
        ///                     If the source has fewer than one shot's worth, the reload
        ///                     completes with however many rounds are available (possibly 0).
        /// </summary>
        private void CompleteReload()
        {
            if (_def.rechargeFrames > 0) return; // recharge weapons self-tick via TRech

            int toLoad;

            // Read once, use for the branch, the inventory calls and the log. A second read of the
            // definition's own type here would make a debug ammo swap half-applied — the reload would
            // fill from the wrong inventory bucket while the guard above used the override.
            string ammoType = State.ResolvedAmmoType;

            if (ammoType == "recharg" || ammoType == "not" || _ammoSource == null)
            {
                // Training mode, a self-recharging weapon, or a suit-fed one — fill unconditionally.
                // The "not" arm is AS3's `reloadWeapon` else branch (Weapon.as:1738-1743,
                // `this.hold = this.holder`) and it is the ONLY way the Alicorn Armor's built-ins ever
                // get rounds: `alicornOn` adds them with `hold = 0`. A partial magazine must still not
                // try to pull a nonexistent "not" item from the inventory, which is why the fill is
                // unconditional here rather than through `_ammoSource`.
                toLoad = _def.magazineSize - State.CurrentAmmo;
            }
            else
            {
                int needed    = _def.magazineSize - State.CurrentAmmo;
                int available = _ammoSource.GetAmmoCount(ammoType);
                toLoad        = Mathf.Min(needed, available);
                if (toLoad > 0)
                    _ammoSource.ConsumeAmmo(ammoType, toLoad);

                if (_debugSettings?.LogWeaponControllerDiagnostics == true)
                    Log?.Invoke($"[RangedWeaponController] CompleteReload weapon='{_def.weaponId}' " +
                              $"ammoType='{ammoType}' needed={needed} available={available} loaded={toLoad}.");
            }

            State.CurrentAmmo           += toLoad;
            State.TReload                = 0;
            State.Jammed                 = false;
            State.SetReloadState(false, 1f);
        }
    }
}
