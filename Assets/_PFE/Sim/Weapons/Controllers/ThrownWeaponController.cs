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
    /// AS3 <c>WThrow.as</c> — the <c>tip == 4</c> thrown-weapon family.
    ///
    /// Two sub-behaviours driven by <see cref="WeaponDefinition.throwTip"/>:
    ///   0 / 2 — arc throw: initial velocity from cursor distance + weapon skill, emitted as
    ///           <see cref="ShotKind.ThrownObject"/>. <c>throwTip == 2</c> additionally latches on
    ///           first tile contact (<c>lip</c>) instead of bouncing.
    ///   1     — mine placement: <see cref="ShotKind.Mine"/> at the thrower's position, arming for
    ///           <c>reloadTime = 75</c> frames (<c>WThrow.as:157</c>).
    ///
    /// Radio detonation (<see cref="WeaponDefinition.radio"/>) lives on <see cref="StartReload"/>, not
    /// on the attack button: AS3 calls <c>detonator()</c> from the RELOAD key
    /// (<c>UnitPlayer.as:2358</c>). That is not a style choice — <c>x37</c> is a mine with
    /// <c>sens='0'</c>, i.e. it never triggers on proximity, so the detonator is its only way to fire.
    ///
    /// <para><b>Deliberately not ported here, and where it lives instead.</b> AS3's <c>WThrow.attack()</c>
    /// opens with its own weapon-skill gate (<c>:78-106</c>: <c>skillConf</c> 0.75/0.5 on a one- or
    /// two-tier deficit, a refusal beyond that, plus the <c>lvlNoUse</c> branch for mines and sticky
    /// bombs). That is the thrown half of the weapon-skill workstream, which also owns
    /// <c>skillPlusDam</c> and the per-type damage shapes — see <c>docs/RPG_Skill_Fix_Plan.md</c>.
    /// Porting the refusal without the 0.75/0.5 penalty would be half a rule, so the whole block waits
    /// for that plan rather than being split across two changes. Consequently <c>_loc1_</c> here is the
    /// owner's live skill multiplier where the oracle reads one, but <c>skillConf</c> is 1 and no damage
    /// term is skill-scaled.</para>
    /// </summary>
    public sealed class ThrownWeaponController : IWeaponController
    {
        // ── Constants ─────────────────────────────────────────────────────────

        private const float PpuScale = 100f;

        // ── State ─────────────────────────────────────────────────────────────

        public WeaponRuntimeState State { get; }
        public Action<string> Log { get; set; }
        private readonly IWeaponStats _def;

        /// <summary>
        /// AS3 <c>Weapon.krep &gt; 0</c> — the weapon is rigidly mounted, so its position <b>snaps</b>
        /// to the owner's hold point instead of easing toward it.
        ///
        /// <para><b>Why a thrown weapon has this at all:</b> <c>WThrow</c> does not override
        /// <c>actions()</c> (measured: <c>grep "override public function actions" WThrow.as</c> → 0
        /// hits; only <c>WClub</c> and <c>WMagic</c> do), so it runs the base
        /// <c>Weapon.actions()</c> rule verbatim — including the <c>krep &gt; 0</c> snap at
        /// <c>Weapon.as:1076-1081</c>. Same two arms as <see cref="RangedWeaponController"/>; see that
        /// property's remarks for the measurement.</para>
        ///
        /// <para>Defaults to <c>false</c>, which is the player's value (<c>UnitPlayer.as:368</c> forces
        /// <c>weaponKrep = 0</c>), so the player's grenade path is unchanged.</para>
        /// </summary>
        public bool SnapToHoldPoint { get; set; }

        /// <summary>
        /// AS3 <c>owner.storona</c> for the rigid arm's aim formula
        /// (<c>atan2(dy, |dx| * owner.storona)</c>, <c>Weapon.as:1080</c>). See
        /// <see cref="RangedWeaponController.OwnerFacingSign"/> for why the term exists at all.
        /// </summary>
        public float OwnerFacingSign { get; set; } = 1f;

        /// <summary>
        /// The owner's RPG multipliers — null means "no owner stats", in which case every accessor
        /// falls back to the AS3 declaration default. Same contract as
        /// <see cref="RangedWeaponController"/>'s source, and read live so a perk taken mid-fight
        /// applies to the next throw.
        /// </summary>
        private readonly IWeaponStatSource _statSource;

        /// <summary>
        /// Turns the live ammo id into its ballistics row. AS3's <c>WThrow.shoot()</c> calls
        /// <c>setBullet(b)</c> (<c>WThrow.as:191</c>), which folds the round's damage/pier/armour/
        /// knock/prec/probiv onto the shot — so a thrown weapon's round matters exactly as much as a
        /// gun's. Null (tests, headless rigs) is AS3's "неправильный патрон" branch: every multiplier
        /// stays at its identity.
        /// </summary>
        private readonly IAmmoResolver _ammoResolver;

        private readonly PFE.Core.Rng.IRngService _rng;

        private float   _frameAccum;
        private bool    _attackHeld;
        private Vector2 _lastAimTarget;
        private float   _skillConf = 1f;

        /// <summary>True when the most recent <see cref="Tick"/> actually ran a flash frame.</summary>
        public bool ProcessedFlashFrame { get; private set; }

        /// <summary>
        /// AS3 <c>WThrow.attack()</c>'s own skill gate (<c>WThrow.as:79-105</c>): <c>lvlNoUse</c> for
        /// mines/sticky bombs refuses any deficit, and the ordinary arc throw scales by 0.75 / 0.5 at
        /// gaps 1 and 2 and refuses beyond. 1 = no penalty, 0 = refused.
        /// </summary>
        public static float ResolveSkillConfidence(int weaponLevel, int ownerSkillTier, bool lvlNoUse)
        {
            if (ownerSkillTier == HitAvoidance.UnknownOwnerSkillLevel) return 1f;

            int gap = weaponLevel - ownerSkillTier;
            if (lvlNoUse)
                return gap > 0 ? 0f : 1f;

            if (gap <= 0) return 1f;
            if (gap == 1) return 0.75f;
            if (gap == 2) return 0.5f;
            return 0f;
        }

        private int OwnerSkillTier => _statSource != null
            ? _statSource.OwnerWeaponSkillLevel(_def.skillLevel)
            : HitAvoidance.UnknownOwnerSkillLevel;

        /// <summary>
        /// The player's inventory, for the half of <c>WThrow.getAmmo()</c> that AS3 gives to
        /// <c>owner.player</c> (<c>WThrow.as:270-273</c>: <c>getInvAmmo(ammo, 1, 1, true) &gt; 0</c>,
        /// which consumes one <b>item</b>). Null means no inventory is wired — the port's training
        /// mode, the same contract <see cref="IAmmoSource"/> and <c>RangedWeaponController</c> use.
        /// <b>This, not <c>_kolAmmo</c>, is what a live session must use:</b> nothing refills the
        /// counter, so running it for the player caps the session at four throws.
        /// </summary>
        private readonly IAmmoSource _ammoSource;

        /// <summary>
        /// The NPC half of <c>WThrow.getAmmo()</c> (<c>WThrow.as:274-279</c>) — <c>kolAmmo</c>,
        /// default 4, decremented per throw and never refilled (<c>reloadWeapon()</c> is an empty
        /// override, <c>:264</c>). Reached only when <see cref="_npcOwner"/> is set.
        /// </summary>
        private int _kolAmmo;
        private const int DefaultKolAmmo = 4;

        /// <summary>
        /// Seed the NPC throw counter from the owner's own data — AS3
        /// <c>UnitMerc.as:33</c> / <c>UnitEncl.as:30</c>: <c>(this.thWeapon as WThrow).kolAmmo =
        /// grenader;</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this cannot be read from the weapon.</b> <c>kolAmmo</c> is not a weapon property
        /// at all — <c>WThrow.as:12</c> declares it <c>4</c>, and the <i>unit</i> overwrites it from its
        /// own <c>&lt;un grenader&gt;</c> attribute right after <c>Weapon.create</c>. So two griffins
        /// holding the same <c>mercgr</c> row carry different numbers of rockets: <c>merc3</c> four
        /// (<c>grenader='4'</c>, <c>AllData.txt:460</c>) and <c>merc5</c> two (<c>grenader='2'</c>,
        /// <c>:491</c>). Seeding from <c>magazineSize</c> instead — which is what the constructor does —
        /// gave both the same count, because <c>mercgr</c> authors no <c>holder</c>.</para>
        ///
        /// <para><b>Ignored for a player-owned weapon and for a zero.</b> A player's throws come from
        /// the inventory (<c>WThrow.getAmmo()</c>'s other half), and a unit with no <c>grenader</c> has
        /// no throw weapon at all in the oracle — <c>UnitMerc.as:30</c> wraps the creation in
        /// <c>if(grenader &gt; 0)</c> — so a zero here must not be applied on top of the constructor's
        /// default and silently disarm a weapon that was correctly built.</para>
        /// </remarks>
        public void SetThrowCount(int count)
        {
            if (!_npcOwner) return;
            if (count <= 0) return;

            _kolAmmo = count;
        }

        /// <summary>
        /// Whether the owner is an NPC, i.e. which half of <c>WThrow.getAmmo()</c> applies.
        /// </summary>
        /// <remarks>
        /// <para><b>This is the port's <c>owner.player</c> test, and without it an enemy threw
        /// endlessly.</b> <see cref="ThrownAmmoRule.Decide"/> reads "no <c>IAmmoSource</c>" as the port's
        /// <i>training</i> mode — correct for the player, and the wrong question for an NPC, which has no
        /// inventory <i>by design</i> and is supposed to burn its own four-round counter
        /// (<c>WThrow.as:274-279</c>). <c>EnemyWeaponMount</c> passes <c>ammoSource: null</c>, so every
        /// enemy grenade thrower landed on <c>TrainingInfinite</c> and had unlimited ammunition —
        /// <c>raider9</c>, <c>merc</c>, <c>bossultra</c> and <c>bossdron</c>. <c>DecideForCounterOwner</c>
        /// existed for exactly this and had no caller.</para>
        /// </remarks>
        private readonly bool _npcOwner;

        /// <summary>
        /// Throws left on the NPC counter — AS3 <c>WThrow.kolAmmo</c>. <c>-1</c> for a player-owned
        /// weapon, whose ammo comes from the inventory and has no counter.
        ///
        /// <para>Read by <c>ArmedShooterBrain</c> because AS3 flips <c>attackerType</c> to 0 the moment the
        /// counter empties (<c>UnitRaider.as:1546-1549</c>): a raider that has thrown its four grenades
        /// stops being a thrower and charges.</para>
        /// </summary>
        public int RemainingThrows => _npcOwner ? _kolAmmo : -1;

        /// <summary>
        /// AS3 <c>_loc1_</c> — the weapon-skill multiplier WThrow reads in <c>shoot()</c>
        /// (<c>WThrow.as:130-138</c>) and again in <c>setTrass</c>. It scales the launch speed, the
        /// distance term and the deviation divisor, so it is a live read rather than a snapshot.
        /// 1 is the oracle's own value for a unit with no <c>Pers</c>.
        /// </summary>
        private float WeaponSkill => _statSource != null
            ? _statSource.WeaponSkillMultiplier(_def.skillLevel)
            : 1f;

        /// <summary>
        /// AS3 <c>owner.mazil</c> (<c>WThrow.as:139</c>) — the muzzle inaccuracy addend, in the
        /// deviation model's own units. For the player this is <c>Pers.mazilAdd</c>
        /// (<c>UnitPlayer.as:1182</c>), which is what <see cref="IWeaponStatSource.MazilAdd"/> carries;
        /// enemies supply their AI value through <c>EnemyWeaponStatSource</c>.
        /// </summary>
        private float Mazil => _statSource != null ? _statSource.MazilAdd : 0f;

        /// <summary>
        /// <c>Pers.allDamMult</c> — the base <c>Weapon.setPers</c> half of <c>damMult</c>
        /// (<c>Weapon.as:979</c>), which <c>WThrow.shoot</c> multiplies into both the impact and the
        /// blast (<c>WThrow.as:185-186</c>). WThrow does not override <c>setPers</c>, so the only
        /// other factor is <c>gunsDamMult</c> for skills 2/3/4 — a thrown weapon's skill is 5
        /// (explosives), so it never applies. 1 for a rig with no owner stats.
        /// </summary>
        private float AllDamMult => _statSource != null ? _statSource.AllDamMult : 1f;

        private readonly List<ShotPlan> _plans = new();

        // ── Constructor ───────────────────────────────────────────────────────

        public ThrownWeaponController(WeaponRuntimeState state, IWeaponStatSource statSource = null,
                                      IAmmoResolver ammoResolver = null,
                                      PFE.Core.Rng.IRngService rng = null,
                                      IAmmoSource ammoSource = null,
                                      bool npcOwner = false)
        {
            State         = state;
            _def          = state.Def;
            _statSource   = statSource;
            _ammoResolver = ammoResolver;
            _ammoSource   = ammoSource;
            _npcOwner     = npcOwner;
            _rng          = rng != null
                ? rng.GetStream(PFE.Core.Rng.RngStream.Combat)
                : new PFE.Core.Rng.PcgRngService().GetStream(PFE.Core.Rng.RngStream.Combat);
            _kolAmmo      = _def.magazineSize > 0 ? _def.magazineSize : DefaultKolAmmo;
        }

        // ── IWeaponController ─────────────────────────────────────────────────

        public void BeginAttack()
        {
            _attackHeld = true;
        }

        public void EndAttack() => _attackHeld = false;

        /// <summary>
        /// The reload key. For a radio weapon this is the detonator, not a reload — AS3's
        /// <c>UnitPlayer.as:2358</c> calls <c>currentWeapon.detonator()</c> from <c>keyReload</c>, and
        /// <c>WThrow.detonator()</c> (<c>:297-312</c>) activates every placed mine whose id matches.
        ///
        /// <para>The key is consumed: AS3 clears <c>ctr.keyReload</c> when <c>detonator()</c> returns
        /// true, so one press is one detonation. The port models that by emitting only on the
        /// <c>StartReload</c> edge — the input layer calls this on key-down, not every frame.</para>
        ///
        /// <para>A non-radio thrown weapon reloads nothing (<c>WThrow.reloadWeapon()</c> is empty), so
        /// this is a no-op for it.</para>
        /// </summary>
        public void StartReload()
        {
            if (!_def.radio) return;
            EmitDetonation();
        }

        public void Tick(float dt, Vector2 holdPoint, Vector2 hornPoint, Vector2 aimTarget)
        {
            ProcessedFlashFrame = false;
            _frameAccum += dt * SimClock.FramesPerSecond;
            int frames = Mathf.FloorToInt(_frameAccum);
            _frameAccum -= frames;

            for (int i = 0; i < frames; i++)
            {
                ProcessedFlashFrame = true;
                TickOneFlashFrame(holdPoint, aimTarget);
            }

            SyncCurrentAmmo();
            State.NotifyChanged();
        }

        private void SyncCurrentAmmo()
        {
            if (_npcOwner)
            {
                State.CurrentAmmo = Mathf.Max(0, _kolAmmo);
            }
            else if (_ammoSource != null)
            {
                State.CurrentAmmo = Mathf.Max(0, _ammoSource.GetAmmoCount(AmmoId));
            }
        }

        public IReadOnlyList<ShotPlan> FlushShotPlans()
        {
            if (_plans.Count == 0) return System.Array.Empty<ShotPlan>();
            var result = new List<ShotPlan>(_plans);
            _plans.Clear();
            return result;
        }

        public void Dispose() => State.Dispose();

        // ── Per-flash-frame ────────────────────────────────────────────────────

        private void TickOneFlashFrame(Vector2 holdPoint, Vector2 aimTarget)
        {
            _lastAimTarget = aimTarget;

            // Position — AS3 `Weapon.actions()` (Weapon.as:1076-1086), the same two arms the ranged
            // controller takes: `krep > 0` assigns `X/Y` outright (a rigid mount), the 1/5 easing is the
            // carried-weapon arm and therefore the player's. `rot2` differs with the arm as well — the
            // rigid one aims along the body's facing and lets only the elevation follow the cursor.
            float rot2;
            if (SnapToHoldPoint)
            {
                State.X = holdPoint.x;
                State.Y = holdPoint.y;
                rot2 = Mathf.Atan2(aimTarget.y - State.Y,
                                   Mathf.Abs(aimTarget.x - State.X) * (OwnerFacingSign >= 0f ? 1f : -1f));
            }
            else if (State.X == 0f && State.Y == 0f)
            {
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

            State.Rot   = rot2;
            State.Ready = true;

            if (_attackHeld)
                RunAttack();

            RunActions();

            State.IsShoot   = false;
            State.WasAttack = State.IsAttack;
            State.IsAttack  = false;
        }

        /// <summary>
        /// Mirrors the tail of <c>WThrow.attack()</c> (<c>WThrow.as:107-114</c>).
        /// </summary>
        private void RunAttack()
        {
            if (State.TAttack > 0) return;

            State.IsAttack = true;

            // Single-shot debounce (non-auto thrown weapons). AS3: `!param1 && !auto && t_auto > 0`
            // → t_auto = 3, no shot. The `param1` half is the "fired by a system, not by a click" flag;
            // its port equivalent is `State.AutomaticTrigger`, set for an NPC's weapon so a held
            // trigger is not locked out after one throw. See WeaponRuntimeState.AutomaticTrigger.
            //
            // NOTE: the oracle's third term, `!World.w.alicorn` (WThrow.as:73), is deliberately NOT
            // added here yet, because this branch is currently unreachable: the `if (State.TAttack > 0)
            // return;` above skips it for the whole throw window, by which time `TAuto` has decayed to
            // 0, and for `rapid <= 3` — the only cadence that could reach it — `IsAuto` is already
            // true. So a held trigger streams today regardless of the flag, and adding the term would
            // be inert code. Recorded rather than papered over; the term becomes necessary the moment
            // that early return is moved below the debounce, which is the real fix for WThrow parity.
            bool isAuto = _def.IsAuto;
            if (!isAuto && State.TAuto > 0 && !State.AutomaticTrigger)
            {
                State.TAuto = 3;
                return;
            }

            // AS3 `WThrow.attack()` (:78-106) runs its own skill gate after the debounce and before
            // the ammo check. A refused throw leaves t_attack untouched and consumes nothing.
            float skillConf = ResolveSkillConfidence(
                _def.weaponLevel, OwnerSkillTier, lvlNoUse: _def.throwTip > 0);
            if (skillConf <= 0f) return;

            // AS3 arms t_attack only when the ammo check passes; a failure leaves the weapon silent
            // rather than refusing outright.
            if (!ConsumeAmmo()) return;

            _skillConf = skillConf;
            State.TAttack = Mathf.RoundToInt(_def.rapid);
        }

        private void RunActions()
        {
            // Shoot trigger at t_attack == rapid (single pulse, not burst). AS3 `Weapon.as:1183`:
            // `if(this.dkol <= 0 && this.t_attack == this.rapid) this.shoot();`
            if (State.TAttack > 0 && State.TAttack == Mathf.RoundToInt(_def.rapid))
                Shoot();

            if (State.TAttack > 0) State.TAttack--;
            if (State.TRet    > 0) State.TRet--;
            if (State.TShoot  > 0) State.TShoot--;
            if (State.TAuto   > 0) State.TAuto--;
            else                    State.Pow = 0;

            if (State.TPrep > 0) State.TPrep--;
            else                  State.KolShoot = 0;
        }

        /// <summary>
        /// Mirrors <c>WThrow.shoot()</c> (<c>WThrow.as:127-220</c>).
        /// Mine placement (<c>throwTip == 1</c>) or arc throw (everything else).
        /// </summary>
        private void Shoot()
        {
            // ── The round this throw consumes ─────────────────────────────────
            // WThrow.shoot() calls setBullet(b) at :191, so the ammo's six fire-time terms reach the
            // shot. Read from ResolvedAmmoType so a debug ammo swap actually changes the throw.
            IAmmoStats ammo = _ammoResolver?.Resolve(State.ResolvedAmmoType);

            // WThrow.attack()'s own gate sets skillConf; it is 1 for a rig with no owner stats.
            float skillConf = _skillConf;

            bool isMinePlacement = _def.throwTip == 1;

            DamageContext damCtx = DamageContext.FromWeapon(
                _def, State.OwnerFaction,
                weaponSkillMultiplier: WeaponSkill,
                ammo: isMinePlacement ? null : ammo,
                // AS3 `WThrow.as:154-156` scales a placed mine's `damage1` only by the halved skill
                // factor (and `sapper` later), never by global/perk damage multipliers.
                ownerDamageMultiplier: isMinePlacement ? 1f : AllDamMult,
                ownerCritChance:     _statSource != null ? _statSource.CritCh : 0f,
                ownerCritMultiplier: _statSource != null ? _statSource.CritDamMult : (float?)null,
                ownerStats: isMinePlacement ? null : _statSource,
                perkFamily: isMinePlacement ? null : State.PerkFamily,
                thrownSkillConf: skillConf);

            // Per-instance `setLevel` factors — AS3 scales the thrown weapon's `damage` and
            // `damageExpl` (`UnitBossDron.as:96-97`, `UnitBossUltra.as:142`). The two fields are
            // separate because some callers scale both and some only one.
            if (!Mathf.Approximately(State.DamageScale, 1f))
            {
                damCtx = damCtx.WithScaledDamage(State.DamageScale, 1f);
            }

            if (!Mathf.Approximately(State.ExplosionDamageScale, 1f))
            {
                damCtx = damCtx.WithScaledExplosionDamage(State.ExplosionDamageScale);
            }

            ShotCues cues = new ShotCues(
                playShootSound:   !string.IsNullOrEmpty(_def.soundShoot),
                spawnShellCasing: false,
                spawnMuzzleFlash: false,
                // WThrow.shoot overrides Weapon.shoot without calling super, so it never calls makeNoise.
                makeNoise:        false,
                noiseRadius:      _def.noiseRadius / PpuScale,
                shineRadius:      0);

            Vector2 spawnPos = new Vector2(State.X, State.Y);

            if (_def.throwTip == 1)
            {
                // ── Mine placement (WThrow.as:142-174) ─────────────────────────
                // AS3 places the mine at the weapon's own (X, Y), arms it for reloadTime = 75 frames
                // (:157) and starts its countdown at `explTime * 0.3` (:155). The countdown source is
                // the SAME <char time> the fuse uses, which is why plan.FuseFrames is right for both.
                //
                // Not modelled here: the collision retry that drops the mine onto the thrower
                // (`setPos(owner.X, owner.Y)`) and then freezes it (`fixed = true`), and the
                // `pers.sapper` perk's damage bonus plus its EXPL/PLASMA immunity (:169-173).
                _plans.Add(new ShotPlan(
                    origin:        ShotOrigin.HoldPoint,
                    worldPosition: spawnPos,
                    angleRad:      0f,
                    kind:          ShotKind.Mine,
                    damage:        damCtx,
                    pelletIndex:   0,
                    totalPellets:  1,
                    cues:          cues,
                    fuseFrames:    _def.fuseFrames,
                    isMine:        true));
            }
            else
            {
                // ── Arc throw (WThrow.as:175-205) ──────────────────────────────
                float throwVelPx = GetVel(spawnPos, _lastAimTarget, WeaponSkill * skillConf);

                // AS3: `b.rot = rot + _loc2_ + getRot(_loc3_, _loc4_, b.vel)` (:180), where _loc2_ is
                // the random deviation below and getRot compensates for the launch arc. Note the
                // order — getRot reads the ALREADY-computed b.vel, not the raw speed.
                float angle = State.Rot
                            + CalculateDeviation()
                            + GetRot(spawnPos, _lastAimTarget, throwVelPx);

                // px/frame → units/s. The one conversion, in one place.
                float throwVel = throwVelPx / PpuScale * SimClock.FramesPerSecond;

                _plans.Add(new ShotPlan(
                    origin:        ShotOrigin.ThrowPoint,
                    worldPosition: spawnPos,
                    angleRad:      angle,
                    kind:          ShotKind.ThrownObject,
                    damage:        damCtx,
                    pelletIndex:   0,
                    totalPellets:  1,
                    cues:          cues,
                    throwVelocity: new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * throwVel,
                    fuseFrames:    _def.fuseFrames,
                    isMine:        false,
                    // throwTip == 2 sets `lip` (WThrow.as:193): the object latches on its first tile
                    // contact instead of bouncing.
                    sticky:        _def.throwTip == 2));
            }

            // ── Post-shot state (WThrow.as:206-218) ────────────────────────────
            // NOTE: no durability charge. WThrow.shoot() OVERRIDES the base shoot() and never calls
            // super, and the only `hp -=` in Weapon.as is :1598 INSIDE that base method — so a thrown
            // weapon never wears out in AS3. The port used to subtract 1 per throw, which is an
            // invention; it is gone.
            //
            // NOTE: no `t_shoot` either. The port used to set `TShoot = 3` here, but AS3 never arms
            // it for a thrown weapon, on two independent grounds:
            //   1. WThrow's constructor sets `animated = false` outright (WThrow.as:39) — not
            //      conditionally like WMagic — and `t_shoot = 3` lives behind
            //      `if(this.animated && this.t_shoot <= 1)` (Weapon.as:1600).
            //   2. That line is inside `Weapon.shoot()`, and `WThrow.shoot()` (WThrow.as:127-220)
            //      never calls `super.shoot()` — its only `super` calls are the constructor,
            //      animate() and setNull().
            // So `t_shoot` stays 0 for the whole life of a thrown weapon. Arming it made the
            // presenter's shoot branch (which runs before its prep branch and needs
            // `shootFrameStart >= 0`) a candidate for a weapon whose vis is a single held frame.
            // AS3 keeps WThrow's vis on frame 1: `vis.gotoAndStop(1)` in the constructor.
            State.TAuto   = 3;
            State.NoteShot();
            _skillConf = 1f;
        }

        /// <summary>
        /// Emit a radio detonation signal.
        /// ProjectileSpawner detects FuseFrames==0 &amp;&amp; IsMine==false and calls
        /// <c>MineObject.DetonateAll</c>.
        /// AS3: <c>WThrow.detonator()</c> iterates <c>loc.units</c> and calls <c>activate()</c> on
        /// every <c>Mine</c> whose id matches.
        /// </summary>
        private void EmitDetonation()
        {
            _plans.Add(new ShotPlan(
                origin:        ShotOrigin.HoldPoint,
                worldPosition: new Vector2(State.X, State.Y),
                angleRad:      0f,
                kind:          ShotKind.Mine,
                // A SIGNAL, not a damage carrier: the spawner reads FuseFrames==0 to call
                // `MineObject.DetonateAll`, and each already-placed mine detonates with the context
                // it was given at placement time (the throw path above, owner stats included). So
                // the defaults here are inert on purpose — do not "fix" them by passing owner stats,
                // that would put a second, differently-scaled context on a shot that deals no damage.
                damage:        DamageContext.FromWeapon(_def, State.OwnerFaction),
                pelletIndex:   0,
                totalPellets:  1,
                cues:          ShotCues.None,
                fuseFrames:    0,      // 0 = detonation signal, not new placement
                isMine:        false));
        }

        // ── Throw velocity (WThrow.getVel / getRot) ────────────────────────────

        /// <summary>
        /// AS3 <c>WThrow.getVel()</c> (<c>WThrow.as:117-120</c>):
        /// <code>
        /// Math.min(speed * param3,
        ///          Math.sqrt(param1*param1 + param2*param2) / 10 * param3 - param2 / 10 * param3)
        /// </code>
        /// where <c>param1</c>/<c>param2</c> are the cursor offset in <b>Flash pixels</b> and
        /// <c>param3</c> is <c>weaponSkill * skillConf</c>.
        ///
        /// <para><b>The vertical term is y-up, so its sign is flipped.</b> AS3 writes
        /// <c>- param2 / 10 * param3</c> with <c>param2 = celY - Y</c> in <b>y-down</b> space, i.e.
        /// positive when the target is <i>below</i> the thrower: the oracle throws harder at a target
        /// above and softer at one below. Unity's <c>dYpx</c> is that quantity negated, so the term
        /// must be <c>+ dYpx / 10</c>. Transcribing the minus was the owner-reported "raiders drop
        /// grenades at their own feet": with the inverted sign a target <i>above</i> shrinks the launch
        /// speed instead of raising it, and at a steep angle the term collapses towards zero.</para>
        ///
        /// <para><b>There is no lower clamp, and adding one changes the game.</b> AS3's
        /// <c>(dist - dy_down) / 10</c> can never be negative — <c>dist &gt;= |dy|</c> — so the oracle
        /// never throws backwards; it only throws slowly. The port used to wrap the result in
        /// <c>Mathf.Max(1f, …)</c>, which hid the inverted sign for shallow angles and turned every
        /// steep one into a 1 px/frame nudge. The clamp is gone and the sign is now correct.</para>
        /// </summary>
        private float GetVel(Vector2 spawnPos, Vector2 aimTarget, float skill)
        {
            float dXpx = (aimTarget.x - spawnPos.x) * PpuScale;
            float dYpx = (aimTarget.y - spawnPos.y) * PpuScale;

            float distTerm = Mathf.Sqrt(dXpx * dXpx + dYpx * dYpx) / 10f * skill
                           + dYpx / 10f * skill;

            return Mathf.Min(_def.projectileSpeed * skill, distTerm);
        }

        /// <summary>
        /// AS3 <c>WThrow.getRot()</c> (<c>WThrow.as:122-125</c>):
        /// <c>-param1 / (param3 + 0.0001) / 100</c> — the launch-angle correction that makes a flat
        /// throw arc. <c>param3</c> is the velocity <see cref="GetVel"/> just returned, in px/frame.
        ///
        /// <para><b>The sign is flipped here, and that is the port's fix, not a transcription error.</b>
        /// Flash's rotation is clockwise-positive with y running <i>down</i>, so AS3's leading minus
        /// tilts the launch <b>upward</b> — the further the target, the higher the lob, which is the
        /// whole point of the correction. Unity's angle is counter-clockwise with y running <i>up</i>,
        /// so the same numeric value tilts the throw <i>downward</i>: every ported throw was aimed into
        /// the floor at <c>dx / vel / 100</c> radians (≈20° at a 700 px range with a 20 px/frame
        /// grenade). That is the owner-reported "grenades land under the thrower while the original
        /// threw them at the player".</para>
        /// </summary>
        private float GetRot(Vector2 spawnPos, Vector2 aimTarget, float velPx)
        {
            float dXpx = (aimTarget.x - spawnPos.x) * PpuScale;
            return dXpx / (velPx + 0.0001f) / 100f;
        }

        /// <summary>
        /// AS3 <c>WThrow.shoot():139</c>:
        /// <code>
        /// (Math.random() - 0.5) * (deviation / (_loc1_ + 0.01) + owner.mazil) * 3.1415 / 180
        /// </code>
        ///
        /// <para><b>This was entirely absent</b> — every throw in the port flew at the exact aim
        /// angle. Note the shape differs from the ranged twin (<c>Weapon.as:1460</c>): WThrow has no
        /// <c>breaking</c> term, no <c>skillConf</c> divisor and no <c>devMult</c>. Only <c>mercgr</c>
        /// and <c>drongr</c> carry a non-zero <c>phis@deviation</c> (5), so this is small in magnitude
        /// but it is the oracle's whole spread model for the family.</para>
        ///
        /// <para>The <c>3.1415 / 180</c> is the oracle's own literal, not a rounded
        /// <c>Mathf.Deg2Rad</c> — reproduced so the angles match.</para>
        /// </summary>
        private float CalculateDeviation()
        {
            float spread = _def.deviation / (WeaponSkill + 0.01f) + Mazil;
            return (_rng.NextFloat() - 0.5f) * spread * 3.1415f / 180f;
        }

        // ── Ammo ──────────────────────────────────────────────────────────────

        /// <summary>
        /// The inventory item a throw consumes — AS3 <c>WThrow.as:42</c>, <c>ammo = id;</c>. See
        /// <see cref="ThrownAmmoRule.AmmoIdFor"/> for why an empty <c>ammoType</c> must not be used
        /// as-is.
        /// </summary>
        private string AmmoId => ThrownAmmoRule.AmmoIdFor(State.ResolvedAmmoType, _def.weaponId);

        /// <summary>
        /// AS3 <c>WThrow.getAmmo()</c> (<c>WThrow.as:268-280</c>). The decision itself is
        /// <see cref="ThrownAmmoRule"/>, which is Unity-free so the offline wall can pin it; this method
        /// only performs the side effect.
        ///
        /// <para><b>The two halves are selected by the owner, not by "is an ammo source wired".</b>
        /// <c>owner.player</c> decides which branch AS3 runs, and the port's stand-in for that flag is
        /// <see cref="_npcOwner"/> — not the presence of an <see cref="IAmmoSource"/>, which is the
        /// port's separate <i>training mode</i> concept. Reading the counter for the player capped a
        /// session at four throws ("quickly press fire, it throws like 5 and then I can't throw grenades
        /// again"); reading training mode for an NPC gave every enemy grenade thrower unlimited
        /// ammunition. Both are the same collapsed distinction.</para>
        /// </summary>
        private bool ConsumeAmmo()
        {
            if (_npcOwner)
            {
                // AS3's non-player branch (WThrow.as:274-279). No inventory is consulted at all: an NPC
                // has none, which is why this is not `Decide(hasAmmoSource: false, …)` — that spelling is
                // the port's training mode and returns TrainingInfinite.
                ThrownAmmoRule.Outcome counterOutcome = ThrownAmmoRule.DecideForCounterOwner(_kolAmmo);
                if (counterOutcome == ThrownAmmoRule.Outcome.ConsumeCounter)
                {
                    _kolAmmo--;
                    return true;
                }
                return false;
            }

            ThrownAmmoRule.Outcome outcome = ThrownAmmoRule.Decide(
                hasAmmoSource:   _ammoSource != null,
                inventoryRounds: _ammoSource != null ? _ammoSource.GetAmmoCount(AmmoId) : 0,
                kolAmmo:         _kolAmmo);

            switch (outcome)
            {
                case ThrownAmmoRule.Outcome.ConsumeInventory:
                    return _ammoSource.ConsumeAmmo(AmmoId, 1) >= 1;

                case ThrownAmmoRule.Outcome.ConsumeCounter:
                    _kolAmmo--;
                    return true;

                case ThrownAmmoRule.Outcome.TrainingInfinite:
                    return true;

                default:
                    return false;
            }
        }
    }
}
