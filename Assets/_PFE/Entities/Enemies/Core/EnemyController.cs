using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;
using VContainer;

namespace PFE.Entities.Enemies
{
    /// <summary>
    /// Base controller for living hostile enemies.
    /// Bridges <see cref="EnemyBrain"/> with <see cref="UnitController"/> locomotion and combat.
    /// </summary>
    public class EnemyController : UnitController,
        PFE.Systems.Combat.IDamageContextSink,
        PFE.Systems.Combat.IIncomingDamageScaler,
        PFE.Systems.Combat.IProjectileDeflector
    {
        protected EnemyBrain _brain;

        public EnemyBrain Brain => _brain;

        private UnitCombatMusicEmitter _combatMusicEmitter;

        /// <summary>AS3 <c>Unit.setCel</c>'s ordinary combat-music priority (<c>Unit.as:4717</c>).</summary>
        public const int StandardCombatMusicPriority = 150;

        /// <summary>AS3 <c>Unit.setCel</c>'s boss combat-music priority (<c>Unit.as:4717</c>).</summary>
        public const int BossCombatMusicPriority = 10000;

        /// <summary>AS3's third argument to <c>Snd.combatMusic</c> — 10000 for a boss, else 150.</summary>
        public static int CombatMusicPriorityFor(bool boss)
            => boss ? BossCombatMusicPriority : StandardCombatMusicPriority;

        /// <summary>
        /// Attach the combat-music emitter created by the spawner (AS3 <c>Unit.sndMusic</c>).
        /// Syncs immediately against the brain's current state.
        /// </summary>
        public void SetCombatMusicEmitter(UnitCombatMusicEmitter emitter)
        {
            _combatMusicEmitter = emitter;
            SyncCombatMusic(_brain != null ? _brain.CurrentState : EnemyAIState.Idle);
        }

        /// <summary>
        /// AS3 <c>Unit.setCel</c> raises combat music on acquiring the player and
        /// <c>Snd.t_combat</c> fades back to ambient once the fight ends. The port's proxy for
        /// "engaged" is the brain's external alert level.
        /// </summary>
        public void OnAIStateChanged(EnemyAIState state) => SyncCombatMusic(state);

        /// <summary>
        /// Explicit awareness control for an archetype whose <c>control()</c> maps its own state ladder
        /// onto <see cref="EnemyAIState"/> without going through <see cref="EnemyBrain.SetState"/> —
        /// the flyer family. A flyer's Alert and CombatChase both mean a target was acquired, while
        /// global <c>SetState</c> would arm the unawareness stagger and shout.
        /// </summary>
        public void SyncCombatMusicAware(bool aware)
        {
            _combatMusicEmitter?.SetAware(aware);
        }

        private void SyncCombatMusic(EnemyAIState state)
        {
            if (_combatMusicEmitter == null) return;
            bool engaged = EnemyAlertLevelMath.FromState(state) == EnemyAlertLevel.Engaged;
            _combatMusicEmitter.SetAware(engaged);
        }

        /// <summary>Forward the AS3 <c>alarma</c> call to the brain (see <see cref="UnitController.Alarma"/>).</summary>
        public override void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
            _brain?.Alarma(sourceX, sourceY);
        }

        /// <summary>
        /// The room's sound service, or <c>null</c> for a rig with no audio.
        ///
        /// <para><b>Read, not injected, by <c>NpcSpellHost</c>.</b> A spell's success cue
        /// (<c>Spell.as:279</c>, <c>Snd.ps(this.snd, X, Y)</c>) needs a sound service, and the host is
        /// built from the controller rather than by VContainer — so the field has to be readable rather
        /// than protected. The alternative was a second audio path for spells, which is how two
        /// services that must agree end up disagreeing.</para>
        /// </summary>
        public ISoundService Sound => _soundService;

        // ── The two services an NPC needs to look and sound like a unit ──────────
        //
        // Both arrive by hand from RoomUnitSpawner, for the reason that class documents at length: a
        // spawned unit is built with AddComponent, which VContainer never observes, so [Inject] on a
        // controller cannot reach it. Before this seam existed NO enemy in the project referenced
        // ISoundService or the weapon stack at all — an enemy's weapon made no projectile and no
        // report, and its `die` voice never played, however much of both was imported and catalogued.

        private IProjectileFactory _projectileFactory;
        private IObjectResolver    _resolver;
        private ISoundService      _soundService;
        private PfeDebugSettings   _debugSettings;
        private PFE.Core.Rng.IRngService _rng;
        private IWeaponDefinitionProvider _weaponProvider;
        private static PFE.Core.Rng.IRngService s_fallbackRngRoot;
        private PFE.Core.Rng.IRngService _aiRng;

        /// <summary>
        /// This unit's deterministic AI stream (<see cref="PFE.Core.Rng.RngStream.Ai"/>). Falls back to a
        /// fixed-seed root when a bare spawner handed no RNG, so a fixture stays deterministic instead of
        /// silently repeating one static draw sequence across every brain.
        /// </summary>
        public PFE.Core.Rng.IRngService AiRng =>
            _aiRng ??= (_rng ?? (s_fallbackRngRoot ??= new PFE.Core.Rng.PcgRngService()))
                .GetStream(PFE.Core.Rng.RngStream.Ai);

        /// <summary>Live mounts by weapon id — an alicorn carries <c>alilight</c> and, at tr3, <c>alipsy</c>.</summary>
        private readonly Dictionary<string, EnemyWeaponMount> _weaponMounts =
            new Dictionary<string, EnemyWeaponMount>(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The same mounts as <see cref="_weaponMounts"/>, in add order, for the per-tick broadcasts.
        ///
        /// <para><b>Why a second container.</b> Every per-tick operation on this controller is "all
        /// mounts" — tick, aim, fire, cease-fire — and four of them walk the dictionary's bucket array
        /// through a <c>KeyValuePair</c> enumerator to reach values the caller never asked for by key.
        /// A plain list makes those four a straight index loop. Only <see cref="GetWeaponMount"/> and
        /// <see cref="EquipWeapon"/>'s idempotence check need the key, and they keep the dictionary.</para>
        ///
        /// <para>Kept in sync at the only two mutation points — <see cref="ClearWeaponMounts"/> and the
        /// add in <see cref="EquipWeapon"/> — so the two can never disagree about which weapons a unit
        /// has.</para>
        /// </summary>
        private readonly List<EnemyWeaponMount> _weaponMountOrder = new List<EnemyWeaponMount>();

        /// <summary>True once the spawner has handed the weapon services over.</summary>
        public bool HasWeaponServices => _projectileFactory != null;

        /// <summary>
        /// AS3 <c>Location.locDifLevel</c> for the room this unit was spawned into — the value
        /// <c>Unit.getXmlWeapon(param1)</c> compares each candidate's <c>dif</c> against
        /// (<c>Unit.as:1459</c>), and the value <c>Land.as:983</c> writes.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the spawner has to hand it over.</b> The difficulty belongs to the room, not to
        /// the unit: it is <c>RoomInstance.difficulty.enemyLevel</c>, and the unit's only reference to
        /// its room is the tile query — which is built <i>after</i> <c>Initialize</c> (see
        /// <c>RoomUnitSpawner.Spawn</c>: <c>SetTileQuery</c> runs below the weapon handover). Reading it
        /// through the tile query would therefore arrive too late for a weapon roll that has to happen in
        /// <c>Initialize</c>, where <c>Stats</c> first exists.</para>
        ///
        /// <para><b>0 is a real value, not "unset".</b> It is difficulty 0, which every candidate with
        /// <c>dif</c> 0 (the overwhelming majority) passes and which the <c>dif='6'</c>/<c>'7'</c> rows
        /// refuse — so a bare test spawn gets the oracle's low-difficulty loadout rather than a special
        /// case. AS3's own default for <c>locDifLevel</c> is 0 for the same reason.</para>
        /// </remarks>
        public float LocationDifficulty { get; private set; }

        /// <summary>
        /// Set AS3's <c>locDifLevel</c> for this unit. Called by <c>RoomUnitSpawner</c> before
        /// <c>Initialize</c>, because the weapon roll reads it there.
        /// </summary>
        public void SetLocationDifficulty(float difficulty)
        {
            LocationDifficulty = difficulty;
        }

        /// <summary>
        /// AS3 <c>Location.earMult</c> for the room this unit was spawned into — the difficulty scalar
        /// <c>Location.setLocDif</c> halves on easy (<c>Location.as:32526</c>: <c>if(globalDif &lt; 2)
        /// this.earMult *= 0.5;</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why it is handed over rather than read.</b> The value belongs to the <i>room</i>, and
        /// the unit's only reference to its room is the tile query — built after <c>Initialize</c>, the
        /// same ordering that forces <see cref="SetLocationDifficulty"/>. It is the <i>listener's</i>
        /// half of <c>Unit.listen()</c>'s <c>noise × ear × loc.earMult</c> product, so it is pushed
        /// straight into <see cref="EnemyBrain.Sensors"/> rather than held as a number nothing reads.</para>
        ///
        /// <para><b>It reaches the hearing path only.</b> The oracle also reads <c>loc.earMult</c> in
        /// <c>Location.budilo</c> (<c>Location.as:36411</c>), which is the <i>alarm</i> radius
        /// (<c>param3² × earMult²</c>) — and the port has no alarm-radius object, so
        /// <c>EnemyBrain.RaiseNeighbourAlarm</c> deliberately passes
        /// <see cref="NoiseMath.DefaultEarMultiplier"/> to <see cref="NoiseMath.AlarmReaches"/> instead
        /// of the neighbour's own multiplier. Setting this field therefore must not, and does not,
        /// change the alarm path.</para>
        ///
        /// <para><b>Applied twice on purpose.</b> The push is attempted here (for a brain that already
        /// exists, which is the live path — <c>[RequireComponent]</c> creates it first) and again from
        /// <see cref="Initialize"/> after the brain is re-resolved, for the case where this component's
        /// <c>Awake</c> ran before the brain existed. Writing it once in the wrong order is a silent
        /// return to the neutral 1.</para>
        /// </remarks>
        public float LocationEarMultiplier { get; private set; } = NoiseMath.DefaultEarMultiplier;

        /// <summary>
        /// Set AS3's <c>Location.earMult</c> for this unit and push it into the live sensors. See
        /// <see cref="LocationEarMultiplier"/> for why it is handed over here and what it does not affect.
        /// </summary>
        public void SetLocationEarMultiplier(float earMultiplier)
        {
            LocationEarMultiplier = earMultiplier;
            if (_brain != null)
            {
                _brain.Sensors.EarMultiplier = earMultiplier;
            }
        }

        /// <summary>
        /// AS3 <c>Location.visMult</c> for the room this unit was spawned into — the <i>sight</i> twin of
        /// <see cref="LocationEarMultiplier"/>, and the term that was missing for the whole life of the
        /// port.
        /// </summary>
        /// <remarks>
        /// <para><b>What was wrong.</b> <c>EnemySensors.LocationVisiMult</c> was declared, multiplied
        /// into <see cref="EnemySensors.EffectiveSightRangePixels"/>, and <b>assigned nowhere</b> — so
        /// every observer in the game saw at the neutral <c>1</c> while the oracle multiplied by the
        /// room's own value. The surf rooms author <c>vis='10'</c> (<c>RoomTemplate.visibilityMultiplier</c>
        /// → <c>RoomEnvironment.visibilityMultiplier</c>), so their sight range was <b>ten times</b>
        /// shorter than the original's: 480 px instead of 4800.</para>
        ///
        /// <para><b>Why that surfaced as "Calamity never targets anyone".</b> <c>surfStory</c> flies him
        /// to tile <c>(40,7)</c>; the nearest raider sits at <c>(37,21)</c>, about 573 px away — just
        /// outside a 480 px range and comfortably inside the oracle's 4800. He was not blind, he was
        /// short-sighted by exactly the room's multiplier, and the one thing that would have closed the
        /// distance (the agro descent) was inverted at the same time.</para>
        ///
        /// <para><b>The two absolute numbers above are historical (2026-10-31).</b> They were measured
        /// against a base sight range of 480 px, which was an invented calibration; the base is now the
        /// oracle's 2000 px, so the same pair reads 2000 / 20000. The <i>shape</i> of the defect — a
        /// missing multiplier, a factor of exactly the room's <c>vis</c> — is unchanged, and that is what
        /// this note exists to record.</para>
        ///
        /// <para><b>Handed over rather than read, for the reason
        /// <see cref="SetLocationDifficulty"/> gives:</b> the value belongs to the room, and the unit's
        /// only handle on its room is the tile query — which <c>RoomUnitSpawner.Spawn</c> builds after
        /// <c>Initialize</c>. The push is repeated from <c>Initialize</c>'s brain re-resolve, so a brain
        /// created later still receives it.</para>
        ///
        /// <para><b>It reaches sight only.</b> The oracle's <c>visMult</c> is not a hearing term and
        /// <c>EnemySensors</c> does not use it on the acoustic path; the alarm radius has its own
        /// <c>earMult</c> handling. Setting this must not change either.</para>
        /// </remarks>
        public float LocationVisibilityMultiplier { get; private set; } = StealthMath.DefaultVisiMult;

        /// <summary>
        /// Set AS3's <c>Location.visMult</c> for this unit and push it into the live sensors. See
        /// <see cref="LocationVisibilityMultiplier"/> for why it is handed over here.
        /// </summary>
        public void SetLocationVisibilityMultiplier(float visibilityMultiplier)
        {
            LocationVisibilityMultiplier = visibilityMultiplier;
            if (_brain != null)
            {
                _brain.Sensors.LocationVisiMult = visibilityMultiplier;
            }
        }

        /// <summary>
        /// The mount for <paramref name="weaponId"/>, or null when the unit does not carry it.
        /// </summary>
        public EnemyWeaponMount GetWeaponMount(string weaponId)
            => weaponId != null && _weaponMounts.TryGetValue(weaponId, out EnemyWeaponMount m) ? m : null;

        /// <summary>
        /// Advance every weapon this enemy carries by one step, so a mount that was told to fire
        /// actually produces a projectile.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the brain drives this and not <c>UnitController.StepUnit</c>.</b> <c>StepUnit</c>
        /// is documented as "the hook for extra work in this unit's step, which both drivers call", and
        /// it is the obvious home for this — but the two drivers it names are the two <i>motor-less</i>
        /// ones. <c>TilePhysicsController.StepMotor</c> calls <c>Unit.TickEffects()</c> and
        /// <b>deliberately does not call <c>StepUnit</c></b> (see its comment at the call site), so a
        /// <c>StepUnit</c> override silently never runs for a motor-driven unit. The live settings asset
        /// has <c>unitMotor: 1</c>, so every spawned unit <i>is</i> motor-driven and a <c>StepUnit</c>
        /// hook would have been dead code in the shipped configuration — the mount would exist, hold a
        /// real weapon, and never fire, which is exactly the symptom this closes.</para>
        ///
        /// <para>The brain is the right owner instead: it is registered on <c>SimLoop</c> whenever the
        /// sim exists, and a brain that does not tick has no firing decision to carry out either, so
        /// there is no configuration in which the decision happens and the weapon does not advance.</para>
        /// </remarks>
        public void TickWeaponMounts(float dt)
        {
            if (_weaponMountOrder.Count == 0) return;

            // Index loop over the order list, not a bucket walk over the dictionary: this runs for
            // every armed unit every tick and the key is never read.
            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                _weaponMountOrder[i]?.Tick(dt);
            }
        }

        /// <summary>
        /// Release (or hold) the trigger on every weapon mount this enemy carries. Used by the
        /// frozen / stunned gates, which skip the family tick that would otherwise clear it — a
        /// mount latched on at the moment of a freeze would keep firing forever.
        /// </summary>
        public void SetAllWeaponMountsFiring(bool firing)
        {
            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                _weaponMountOrder[i]?.SetFiring(firing);
            }
        }

        /// <summary>How many shots every mount has fired, used by the replicated muzzle cue.</summary>
        public int TotalShotsFired
        {
            get
            {
                int total = 0;
                for (int i = 0; i < _weaponMountOrder.Count; i++)
                {
                    EnemyWeaponMount mount = _weaponMountOrder[i];
                    if (mount != null) total += mount.ShotsFired;
                }
                return total;
            }
        }

        /// <summary>The first equipped weapon's muzzle-flare particle id, or null.</summary>
        public string FirstMuzzleFlareId
        {
            get
            {
                for (int i = 0; i < _weaponMountOrder.Count; i++)
                {
                    EnemyWeaponMount mount = _weaponMountOrder[i];
                    if (mount == null || mount.Definition == null) continue;
                    if (!string.IsNullOrEmpty(mount.Definition.muzzleFlareId))
                    {
                        return mount.Definition.muzzleFlareId;
                    }
                }
                return null;
            }
        }

        /// <summary>Hide every held weapon sprite on a mirrored death (the oracle's dropLoot hides
        /// the gun the unit carried).</summary>
        public void HideAllHeldWeaponVisuals()
        {
            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                _weaponMountOrder[i]?.SetHeldVisualVisible(false);
            }
        }

        /// <summary>
        /// Aim every weapon this enemy carries at one world point — AS3's <c>celX</c>/<c>celY</c>
        /// (<c>Unit.as:4703-4735</c>), which every <c>Weapon.actions()</c> reads to compute its barrel
        /// angle (<c>Weapon.as:1074-1086</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why a broadcast rather than one call per weapon id.</b> The oracle's <c>celX</c> is a
        /// field on the <i>unit</i>, not on the weapon — <c>currentWeapon</c> and <c>dopWeapon</c> read
        /// the same one. Routing it through <see cref="GetWeaponMount"/> would invite a caller to aim
        /// only the primary weapon, which is not a state the oracle can express. This is the aim-side
        /// twin of <see cref="TickWeaponMounts"/>, and iterating the same dictionary keeps the two from
        /// ever disagreeing about which weapons a unit has.</para>
        /// </remarks>
        public void SetWeaponAimPoint(Vector2 worldPoint)
        {
            if (_weaponMountOrder.Count == 0) return;

            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                _weaponMountOrder[i]?.SetAimTarget(worldPoint);
            }
        }

        /// <summary>
        /// Drop every mounted weapon and destroy its GameObject, so a later <see cref="EquipWeapon"/>
        /// starts from nothing.
        ///
        /// <para><b>Why this exists: the placement arrives after the first roll.</b> AS3 reads the
        /// placement's <c>weap</c> inside the unit's constructor, before any weapon is chosen
        /// (<c>UnitRaider.as:162-181</c>). The port's spawner calls <c>Initialize</c> — which rolls — at
        /// <c>RoomUnitSpawner.cs:1149</c> and <c>ApplyPlacement</c> at <c>:1233</c>, so the raider family
        /// has to re-roll once the placement is known. Without a clear, a raider authored
        /// <c>weap="lmg"</c> whose row rolled <c>p9mm</c> would end up holding both.</para>
        ///
        /// <para><b>Only ever called during spawn.</b> Both call sites run before the first
        /// <c>SimTick</c>, so nothing has fired from the mounts being destroyed — but that is a
        /// precondition, not a guarantee this method enforces, and it must stay true of any future
        /// caller.</para>
        /// </summary>
        protected void ClearWeaponMounts()
        {
            if (_weaponMounts.Count == 0) return;

            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                EnemyWeaponMount mount = _weaponMountOrder[i];
                if (mount != null)
                {
                    Destroy(mount.gameObject);
                }
            }

            _weaponMounts.Clear();
            _weaponMountOrder.Clear();
        }

        /// <summary>
        /// The elite weapon factor — AS3 <c>this.currentWeapon.damage *= 1.5</c> for a tier-1 hero
        /// (<c>Unit.as:1652-1655</c>).
        ///
        /// <para><b>Why it is a field and not a one-shot multiply.</b> The raider family re-rolls and
        /// re-equips its weapon from its own <c>ApplyPlacement</c> override, which runs <i>after</i>
        /// <c>base.ApplyPlacement</c> — i.e. after the tier is known and after
        /// <see cref="ScaleWeaponDamage"/> has already scaled the first mount. A one-shot would be
        /// thrown away with that mount. Holding the factor here lets <see cref="EquipWeapon"/> stamp it
        /// on every mount it builds, so a re-roll and a late <c>OnWeaponServicesReady</c> both end up
        /// scaled exactly once.</para>
        /// </summary>
        private float _eliteWeaponDamageMultiplier = 1f;

        /// <summary>
        /// AS3 <c>currentWeapon.damage *= 1.5</c>, applied through
        /// <c>WeaponRuntimeState.DamageScale</c> — the per-instance damage factor the ranged controller
        /// already multiplies into the finished damage product (<c>RangedWeaponController</c>'s wear
        /// penalty, which the gutsy variant's <c>dopWeapon.damage *= 2</c> also rides on).
        ///
        /// <para><b>Multiplied, not assigned.</b> The gutsy variant assigns <c>2</c> from its own tuning
        /// hook, and AS3 composes the two (<c>UnitGutsy.as:30-33</c> runs in the constructor,
        /// <c>setHero</c> afterwards), so a gutsy tier-1 hero fires at 3×. Assigning would silently
        /// cancel whichever ran first.</para>
        /// </summary>
        protected override void ScaleWeaponDamage(float multiplier)
        {
            _eliteWeaponDamageMultiplier = multiplier;

            MultiplyMountedWeaponDamage(multiplier);
        }

        /// <summary>
        /// AS3 <c>setLevel</c>'s weapon half (<c>Unit.as:1614-1621</c>), for a weapon that is about to
        /// be mounted:
        ///
        /// <code>
        /// if(currentWeapon &amp;&amp; currentWeapon.tip == 0) currentWeapon.damage *= 1 + level * 0.07;
        /// else                                              weaponSkill     *= 1 + level * 0.035;
        /// </code>
        ///
        /// <para><b>The <c>tip == 0</c> gate is load-bearing.</b> <c>WeaponType.Internal</c> is AS3's
        /// base <c>Weapon</c> class — the punch, the alicorn's light blades, the zombie spitter — and
        /// those take the damage factor. Guns, melee, thrown and magic take the <i>skill</i> factor
        /// instead, which is now carried by <see cref="EffectiveWeaponSkill"/> through the enemy
        /// stat source rather than folded into the mount's damage scale.</para>
        ///
        /// <para><b>Read from <see cref="UnitController.UnitLevel"/> rather than a stored factor.</b>
        /// The level is pushed in by <c>SetSpawnLevel</c> <i>before</i> <c>Initialize</c>, so the
        /// archetype's own <c>Initialize</c> equips its weapons with the right number on the first try;
        /// a re-roll later (the raider family re-equips from <c>ApplyPlacement</c>) also lands here and
        /// gets the same answer, which is what makes the factor idempotent without a latch.</para>
        /// </summary>
        protected virtual float LevelWeaponDamageScale(WeaponDefinition def)
        {
            if (def == null || def.weaponType != WeaponType.Internal)
            {
                return 1f;
            }

            return UnitLevelRules.WeaponDamageScale(UnitLevel);
        }

        /// <summary>
        /// The full per-mount damage multiplier a fresh mount for <paramref name="def"/> must carry:
        /// the held elite factor times the archetype's level scale. One accessor so
        /// <see cref="EquipWeapon"/> and an archetype's own post-equip tuning (the Gutsy variant's
        /// <c>*= 2</c>) compose the same three factors rather than one overwriting another.
        /// </summary>
        protected float WeaponDamageMultiplier(WeaponDefinition def)
            => _eliteWeaponDamageMultiplier * LevelWeaponDamageScale(def);

        /// <summary>The held elite factor alone, for an archetype composing it with its own factors.</summary>
        protected float EliteWeaponDamageMultiplier => _eliteWeaponDamageMultiplier;

        /// <summary>
        /// AS3 <c>UnitBossNecr.spawn()</c>'s damage scaling (<c>:669-674</c>) — a summon fights at
        /// <c>summonAtkMult</c> of its row's strength: <c>_loc4_.dam *= this.summonAtkMult</c> and
        /// <c>currentWeapon.damage/damageExpl *= this.summonAtkMult</c>.
        ///
        /// <para><b>Two multipliers, and both are multiplied rather than assigned.</b> The melee term
        /// goes through <see cref="UnitController.MeleeDamage"/>'s own per-instance factor;
        /// the weapon term is folded <i>into</i> <see cref="_eliteWeaponDamageMultiplier"/> so a later
        /// <see cref="EquipWeapon"/> — the raider family re-rolls its weapon from its own
        /// <c>ApplyPlacement</c> — stamps the product instead of cancelling one of the two factors.
        /// Assigning would be right only if a unit could never be both starred and summoned, and that is
        /// a property of today's content rather than of this method.</para>
        ///
        /// <para><b>Called after the spawn, not before.</b> The weapon mounts do not exist until
        /// <c>Initialize</c> has run, which <c>RoomUnitSpawner</c> does inside
        /// <c>SpawnUnitNow</c> — so a caller that scaled first would have nothing to scale and the
        /// <c>MultiplyMountedWeaponDamage</c> pass would be a silent no-op for any unit that equips on
        /// spawn.</para>
        /// </summary>
        /// <param name="multiplier">
        /// <c>summonAtkMult</c>: <c>1</c> is a no-op, and a value <c>&lt;= 0</c> is refused rather than
        /// applied, because a zero would leave the summon harmless in a way the oracle never produces.
        /// </param>
        public void ScaleSummonDamage(float multiplier)
        {
            if (multiplier <= 0f || Mathf.Approximately(multiplier, 1f)) return;

            ScaleMeleeDamage(multiplier);

            _eliteWeaponDamageMultiplier *= multiplier;

            MultiplyMountedWeaponDamage(multiplier);
        }

        /// <summary>
        /// <c>controller.State.DamageScale *= multiplier</c> on every mount — the shared tail of
        /// <see cref="ScaleWeaponDamage"/> and <see cref="ScaleSummonDamage"/>.
        /// </summary>
        void MultiplyMountedWeaponDamage(float multiplier)
        {
            if (_weaponMountOrder.Count == 0) return;

            for (int i = 0; i < _weaponMountOrder.Count; i++)
            {
                IWeaponController controller = _weaponMountOrder[i] != null
                    ? _weaponMountOrder[i].Controller
                    : null;
                if (controller != null)
                {
                    controller.State.DamageScale *= multiplier;
                }
            }
        }

        /// <summary>
        /// AS3's tier-4 speed block, forwarded to the brain — see
        /// <see cref="EnemyBrain.ScaleMovementSpeeds"/> for why the three speeds live there.
        /// </summary>
        protected override void ScaleMovementSpeed(float walkScale, float runScale)
        {
            _brain?.ScaleMovementSpeeds(walkScale, runScale);
        }

        /// <summary>
        /// Hand the enemy the services it needs to fire a weapon and make a sound. Called by
        /// <c>RoomUnitSpawner</c> immediately after the component is added and <i>before</i>
        /// <c>Initialize</c>, so an archetype can equip in <c>Initialize</c>/<c>OnDefinitionAssigned</c>.
        ///
        /// <para>Every argument is optional and null is a legitimate state — a bare test spawn has no
        /// container. A unit with no <paramref name="factory"/> stays unarmed (loudly, once, from
        /// <see cref="EnemyWeaponMount"/>); a unit with no <paramref name="sound"/> is silent, which is
        /// the state every enemy in the project was in until now.</para>
        /// </summary>
        public virtual void SetWeaponServices(
            IProjectileFactory factory,
            IObjectResolver resolver = null,
            ISoundService sound = null,
            PfeDebugSettings debug = null,
            PFE.Core.Rng.IRngService rng = null,
            IWeaponDefinitionProvider weaponProvider = null)
        {
            _projectileFactory = factory;
            _resolver          = resolver;
            _soundService      = sound;
            _debugSettings     = debug;
            _rng               = rng;
            _weaponProvider    = weaponProvider;

            // The archetype equips here, not in the setter itself, so the two arrival orders both
            // work. The spawner hands the services over *before* Initialize (the normal order), but a
            // later handover — a spawner built by a test, or a container that arrived after the first
            // room — reaches an archetype that already ran Initialize. EquipWeapon is idempotent per
            // id, so re-entering it costs a dictionary hit rather than a second controller.
            OnWeaponServicesReady();
        }

        /// <summary>
        /// Called whenever the weapon services are (re-)assigned. Archetypes equip their weapons here.
        /// </summary>
        protected virtual void OnWeaponServicesReady()
        {
        }

        /// <summary>
        /// The weapon table this unit resolves ids against — the injected provider when there is one,
        /// otherwise the <c>Resources</c>-backed shared instance.
        ///
        /// <para>Exposed <c>protected</c> so an archetype can ask "does this id exist?" <i>before</i>
        /// deciding what to equip, which is what the oracle's weapon roll needs: <c>Weapon.create</c>
        /// returns <c>null</c> for an unknown id and <c>Unit.getXmlWeapon</c> then falls through to the
        /// next candidate (<c>Unit.as:1470-1474</c>). A roll that could not ask would equip a
        /// non-existent weapon and leave the unit silently unarmed.</para>
        /// </summary>
        protected IWeaponDefinitionProvider WeaponDefinitionProvider =>
            _weaponProvider ?? ResourcesWeaponDefinitionProvider.Shared;

        /// <summary>
        /// Resolve a weapon id, or report that it does not exist. See <see cref="WeaponDefinitionProvider"/>.
        ///
        /// <para><b><c>virtual</c> so a boss can hand back a tuned <i>instance</i>.</b> AS3's
        /// <c>Weapon.create</c> builds a fresh weapon per unit and the constructor is free to mutate it
        /// — <c>UnitBossEncl</c> slows its launcher to <c>speed 12</c>, <c>accel 0.6</c>,
        /// <c>reload 30</c> and cuts <c>damageExpl</c> by 40 % (<c>:66-69</c>). The port's definitions
        /// are shared assets, so writing those numbers onto the row would retune every launcher in the
        /// game; the enclave's override returns a private clone instead. Nothing else overrides this,
        /// so the default path is unchanged.</para>
        /// </summary>
        protected virtual bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
            => WeaponDefinitionProvider.TryGetWeapon(weaponId, out definition);

        /// <summary>
        /// Which AS3 class's <c>setWeaponPos</c> override this unit runs — see
        /// <see cref="WeaponHoldRule"/>.
        ///
        /// <para><b>Answered by the controller, not by the mount.</b> The mount is a child component
        /// that only knows the <see cref="UnitDefinition"/>; the thing that knows whether it is standing
        /// in for a <c>UnitSentinel</c> or a <c>UnitRobobrain</c> is this controller. The base answer is
        /// <see cref="WeaponHoldRule.Base"/> — the inherited <c>Unit.setWeaponPos</c> — so an archetype
        /// that has not been mapped gets the inherited rule rather than a guess.</para>
        /// </summary>
        protected virtual WeaponHoldRule ResolveHoldRule() => WeaponHoldRule.Base;

        protected virtual float ResolveEnemyMazil() => 0f;

        /// <summary>
        /// AS3 <c>Unit.weaponSkill</c> (<c>Unit.as:314</c>, default 1) as every weapon this enemy fires
        /// sees it — the shot's spread divisor and damage factor (<c>Weapon.as:1451-1460</c>,
        /// <c>:1627-1630</c>; <c>WThrow.as:185-186</c>; <c>WClub</c>).
        ///
        /// <para><b>Three terms, all the oracle's:</b> the row's <c>&lt;comb skill&gt;</c>
        /// (<c>Unit.as:1182-1185</c>, fallback 1); the placement's <c>ai="sniper"</c> override to
        /// <b>2</b> (<c>UnitRaider.as:236-241</c>); and <c>setLevel</c>'s
        /// <c>weaponSkill *= 1 + level * 0.035</c> (<c>Unit.as:1620</c>,
        /// <see cref="UnitLevelRules.WeaponSkillScale"/>). The row value is read on every call, so a
        /// late definition, placement or spawn level is reflected without re-equipping the mount.</para>
        /// </summary>
        public float EffectiveWeaponSkill
        {
            get
            {
                UnitDefinition def = Definition;
                float baseSkill = PlacementUsesSniperSkill
                    ? 2f
                    : (def != null && def.skill > 0f ? def.skill : 1f);
                return baseSkill * UnitLevelRules.WeaponSkillScale(UnitLevel);
            }
        }

        /// <summary>
        /// The one stat source every mount this enemy builds reads live from. Cached per controller so
        /// a multi-weapon enemy — an alicorn's <c>alilight</c> and <c>alipsy</c>, a boss's gun — reuses
        /// one wrapper and one pair of delegates instead of allocating a source per mount. Both
        /// providers read live state (<see cref="ResolveEnemyMazil"/> and
        /// <c>UnitStats.PrecMultCont</c>), so every mount still observes later changes.
        /// </summary>
        private EnemyWeaponStatSource _weaponStatSource;

        /// <summary>
        /// Equip a weapon by id and return its mount. Idempotent per id: calling twice returns the same
        /// mount rather than stacking a second controller on the unit.
        ///
        /// <para><b>Why the id and not a <see cref="WeaponDefinition"/>.</b> The caller is an archetype
        /// that knows the oracle's weapon id (<c>Weapon.create(this,"alilight")</c>), and a
        /// <c>ScriptableObject</c> reference cannot be authored on a component that is created at
        /// runtime. The id is also what the oracle actually writes.</para>
        /// </summary>
        protected EnemyWeaponMount EquipWeapon(string weaponId)
            => EquipWeapon(weaponId, 0);

        /// <summary>
        /// Equip a weapon at a specific variant tier — AS3 <c>Weapon.create</c> on a
        /// <c>weap='lmg^1'</c> placement, or after <c>setHero</c>'s <c>updVariant(1)</c>.
        ///
        /// <para><b>Why the tier is a parameter and not read from the placement here.</b> This base class
        /// sees only an id; the archetype that parsed the placement is the one that knows the tier
        /// (<see cref="Archetypes.ArmedShooter.ArmedShooterController.HeldWeaponVariant"/>). Passing it in
        /// keeps the two from disagreeing about which weapon was rolled, and a caller with no tier
        /// (<c>alilight</c>, a turret's fixed gun) says 0 by simply not using this overload.</para>
        /// </summary>
        protected EnemyWeaponMount EquipWeapon(string weaponId, int variant)
        {
            if (string.IsNullOrEmpty(weaponId)) return null;
            if (_weaponMounts.TryGetValue(weaponId, out EnemyWeaponMount existing)) return existing;

            if (!TryGetWeaponDefinition(weaponId, out WeaponDefinition def) || def == null)
            {
                Debug.LogWarning(
                    $"[{GetType().Name}] no WeaponDefinition for id '{weaponId}' on '{name}'. " +
                    "The enemy fights unarmed (no projectile, no flare, no report).");
                return null;
            }

            // The tier-1 numbers, or the row itself for tier 0. Same rule the player's loadout uses —
            // one gap for both, and now one fix for both.
            def = WeaponVariantStats.Effective(def, variant);

            // One child GameObject per weapon, because a unit may carry several at once — the tr3
            // alicorn holds `alilight` and `alipsy` and fires them independently — and
            // EnemyWeaponMount is [DisallowMultipleComponent], so they cannot share a GameObject.
            var mountGo = new GameObject("Weapon_" + weaponId);
            mountGo.transform.SetParent(transform, false);

            EnemyWeaponMount mount = mountGo.AddComponent<EnemyWeaponMount>();

            // Before Initialize, so a mount that is armed and ticking in the same frame already holds
            // the right rule. See WeaponHoldRule: the hold point is a per-class constant in the oracle,
            // not one shared fraction of the body.
            mount.HoldRule = ResolveHoldRule();

            _weaponStatSource ??= new EnemyWeaponStatSource(
                mazil: ResolveEnemyMazil,
                precMultCont: () => UnitStats != null ? UnitStats.PrecMultCont : 1f,
                weaponSkillMultiplier: () => EffectiveWeaponSkill);

            mount.Initialize(def, Faction, _projectileFactory, _resolver, _soundService, _debugSettings, _rng,
                statSource: _weaponStatSource);

            // Two per-instance factors stamp every mount this unit ever builds — the starred enemy's
            // and the room level's — including one built by a re-roll long after both were known. See
            // _eliteWeaponDamageMultiplier for why the factors are held rather than applied once.
            float damageScale = WeaponDamageMultiplier(def);
            if (!Mathf.Approximately(damageScale, 1f) && mount.Controller != null)
            {
                mount.Controller.State.DamageScale *= damageScale;
            }

            _weaponMounts[weaponId] = mount;
            _weaponMountOrder.Add(mount);
            return mount;
        }

        protected override void Awake()
        {
            base.Awake();
            _brain = GetComponent<EnemyBrain>();

            // Hand ourselves over, because the brain's own Awake has ALREADY run and could not find us.
            //
            // `[RequireComponent(typeof(ZombieBrain))]` on the archetype controllers makes Unity create
            // the required component first, so `AddComponent<ZombieController>()` runs ZombieBrain.Awake
            // before this component exists at all. That Awake's `GetComponent<UnitController>()` returned
            // null and nothing ever retried it: `EnemyBrain._controller` stayed null for the unit's whole
            // life, which killed the animation (ResolveAnimState early-returns null) and threw
            // NullReferenceException on every attack. See EnemyBrain.ResolveComponents.
            _brain?.AttachController(this);
        }

        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);
            if (_brain == null)
            {
                _brain = GetComponent<EnemyBrain>();
            }

            // Again, for the mirror case: a brain added AFTER this component found no controller in its
            // own Awake either (it ran before this Initialize, or before this component existed).
            // Idempotent, so repeating the Awake-time handover costs nothing.
            _brain?.AttachController(this);

            // Re-apply the room's earMult for the same mirror case: SetLocationEarMultiplier ran before
            // Initialize, so a brain that did not exist yet took no push. Harmless when the brain did
            // exist — it is the same value written to the same field. See LocationEarMultiplier.
            if (_brain != null)
            {
                _brain.Sensors.EarMultiplier = LocationEarMultiplier;

                // ...and its sight twin, for exactly the same reason. See
                // LocationVisibilityMultiplier — the term was never written before this.
                _brain.Sensors.LocationVisiMult = LocationVisibilityMultiplier;
            }

            // The definition has only just arrived — `RoomUnitSpawner` adds the component first and
            // calls this second — so anything the brain reads out of it has to happen here rather than
            // in `Awake`, where `Stats` is still null.
            _brain?.OnDefinitionAssigned();
        }

        public override void SetTileQuery(ITileQueryService tileQuery)
        {
            base.SetTileQuery(tileQuery);
            if (_brain != null && SimLoop != null)
            {
                _brain.Initialize(tileQuery, SimLoop);
            }
        }

        /// <summary>
        /// Apply the placement's own fields, then let the brain read them — AS3's <c>setPos</c>.
        ///
        /// <para><b>Why the brain is told here rather than reading the record itself.</b> The brain holds
        /// no reference to <see cref="UnitInstance"/>: it drives a live unit through
        /// <see cref="UnitController"/> and the tile query, and the placement record is a spawn-layer
        /// object that the spawner owns. Handing it over once, at the same seam the oracle reads the
        /// placed <c>&lt;obj&gt;</c> node, keeps that direction of dependency one-way.</para>
        ///
        /// <para>The base call runs first, so a brain reading the record sees a unit whose facing has
        /// already been applied — AS3's constructor order too, where <c>storona</c> is resolved before
        /// the subclass constructor body runs (<c>Unit.as:596-613</c> before
        /// <c>UnitZombie.as:120-127</c>).</para>
        /// </summary>
        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);
            _brain?.OnPlacementApplied(placement);
        }

        public override void AttachSimulation(PFE.Core.SimClock simClock, PFE.Core.SimLoop simLoop)
        {
            base.AttachSimulation(simClock, simLoop);
            if (_brain != null && _tileQuery != null)
            {
                _brain.Initialize(_tileQuery, simLoop);
            }
        }

        public override void TakeDamage(float damage)
        {
            base.TakeDamage(damage);
            if (_brain != null && IsAlive)
            {
                RaiseDamageStagger(damage, IsDotOrIndirect(IncomingDamageType));
                _brain.OnDamaged(damage, (Vector2)transform.position * 100f);
            }
        }

        public override bool ApplyDamage(in PFE.Systems.Combat.DamageOutcome outcome)
        {
            bool broke = base.ApplyDamage(outcome);
            if (_brain != null && IsAlive)
            {
                RaiseDamageStagger(outcome.HpDamage, outcome.SuppressStagger);
                _brain.OnDamaged(outcome.HpDamage, (Vector2)transform.position * 100f);
            }
            return broke;
        }

        /// <summary>
        /// AS3 <c>Unit.damage()</c>'s stagger write (<c>Unit.as:3700-3712</c>):
        /// <c>shok = max(shok, round((rand * 0.8 + 0.2) * maxShok * 4 * damage / maxhp))</c>, clamped to
        /// <c>maxShok</c>, zeroed below 5 or when <c>param4</c> says "no stagger".
        ///
        /// <para><b>Why here.</b> <see cref="EnemyController.ApplyDamage"/> is the runtime enemy entry
        /// point (<c>DamageSystem</c> calls it with the post-mitigation <c>HpDamage</c>), and
        /// <see cref="TakeDamage"/> is the raw/indirect one; both know the health pool
        /// (<c>UnitStats.MaxHp</c>). The roll comes from the deterministic AI stream, so it does not add
        /// a new <c>UnityEngine.Random</c> site to the linted inventory.</para>
        /// </summary>
        void RaiseDamageStagger(float hpDamage, bool suppress)
        {
            if (_brain == null || hpDamage <= 0f) return;

            float maxHp = UnitStats != null ? UnitStats.MaxHp.Value : 0f;
            if (maxHp <= 0f) return;

            float roll = AiRng != null ? AiRng.NextFloat() : 0f;
            int candidate = StaggerMath.FromDamage(hpDamage, maxHp, roll, suppress);

            EnemyBlackboard blackboard = _brain.Blackboard;
            if (blackboard == null) return;
            blackboard.ShockTimerTicks = StaggerMath.Raise(blackboard.ShockTimerTicks, candidate);
        }

        /// <summary>
        /// The damage channels AS3 passes <c>param4 = true</c> for when they arrive as raw,
        /// untargeted damage: periodic effect payloads and environmental ticks
        /// (<c>Effect.as:417/423/434/438</c>, <c>Unit.as:3186</c>). A direct weapon hit of the same
        /// <see cref="DamageType"/> travels through <c>DamageSystem</c> and is <i>not</i> suppressed
        /// unless the report itself was effect-shaped (<see cref="PFE.Systems.Combat.DamageOutcome.SuppressStagger"/>).
        /// </summary>
        static bool IsDotOrIndirect(DamageType type)
        {
            switch (type)
            {
                case DamageType.Poison:
                case DamageType.Bleed:
                case DamageType.Internal:
                case DamageType.Spark:
                case DamageType.Venom:
                case DamageType.Pink:
                case DamageType.Necrotic:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The shot itself, before it is applied — see
        /// <see cref="PFE.Systems.Combat.IDamageContextSink"/>.
        ///
        /// <para><b>Why the controller and not the brain is the sink.</b> The resolver holds an
        /// <c>IDamageable</c> and nothing else; the controller is that object, and the brain is a
        /// component hanging off it. Forwarding here keeps the resolver from having to know what a brain
        /// is, and keeps <see cref="EnemyBrain"/> free of a second lifetime to reason about.</para>
        /// </summary>
        bool PFE.Systems.Combat.IDamageContextSink.OnDamageContext(in PFE.Systems.Weapons.DamageContext context)
        {
            if (_brain == null)
            {
                return false;
            }

            if (_brain.OnDamageContext(in context))
            {
                return true;
            }

            _brain.RecordDamageAttacker(in context);
            return false;
        }

        /// <summary>
        /// The shot's <i>magnitude</i>, scaled by the archetype — see
        /// <see cref="PFE.Systems.Combat.IIncomingDamageScaler"/>.
        ///
        /// <para><b>Why the brain and not the controller owns the number.</b> Same reason as
        /// <see cref="PFE.Systems.Combat.IDamageContextSink"/>: the rule is the archetype's
        /// (<c>UnitZebra.damage()</c>), and the archetype is the brain. The controller is the object
        /// the resolver holds and nothing more — a forward, not a policy.</para>
        /// </summary>
        float PFE.Systems.Combat.IIncomingDamageScaler.IncomingDamageScale(in PFE.Systems.Weapons.DamageContext context)
        {
            return _brain != null ? _brain.IncomingDamageScale(in context) : 1f;
        }

        /// <summary>
        /// Pre-report deflection hook — see <see cref="PFE.Systems.Combat.IProjectileDeflector"/>.
        /// Forwarded to the brain like the two interfaces above: the rule is the archetype's
        /// (<c>UnitDron.udarBullet</c> for <c>dron3</c>) and the controller is only the object the
        /// projectile and melee volume hold.
        /// </summary>
        bool PFE.Systems.Combat.IProjectileDeflector.TryDeflectProjectile(
            in PFE.Systems.Weapons.DamageContext context, Vector2 projectileVelocityUnitsPerSecond)
        {
            return _brain != null && _brain.TryDeflectProjectile(in context, projectileVelocityUnitsPerSecond);
        }

        protected override void OnDeath()
        {
            base.OnDeath();
            PlayDeathSound();
            if (_brain != null)
            {
                _brain.SetState(EnemyAIState.Dead);
            }
            _combatMusicEmitter?.SetAware(false);
        }

        /// <summary>
        /// The service the dissolve's one-shot sound plays through — see
        /// <see cref="UnitController.DeathSoundService"/>.
        /// </summary>
        /// <remarks>
        /// <b>This is the only thing that makes a plasma kill audible.</b> AS3's <c>Desintegr</c>
        /// constructor calls <c>Snd.ps("desintegr_f"|"liquid_f"|"freezing_f", X, Y)</c> for the four
        /// elemental tips (<c>serv/Desintegr.as:67, :74, :81, :88</c>), and the port had no sound service
        /// on the corpse path at all. The field is private to this class, so the base's virtual read is
        /// forwarded here rather than duplicated.
        /// </remarks>
        protected override ISoundService DeathSoundService => _soundService;

        /// <summary>
        /// Corpse-dropped loot lands through the same service — see
        /// <see cref="UnitController.LootDropSoundService"/>.
        /// </summary>
        protected override ISoundService LootDropSoundService => _soundService;

        /// <summary>
        /// AS3 <c>Unit.as:4316-4318</c> — <c>if(param1 == 0 &amp;&amp; sost == 1 &amp;&amp; sndDie)
        /// sound(sndDie)</c>, i.e. the unit's <c>&lt;snd die='…'/&gt;</c> row, played at the unit.
        ///
        /// <para><b>This is the whole enemy audio path.</b> Until it existed, nothing under
        /// <c>Entities/Enemies</c> or <c>Entities/Units</c> referenced <c>ISoundService</c> at all, so
        /// no enemy in the project made a sound — the alicorn's <c>die='ali'</c> (→ the three
        /// <c>sound_unit/ali1..3.wav</c> variants, already imported and already in
        /// <c>SoundCatalog</c> as the group <c>ali</c>) never played.</para>
        ///
        /// <para>The sound <b>id</b> is data (<see cref="UnitDefinition.deathSoundId"/>) and may be
        /// empty, which is the honest state for a unit whose row carries no <c>die</c> attribute. That
        /// field was declared and written by nobody for all 148 units until the unit importer was fixed
        /// in the same change — so a silent death here means the asset has not been re-imported yet,
        /// not that this call is missing.</para>
        /// </summary>
        protected virtual void PlayDeathSound()
        {
            if (_soundService == null) return;

            // AS3 `Unit.as:4316-4318` — `if(param1 == 0 && sost == 1 && sndDie) sound(sndDie)`. A death
            // that began a dissolve (`param1 > 0`) takes the dissolve's own one-shot from
            // `BeginDissolve` instead of the row's death rattle.
            if (CorpseTip != DesintegrTip.None) return;

            string id = ResolveDeathSoundId(Stats, _soundService.Has);
            if (string.IsNullOrEmpty(id)) return;

            _soundService.Play(id, transform.position);
        }

        /// <summary>
        /// The death sound id after AS3's gender swap — <c>UnitRaider.as:292-295</c>:
        /// <c>if(sndDie == "rm" &amp;&amp; !msex) sndDie = "rw";</c>.
        /// </summary>
        /// <remarks>
        /// <para><b><c>msex</c> is the row's <c>&lt;vis sex='w'&gt;</c>.</b> <c>Unit.as:1277-1281</c>
        /// sets <c>msex = false</c> for the female forms, and the raider family's death row is
        /// <c>die='rm'</c> for all of them — so <c>raider1/2/5/9</c> and <c>slaver1/3</c> are authored to
        /// die with the female voice <c>rw</c>. The port played <c>rm</c> for every one of them.</para>
        ///
        /// <para><b>The remap is conditional on the clip existing.</b> <c>rw</c> is a sound-bank id; a
        /// catalogue without it would turn the swap into silence. <paramref name="soundExists"/> is the
        /// service's <see cref="ISoundService.Has"/>, and a missing <c>rw</c> keeps the authored
        /// <c>rm</c>. A null predicate means "cannot answer" and therefore keeps the authored id —
        /// the same direction as the rest of the port's resolve-or-keep rules.</para>
        /// </remarks>
        public static string ResolveDeathSoundId(UnitDefinition definition, Func<string, bool> soundExists)
        {
            string id = definition != null ? definition.deathSoundId : null;
            if (string.IsNullOrEmpty(id)) return id;

            if (definition.gender != Gender.Female) return id;
            if (!string.Equals(id, MaleRaiderDeathSoundId, StringComparison.Ordinal)) return id;

            return soundExists != null && soundExists(FemaleRaiderDeathSoundId)
                ? FemaleRaiderDeathSoundId
                : id;
        }

        /// <summary><c>&lt;snd die='rm'&gt;</c> — the raider/slaver family's authored death id.</summary>
        public const string MaleRaiderDeathSoundId = "rm";

        /// <summary><c>sndDie = "rw"</c> for the female forms (<c>UnitRaider.as:295</c>).</summary>
        public const string FemaleRaiderDeathSoundId = "rw";
    }
}
