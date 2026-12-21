using System;
using PFE.Data.Definitions;
using PFE.Systems.Combat;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// All mutable state for a single equipped weapon instance.
    ///
    /// Plain C# class — no MonoBehaviour. Owned by PlayerWeaponLoadout, passed
    /// into the IWeaponController every Tick(). UI binds to the reactive properties.
    ///
    /// Field names mirror AS3 Weapon.as so diffs against the source stay readable.
    ///   hold      → CurrentAmmo
    ///   hp        → CurrentDurability
    ///   t_attack  → TAttack
    ///   t_reload  → TReload
    ///   t_prep    → TPrep
    ///   t_ret     → TRet
    ///   rotUp     → RotUp
    ///   t_rech    → TRech
    ///   t_rel     → TRel      (magic lockout)
    ///   t_shoot   → TShoot    (animation lockout after shoot)
    ///   kol_shoot → KolShoot  (shot counter for sndShoot_n)
    /// </summary>
    public sealed class WeaponRuntimeState
    {
        // ── Definition reference ───────────────────────────────────────────────
        public readonly IWeaponStats Def;

        // ── Ammo type ─────────────────────────────────────────────────────────

        /// <summary>
        /// Per-instance ammo-type override, or null to use <see cref="WeaponDefinition.ammoType"/>.
        ///
        /// <para><b>Why this lives here and not on the definition.</b> <see cref="WeaponDefinition"/> is a
        /// shared <c>ScriptableObject</c>: every wielder of that weapon points at the one asset, and in the
        /// editor a write survives play-mode exit. Mutating it to "swap the ammo" would therefore change
        /// the weapon for every unit carrying it and persist past the session — the debug tool would be
        /// editing the game's data, not a running instance. This field is the per-instance seam.</para>
        ///
        /// <para><b>Read through <see cref="ResolvedAmmoType"/>, never directly.</b> Four sites in
        /// <c>RangedWeaponController</c> decide reload/recycle behaviour from the ammo type; if any of them
        /// kept reading <c>Def.ammoType</c> the dropdown would appear to work while half the behaviour
        /// ignored it — the "inert fix" shape this project keeps hitting.</para>
        /// </summary>
        public string AmmoTypeOverride;

        /// <summary>
        /// The ammo type actually in effect: the override when one is set, else the definition's own.
        /// Single source of truth for every reader.
        /// </summary>
        public string ResolvedAmmoType =>
            string.IsNullOrEmpty(AmmoTypeOverride) ? Def?.ammoType : AmmoTypeOverride;

        /// <summary>
        /// True when the type in effect differs from the definition's original — i.e. a debug swap is
        /// active. Used by the overlay to label the state honestly rather than showing a selection that
        /// looks like the weapon's own ammo.
        /// </summary>
        public bool HasAmmoTypeOverride =>
            !string.IsNullOrEmpty(AmmoTypeOverride) &&
            !string.Equals(AmmoTypeOverride, Def?.ammoType, System.StringComparison.Ordinal);

        /// <summary>
        /// Set or clear the override. Passing the definition's own type clears it, so "back to regular"
        /// leaves no override behind and <see cref="HasAmmoTypeOverride"/> stays truthful.
        /// </summary>
        public void SetAmmoTypeOverride(string ammoType)
        {
            AmmoTypeOverride = string.Equals(ammoType, Def?.ammoType, System.StringComparison.Ordinal)
                ? null
                : ammoType;
        }

        // ── Frame-counter timers (30 fps cadence, matching AS3) ────────────────
        public int   TAttack;    // countdown frames until next allowed fire
        public int   TReload;    // reload countdown
        public int   TPrep;      // charge-up progress (increments while held)
        public int   TRet;       // recoil push-back duration
        public int   TRech;      // self-recharge cadence timer
        public int   TRel;       // magic lockout after resource failure
        public int   TShoot;     // animation lockout (prevents retriggering shoot anim)
        public int   TAuto;      // "auto" cooldown (single-shot tap debounce)
        public int   Pow;        // power-charge accumulator (held frames while t_auto>0)
        public float RotUp;      // angular barrel lift (degrees); decays each frame — rotUp in AS3

        /// <summary>
        /// This weapon's trigger has no <b>click edge</b> — it is fired by a system that holds it, so
        /// the single-shot debounce must not apply. AS3 spells the same thing as <c>attack(true)</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>What the debounce is for, and the case it breaks.</b> <c>Weapon.attack()</c>
        /// (<c>Weapon.as:1297-1302</c>) is
        /// <c>if(!param1 &amp;&amp; !World.w.alicorn &amp;&amp; !this.auto &amp;&amp; this.t_auto &gt; 0) { this.t_auto = 3;
        /// ++this.pow; return true; }</c> — a semi-auto weapon fires once per <i>press</i>, because
        /// <c>t_auto</c> is only allowed to expire while nobody is calling <c>attack()</c>. The player
        /// supplies that gap by releasing the key; the <c>sats</c> turret sidesteps it entirely by
        /// calling <c>attack(true)</c> (<c>UnitPlayer.as:1161</c>), which skips the branch.</para>
        ///
        /// <para><b><c>UnitNPC.control()</c> does neither.</b> It calls <c>currentWeapon.attack()</c>
        /// with no argument on <b>every frame</b> while a live <c>celUnit</c> is in sight
        /// (<c>UnitNPC.as:570-577</c>), and <c>Weapon.step()</c> — the only place <c>t_auto</c> decays
        /// (<c>:1226</c>) — runs <i>after</i> <c>control()</c> in the same frame
        /// (<c>Unit.as:1806-1852</c>). So <c>t_auto</c> is refreshed to 3 and decayed to 2 forever, the
        /// branch is taken on every frame after the first shot, and the NPC fires <b>exactly once per
        /// engagement</b> and is locked out until its target leaves <c>sost == 1</c>.</para>
        ///
        /// <para>Raiders do not hit this because their call is intermittent — <c>isrnd(0.1)</c>
        /// (<c>UnitRaider.as:1521</c>) — which is the gap the debounce needs. An NPC's is
        /// unconditional, which is what turns a debounce into a permanent lockout.</para>
        ///
        /// <para><b>Raiders and every other non-player owner.</b> <c>Weapon.as:339-342</c> sets
        /// <c>this.auto = true</c> on every weapon whose owner is not the player, so the click-edge
        /// debounce never applies to an enemy. <c>EnemyWeaponMount.Initialize</c> reproduces that
        /// rule for every non-player mount; the local player (and remote player bodies, whose
        /// <c>IsPlayer</c> is true) keep the debounce. The flag is also honoured by the thrown,
        /// magic and unarmed controllers because the oracle's field lives on the base
        /// <c>Weapon</c>; <c>MeleeWeaponController</c> deliberately ignores it because its same
        /// branch accumulates the power-attack charge (<c>WClub.as:340-351</c>).</para>
        ///
        /// <para><b>The turret caller.</b>
        /// <c>UnitTurret</c>'s constructor writes <c>currentWeapon.auto = true</c> directly
        /// (<c>UnitTurret.as:130</c>), overriding the row's <c>auto = rapid &lt;= 6</c> default
        /// (<c>Weapon.as:856</c>). That is the same construction rule, so the turret mount gets the
        /// flag from <c>Initialize</c> as well as from <c>TrapController.BindTurretParts</c>.</para>
        /// </remarks>
        public bool AutomaticTrigger;

        /// <summary>
        /// AS3 <c>Weapon.fromWall</c> (<c>Weapon.as:232</c>), set by the owning unit rather than the
        /// weapon row: <c>UnitAlicorn.as:150</c> writes <c>currentWeapon.fromWall = true</c> on its
        /// <c>alilight</c>. When set, <c>Weapon.shoot()</c> arms <c>Bullet.inWall</c> at spawn when
        /// the muzzle is inside a solid tile (<c>Weapon.as:1479-1491</c>), so that wall does not
        /// detonate the round (<c>Bullet.as:478-496</c>). Per-instance, like
        /// <see cref="AutomaticTrigger"/>, because a definition is shared by every wielder.
        /// </summary>
        public bool FromWall;

        // ── Magazine / durability ──────────────────────────────────────────────
        public int CurrentAmmo;         // hold in AS3 — bullets in current magazine
        public int CurrentDurability;   // hp in AS3

        // ── Jam state ─────────────────────────────────────────────────────────
        public bool Jammed;

        // ── Per-shot counters ──────────────────────────────────────────────────
        public int KolShoot;     // increments each shot — used for sndShoot_n gating

        /// <summary>
        /// Per-<b>instance</b> damage multiplier, applied to the shot's direct damage
        /// (<see cref="DamageContext.BaseDamage"/>) on top of everything the definition and the ammo
        /// say. <c>1</c> is the identity and the value every weapon has unless something explicitly
        /// stamps it.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this has to live on the state and not on the definition.</b>
        /// <c>WeaponDefinition</c> is a <c>ScriptableObject</c> shared by every unit holding that weapon
        /// id, so writing a multiplier into it would double the damage of <i>every</i> gutsy in the game
        /// rather than the one variant that earned it. AS3 can mutate its weapon freely because each
        /// <c>Weapon.create</c> builds a fresh object
        /// (<c>UnitGutsy.as:30-33</c>: <c>this.dopWeapon.damage *= 2</c>), which is exactly the
        /// per-instance semantics this field reproduces.</para>
        ///
        /// <para><b>Consumed by <c>RangedWeaponController</c> and <c>ThrownWeaponController</c>.</b>
        /// The latter is reached by boss thrown weapons (<c>drongr</c>, <c>roboplagr</c>) whose AS3
        /// <c>setLevel</c> scales <c>damage</c>; without it the boss's difficulty/level multiplier on
        /// the thrown mount had no effect on the shot. <c>DamageContext.BaseDamage</c> only — the
        /// explosion half is <see cref="ExplosionDamageScale"/>, because AS3 scales the two fields
        /// independently (<c>UnitBossUltra.setLevel</c> writes <c>damage</c> and <c>damageExpl</c>
        /// separately, and <c>UnitBossDron.setLevel</c> scales only the grenade's pair).</para>
        /// </remarks>
        public float DamageScale = 1f;

        /// <summary>
        /// Per-<b>instance</b> multiplier on <see cref="DamageContext.ExplosionDamage"/> — AS3's
        /// <c>damageExpl *= …</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Separate from <see cref="DamageScale"/> on purpose.</b> Only some oracle callers
        /// scale both halves: <c>UnitBossDron.setLevel</c> scales <c>thWeapon.damageExpl</c> and
        /// <c>thWeapon.damage</c> (<c>:96-97</c>), and <c>UnitBossUltra.setLevel</c> does the same for
        /// <c>robomlau2</c>, <c>robogas</c> and <c>roboplagr</c> (<c>:130-142</c>) but not the
        /// gatlings. <c>Unit.as:1606</c>'s <c>dam *= …</c> and <c>Unit.as:1614-1617</c>'s
        /// <c>currentWeapon.damage *= …</c> touch direct damage only, and <c>BossEnclController</c>
        /// deliberately does not scale <c>damageExpl</c>. A single combined field would have to
        /// over-scale one family or under-scale the other; two fields let each caller stamp exactly
        /// what its oracle line says.</para>
        /// </remarks>
        public float ExplosionDamageScale = 1f;

        // ── Input edge-detection (set by controller from BeginAttack/EndAttack) ──
        public bool IsAttack;    // attack is held this tick
        public bool WasAttack;   // attack was held last tick (for prep-sound edge)

        /// <summary>
        /// <b>Same-tick</b> flag: a round left the barrel during this controller's <c>Tick()</c>.
        /// Every controller clears it at the <i>end</i> of that tick, so it is <b>never observable
        /// on the following tick</b>. It is not, and cannot be, "did a shot fire last tick" — the
        /// old comment here claimed "reset each tick start", which was never true. Code that needs
        /// the cross-tick edge must use <see cref="ShotsFired"/> instead.
        /// </summary>
        public bool IsShoot;

        /// <summary>
        /// Monotonic count of rounds that have left this weapon's barrel. <b>Never reset</b> — not on
        /// reload, not on equip, not on save (it is runtime bookkeeping, not what
        /// <c>kol_shoot</c> is). A consumer snapshots it, then charges the difference.
        ///
        /// <para><b>Why a counter and not a one-tick latch.</b> AS3's <c>Weapon.is_shoot</c> is set
        /// by <c>shoot()</c> in <c>actions()</c> (<c>Weapon.as:1618</c>) and cleared at the head of
        /// the next <c>UnitPlayer.control()</c> (<c>:1133-1140</c>) — a one-tick latch that
        /// <c>sats.act()</c> reads. The port's controllers clear <c>IsShoot</c> at the end of their
        /// own tick, before anyone outside can read it; that is what made an accepted S.A.T.S. plan
        /// never advance its cells. A monotonic counter has no lifetime to get wrong, and it also
        /// survives a <c>Tick()</c> that ran more than one flash frame.</para>
        /// </summary>
        public int ShotsFired;

        /// <summary>Record one round leaving the barrel — the single writer for both fields above.</summary>
        public void NoteShot()
        {
            IsShoot = true;
            ShotsFired++;
        }

        // ── Aim state ─────────────────────────────────────────────────────────
        public bool  Ready;      // weapon has rotated to aim target (drot reached)
        public float Rot;        // current weapon angle in radians (world)

        // ── World-space position (lerped toward hold point, matches AS3 X/Y) ───
        public float X;
        public float Y;

        /// <summary>
        /// AS3 <c>WClub.blumR</c> — a rotation offset in <b>degrees</b> added to the <i>drawn</i>
        /// angle only (<c>WClub.as:332</c> computed, <c>:747</c> applied as
        /// <c>vis.rotation = rot*180/PI + blumR</c>).
        ///
        /// <para><b>It must not touch <see cref="Rot"/>.</b> <c>rot</c> is what the blade tip is
        /// projected along, so folding a cosmetic lean into it would move the hit volume. Zero for
        /// every non-melee weapon and for a rigidly mounted (<c>weaponKrep &gt; 0</c>) one, which never
        /// runs the spring that produces it.</para>
        /// </summary>
        public float BlumRDeg;

        /// <summary>
        /// AS3 <c>owner.weaponR</c> — the per-animation-frame hold angle written by the <c>wPos</c>
        /// bone-table <c>setWeaponPos</c> overrides (<c>UnitGutsy.as:110</c>, <c>UnitAlicorn.as:242</c>,
        /// <c>UnitBossAlicorn.as:183</c>, <c>UnitRaider.as:395</c>), in degrees.
        ///
        /// <para>The oracle's one reader of ranged/melee <c>owner.weaponR</c> is
        /// <c>WClub.as:757</c> (<c>vis.rotation = 90*storona - 90 + owner.weaponR*storona</c>), which
        /// <see cref="WeaponVisMath.MeleeFixedVisRotationDeg"/> already models. It is stored here so a
        /// fixed melee weapon on a <c>wPos</c> unit — a Gutsy placed with a club — receives its authored
        /// angle; <c>Weapon.animate</c>'s ranged branches ignore it, exactly as the oracle does.</para>
        /// </summary>
        public float WeaponRDeg;

        /// <summary>
        /// Faction of the unit that owns this weapon — the attacker side of
        /// <see cref="FactionRule"/>, and what AS3 reads as <c>this.weap.owner.fraction</c>.
        ///
        /// <para>It lives on the state rather than on the controller because the state is created by
        /// <c>WeaponControllerFactory</c> from a definition alone, with no unit in scope, while the
        /// loadout that equips the weapon <i>does</i> know whose it is. Set once at equip time;
        /// defaults to <see cref="FactionType.Neutral"/>, which is AS3's own default
        /// (<c>Unit.as:454</c>) and makes an unowned weapon hit everyone.</para>
        /// </summary>
        public FactionType OwnerFaction = FactionType.Neutral;

        /// <summary>
        /// AS3 <c>this.owner.player</c> — whether the unit that owns this weapon is a player.
        ///
        /// <para><b>What reads it.</b> The jam/misfire roll is guarded by <c>owner.player</c>
        /// (<c>Weapon.as:1426</c>), ranged durability wear by
        /// <c>owner.player &amp;&amp; tip &lt; 4 &amp;&amp; tip != 0</c> (<c>Weapon.as:1596-1599</c>) and melee wear
        /// by <c>owner.player</c> in <c>WClub.crash</c> (<c>WClub.as:694-707</c>). Non-player
        /// weapons therefore never jam, never misfire and never lose durability.</para>
        ///
        /// <para><b>Why it is not inferred from the stat source.</b> Enemy mounts also receive an
        /// <c>IWeaponStatSource</c> (<c>EnemyWeaponStatSource</c>, the AI spread channel), so a
        /// non-null source does not mean "player". The state starts false and is stamped by the
        /// owner that knows whose weapon it is: <c>WeaponControllerFactory</c> from its
        /// <c>npcOwner</c> flag (the local player's loadout passes the default <c>false</c>) and
        /// <c>EnemyWeaponMount.Initialize</c> from <c>owner.IsPlayer</c> (remote player bodies are
        /// <c>IsPlayer</c>, enemies are not) — the same split as <c>AutomaticTrigger</c>.</para>
        /// </summary>
        public bool OwnerIsPlayer;

        /// <summary>
        /// The weapon's root <c>@perk</c> family — AS3's <c>this.opt[family]</c>
        /// (<c>Weapon.as:427</c>), the key <c>Weapon.setPers</c> tests before applying any of the ten
        /// perk stats (<c>:999-1041</c>). <c>null</c> or empty means "no family", which is AS3's state
        /// for a row with no <c>@perk</c>.
        ///
        /// <para><b>Why here and not on the definition.</b> Same reason as
        /// <see cref="AmmoTypeOverride"/> one field up: <c>WeaponDefinition</c> is a shared
        /// <c>ScriptableObject</c> and does not even carry this attribute — <c>@perk</c> lives in
        /// AllData and the importer never read it, so the only existing source is
        /// <c>WeaponXmlExtrasReader</c>. The state is per instance, created by
        /// <c>WeaponControllerFactory</c>, which is the one place that can resolve the row and stamp
        /// it. Controllers read it as <c>State.PerkFamily</c> and hand it to
        /// <c>DamageContext.FromWeapon</c>.</para>
        ///
        /// <para><b>Null is the safe default.</b> An enemy built without the AllData text, or a test
        /// rig, gets no family and therefore every perk stat at its identity — AS3's behaviour for a
        /// weapon that opted into nothing.</para>
        /// </summary>
        public string PerkFamily;

        // ── Observable state for the view ─────────────────────────────────────
        //
        // Plain values, not R3 ReactiveProperty<T>: PFE.Sim must not reference R3.Unity, and the
        // HUD's reactive surface belongs to the view that renders it. The view mirrors this state
        // through StateChanged.

        /// <summary>True while the reload sequence is running.</summary>
        public bool IsReloading { get; private set; }

        /// <summary>0–1 progress through the reload, for the HUD bar.</summary>
        public float ReloadProgress { get; private set; }

        /// <summary>
        /// Raised whenever ammo, durability or the reload state moves. One event rather than four
        /// properties: every consumer reads the whole snapshot anyway.
        /// </summary>
        public event Action StateChanged;

        // ── Constructor ────────────────────────────────────────────────────────

        public WeaponRuntimeState(IWeaponStats def)
        {
            Def              = def;
            CurrentAmmo      = def.magazineSize;
            CurrentDurability = def.maxDurability;
            TRech            = def.rechargeFrames;

            // Self-recharge weapons start full.
            if (def.rechargeFrames > 0)
                CurrentAmmo = def.magazineSize;
        }

        // ── Helpers called by controllers ──────────────────────────────────────

        /// <summary>Announce that ammo or durability moved. Call after mutating either field.</summary>
        public void NotifyChanged() => StateChanged?.Invoke();

        /// <summary>Set both reload values and announce them. The bar and the sound cue read one event.</summary>
        public void SetReloadState(bool isReloading, float progress)
        {
            IsReloading = isReloading;
            ReloadProgress = progress;
            StateChanged?.Invoke();
        }

        /// <summary>Advance the reload bar without changing whether a reload is running. Silent when
        /// the value did not move, so a tick that recomputes the same fraction wakes nobody.</summary>
        public void SetReloadProgress(float progress)
        {
            if (ReloadProgress == progress) return;
            ReloadProgress = progress;
            StateChanged?.Invoke();
        }

        /// <summary>
        /// Durability as a 0–1 fraction past the halfway point — AS3 <c>Weapon.breaking</c>. Thin
        /// delegation to <see cref="WeaponWearMath.Breaking"/>, which is where the formula lives so it
        /// can be executed offline; this method exists because the state is the natural place for a
        /// caller to ask the question. The three consumers are the ranged spread, the jam chance and
        /// (through the two damage multipliers) the damage itself.
        /// </summary>
        public float Breaking() => WeaponWearMath.Breaking(Def.maxDurability, CurrentDurability);

        /// <summary>True when magazine has fewer rounds than one shot costs.</summary>
        public bool NeedsReload => Def.magazineSize > 0 && CurrentAmmo < Def.ammoPerShot;

        /// <summary>True when the weapon is fully broken.</summary>
        public bool IsBroken => CurrentDurability <= 0;

        /// <summary>Drop every subscriber: a retired weapon must not push into a HUD that moved on.</summary>
        public void Dispose() => StateChanged = null;
    }
}
