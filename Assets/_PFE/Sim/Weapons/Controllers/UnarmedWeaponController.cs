using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Systems.Combat;

namespace PFE.Systems.Weapons.Controllers
{
    /// <summary>
    /// The player's bare-hoof strikes — AS3 <c>WKick</c> (<c>weapon/WKick.as</c>), the weapon
    /// <c>UnitPlayer</c> builds directly as <c>new WKick(this,"punch")</c> (<c>:431</c>) and keeps
    /// alongside whatever is in hand.
    ///
    /// <para><b>Two strikes, one flag.</b> <c>kick = ctr.keyRun</c> (<c>UnitPlayer.as:2379</c>) picks
    /// between the front hoof strike and the back kick. Everything that differs between them —
    /// reach (60 vs 70 px), height lines (five vs two), damage (×1 vs ×2), knock (×1 vs ×1.5), the
    /// tile budget (the weapon's 4 vs <c>Pers.kickDestroy</c> 30) and the sound — is in
    /// <see cref="HoofStrikeRules"/>, which is Unity-free and fixture-pinned. This class is wiring:
    /// when to fire, where the body is, and what to do with the answer.</para>
    ///
    /// <para><b>What this class used to be, and why that was wrong twice.</b> It modelled
    /// <c>WPunch</c> — the <i>scorpion</i> punch — instead: it aimed the strike at the cursor, fired
    /// at <c>rapid-5</c>, and detected the "back hit" from the aim being opposite the facing. Three
    /// separate divergences, and the third is the interesting one: <c>WPunch</c>'s back-hit branch is
    /// gated on <c>WPunch.zadok</c>, a field that is <b>declared and read but never assigned anywhere
    /// in the oracle</b>, so it is dead code. The live rule is <c>WKick</c>'s run key. The port had
    /// therefore implemented the branch that never runs and omitted the one that does — and because
    /// the two look alike from the outside ("a stronger strike when you are facing away"), a
    /// structural review could not tell them apart.</para>
    ///
    /// <para><b>The strike is a fixed horizontal sweep, not an aimed segment.</b> <c>WKick</c> never
    /// reads <c>celX</c>/<c>celY</c>: it binds <c>bindMove</c> lines at fixed heights in front of (or
    /// behind) the body, and the bullet walks them. The cursor only decides which way the body faces,
    /// via <c>storona</c>. Aiming the hit volume at the cursor — what this class did — made a
    /// down-right cursor punch the floor.</para>
    ///
    /// <para><b>Delivery.</b> One <see cref="ShotKind.MeleeSweep"/> plan per strike carries the damage
    /// context to <see cref="IMeleeHitVolume"/> (the same seam <c>MeleeWeaponController</c> uses), and
    /// on the single fire frame the controller opens the volume, binds every line through
    /// <c>BindMove</c> in oracle order, and closes it again. That mirrors AS3 <c>WKick.actions()</c>
    /// (<c>WKick.as:71-104</c>): all <c>bindMove</c> calls execute in one pass, and
    /// <c>Bullet.bindMove</c> (<c>Bullet.as:280-309</c>) calls <c>run()</c> immediately for each line
    /// rather than spreading them across later frames. Nothing here becomes a projectile:
    /// <c>ProjectileSpawner</c> ignores <c>MeleeSweep</c>.</para>
    ///
    /// <para><b>Owner multipliers (WKick.as:47-54, :69).</b> WIRED: <c>punchDamMult</c> scales both
    /// <c>b.damage</c> and <c>b.otbros</c>; <c>kickDestroy</c> replaces the weapon's <c>destroy</c> on
    /// the kick; the stun proc (<c>dopEffect = "stun"</c>, <c>dopCh = punchDamMult - 1</c>,
    /// <c>dopDamage = 30/60</c>) is stamped onto the damage context and consumed by
    /// <c>DamageSystem.ApplyOnHitEffects</c> → <c>OnHitEffectProducers.ApplyWeaponDop</c>; and
    /// <c>b.retDam = true</c> (<c>WKick.as:39</c>) is carried on the context for a <c>retDamage</c>
    /// target's contact retaliation (<c>Unit.as:4081-4084</c>).</para>
    /// </summary>
    public sealed class UnarmedWeaponController : IWeaponController
    {
        // ── Constants ─────────────────────────────────────────────────────────

        /// <summary>100 px = 1 unit, the project's own scale (see <c>TileQueryConstants</c>). Kept
        /// local because this assembly must not reach into the map's query layer for one constant.</summary>
        private const float PpuScale = 100f;

        // ── State ─────────────────────────────────────────────────────────────

        public WeaponRuntimeState State { get; }
        public Action<string> Log { get; set; }
        private readonly IWeaponStats _def;

        /// <summary>
        /// True when the most recent <see cref="Tick"/> actually ran at least one flash frame.
        /// Mirrors <see cref="ThrownWeaponController.ProcessedFlashFrame"/>: a <c>FixedUpdate</c> at
        /// 50 Hz against the 30 Hz flash cadence can process zero frames, and the caller must not
        /// clear its pending press on a tick the weapon never saw.
        /// </summary>
        public bool ProcessedFlashFrame { get; private set; }

        /// <summary>
        /// True while a strike is still in flight — AS3 <c>t_work &gt; 0</c> / <c>t_attack &gt; 0</c>.
        /// The sweep itself completes synchronously on the fire frame, so the timer is the whole busy
        /// window. A fresh press must be refused rather than queued: the oracle's <c>keyPunch</c> arm
        /// requires <c>t_work == 0</c>.
        /// </summary>
        public bool IsBusy => State.TAttack > 0;

        private float _frameAccum;
        private bool  _attackHeld;
        private Vector2 _lastAimTarget;
        private Vector2 _lastHoldPoint;

        /// <summary>
        /// <c>owner.storona</c> — +1 right, −1 left. Taken from <see cref="Owner"/> when the caller
        /// supplies a body (production always does); the aim-based fallback is the port's old
        /// approximation and only exists so a test with no unit still works.
        /// </summary>
        private float _storona = 1f;

        private readonly List<ShotPlan> _plans = new();

        // ── The strike in flight ──────────────────────────────────────────────

        /// <summary><c>WKick.kick</c>, latched at attack start — AS3 assigns it immediately before
        /// <c>attack()</c> (<c>UnitPlayer.as:2379-2380</c>), so a mid-swing key change cannot move the
        /// hit volume out from under the animation.</summary>
        private bool _kick;

        /// <summary>The AS3 sound id of the strike that just fired, or null. Read once by the caller.</summary>
        private string _pendingSound;

        /// <summary>
        /// True only between the synchronous open and close of a strike window inside <see cref="Shoot"/>.
        /// Used by <see cref="Dispose"/> to close the volume defensively if disposal ever lands mid-strike.
        /// </summary>
        private bool _volumeOpen;

        // ── Owner inputs ──────────────────────────────────────────────────────

        /// <summary>
        /// <c>WKick.kick</c> — the run key, set by the caller immediately before
        /// <see cref="BeginAttack"/>. Shift in AS3 (<c>inter/Ctr.as:23</c>).
        ///
        /// <para><b>This is the whole difference between the two attacks.</b> It is not the cursor, and
        /// it is not "am I facing away": holding run while striking throws the back hooves.</para>
        /// </summary>
        public bool Kick { get; set; }

        /// <summary>
        /// The body the strike is thrown from: <c>owner.X</c>, <c>owner.Y</c> (feet) and
        /// <c>owner.storona</c>. Set per tick by the caller, like <c>MeleeWeaponController.Owner</c>.
        ///
        /// <para>Null falls back to the hold point and the aim, which is what this controller did
        /// before the seam existed — and it is wrong by a body height, because the hold point sits at
        /// chest level while every line is measured from the feet.</para>
        /// </summary>
        public HoofOwnerFrame? Owner { get; set; }

        /// <summary>
        /// The sweep surface. <c>MeleeHitVolume</c> in production; a recording stub in tests.
        ///
        /// <para>Optional: with no volume the strike still consumes its cooldown, still plays its
        /// sound and still emits its plan — it simply cannot hit anything. That is the state the whole
        /// unarmed path was in before this seam: the plan was emitted and nothing read it, so a punch
        /// had never dealt damage or broken a tile.</para>
        /// </summary>
        public IMeleeHitVolume HitVolume { get; set; }

        /// <summary>
        /// The oracle's tile query, for the "is there a low obstacle in front of me?" probe
        /// (<c>WKick.as:60-65</c>). Takes a <b>world</b> point; returns whether a tile is there and its
        /// <c>thre</c>.
        ///
        /// <para>Null means "no tiles in this world" — the probe then reports false, which is the
        /// oracle's own answer when <c>getAbsTile</c> returns null. It is <i>not</i> the same as
        /// "no obstacle": a wall the strike should have cleared over would be missed, so production
        /// must supply this.</para>
        /// </summary>
        public Func<Vector2, HoofTileProbe> ProbeTile { get; set; }

        // ── Owner stats ───────────────────────────────────────────────────────

        /// <summary>
        /// The wielder's RPG multipliers, or null for a weapon with no owner (an enemy, or a test).
        ///
        /// <para>AS3 reads these straight off <c>World.w.pers</c> inside <c>WKick.actions()</c>
        /// (<c>WKick.as:47-54,69</c>) rather than copying them in <c>setPers</c> — the punch/kick
        /// family is the one weapon type that reaches into <c>Pers</c> at fire time. The port holds a
        /// live reference for the same reason the ranged controller does.</para>
        /// </summary>
        private readonly IWeaponStatSource _statSource;

        /// <summary><c>Pers.punchDamMult</c> (<c>WKick.as:47-48</c>), 1 when there is no owner.</summary>
        private float PunchDamMult => _statSource != null ? _statSource.PunchDamMult : 1f;

        /// <summary>
        /// <c>Pers.kickDestroy</c> (<c>WKick.as:69</c>) — the tile damage a <b>kick</b> carries, in
        /// place of the weapon's own <c>destroy</c>. Only read on the kick branch, which is the whole
        /// reason a bare kick can break a wall the punch only dents: the punch uses the row's
        /// <c>destroy='4'</c> (<c>AllData.as:26</c>), the kick uses <c>Pers</c>' 30
        /// (<c>Pers.as:335</c>) — and a perk can raise it to 80 (<c>powerkick</c>, <c>AllData.as:5785</c>).
        /// </summary>
        private float KickDestroy => _statSource != null ? _statSource.KickDestroy : 0f;

        // ── Constructor ───────────────────────────────────────────────────────

        public UnarmedWeaponController(WeaponRuntimeState state, IWeaponStatSource statSource = null)
        {
            State       = state;
            _def        = state.Def;
            _statSource = statSource;
        }

        // ── IWeaponController ─────────────────────────────────────────────────

        public void BeginAttack() => _attackHeld = true;

        public void EndAttack() => _attackHeld = false;
        public void StartReload() { }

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

            State.NotifyChanged();
        }

        public IReadOnlyList<ShotPlan> FlushShotPlans()
        {
            if (_plans.Count == 0) return System.Array.Empty<ShotPlan>();
            var result = new List<ShotPlan>(_plans);
            _plans.Clear();
            return result;
        }

        public void Dispose()
        {
            if (_volumeOpen)
            {
                _volumeOpen = false;
                HitVolume?.SetActive(false);
            }

            State.Dispose();
        }

        /// <summary>
        /// The AS3 sound id of the strike that fired this tick — <c>m_big</c> for the kick,
        /// <c>m_med</c> for the punch (<c>WKick.as:81</c>, <c>:105</c>) — or null. Cleared on read so a
        /// caller that ticks twice in one frame cannot play it twice.
        ///
        /// <para>Played here rather than through <c>ShotCues</c> because the cue carries a bool and the
        /// id comes from the weapon's row: <c>punch</c> authors no <c>&lt;snd shoot&gt;</c>, and the
        /// oracle's two strike sounds are hard-coded at the call site, not data.</para>
        /// </summary>
        public string ConsumeStrikeSound()
        {
            string s = _pendingSound;
            _pendingSound = null;
            return s;
        }

        // ── Per-flash-frame ────────────────────────────────────────────────────

        private void TickOneFlashFrame(Vector2 holdPoint, Vector2 aimTarget)
        {
            _lastAimTarget = aimTarget;
            _lastHoldPoint = holdPoint;

            // AS3 `WKick.actions():30-32` — X/Y/storona are refreshed from the owner every frame.
            _storona = Owner.HasValue
                ? Owner.Value.Storona
                : (aimTarget.x >= holdPoint.x ? 1f : -1f);

            // Unarmed: no world position tracking — position follows owner.
            State.X = holdPoint.x;
            State.Y = holdPoint.y;
            State.Rot   = Mathf.Atan2(aimTarget.y - holdPoint.y, aimTarget.x - holdPoint.x);
            State.Ready = true;

            // ── attack() ─────────────────────────────────────────────────────
            if (_attackHeld && State.TAttack <= 0)
                RunAttack();

            // ── actions() ────────────────────────────────────────────────────
            RunActions();

            State.IsShoot   = false;
            State.WasAttack = State.IsAttack;
            State.IsAttack  = false;
        }

        // ── attack() ─────────────────────────────────────────────────────────

        /// <summary>
        /// <c>WKick.attack()</c> (<c>:110-117</c>): sets <c>t_attack = rapid</c> unconditionally.
        /// </summary>
        private void RunAttack()
        {
            // No `t_auto` click debounce here: AS3 `WKick.attack()` (`WKick.as:110-117`) sets
            // `t_attack = rapid` unconditionally when `t_attack <= 0`. The base `Weapon.attack()`
            // debounce does not run — WKick overrides the method and never calls super — so a fresh
            // strike must not be swallowed just because `State.TAuto` happens to be positive.

            // AS3 `UnitPlayer.as:2379` assigns `kick` immediately before `attack()`, so the mode is
            // fixed for the whole swing even if the run key is released mid-animation.
            _kick = Kick;

            State.TAttack  = Mathf.RoundToInt(_def.rapid);
            State.IsAttack = true;
            State.KolShoot++;
            State.TShoot = 3;
        }

        // ── actions() ────────────────────────────────────────────────────────

        private void RunActions()
        {
            // AS3 `WKick.actions():33-37` decrements FIRST and then tests the decremented value
            // (`if(t_attack > 0) --t_attack;` … `if(t_attack == rapid - 8)`). The port tested before
            // decrementing, which fired one frame late — the same off-by-one MeleeWeaponController
            // had (WClub.as:495 is the last statement of its block).
            if (State.TAttack > 0) State.TAttack--;

            if (State.TAttack == Mathf.RoundToInt(_def.rapid) - HoofStrikeRules.FireFrameOffset)
                Shoot();

            if (State.TRet   > 0) State.TRet--;
            if (State.TShoot > 0) State.TShoot--;
            if (State.TAuto  > 0) State.TAuto--;
            else                  State.Pow = 0;

            State.RotUp = 0f;  // No recoil lift on unarmed.
        }

        // ── shoot() ──────────────────────────────────────────────────────────

        /// <summary>
        /// <c>WKick.actions()</c>'s fire block (<c>:37-107</c>): probe for a low obstacle, pick the
        /// branch, arm the volume and publish the damage.
        /// </summary>
        private void Shoot()
        {
            float bodyX  = Owner.HasValue ? Owner.Value.X          : _lastHoldPoint.x;
            float feetY  = Owner.HasValue ? Owner.Value.FeetWorldY : _lastHoldPoint.y;

            // The side the strike lands on: the kick is mirrored (`WKick.as:59`).
            float strikeSign = _kick ? -_storona : _storona;

            // ── The probe (WKick.as:60-65 for the kick, :85-90 for the punch) ────────────────
            // Both branches probe at 60 px even though the kick sweeps to 70 — `:60-61` is inside the
            // kick branch and still says 60.
            bool overLowTile = false;
            if (ProbeTile != null)
            {
                float probeX = bodyX + strikeSign * HoofStrikeRules.PunchReachPx / PpuScale;

                HoofTileProbe lower = ProbeTile(new Vector2(
                    probeX, feetY + HoofStrikeRules.LowLinePx / PpuScale));
                HoofTileProbe upper = ProbeTile(new Vector2(
                    probeX, feetY + HoofStrikeRules.HighLinePx / PpuScale));

                overLowTile = HoofStrikeRules.OverLowTile(
                    lower.Exists, upper.Exists, lower.Threshold, upper.Threshold);
            }

            // ── The path ────────────────────────────────────────────────────────────────────
            // Handed a zero origin: the rules return feet-relative pixels, and the bind loop adds the
            // body back. Same arithmetic the oracle does with absolute X/Y, one conversion less.
            HoofSegment[] segments = HoofStrikeRules.Segments(
                _kick, overLowTile, x: 0f, feetY: 0f, storona: _storona);

            // ── Damage (WKick.as:47-49, :66-70) ─────────────────────────────────────────────
            // AS3 stamps the two hit procs on the bullet at fire time, like any weapon.
            DamageContext baseDmg = DamageContext.FromWeapon(
                _def, State.OwnerFaction,
                critInvisChance: _statSource != null ? _statSource.CritInvis : 0f,
                desintegrChance: _statSource != null ? _statSource.Desintegr : 0f,
                // `b.critCh = weapon.critCh + owner.critCh + critchAdd` (Weapon.setBullet:1696-1698) —
                // WKick builds its bullet in the constructor through setBullet, so the hoof carries
                // the owner's crit chance like any other shot. NO `ownerDamageMultiplier` here: WKick
                // assigns `b.damage = damage * pers.punchDamMult` (WKick.as:47) straight from the
                // row, never through `resultDamage`, so `damMult`/allDamMult does not apply to a hoof.
                //
                // For the same reason NO `perkFamily` is passed, and that is deliberate rather than an
                // oversight: every perk stat FromWeapon would fold — `Dam`, `Det`, `Pier`, `Knock` —
                // is consumed by `resultDamage`/`setBullet` arithmetic the kick path never runs. Only
                // `Critch` would legitimately apply, and the `punch` row carries no `@perk`
                // (AllData.as:25), so there is no family to lose. Passing one would ADD a phantom
                // `Det` to a kick.
                ownerCritChance:     _statSource != null ? _statSource.CritCh : 0f,
                ownerCritMultiplier: _statSource != null ? _statSource.CritDamMult : (float?)null,
                // WKick.as:39 / WPunch.as:63 — the bare-hoof bullet is the one that carries retDam.
                retDam:              true);

            // `punchDamMult` scales BOTH damage and knockback (unlike melee, where the knock has no
            // stat term at all — WClub.as:594).
            float punchMult = PunchDamMult;

            float damageScale    = (_kick ? HoofStrikeRules.KickDamageScale      : 1f) * punchMult;
            float knockbackScale = (_kick ? HoofStrikeRules.KickKnockbackScale   : 1f) * punchMult;

            // `b.knockx = storona; b.knocky = -0.1` (:43, :66) — almost flat, and in AS3's Y-down
            // space −0.1 is UP, hence the negation for Unity.
            Vector2 knockDir = new Vector2(strikeSign, -HoofStrikeRules.KnockY);

            DamageContext dmgCtx = baseDmg.WithScaledDamage(damageScale, knockbackScale, knockDir);

            // `b.destroy = World.w.pers.kickDestroy` on the kick only (:69), gated on `owner.player` in
            // the oracle — which is "there is a Pers" here. The punch keeps the row's own destroy (4).
            if (_kick && _statSource != null)
                dmgCtx = dmgCtx.WithDestroyTiles(KickDestroy);

            // `b.retDam = true` (WKick.as:39) — carried on the shot so a `retDamage` target hits back
            // (Unit.as:4081-4084).
            dmgCtx = dmgCtx.WithRetDam(true);

            // AS3 `WKick.as:52-56, 70` — `if(punchDamMult > 1) { dopCh = punchDamMult - 1;
            // dopDamage = 30; }`, with the kick overwriting `dopDamage = 60`. Below 1 the oracle leaves
            // `dopCh` at its constructor value of 0 (WKick.as:19), so no effect is stamped.
            float stunChance = HoofStrikeRules.StunChance(punchMult);
            dmgCtx = stunChance > 0f
                ? dmgCtx.WithDop("stun", stunChance, HoofStrikeRules.StunDamage(_kick))
                : dmgCtx.WithDop(null, 0f, 0f);

            // ── Arm the volume ──────────────────────────────────────────────────────────────
            // AS3 sets `b.tilehit = false`, `b.off = false` and `b.parr = null` here; the port's
            // equivalents are cleared by SetActive(true) (see MeleeHitVolume).
            //
            // The PAYLOAD goes on before the window opens, and that order is the fix for "the kick
            // cannot break anything". The controller sweeps every line inside this same tick, while
            // PlayerWeaponLoadout only forwards a plan's damage at the END of that tick — so before
            // this line existed the first line of every strike swept with the *previous* strike's
            // payload, and the first strike of a run swept with none at all
            // (SweepTilesForImpact returns early on `!_hasDamageContext`). For the back kick that
            // first line is the low one, the only line that can reach a wall, so a kick after a punch
            // spent its one tile hit on the punch's destroy=4 instead of Pers.kickDestroy=30, and the
            // opening kick of a run did nothing at all. The loadout's forward is now a second,
            // identical write for the melee volume; the hooves use their own dedicated volume.
            HitVolume?.SetDamageContext(dmgCtx);
            HitVolume?.SetActive(true);
            _volumeOpen = true;

            // ── The sweep (WKick.as:71-104) ─────────────────────────────────────────────────
            // All lines are bound in oracle order on this single fire frame. AS3's `bindMove`
            // (Bullet.as:280-309) calls `run()` synchronously for each line's sub-steps, so nothing
            // is deferred to later frames; MeleeHitVolume resolves both tiles and units immediately.
            for (int i = 0; i < segments.Length; i++)
            {
                HoofSegment seg = segments[i];

                // Feet-relative px → world units. `FromY` is `-height` (AS3 writes `Y - h` with Y
                // down), so subtracting it moves the line UP in Unity.
                Vector2 from = new Vector2(bodyX + seg.FromX / PpuScale, feetY - seg.FromY / PpuScale);
                Vector2 to   = new Vector2(bodyX + seg.ToX   / PpuScale, feetY - seg.ToY   / PpuScale);

                HitVolume?.BindMove(from, to);
            }

            _volumeOpen = false;
            HitVolume?.SetActive(false);

            // ── Publish ─────────────────────────────────────────────────────────────────────
            // The plan keeps the damage context visible to the loadout and observers, the same way a
            // club's does. WorldPosition is the far end of the first line — where the hooves are at
            // the moment of impact, used by impact effects and the debug overlay.
            HoofSegment first = segments[0];
            Vector2 impactPos = new Vector2(
                bodyX + first.FromX / PpuScale,
                feetY - first.FromY / PpuScale);

            _plans.Add(new ShotPlan(
                origin:        ShotOrigin.HoldPoint,
                worldPosition: impactPos,
                angleRad:      strikeSign >= 0f ? 0f : Mathf.PI,
                kind:          ShotKind.MeleeSweep,
                damage:        dmgCtx,
                pelletIndex:   0,
                totalPellets:  1,
                cues:          new ShotCues(
                                   playShootSound:   false,   // the oracle's cue is hard-coded, see ConsumeStrikeSound
                                   spawnShellCasing: false,
                                   spawnMuzzleFlash: false,
                                   // AS3 hoof noise (Unit.crash → makeNoise(weap.noise, true)) fires only
                                   // on a tile/door impact, never on an empty swing; MeleeHitVolume emits it.
                                   makeNoise:        false,
                                   noiseRadius:      _def.noiseRadius / PpuScale,
                                   shineRadius:      0),
                meleePrevTip:  impactPos,
                meleeCurrTip:  impactPos));

            _pendingSound = _kick ? HoofStrikeRules.KickSound : HoofStrikeRules.PunchSound;
            State.NoteShot();
        }
    }

    /// <summary>
    /// The scorpion's punch — AS3 <c>WPunch</c> (<c>weapon/WPunch.as</c>), mounted by
    /// <c>UnitMonstrik</c> for <c>scorp1</c>/<c>scorp2</c>/<c>scorp3</c> (<c>:45-65</c>) as
    /// <c>new WPunch(this, "scorppunch" | "scorp2punch" | "scorp3punch")</c>.
    ///
    /// <para><b>It emits a real <c>Bullet</c>.</b> <c>WPunch.actions()</c> calls the inherited
    /// <c>Weapon.shoot()</c> on the <c>rapid - 5</c> frame (<c>WPunch.as:28</c>), then stamps the
    /// bullet with <c>liv = 5</c> (<c>:46</c>), <c>probiv = 1</c> (<c>:62</c>) and plays
    /// <c>"m_med"</c> (<c>:60</c>). Those four facts are carried on the emitted
    /// <see cref="ShotPlan"/>; the projectile pipeline applies them.</para>
    ///
    /// <para><b>No click debounce.</b> <c>WPunch.attack()</c> overrides the base method and never
    /// calls it: <c>if(t_attack &lt;= 0) t_attack = rapid; return true;</c> (<c>WPunch.as:67-74</c>).
    /// The base <c>Weapon.attack()</c> <c>t_auto</c> debounce therefore does not run for a punch.</para>
    ///
    /// <para><b>What is deliberately not ported.</b> <c>WPunch.zadok</c> is declared
    /// (<c>WPunch.as:10</c>) and read (<c>:47</c>) but never assigned anywhere in the oracle, so
    /// its back-hit branch is dead code (<see cref="HoofStrikeRules"/> records the same fact).</para>
    /// </summary>
    public sealed class PunchWeaponController : IWeaponController
    {
        // ── Constants (WPunch.as) ─────────────────────────────────────────────

        /// <summary><c>if(t_attack == rapid - 5)</c> — <c>WPunch.as:28</c>.</summary>
        public const int FireFrameOffset = 5;

        /// <summary><c>b.liv = 5</c> — five canonical 30 Hz frames (<c>WPunch.as:46</c>).</summary>
        public const int BulletLifetimeFrames = 5;

        /// <summary><c>b.probiv = 1</c> — pierces units without stopping (<c>WPunch.as:62</c>).</summary>
        public const float BulletPenetration = 1f;

        /// <summary><c>Snd.ps("m_med", …)</c> — <c>WPunch.as:60</c>.</summary>
        public const string StrikeSoundId = "m_med";

        private const float PpuScale = 100f;

        // ── State ─────────────────────────────────────────────────────────────

        public WeaponRuntimeState State { get; }
        public Action<string> Log { get; set; }
        private readonly IWeaponStats _def;
        private readonly IWeaponStatSource _statSource;
        private readonly List<ShotPlan> _plans = new();

        /// <summary>
        /// True when the most recent <see cref="Tick"/> ran at least one flash frame. Mirrors
        /// <see cref="ThrownWeaponController.ProcessedFlashFrame"/>: a 50 Hz <c>FixedUpdate</c>
        /// against the 30 Hz flash cadence can process zero frames.
        /// </summary>
        public bool ProcessedFlashFrame { get; private set; }

        /// <summary>True while <c>t_attack &gt; 0</c> — the punch is still winding down.</summary>
        public bool IsBusy => State.TAttack > 0;

        private float _frameAccum;
        private bool _attackHeld;
        private string _pendingSound;

        private float WeaponSkill => _statSource != null
            ? _statSource.WeaponSkillMultiplier(_def.skillLevel)
            : 1f;

        private float AllDamMult => _statSource != null ? _statSource.AllDamMult : 1f;

        // ── Constructor ───────────────────────────────────────────────────────

        public PunchWeaponController(WeaponRuntimeState state, IWeaponStatSource statSource = null)
        {
            State = state;
            _def = state.Def;
            _statSource = statSource;
        }

        // ── IWeaponController ─────────────────────────────────────────────────

        public void BeginAttack() => _attackHeld = true;

        public void EndAttack() => _attackHeld = false;

        public void StartReload() { }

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

            State.NotifyChanged();
        }

        public IReadOnlyList<ShotPlan> FlushShotPlans()
        {
            if (_plans.Count == 0) return System.Array.Empty<ShotPlan>();
            var result = new List<ShotPlan>(_plans);
            _plans.Clear();
            return result;
        }

        public void Dispose() => State.Dispose();

        /// <summary>
        /// The AS3 sound id of the punch that fired, or null. Cleared on read so a caller that ticks
        /// twice in one frame cannot play it twice.
        /// </summary>
        public string ConsumeStrikeSound()
        {
            string s = _pendingSound;
            _pendingSound = null;
            return s;
        }

        // ── Per-flash-frame ────────────────────────────────────────────────────

        private void TickOneFlashFrame(Vector2 holdPoint, Vector2 aimTarget)
        {
            // AS3 `WPunch.actions()` — `owner.setPunchWeaponPos(this)` refreshes X/Y from the body,
            // then the aim target picks `rot` (WPunch.as:30-40).
            State.X = holdPoint.x;
            State.Y = holdPoint.y;

            Vector2 toAim = aimTarget - holdPoint;
            if (toAim.sqrMagnitude > 1e-6f)
                State.Rot = Mathf.Atan2(toAim.y, toAim.x);

            State.Ready = true;

            // ── attack() (WPunch.as:67-74) ───────────────────────────────────
            // No `t_auto` click debounce: WPunch overrides attack() and never calls the base method.
            if (_attackHeld && State.TAttack <= 0)
                State.TAttack = Mathf.Max(1, Mathf.RoundToInt(_def.rapid));

            // ── actions() (WPunch.as:24-28) ──────────────────────────────────
            // Decrement first, then test the decremented value — matching the oracle's order,
            // and only while a punch is actually active (so rapid <= FireFrameOffset cannot re-fire idle).
            if (State.TAttack > 0)
            {
                State.TAttack--;

                if (State.TAttack == Mathf.Max(0, Mathf.RoundToInt(_def.rapid) - FireFrameOffset))
                    FirePunch(holdPoint);
            }

            State.IsShoot = false;
            State.WasAttack = State.IsAttack;
            State.IsAttack = false;
        }

        // ── shoot() ──────────────────────────────────────────────────────────

        private void FirePunch(Vector2 holdPoint)
        {
            // AS3 `b.retDam = true` (WPunch.as:63) — carried on the shot so a `retDamage` target
            // retaliates (Unit.as:4081-4084).
            DamageContext dmgCtx = DamageContext.FromWeapon(
                _def,
                State.OwnerFaction,
                weaponSkillMultiplier: WeaponSkill,
                critInvisChance: _statSource != null ? _statSource.CritInvis : 0f,
                desintegrChance: _statSource != null ? _statSource.Desintegr : 0f,
                ownerDamageMultiplier: AllDamMult,
                ownerCritChance: _statSource != null ? _statSource.CritCh : 0f,
                ownerCritMultiplier: _statSource != null ? _statSource.CritDamMult : (float?)null,
                ownerStats: _statSource,
                perkFamily: State.PerkFamily).WithRetDam(true);

            _plans.Add(new ShotPlan(
                origin:        ShotOrigin.HoldPoint,
                worldPosition: holdPoint,
                angleRad:      State.Rot,
                kind:          ShotKind.Projectile,
                damage:        dmgCtx,
                pelletIndex:   0,
                totalPellets:  1,
                cues:          new ShotCues(
                                   playShootSound:   false,   // the strike sample is the controller's (m_med)
                                   spawnShellCasing: false,
                                   spawnMuzzleFlash: false,
                                   // `scorppunch*` author no `<snd noise>`: noiseRadius is 0.
                                   makeNoise:        _def.noiseRadius > 0f,
                                   noiseRadius:      _def.noiseRadius / PpuScale,
                                   shineRadius:      0),
                lifetimeFramesOverride: BulletLifetimeFrames,
                penetrationOverride:    BulletPenetration));

            _pendingSound = StrikeSoundId;
            State.NoteShot();
        }
    }
}
