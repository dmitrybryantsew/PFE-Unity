using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.State;
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Particles;
using PFE.Systems.Security;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Systems.Map;
using PFE.Systems.Map.Actions;
using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    public enum TrapKind
    {
        Turret = 0,
        BearTrap = 1,
        Trigger = 2,
        Damager = 3,
        MagicWall = 4,
        Transmitter = 5,
        Destructible = 6
    }

    /// <summary>
    /// Brain for stationary emplacements, traps, turrets and triggers.
    /// The <b>composition root</b> for the six trap-family modules (thread K's uber-brain split):
    /// AS3 ships <c>UnitTurret</c>, <c>UnitTrap</c>, <c>UnitTrigger</c>, <c>UnitDamager</c>,
    /// <c>UnitMWall</c> and <c>UnitTransmitter</c> as separate classes, and the port used to fuse
    /// them behind one <c>switch (_kind)</c> in this file. Each family now lives in its own
    /// <see cref="ITrapKindModule"/> — same behavior, same docs, its own state and test surface —
    /// and this brain keeps only what the oracle shares across all emplacements: lifecycle,
    /// the freeze/disabled gates, the ten-tick perception cadence, the shared fire cooldown, and
    /// the weapon-advance tail. The unit surface the modules command is
    /// <see cref="ITrapModuleHost"/>, implemented explicitly at the bottom of this file.
    /// </summary>
    public class TrapBrain : EnemyBrain, ITrapModuleHost, IReplicatedUnitExtras
    {
        [SerializeField] protected TrapKind _kind = TrapKind.Turret;
        [SerializeField] protected bool _isArmed = true;
        [SerializeField] protected float _range = 400f;
        [SerializeField] protected float _damage = 35f;

        // The damager's tip/status, the turret's ladder/sweep/hidden state and the per-kind tick
        // bodies moved into the ITrapKindModule family files (thread K). Shared scalars stay here
        // because more than one family reads them: the latch (bear trap + trigger), the range and
        // damage figures (damager, transmitter, turret contact), the fire cooldown (damager +
        // mount-less turret fallback) and the wall's decay accumulator (kept on the host for parity
        // with the fused field; it belongs to the wall family semantically).

        [SerializeField] protected bool _disabled;

        protected int _fireCooldownTicks;
        protected float _wallDecayAccumulator;

        /// <summary>
        /// The sound service a running hum loop was started on, or null when no loop is active.
        /// Cached rather than re-read from the controller so <see cref="OnDestroy"/> can stop it after
        /// the unit's components are torn down.
        /// </summary>
        ISoundService _humSound;

        /// <summary>Whether <see cref="_humSound"/> has a live loop keyed on this brain.</summary>
        bool _humActive;

        /// <summary>Whether the sensors ran a look this tick — set by <see cref="UpdateSenses"/>'s
        /// cadence gate, read by the turret module's ladder promotions through the host.</summary>
        protected bool _lookedThisTick;

        /// <summary>The active family module, resolved from <see cref="Kind"/> by
        /// <see cref="SyncModule"/>.</summary>
        private ITrapKindModule _module;

        // ── Robot replication (ROBOT-10) ──────────────────────────────────────────────────────
        byte _replicatedEvents;
        int _lastReplicatedShots;
        byte _lastMirroredEvents;
        bool _mirroredEventsInitialized;
        bool _lastMirroredDisabled;
        bool _lastMirroredDetached;
        bool _mirroredFlagsInitialized;

        public TrapKind Kind { get => _kind; set { _kind = value; SyncModule(); } }
        public bool IsArmed { get => _isArmed; set => _isArmed = value; }

        /// <summary>
        /// This emplacement has been <b>switched off by a hacked robot terminal</b> — AS3
        /// <c>UnitTurret.sleep</c> (<c>UnitTurret.as:389</c>, set by <c>hack(0)</c>).
        ///
        /// <para><b>Why a separate flag from <see cref="IsArmed"/>.</b> <c>IsArmed</c> is the
        /// bear-trap/trigger latch — a trap that has already sprung. <c>sleep</c> is a turret that is
        /// <i>deliberately</i> inert and can be brought back by a second hack
        /// (<c>UnitTurret.as:394-406</c>). Overloading one flag would make a hacked-off turret
        /// indistinguishable from a spent bear trap, and the two are re-armed differently.</para>
        ///
        /// <para><b>It gates perception as well as firing.</b> AS3's <c>control()</c> opens with
        /// <c>if(World.w.enemyAct &lt;= 0 || this.sleep) return;</c> (<c>UnitTurret.as:572</c>) — before
        /// the cadence-gated <c>findCel()</c> — so a sleeping turret never acquires a target. Gating
        /// only the shot would leave it tracking the player with its barrel, which reads as "not
        /// hacked".</para>
        /// </summary>
        public bool Disabled
        {
            get => _disabled;
            set
            {
                _disabled = value;
                if (!value) return;

                SyncModule();
                if (_blackboard != null)
                {
                    _blackboard.TargetUnit = null;
                }

                // AS3 `hack(0)` (`UnitTurret.as:385-393`): `sleep = true; aiState = 0;` — the module
                // half (the ladder's dark-lamp reset; the lamp going dark is the only in-world signal
                // that a terminal did something).
                _module.OnDisabled();
                CeaseAllFire();

                SetState(EnemyAIState.Idle);
            }
        }

        /// <summary>
        /// The state lamp's frame index — <c>vis.osn.light.gotoAndStop(aiState + 1)</c>
        /// (<c>UnitTurret.as:310-313</c>). See <see cref="EnemyBrain.LampStateIndex"/> for why this
        /// cannot be the generic brain state. The turret module supplies its ladder state; every
        /// other family's lamp is the generic brain state.
        /// </summary>
        public override int LampStateIndex
        {
            get
            {
                // Eager, not null-guarded: a bare turret brain's lamp must read its ladder's initial
                // state — the same TurretAIStateMath.Step.Initial the fused field carried — and the
                // default kind IS Turret.
                SyncModule();
                return _module.TryGetLampStateIndex(out int lampStateIndex)
                    ? lampStateIndex
                    : base.LampStateIndex;
            }
        }

        protected override bool StopsToAttack => false;

        /// <summary>
        /// AS3 <c>UnitTurret.otryv()</c> (<c>UnitTurret.as:443-463</c> + <c>Unit.as:3124-3136</c>):
        /// the telekinetic tear-off. A boss mount (<c>turret5</c>) is a no-op and stays fixed; tips
        /// 0/2/4 emit 20 <c>iskr_bul</c> sparks, sleep (disabled), drop their target, pay their XP
        /// once and then clear it, and clear <c>fixed</c>. Every other tip simply clears <c>fixed</c>,
        /// matching the base <c>Unit.otryv()</c>.
        /// </summary>
        public virtual void DetachFromMount()
        {
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            SyncModule();

            if (_controller == null)
            {
                return;
            }

            if (_module is TurretTrapModule turret)
            {
                // `if(this.turrettip == 5) return;` — the boss mount does not tear off at all.
                if (turret.IsBossMount)
                {
                    return;
                }

                if (turret.TearsOffWhenLevitated)
                {
                    Vector2 centrePixels =
                        (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                        + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);

                    _controller.EmitParticle(
                        "iskr_bul",
                        centrePixels,
                        new ParticleSpec { Kol = TurretMountMath.OtryvSparkCount });

                    // `sleep = true; aiState = 0; currentWeapon.findCel = false; warn = 0;`
                    Disabled = true;

                    // `if(xp > 0) loc.takeXP(xp, X, Y, true); xp = 0;`
                    if (_controller.XpReward > 0)
                    {
                        _controller.AwardXpToPlayer();
                    }
                    _controller.SetXpReward(0);
                }
            }

            _controller.SetDetached();
        }

        protected override void Awake()
        {
            base.Awake();
            ApplyDefinitionTuning();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            ApplyDefinitionTuning();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyDefinitionTuning();
        }

        /// <summary>
        /// Resolve the family from the definition id — the fused switch's dispatch key. The family
        /// modules themselves never re-derive it; the oracle's families are classes, and the placed
        /// unit's id is the only carrier the port has.
        /// </summary>
        protected virtual void ApplyDefinitionTuning()
        {
            if (_controller == null || _controller.Definition == null) return;
            UnitDefinition def = _controller.Definition;

            if (def.damage > 0) _damage = def.damage;

            string id = def.id != null ? def.id.ToLowerInvariant() : "";
            if (id.Contains("turret")) _kind = TrapKind.Turret;
            else if (id.Contains("trap")) _kind = TrapKind.BearTrap;
            else if (id.Contains("trig")) _kind = TrapKind.Trigger;
            else if (id.Contains("dam")) _kind = TrapKind.Damager;
            else if (id.Contains("wall") || id.Contains("mwall")) _kind = TrapKind.MagicWall;
            else if (id.Contains("transm")) _kind = TrapKind.Transmitter;
            else if (id.Contains("destr")) _kind = TrapKind.Destructible;

            SyncModule();
            _module.ApplyDefinitionTuning(def);
        }

        /// <summary>
        /// (Re)build the family module when the resolved kind changes — eagerly from
        /// <see cref="ApplyDefinitionTuning"/> and the <see cref="Kind"/> setter (controllers pin
        /// their family in <c>Awake</c>), lazily at the top of <see cref="SimTick"/> as defence
        /// against any other writer. Per-kind state lives on the module, so a kind swap builds a
        /// fresh module exactly as the fused code's switch used to read the freshly-written kind.
        /// </summary>
        public void SyncModule()
        {
            if (_module != null && _module.Kind == _kind)
            {
                return;
            }

            _module = TrapKindModules.Create(_kind, this);
        }

        /// <summary>
        /// Called once with this unit's <see cref="UnitInstance"/> after the controller has applied
        /// the placement's own fields — the per-family half (the turret's sweep table and aim, the
        /// charge's initial visibility) dispatches to the module; the shared sensor/alarm-script
        /// half stays on the base.
        /// </summary>
        public override void OnPlacementApplied(UnitInstance placement)
        {
            _placement = placement;
            base.OnPlacementApplied(placement);
            SyncModule();
            _module.OnPlacementApplied(placement);
        }

        /// <summary>
        /// The placement this unit was spawned from, kept because <c>allid</c> lives there.
        ///
        /// <para><b>Why the brain holds it and not the controller.</b> <c>UnitController.ApplyPlacement</c>
        /// copies out the fields it needs and lets the record go — its own doc says the placement "is not
        /// reachable from the brain afterwards". The trigger's pairing tag is a placement attribute with
        /// no home on the definition (it is per-<i>placement</i>, and two <c>damshot</c>s in one room
        /// differ only by it), so this is the one caller that has to keep the reference. Same shape as
        /// <c>EnemyBrain</c>'s <c>_digger</c> and <c>_hasAuthoredAlarmScript</c>.</para>
        /// </summary>
        private UnitInstance _placement;

        /// <summary>
        /// This unit's own <c>allid</c> placement tag, or <c>""</c>. The damager half of
        /// <c>UnitTrigger</c>'s pairing (<c>UnitTrigger.as:386-392</c>).
        /// </summary>
        public string PlacementAllId =>
            _placement != null ? _placement.GetAttribute("allid", string.Empty) ?? string.Empty : string.Empty;

        public override void SimTick(int tickIndex)
        {
            // Host-authority gate: a joined client mirrors traps from the snapshot and must never
            // run the ladder, wake damagers, pulse transmitter damage or self-destruct on a stale
            // support tile.
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            // ── AS3's freeze gate ───────────────────────────────────────────────────────────────────
            //
            // `UnitTurret.control()` opens with `if(World.w.enemyAct <= 0 || this.sleep) return;`
            // (`UnitTurret.as:572`), before the `aiTCh` decrement at :576 and before the cadence-gated
            // `findCel()` at :638 (`enemyAct > 1 && aiTCh % 10 == 1`). So a frozen emplacement neither
            // acquires a target nor advances its cadence.
            //
            // This override deliberately does NOT call `base.SimTick` — see the perception note below —
            // so it cannot inherit the gate that lives there. It has to be repeated here.
            //
            // What still runs: the oracle's return is from `control()` only. `forces()`, `run()`,
            // `actions()` and `animate()` are all outside it (`Unit.as:1806-1840`), so the emplacement
            // keeps drawing and its weapon mount keeps advancing — which is why `TickWeapons()` is
            // called here exactly as the live path's own tail calls it.
            if (EnemyActivity.IsFrozen)
            {
                CeaseAllFire();
                StopHum();
                AdvanceModuleVisual();
                TickWeapons();
                return;
            }

            // ── A hacked-off turret ────────────────────────────────────────────────────────────────
            //
            // AS3 `if(World.w.enemyAct <= 0 || this.sleep) return;` (UnitTurret.as:572) — the return is
            // from control() only, so the mount keeps advancing and the sprite keeps drawing. That is
            // why TickWeapons() still runs and why the trigger is released explicitly: a turret that
            // was firing when it was hacked must stop, not finish its burst.
            if (_disabled)
            {
                CeaseAllFire();
                StopMovement();
                StopHum();
                AdvanceModuleVisual();
                TickWeapons();
                return;
            }

            // A stunned emplacement holds its fire; the per-family modules also gate their own
            // perception and firing, so a stunned turret neither acquires nor shoots.
            if (_controller != null && _controller.IsStunned)
            {
                CeaseAllFire();
            }

            if (_fireCooldownTicks > 0) _fireCooldownTicks--;

            // Stationary emplacements never run motor locomotion
            StopMovement();

            if (_controller == null || !_controller.IsAlive)
            {
                StopHum();
                AdvanceModuleVisual();
                return;
            }

            // ── Perception, BEFORE the family dispatch ──────────────────────────────────────────────
            //
            // AS3's traps are not exempt from the base perception entry: `UnitTurret.control()` runs
            // the shared `findCel()` on the same tick as its own branch (`UnitTurret.as:648</c>), and
            // `UnitTrap`/`UnitTrigger`/`UnitDamager`/`UnitMWall` are all ordinary `Unit`s that call
            // `super.control()`. This used to jump straight to its own switch, so
            // `EnemySensors.Evaluate` — the ONLY writer of `EnemyBlackboard.TargetUnit` in the whole
            // project — never ran for ANY trap-family unit, and every
            // `if (_blackboard.TargetUnit == null) return;` in the family bodies was unconditionally
            // true. That is the reported "turrets never target the player and never attack": not per
            // unit, per family.
            UpdatePerception(tickIndex);

            SyncModule();
            _module.Tick(tickIndex);

            // Advance whatever the controller equipped, last, so the aim this tick published is the
            // one the weapon consumes — the same order the base ends its own tick with.
            TickWeapons();
        }

        /// <summary>
        /// Advance a timeline-driven family visual by one 30 Hz frame without running the family's
        /// decisions. <see cref="ITrapKindModule.Tick"/> also steps it at its head, so the normal
        /// path advances exactly once per tick; this is for the frozen, disabled and dead branches,
        /// which return before dispatch — the same reason those branches still draw a brain's
        /// animation in AS3 (<c>Unit.as:1806-1840</c>).
        /// </summary>
        private void AdvanceModuleVisual()
        {
            SyncModule();
            _module.TickVisual();
        }

        private void CeaseAllFire()
        {
            if (_controller is EnemyController enemy)
            {
                enemy.SetAllWeaponMountsFiring(false);
            }
        }

        // ── Perception cadence ───────────────────────────────────────────────────────────────────────
        //
        // An emplacement in AS3 looks once every ten ticks, not every tick:
        //
        //    if(World.w.enemyAct > 1 && aiTCh % 10 == 1)
        //    {
        //       ...
        //       if(!stun && this.findCel())
        //
        // (`UnitTurret.as:638`). `findCel` is where the candidate list is built *and* where the line of
        // sight is traced, so one gate throttles both — which is exactly what the oracle does.
        //
        // The port ran it every tick. Measured 2026-10-27: nine traps at 0.516 ms each were 4.65 ms of a
        // 9.64 ms tick — 48 % of the entire dispatch loop — for emplacements whose own logic is a handful
        // of comparisons. The cost was never trap logic; it was unit perception running at 30 Hz on
        // something that has no business looking that often. See docs/Perf_FpsLoss_Plan_2026-10-27.md §9.
        //
        // WHY THE PHASE IS `RaycastPhase` AND NOT `0`. EnemySensors.Evaluate traces the line of sight only
        // on `tickIndex % RaycastThrottleInterval == RaycastPhase` (`EnemySensors.cs`). A trap that looked
        // on any other phase would evaluate with `shouldRaycast` false on every one of its looks, so it
        // would never establish line of sight and never acquire a target — a silent behavioural
        // regression with no error and no failing test. Both the interval and the phase are read off the
        // sensor rather than restated here so the two cannot drift apart.
        //
        // `UpdateSenses` and not `UpdatePerception`: the timer countdowns in the base run every tick in
        // AS3 too, and throttling them would make a stun last ten times longer.
        protected override void UpdateSenses(int tickIndex)
        {
            // The stagger lives in the sensor, not here: this override used to restate the phase as
            // `tickIndex % cadence == RaycastPhase`, which ignores `RaycastStagger` — and a staggered
            // trap would then have set `_lookedThisTick` on a tick the base class skips, so it would
            // report "I looked" while sampling nothing, forever. One predicate, two readers.
            _lookedThisTick = EnemyActivity.RunsCadence && _sensors.ShouldSampleOn(tickIndex);

            if (!_lookedThisTick)
            {
                return;
            }

            base.UpdateSenses(tickIndex);
        }

        /// <summary>
        /// Hand the equipped weapon its sweep and elevation limit — the <c>currentWeapon</c> half of
        /// <c>putLoc</c>, called by the controller whichever side arrives second (the placement or
        /// the mount). Forwards to the family module; every family but the turret ignores it.
        /// </summary>
        public void ApplySweepToWeapon(EnemyWeaponMount mount)
        {
            SyncModule();
            _module.ApplySweepToWeapon(mount);
        }

        /// <summary>
        /// AS3 <c>UnitDamager.command("dam")</c> → <c>activate()</c> — the public seam a room script's
        /// <c>&lt;s act="dam" targ="…"/&gt;</c> reaches (via the controller's <c>Command</c> override).
        /// The activation decision lives in <see cref="DamagerTrapModule"/>; the blast it triggers
        /// stays here as <see cref="DetonateBomb"/> because it is Unity-bound.
        /// </summary>
        /// <returns><c>true</c> when the command was understood, even if the charge was already spent.</returns>
        public bool ActivateDamager()
        {
            if (_kind != TrapKind.Damager || _controller == null) return false;

            SyncModule();
            return _module.TryActivate();
        }

        /// <summary>
        /// AS3 <c>UnitTurret.command("shoot")</c> → <c>currentWeapon.attack()</c>
        /// (<c>UnitTurret.as:470-473</c>) — the public seam a room script's
        /// <c>&lt;s act="shoot" targ="…"/&gt;</c> reaches, via <c>TurretController.Command</c>.
        ///
        /// <para><b>Two shipped rooms use it</b> and both are challenge rooms:
        /// <c>buttons1</c>'s <c>knop1</c> (at 24,6) fires the <c>wturret</c> authored as
        /// <c>buttons1_a2</c> at (43,4), and <c>talisman</c>'s area at (3,3) fires
        /// <c>talisman_a2</c>. Neither needs the shot to clear the room, which is why its absence read
        /// as "the turret ignores the button" rather than as a block.</para>
        ///
        /// <para><b>Gated on the kind, exactly like <see cref="ActivateDamager"/>.</b> One controller
        /// serves the whole trap family, so <c>TrapKind</c> is the class test — a bear trap a script
        /// mistakenly addresses <c>shoot</c> to answers <c>false</c> and takes the ordinary "no such
        /// verb" path, which is what the oracle does by not having the method.</para>
        /// </summary>
        /// <returns><c>true</c> when the command was understood, whether or not a round leaves the
        /// barrel (the weapon's own cooldown decides that, as in the oracle).</returns>
        public bool ShootTurret()
        {
            if (_kind != TrapKind.Turret || _controller == null) return false;

            SyncModule();
            return _module.TryShoot();
        }

        /// <summary><c>UnitTurret.hack(mode)</c>'s ladder half — forwards to the turret module.</summary>
        public void OnHacked(int mode)
        {
            SyncModule();
            _module.OnHacked(mode);
        }

        /// <summary><c>UnitTurret.command("port")</c>'s <c>aiState = 2; aiTCh = 60;</c> tail.</summary>
        public void SetTurretLadderState(int state, int ticks)
        {
            SyncModule();
            if (_module is TurretTrapModule turret)
            {
                turret.SetLadderState(state, ticks);
            }
        }

        /// <summary>The live damager state — 0 dormant, 1 awake, 2 disarmed. Forwarded from the damager module;
        /// 0 for every other family.</summary>
        public int DamagerStatus => (_module as DamagerTrapModule)?.Status ?? 0;

        /// <summary>The resolved <c>&lt;un tip&gt;</c> — 1 shooter, 2 thrower, 3 charge. Forwarded from
        /// the damager module.</summary>
        public int DamagerTip => (_module as DamagerTrapModule)?.Tip ?? DamagerTrapRules.DefaultTip;

        /// <summary>Whether a trigger trap has been disarmed (<c>UnitTrigger.status == 2</c>).</summary>
        public bool IsTriggerDisarmed => (_module as TriggerTrapModule)?.Status == TriggerTrapModule.StatusDisarmed;

        /// <summary>The turret mount's <c>hidden</c> shutter flag (0 open, 1 shutter, 2 inert).</summary>
        public int TurretHidden
        {
            get
            {
                SyncModule();
                return _module is TurretTrapModule turret ? turret.Hidden : 0;
            }
        }

        /// <summary>The turret ladder's current <c>aiSpok</c> — 0 for other families.</summary>
        public int TurretSpok
        {
            get
            {
                SyncModule();
                return _module is TurretTrapModule turret ? turret.AIState.Spok : 0;
            }
        }

        /// <summary>The blackboard's current target unit — read by tests after Hack(1) drops it.</summary>
        public UnitController BlackboardTarget => _blackboard?.TargetUnit;

        /// <summary>AS3 <c>UnitTrap.disarm()</c> when armed — snaps the jaws without self-damaging.</summary>
        public bool DisarmBearTrap()
        {
            if (_kind != TrapKind.BearTrap) return false;
            SyncModule();
            return (_module as BearTrapModule)?.DisarmAndSnap() ?? false;
        }

        /// <summary>AS3 <c>UnitTrap.disarm()</c> when sprung — re-arms the trap for the player faction.</summary>
        public bool RearmBearTrapForPlayer()
        {
            if (_kind != TrapKind.BearTrap) return false;
            SyncModule();
            bool rearmed = (_module as BearTrapModule)?.RearmForPlayer() ?? false;
            if (rearmed && _placement != null)
            {
                _placement.SetAttribute("rearm", "1");
                _placement.fraction = FactionType.Player;
            }
            return rearmed;
        }

        /// <summary>AS3 <c>UnitTrigger.disarm()</c> — permanently disarms a trigger trap.</summary>
        public bool DisarmTrigger()
        {
            if (_kind != TrapKind.Trigger) return false;
            SyncModule();
            return (_module as TriggerTrapModule)?.Disarm() ?? false;
        }

        /// <summary>AS3 <c>UnitDamager.disarm()</c> — permanently disarms a damager trap.</summary>
        public bool DisarmDamager()
        {
            if (_kind != TrapKind.Damager) return false;
            SyncModule();
            return (_module as DamagerTrapModule)?.TryDisarm() ?? false;
        }

        /// <summary>
        /// Death hook called by <see cref="TrapController.OnDeath"/> so an armed trigger fires
        /// <c>activate()</c> on destruction (<c>UnitTrigger.as:291-298</c>) and a live bomb damager
        /// detonates when destroyed (<c>UnitDamager.as:321-332</c>).
        /// </summary>
        public void OnControllerDeath()
        {
            StopHum();

            SyncModule();
            if (_module is TriggerTrapModule trigger)
            {
                trigger.OnUnitDeath();
            }
            else if (_module is DamagerTrapModule damager
                     && DamagerTrapRules.IsBomb(damager.Tip)
                     && damager.Status != DamagerTrapModule.StatusDisarmed)
            {
                DetonateBomb();
            }
        }

        /// <summary>
        /// <c>UnitTurret.alarma()</c> (<c>UnitTurret.as:343-362</c>) — a mount that is shot at or hears a
        /// neighbour jumps <b>straight to <c>aiState 3</c></b> with a full awareness budget, skipping the
        /// 30..39-tick spotted delay. The base-class alarm (which runs first) promotes
        /// <c>Idle</c>/<c>Patrol</c> to <c>Alert</c>, which for a turret only ever moved the generic
        /// enum and left the ladder — and therefore the lamp — where it was; the family's half is the
        /// module hook below.
        /// </summary>
        public override void OnDamaged(float amount, Vector2 damageSourcePx)
        {
            base.OnDamaged(amount, damageSourcePx);

            _replicatedEvents ^= PFE.Sim.State.SimUnitState.RobotEventHit;

            SyncModule();
            _module.OnDamaged();
        }

        protected override bool IsTargetInAttackRange()
        {
            if (_blackboard.TargetUnit == null) return false;

            SyncModule();
            return _module.IsTargetInAttackRange();
        }

        protected override void ExecuteAttackAction()
        {
            if (_controller == null || !_controller.IsAlive || _blackboard.TargetUnit == null) return;

            // Ranged direct attack or contact attack — the fallback the damager and the mount-less
            // turret use; a mounted turret fires through its weapon instead.
            Vector2 targetPos = (Vector2)_blackboard.TargetUnit.transform.position * 100f;
            var pending = PendingDamage.Direct(
                DamageContext.Contact(_damage > 0 ? _damage : 15f, DamageType.PhysicalBullet),
                _blackboard.TargetUnit,
                targetPos);

            if (_controller.DamageSystem != null)
            {
                _controller.DamageSystem.Report(pending);
            }
            else
            {
                _controller.TryContactAttack(_blackboard.TargetUnit, 1f);
            }
        }

        /// <summary>
        /// The tip-3 arm — AS3 <c>activate()</c> → <c>iExpl()</c> → <c>disarm()</c>.
        ///
        /// <para><b>Every number is a literal in the oracle, not data.</b> <c>setWeapon()</c> writes
        /// <c>damageExpl = 250</c>, <c>destroyExpl = 1000</c>, <c>explRadius = 200</c> for
        /// <c>tipDamager == 3</c> (<c>:166-172</c>) and <c>iExpl</c> anchors the bullet at
        /// <c>(X, Y - 20)</c> because a charge never builds a <c>currentWeapon</c> (<c>:357-362</c>).
        /// They live in <see cref="DamagerTrapRules"/> with their citations and are asserted by a
        /// fixture.</para>
        ///
        /// <para><b>Order: tiles, then bodies, then the visual.</b> That is <c>explRun</c>
        /// (<c>Bullet.as:705-720</c>) and it is the same order a mine and a thrown grenade use here.</para>
        ///
        /// <para><b>Why it stays on the brain.</b> The blast is Unity-bound — tile sweep through
        /// <see cref="ITileQueryService"/>, body sweep through <c>Physics2D.OverlapCircleAll</c>,
        /// particle and sound emission — so it is an effect the module decides about
        /// (<see cref="ITrapModuleHost.DetonateSatchelCharge"/>) but does not own.</para>
        /// </summary>
        protected virtual void DetonateBomb()
        {
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            Vector3 centre = transform.position
                + Vector3.up * (DamagerTrapRules.BombCentreOffsetPixels * DamagerTrapRules.PixelToUnit);
            float radius = DamagerTrapRules.BombRadiusPixels * DamagerTrapRules.PixelToUnit;

            // `if(this.destroy > 0) this.explDestroy()` — the charge's 1000 is tile hp per hit.
            // The trap's own room binding feeds the tile sweep; a trap with no room (a bare test
            // spawn) still sweeps props, and finds no tiles — the oracle's answer for no Location.
            ExplosionTileDamage.Apply(_tileQuery, centre, radius, DamagerTrapRules.BombDestroyTiles,
                                      DamageType.Explosive, DecalType.None);

            var context = DamageContext.Blast(DamagerTrapRules.BombDamage, DamageType.Explosive,
                                              DamagerTrapRules.BombDestroyTiles);

            Collider2D[] hits = Physics2D.OverlapCircleAll(centre, radius);
            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null || hit.isTrigger) continue;

                var damageable = hit.GetComponent<IDamageable>();
                if (damageable == null || !damageable.CanBeHit) continue;

                // The charge itself is left out of the sweep and removed explicitly below. AS3 includes
                // the owner in `explBlast`'s loop and lets the child bullet kill it three frames later;
                // that ordering is invisible in the game (the charge is gone either way) and cannot be
                // reproduced through the resolver, which reports rather than resolves.
                if (damageable is Component self && self.transform == transform) continue;

                if (_controller.DamageSystem != null)
                {
                    // `factionMultiplier: 1` — AS3's blast builds `weap = null`, so the
                    // `this.weap && owner.fraction == …` gate short-circuits and a charge hurts its own
                    // side at full strength. Same reasoning as the mine's.
                    // Shape and throw: `UnitDamager.iExpl()` (`UnitDamager.as:334-352`) calls
                    // `Bullet.iExpl(...)`, which sets `otbros = 10` and leaves `explTip` at 1 — a blast
                    // shape, so the charge pushes its victims like a grenade does
                    // (`Bullet.as:694-703`).
                    _controller.DamageSystem.Report(PendingDamage.Explosion(
                        context, damageable, hit.transform.position, centre, radius,
                        factionMultiplier: 1f,
                        blastKnockback: DamagerTrapRules.BombOtbros,
                        isBlastShape: true));
                }
                else
                {
                    // Headless / no resolver: the number is still the oracle's, the reduction is not.
                    damageable.TakeDamage(DamagerTrapRules.BombDamage);
                }
            }

            EmitBombVisuals(centre);

            // `budilo(X, Y, 1500)` — the D_EXPL arm of `explVis` (`Bullet.as:972`).
            Budilo(1500f);

            // `disarm()` → `loc.remObj(this)`: the charge is consumed. Routed through the ordinary death
            // path so the room RECORD learns it is gone — a record that still says "alive" respawns the
            // charge on every re-entry, which is the defect `RoomUnitSpawner.OnUnitDied` exists to stop.
            // Named divergence: AS3's `remObj` does not run `die()`, so the authored
            // `<scr eve="die">` on `room_1_4`'s `trExpl1` fires here and would not in the oracle.
            _controller.TakeDamage(float.MaxValue);
        }

        /// <summary>
        /// <c>explVis()</c>'s D_EXPL arm (<c>Bullet.as:962-977</c>) — <c>expl</c>, <c>flare</c>,
        /// <c>iskr ×16</c> and <c>expl_e</c>.
        ///
        /// <para><b>The table is not restated here.</b> <see cref="ExplosionVisualRules.Plan"/> already
        /// owns it (and every other damage type's), so this method only converts the centre to pixels and
        /// forwards. <c>visExpl</c> is <c>null</c> on purpose: a charge has no weapon, so the per-weapon
        /// override branch cannot fire.</para>
        ///
        /// <para><b>Not modelled:</b> the underwater arm (<c>explw</c>/<c>bubble</c>/<c>expl_uw</c>) —
        /// the brain has no water query — and <c>World.w.quake</c>. Both are named rather than silently
        /// approximated.</para>
        /// </summary>
        void EmitBombVisuals(Vector3 centre)
        {
            if (_controller == null) return;

            var emits = new List<ParticleEmit>(4);
            if (!ExplosionVisualRules.Plan(visExpl: null, DamageType.Explosive, inWater: false,
                                           isInitialPulse: true, rng: null, emits: emits,
                                           out string soundId))
            {
                return;
            }

            Vector2 centrePixels = (Vector2)centre * TileQueryConstants.UnitToPixel;
            for (int i = 0; i < emits.Count; i++)
            {
                ParticleEmit emit = emits[i];
                _controller.EmitParticle(emit.Id,
                    centrePixels + new Vector2(emit.OffsetX, -emit.OffsetY), emit.Spec);
            }

            if (!string.IsNullOrEmpty(soundId))
            {
                (_controller as EnemyController)?.Sound?.Play(soundId, centre);
            }
        }

        protected override string ResolveAnimState()
        {
            // Flash vector MovieClips / no blit rows (guide 18 §7)
            return null;
        }

        // ── IReplicatedUnitExtras (ROBOT-10) ─────────────────────────────────────────────────────────

        public void StampReplicatedExtras(ref SimUnitState state)
        {
            SyncModule();

            if (_disabled) state.RobotFlags |= SimUnitState.RobotFlagDisabled;

            switch (_kind)
            {
                case TrapKind.Turret:
                    if (_module is TurretTrapModule turret)
                    {
                        state.RobotAux = (byte)((state.RobotAux & ~SimUnitState.RobotAuxHiddenMask)
                            | (turret.Hidden & SimUnitState.RobotAuxHiddenMask));
                        state.RobotState = (byte)Mathf.Clamp(turret.AIState.State, 0, 255);
                    }

                    state.RobotLamp = (byte)Mathf.Clamp(LampStateIndex, 0, 255);

                    EnemyWeaponMount turretMount = (_controller as TurretController)?.TurretWeaponMount;
                    if (turretMount != null)
                    {
                        if (turretMount.Controller is RangedWeaponController ranged)
                        {
                            state.RobotAngle = SimUnitState.EncodeRobotAngleDegrees(
                                ranged.State.Rot * Mathf.Rad2Deg);
                        }

                        TrackReplicatedShots(turretMount.ShotsFired);
                    }
                    break;

                case TrapKind.Transmitter:
                    if (_module is TransmitterTrapModule transmitter)
                    {
                        state.RobotTransmitter = SimUnitState.EncodeUnitByte(transmitter.UpKoef);
                    }

                    if (_controller is TrapController trap && trap.IsFixed)
                    {
                        state.RobotAux |= SimUnitState.RobotAuxTransmitterFixed;
                    }
                    break;

                case TrapKind.Damager:
                    EnemyWeaponMount damagerMount = (_controller as TrapController)?.DamagerWeaponMount;
                    if (damagerMount != null) TrackReplicatedShots(damagerMount.ShotsFired);
                    break;
            }

            state.RobotEvents = _replicatedEvents;
        }

        public void ApplyReplicatedExtras(in SimUnitState state)
        {
            SyncModule();

            bool disabled = (state.RobotFlags & SimUnitState.RobotFlagDisabled) != 0;
            if (_disabled != disabled)
            {
                Disabled = disabled;
            }

            byte changed = _mirroredEventsInitialized
                ? (byte)(state.RobotEvents ^ _lastMirroredEvents)
                : (byte)0;
            _mirroredEventsInitialized = true;
            _lastMirroredEvents = state.RobotEvents;

            if (_module is TurretTrapModule turret)
            {
                turret.ApplyMirroredState(
                    state.RobotAux & SimUnitState.RobotAuxHiddenMask,
                    state.RobotState);

                EnemyWeaponMount mount = (_controller as TurretController)?.TurretWeaponMount;
                if (mount != null && mount.Controller is RangedWeaponController ranged)
                {
                    float radians = SimUnitState.DecodeRobotAngleDegrees(state.RobotAngle) * Mathf.Deg2Rad;
                    ranged.State.Rot = radians;
                    ranged.ForceRot = radians;
                }
            }
            else if (_module is TransmitterTrapModule transmitter)
            {
                transmitter.ApplyMirroredUpKoef(SimUnitState.DecodeUnitByte(state.RobotTransmitter));
                if (_controller is TrapController trap)
                {
                    trap.Pinned = (state.RobotAux & SimUnitState.RobotAuxTransmitterFixed) != 0;
                }
                if (_controller != null && _controller.IsAlive)
                {
                    DriveMirroredTransmitter(transmitter, changed);
                }
                else
                {
                    StopHum();
                }
            }

            bool detached = (state.RobotFlags & SimUnitState.RobotFlagDetached) != 0;
            if (_mirroredFlagsInitialized && detached && !_lastMirroredDetached && _controller != null)
            {
                Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                    + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
                _controller.EmitParticle("iskr_bul", centre, new ParticleSpec
                {
                    Kol = TurretMountMath.OtryvSparkCount,
                });
            }
            _lastMirroredDetached = detached;
            _mirroredFlagsInitialized = true;

            if (state.IsDead) return;
            if ((changed & SimUnitState.RobotEventMuzzle) != 0) PlayMirroredMuzzleCue();
            if ((changed & SimUnitState.RobotEventHit) != 0) PlayMirroredHitCue();
        }

        public void ApplyMirroredDeath()
        {
            if (_controller == null) return;

            TrapController controller = _controller as TrapController;
            (controller as TurretController)?.TurretWeaponMount?.SetHeldVisualVisible(false);
            controller?.DamagerWeaponMount?.SetHeldVisualVisible(false);
            StopHum();

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);

            int metalParts = _kind == TrapKind.Turret ? 4
                : (_kind == TrapKind.Transmitter ? TransmitterRules.MetalPartsOnDeath : 0);
            for (int i = 0; i < metalParts; i++) _controller.EmitParticle("metal", centre);
            if (_kind == TrapKind.Turret) _controller.EmitParticle("miniexpl", centre);

            TurretPartPresenter parts = GetComponentInChildren<TurretPartPresenter>(true);
            if (parts != null) parts.SyncFromBody();
        }

        private void TrackReplicatedShots(int shots)
        {
            if (shots > _lastReplicatedShots)
            {
                _replicatedEvents ^= SimUnitState.RobotEventMuzzle;
            }
            _lastReplicatedShots = shots;
        }

        private void PlayMirroredMuzzleCue()
        {
            if (_controller == null) return;

            EnemyWeaponMount mount = (_controller as TurretController)?.TurretWeaponMount
                ?? (_controller as TrapController)?.DamagerWeaponMount;
            string flare = mount != null && mount.Definition != null ? mount.Definition.muzzleFlareId : null;
            if (string.IsNullOrEmpty(flare)) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle(flare, centre);
        }

        private void PlayMirroredHitCue()
        {
            if (_controller == null) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle("iskr_bul", centre);
            (_controller as EnemyController)?.Sound?.Play("hit_metal", transform.position);
        }

        private void DriveMirroredTransmitter(TransmitterTrapModule transmitter, byte changedEvents)
        {
            float volume = 0f;
            UnitController player = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player != null && player.IsAlive && _controller != null)
            {
                RoomInstance room = _controller.Room;
                if (room == null || ReferenceEquals(room, player.Room))
                {
                    Vector2 selfFeetPixels = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel;
                    Vector2 selfSize = _controller.SpriteSizePixels;
                    Vector2 playerFeetPixels = (Vector2)player.transform.position * TileQueryConstants.UnitToPixel;
                    float distance = TransmitterRules.DistancePixels(
                        selfFeetPixels, selfSize, playerFeetPixels, player.SpriteSizePixels);

                    if (distance < TransmitterRules.HumRangePixels)
                    {
                        float proximity = TransmitterRules.HumFactor(distance);
                        volume = TransmitterRules.AudibleVolume(proximity, transmitter.UpKoef);
                        if (room != null && !room.isActive) volume = 0f;
                    }
                }
            }

            ((ITrapModuleHost)this).SetHum(TransmitterRules.SoundId, volume);

            if ((changedEvents & SimUnitState.RobotEventTransmitterPulse) != 0)
            {
                ((ITrapModuleHost)this).EmitParticle(
                    TransmitterRules.ParticleId,
                    new Vector2(0f, TransmitterRules.NecroNoiseOffsetPixels),
                    volume);
            }
        }

        // ── ITrapModuleHost ────────────────────────────────────────────────────────────────────────────
        //
        // The explicit surface the family modules command. Each member is a forwarder onto the
        // protected brain/unit machinery the fused methods used to reach directly — no member
        // re-derives anything, so the module view and the brain view cannot drift apart.

        UnitController ITrapModuleHost.Controller => _controller;
        EnemyBlackboard ITrapModuleHost.Blackboard => _blackboard;
        EnemySensors ITrapModuleHost.Sensors => _sensors;

        /// <summary>
        /// <c>World.w.gg</c> — the global the transmitter reads three times
        /// (<c>UnitTransmitter.as:91, 109</c>). The player is not a candidate the sensors pick; it is
        /// whoever holds the single-player slot, which is why this goes through the slot context and
        /// not through <see cref="EnemyBlackboard.TargetUnit"/>.
        /// </summary>
        UnitController ITrapModuleHost.Player => PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);

        /// <summary>
        /// <c>loc == World.w.gg.loc</c>. A unit with no room is a fixture spawn and answers
        /// <c>true</c>, because the oracle always has a location — the alternative would silently
        /// disable every transmitter in a test scene.
        /// </summary>
        bool ITrapModuleHost.IsPlayerInSameRoom(UnitController player)
        {
            if (player == null) return false;
            if (_controller == null) return true;

            RoomInstance room = _controller.Room;
            return room == null || ReferenceEquals(room, player.Room);
        }

        /// <summary><c>loc.active</c> — no room is the fixture case and reads as live.</summary>
        bool ITrapModuleHost.RoomActive
        {
            get
            {
                RoomInstance room = _controller != null ? _controller.Room : null;
                return room == null || room.isActive;
            }
        }

        EnemyWeaponMount ITrapModuleHost.TurretMount =>
            _controller is TurretController turretController ? turretController.TurretWeaponMount : null;

        int ITrapModuleHost.FacingDirection =>
            _controller != null ? _controller.FacingDirection : _blackboard.FacingDirection;

        Vector3 ITrapModuleHost.Position => transform.position;
        string ITrapModuleHost.UnitName => name;
        bool ITrapModuleHost.LookedThisTick => _lookedThisTick;
        bool ITrapModuleHost.Disabled => _disabled;
        float ITrapModuleHost.Range => _range;
        float ITrapModuleHost.Damage => _damage;

        bool ITrapModuleHost.Armed
        {
            get => _isArmed;
            set => _isArmed = value;
        }

        float ITrapModuleHost.WallDecay
        {
            get => _wallDecayAccumulator;
            set => _wallDecayAccumulator = value;
        }

        int ITrapModuleHost.FireCooldown
        {
            get => _fireCooldownTicks;
            set => _fireCooldownTicks = value;
        }

        void ITrapModuleHost.ApplyFacing(int direction) => ApplyFacing(direction);
        void ITrapModuleHost.StopMovement() => StopMovement();
        void ITrapModuleHost.Budilo(float radius) => Budilo(radius);
        void ITrapModuleHost.ExecuteAttackAction() => ExecuteAttackAction();
        void ITrapModuleHost.DetonateSatchelCharge() => DetonateBomb();

        void ITrapModuleHost.SetVisible(bool visible)
        {
            if (_controller != null)
            {
                _controller.SetVisible(visible);
            }
        }

        bool ITrapModuleHost.SetVisualFrame(int frameIndex)
        {
            return _controller != null && _controller.ApplySpriteSheetFrame(frameIndex);
        }

        void ITrapModuleHost.ReportDamage(PendingDamage pending)
        {
            _controller?.DamageSystem?.Report(pending);
        }

        bool ITrapModuleHost.TryContactAttack(UnitController target, float damageScale)
        {
            return _controller != null && _controller.TryContactAttack(target, damageScale);
        }

        /// <summary>
        /// This emplacement's own position in room-local pixels — the origin a
        /// <c>loc.enemySpawn</c>/<c>loc.budilo</c> call is made from.
        /// </summary>
        /// <remarks>
        /// <c>RoomLocalBoundsPixels</c> already subtracts the room origin, so its centre is the same
        /// quantity AS3's <c>X</c>/<c>Y</c> carry. Going through
        /// <c>transform.position * 100</c> instead would hand the security layer world pixels and
        /// silently miss by the room's offset.
        /// </remarks>
        private Vector2 ResolveRoomLocalPixels()
        {
            if (_controller == null) return Vector2.zero;

            return _controller.RoomLocalBoundsPixels().center;
        }

        EnemyWeaponMount ITrapModuleHost.DamagerMount =>
            _controller is TrapController trapController ? trapController.DamagerWeaponMount : null;

        int ITrapModuleHost.DamagerShotsFired
        {
            get
            {
                EnemyWeaponMount mount = (_controller as TrapController)?.DamagerWeaponMount;
                return mount != null ? mount.ShotsFired : 0;
            }
        }

        void ITrapModuleHost.BeginDamagerBurst(out int kolAmmo, out int och)
        {
            TrapController controller = _controller as TrapController;
            if (controller == null)
            {
                kolAmmo = 1;
                och = 1;
                return;
            }

            controller.GetDamagerBurst(out kolAmmo, out och);
        }

        void ITrapModuleHost.SetWeaponFiring(bool firing)
        {
            EnemyWeaponMount mount = (_controller as TrapController)?.DamagerWeaponMount;
            mount?.SetFiring(firing);
        }

        void ITrapModuleHost.AimWeaponAt(Vector2 worldPosition)
        {
            EnemyWeaponMount mount = (_controller as TrapController)?.DamagerWeaponMount;
            mount?.SetAimTarget(worldPosition);
        }

        void ITrapModuleHost.Warn(string message) => Debug.LogWarning(message, this);

        // ── The trigger's four effect seams ───────────────────────────────────────────────────────────
        //
        // `UnitTrigger.activate` fans out to four different owners — the damager list, the room's spawn
        // pool, the tagged interaction broadcast and the audio service. Each is a forwarder here so the
        // module stays a decision engine and every effect stays in the layer that owns it.

        /// <summary>
        /// <c>UnitTrigger.activate</c>'s damager loop (<c>:386-392</c>) — every
        /// <c>UnitDamager</c> in the room whose placement carries this tag wakes up.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the tag comes off the placement, not the definition.</b> <c>allid</c> is an
        /// <c>&lt;obj&gt;</c> attribute: <c>RRContentPlan.PairTrap</c> mints one group id per pair and
        /// writes it onto both the trigger and the gun, so two <c>damshot</c>s in different pairs are
        /// distinguished only by this string.</para>
        ///
        /// <para><b>The oracle compares against <c>(_loc2_ as UnitDamager).allid</c>, and the port's
        /// damager is a <see cref="TrapKind"/> rather than a class</b> — so the kind is the type test,
        /// and <see cref="TrapBrain.PlacementAllId"/> is the tag. Nothing else in the room can answer
        /// both.</para>
        /// </remarks>
        int ITrapModuleHost.ActivateLinkedDamagers(string allId)
        {
            if (_controller == null || string.IsNullOrEmpty(allId)) return 0;

            UnitViewRegistry registry = _controller.ViewRegistry;
            IReadOnlyList<UnitController> live = registry != null ? registry.Live : null;
            if (live == null) return 0;

            int woken = 0;

            for (int i = 0; i < live.Count; i++)
            {
                UnitController other = live[i];
                if (other == null || ReferenceEquals(other, _controller)) continue;

                TrapBrain brain = (other as EnemyController)?.Brain as TrapBrain;
                if (brain == null || brain._kind != TrapKind.Damager) continue;
                if (!string.Equals(brain.PlacementAllId, allId, StringComparison.Ordinal)) continue;

                if (brain.ActivateDamager())
                {
                    woken++;
                }
            }

            return woken;
        }

        /// <summary>
        /// <c>loc.enemySpawn(true, true)</c> — the <c>allact='spawn'</c> arm
        /// (<c>UnitTrigger.as:381-385</c>).
        /// </summary>
        /// <remarks>
        /// <c>SecurityRuntime.SpawnRoomReinforcement</c> is the port's transcription of that exact call,
        /// including the two parameters that matter: <c>param1 = true</c> so the alarm's spawn timer is
        /// <i>not</i> re-rolled, and <c>param2 = true</c> so the newcomer is pointed at the player. The
        /// origin is this trigger's own position, because <c>enemySpawn</c> picks a spawn marker but
        /// aims the newcomer from where the call was made.
        /// </remarks>
        bool ITrapModuleHost.RequestReinforcement()
        {
            RoomInstance room = _controller != null ? _controller.Room : null;
            if (room == null) return false;

            return SecurityRuntime.SpawnRoomReinforcement(room, ResolveRoomLocalPixels());
        }

        /// <summary>
        /// <c>loc.allAct(this, allact, allid)</c> (<c>UnitTrigger.as:393-396</c>) — the tagged broadcast.
        /// </summary>
        /// <remarks>
        /// The oracle's sender is the trigger <i>Unit</i>, and <c>allAct</c>'s object loop compares it
        /// against each <c>Obj</c> — a comparison between two different lists that can never match
        /// (<c>ObjectInteractionBroadcast.Run</c> documents this). Passing <c>null</c> is therefore the
        /// faithful equivalent rather than a simplification.
        /// </remarks>
        int ITrapModuleHost.BroadcastInteraction(string verb, string allId)
        {
            RoomInstance room = _controller != null ? _controller.Room : null;
            if (room == null || string.IsNullOrEmpty(verb)) return 0;

            return ObjectInteractionBroadcast.Current?.Run(room, null, verb, allId) ?? 0;
        }

        /// <summary><c>if(this.sndAct) sound(this.sndAct);</c> (<c>UnitTrigger.as:410-413</c>).</summary>
        void ITrapModuleHost.PlaySound(string soundId)
        {
            if (string.IsNullOrEmpty(soundId)) return;

            ISoundService sound = (_controller as EnemyController)?.Sound;
            sound?.Play(soundId, transform.position);
        }

        /// <summary>
        /// <c>Snd.pshum(sndRun, koef)</c> (<c>UnitTransmitter.as:104-107</c>) — one keyed loop whose
        /// volume is the proximity/warm-up coefficient. Zero stops it.
        /// </summary>
        void ITrapModuleHost.SetHum(string soundId, float volumeScale)
        {
            ISoundService sound = (_controller as EnemyController)?.Sound ?? _humSound;
            if (sound == null) return;

            if (volumeScale <= 0f || string.IsNullOrEmpty(soundId))
            {
                StopHum();
                return;
            }

            // A room teardown can destroy the service before this brain, and a destroyed
            // UnityEngine.Object is not reference-null — check the Unity identity before reusing it.
            bool humSoundDestroyed = _humSound is UnityEngine.Object humObject && humObject == null;

            if (!_humActive || humSoundDestroyed)
            {
                _humSound = sound;
                sound.PlayLoop(soundId, this, Mathf.Clamp01(volumeScale));
                _humActive = true;
                return;
            }

            _humSound.SetLoopVolume(this, volumeScale);
        }

        /// <summary>Stop the transmitter hum, if this brain started one.</summary>
        /// <remarks>
        /// The loop lives on the sound service, not on this component, so a room teardown would leave
        /// it playing after its emitter is gone. <see cref="OnDestroy"/> and the death hook are both
        /// stop sites for that reason; the cache is checked for Unity's destroyed-object equality
        /// before it is called.
        /// </remarks>
        void StopHum()
        {
            if (!_humActive)
            {
                _humSound = null;
                return;
            }

            _humActive = false;

            if (_humSound is UnityEngine.Object soundObject && soundObject == null)
            {
                _humSound = null;
                return;
            }

            _humSound?.StopLoop(this);
            _humSound = null;
        }

        protected override void OnDestroy()
        {
            StopHum();
            base.OnDestroy();
        }

        /// <summary>
        /// <c>Emitter.emit(id, loc, X, Y - 10, {alpha})</c> (<c>UnitTransmitter.as:105-108</c>) — a
        /// particle anchored on this unit plus a room-pixel offset.
        /// </summary>
        /// <remarks>
        /// <b>The offset is y-up</b>, matching <see cref="ITrapModuleHost.EmitParticle"/>'s contract;
        /// <see cref="UnitController.EmitParticle"/> takes <b>world</b> pixels, so the unit's own
        /// room-local position is multiplied out and the offset added afterwards. Since both terms are
        /// a difference from the same origin, the room's world offset cancels.
        /// </remarks>
        void ITrapModuleHost.EmitParticle(string particleId, Vector2 offsetPixels, float alpha)
        {
            if (_controller == null || string.IsNullOrEmpty(particleId)) return;

            Vector2 worldPixels = (Vector2)_controller.transform.position
                                  * TileQueryConstants.UnitToPixel + offsetPixels;

            var spec = new ParticleSpec();
            if (alpha > 0f)
            {
                // AS3's `param4.alpha` is truthy-tested, so a zero would mean "use the definition's";
                // only a positive coefficient is a suppression worth asking for.
                spec.Alpha = Mathf.Clamp01(alpha);
            }

            _controller.EmitParticle(particleId, worldPixels, spec);
        }

    }
}
