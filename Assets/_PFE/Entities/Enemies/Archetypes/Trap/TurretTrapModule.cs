using PFE.Entities.Enemies;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The turret family — a port of AS3 <c>UnitTurret</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickTurret</c>/<c>BuildSweepTable</c>/<c>ApplySweepToWeapon</c> methods it replaced; only
    /// the unit surface they touched moved behind <see cref="ITrapModuleHost"/>.
    ///
    /// <para><b>Why the module owns the whole oracle class's state.</b> <c>UnitTurret</c>'s fields
    /// are this family's and no other family's: the <c>aRot</c> sweep table (<c>_sweepTable</c>),
    /// its index, the mount ladder (<c>_ai</c>), the <c>hidden</c> shutter flag, the mount tip and
    /// the watch period. Keeping them here is what lets the offline fixtures drive the same object
    /// the brain does without constructing a GameObject.</para>
    /// </summary>
    public sealed class TurretTrapModule : TrapKindModuleBase
    {
        // ── Barrel watch sweep — UnitTurret.putLoc/control ───────────────────────────────────────────
        //
        // The oracle's aiState 1 is a *watch*: `control()` walks `aRot` one entry every `period`
        // ticks (`:615-621`) and writes the entry to `currentWeapon.forceRot`, while
        // `Weapon.actions()` eases the barrel toward it at `drot` (`Weapon.as:1087-1145`). The port
        // published no force angle at all and its controller snapped the barrel straight to the aim,
        // so a turret's barrel was a rigid pointer with no sweep and no drift — the "it does not
        // rotate and watch the way it did" report.
        //
        // Three pieces of state, one per oracle field: the table (`aRot`), the index (`nRot`) and
        // the countdown (`aiTCh`). Built once, from the placement, because the oracle builds them in
        // `putLoc` before the unit ever ticks.
        float[] _sweepTable;
        int _sweepIndex;
        int _turretTip = -1;

        /// <summary>
        /// The mount's live <c>aiState</c> / <c>aiTCh</c> / <c>aiSpok</c> — <c>UnitTurret</c>'s whole
        /// state, as the pure ladder in <see cref="TurretAIStateMath"/>.
        ///
        /// <para><b>Why a struct and not three fields.</b> The ladder is one machine: a transition reads
        /// all three and writes all three, and splitting them across fields is how the port ended up
        /// with a boolean where the oracle has five states. Keeping it as one value also means the
        /// offline fixtures drive the <i>same</i> object the brain does.</para>
        /// </summary>
        TurretAIStateMath.Step _ai = TurretAIStateMath.Step.Initial(false);

        /// <summary>
        /// The mount's <c>hidden</c> field — <c>UnitTurret.as:78-85</c>: 0 open, 1 shutter
        /// (<c>hturret</c>), 2 inert (<c>hturret2</c>). A hidden mount is the only one that ever sits
        /// in <c>aiState 0</c>.
        /// </summary>
        int _hidden;

        /// <summary>The watch period in ticks — <see cref="TurretSweepMath.PeriodTicks"/>.</summary>
        int _periodTicks = 120;

        public TurretTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Turret;

        /// <summary>
        /// AS3 <c>UnitTurret.putLoc</c>'s aim setup (`UnitTurret.as:179-269</c>), applied from the
        /// placement the way the oracle reads the placed <c>&lt;obj&gt;</c> node: the mount tip's
        /// <c>aRot</c> table, narrowed by the node's <c>@vis</c>.
        ///
        /// <para><b>Only tips 2 and 5 honour <c>@vis</c>.</b> <c>UnitTurret.as:136-139</c> stores the
        /// attribute for every tip, but the <c>angle</c> cases live inside the
        /// <c>turrettip == 2 || turrettip == 5</c> branch (`:201-231</c>). The shipped rooms author
        /// <c>vis</c> on 2 <c>landturret</c> and 3 <c>cturret</c> placements too — values the oracle
        /// ignores — and honouring them here would aim those turrets differently from the game.</para>
        ///
        /// <para><b>An absent <c>@vis</c> is not "face right".</b> The tip-2 table is
        /// <c>[45,135,-135,-45]</c> and <c>nRot</c> is a random index into it (`:252</c>), so the
        /// initial aim is random — which is exactly the coin flip
        /// <c>UnitController.ResolveFacing</c> already resolved at population time for the
        /// facing. Leaving it alone is the faithful arm, and the cone alone is not touched either:
        /// without an aim the AS3 unit still sweeps all four directions in turn, and the port's
        /// hemisphere is the aggregate of any two of them.</para>
        /// </summary>
        public override void OnPlacementApplied(UnitInstance placement)
        {
            if (placement == null) return;

            int tip = TurretMountMath.TipOfDefinitionId(
                Host.Controller != null && Host.Controller.Definition != null
                    ? Host.Controller.Definition.id
                    : null);

            // ── UnitTurret.putLoc's aRot table (UnitTurret.as:186-253) ─────────────────────────────
            //
            // Built here, once, because that is where the oracle builds it: `putLoc` runs from
            // `setPos` when the room is still inactive, before any `control()` call. The tip is
            // captured too — `fixRot`, `period` and `watchDrot` are all functions of it.
            BuildSweepTable(tip, placement);

            // `UnitTurret.as:144-147` — the placement's `@hidden` overrides the constructor's value, and
            // `:78-85` is where the constructor's came from (`cid='hidden'` / `'hidden2'` on the
            // `hturret` / `hturret2` object rows, which is all `param1` ever carries).
            _hidden = ResolveHidden(
                Host.Controller != null && Host.Controller.Definition != null
                    ? Host.Controller.Definition.id
                    : null,
                placement);

            // `:255-261` — `aiState = 1`, or `0` for a hidden mount, and `nRot` already rolled.
            _ai = TurretAIStateMath.Step.Initial(_hidden > 0);

            if (tip != 2 && tip != 5) return;

            string vis = placement.GetAttribute("vis", null);
            EnemySensors.VisionCone? cone = TurretMountMath.ConeForVis(vis);
            if (cone == null)
            {
                // UnitTurret.as:216-231 has four cases and no else. An unrecognised value is reported
                // rather than silently treated as "no angle", because the oracle would leave the aim at
                // the table default and an authored typo would look identical.
                Host.Warn(
                    $"[TrapBrain] '{Host.UnitName}': placement vis='{vis}' is not one of " +
                    "up/down/left/right (UnitTurret.as:216-231); the mount keeps its aRot default.");
                return;
            }

            SetAim(cone.Value, TurretMountMath.FacingForVis(vis, Host.FacingDirection));
        }

        /// <summary>
        /// The mount's <c>hidden</c> field — <c>UnitTurret.as:78-85</c> (from the object row's
        /// <c>cid</c>) with <c>:144-147</c>'s placement override applied.
        ///
        /// <para><b>The port has no <c>cid</c> channel, so the two shipped carriers are matched by
        /// id.</b> <c>AllData.as:4968-4969</c> declares exactly two: <c>hturret</c> (<c>cid='hidden'</c>)
        /// and <c>hturret2</c> (<c>cid='hidden2'</c>), and 54 room placements use them. Both keep
        /// <c>turrettip = 0</c> — a hidden mount is a floor mount with a shutter, not a seventh kind —
        /// which is why this is a separate field rather than another tip.</para>
        /// </summary>
        static int ResolveHidden(string definitionId, UnitInstance placement)
        {
            string authored = placement != null ? placement.GetAttribute("hidden", null) : null;
            if (!string.IsNullOrEmpty(authored) && int.TryParse(authored, out int value))
            {
                return value;
            }

            string id = definitionId != null ? definitionId.ToLowerInvariant() : string.Empty;
            if (id == "hturret2") return 2;
            if (id == "hturret") return 1;
            return 0;
        }

        /// <summary>
        /// Build this mount's <c>aRot</c> table — <c>UnitTurret.putLoc</c>, <c>UnitTurret.as:186-253</c>.
        ///
        /// <para><b>Reads the placement's <c>@vis</c> only for tips 2 and 5</b>, exactly as the oracle
        /// does: <c>:136-139</c> stores the attribute for every tip but the four <c>angle</c> cases live
        /// inside the <c>turrettip == 2 || turrettip == 5</c> branch. The shipped rooms author
        /// <c>vis</c> on some <c>landturret</c>/<c>cturret</c> placements too, and those values are dead
        /// in the original.</para>
        ///
        /// <para><b>Mirroring.</b> <c>:205-210</c> flips a <c>left</c>/<c>right</c> <c>@vis</c> when the
        /// room is mirrored. The port's rooms are pre-mirrored at import, so the attribute already reads
        /// the way the oracle ends up with it and no flip is applied here.</para>
        ///
        /// <para><b>The initial index is random</b> (<c>:248</c>,
        /// <c>nRot = floor(random * aRot.length)</c>) and the initial angle is that entry
        /// (<c>:249</c>). Random rather than 0 is load-bearing for the wall mount, whose four-entry
        /// table would otherwise always start pointing the same diagonal.</para>
        /// </summary>
        void BuildSweepTable(int tip, UnitInstance placement)
        {
            _turretTip = tip;

            // `vis` narrows the table only for the wall/ceiling mounts — see the summary above.
            string vis = (tip == 2 || tip == 5) && placement != null
                ? placement.GetAttribute("vis", null)
                : null;

            _sweepTable = TurretSweepMath.SweepTable(tip, vis, Host.FacingDirection);
            _sweepIndex = TurretSweepMath.InitialIndex(_sweepTable.Length, UnityEngine.Random.value);
            _periodTicks = TurretSweepMath.PeriodTicks(tip);

            // ── `vKonus = Math.PI / 2` for the wall/ceiling mounts (UnitTurret.as:204, :248) ─────────
            //
            // Only tips 2 and 5 have a real cone, and `look()` reads `vKonus == 0` to decide whether to
            // apply the below-the-eye range penalty (`Unit.as:4589`). Without this a ceiling mount
            // halves its own range for every target under it — i.e. for the floor it was installed to
            // cover. Set here rather than in the `tip == 2 || tip == 5` block below because that block
            // returns early on an unrecognised `@vis` and the cone flag is independent of the aim.
            Host.Sensors.HasElevationCone = tip == 2 || tip == 5;
        }

        /// <summary>
        /// Hand the equipped weapon its sweep and elevation limit — the <c>currentWeapon</c> half of
        /// <c>putLoc</c>.
        ///
        /// <para><b>Why it is not done in <see cref="BuildSweepTable"/>.</b> The table is built from the
        /// placement, but the weapon mount is created by <c>TryEquipTurretWeapon</c>, which can run
        /// <i>before</i> the placement (from <c>Initialize</c>) or <i>after</i> it (from
        /// <c>OnWeaponServicesReady</c>). So the two are set from whichever side arrives second, which
        /// is what this idempotent method is for.</para>
        /// </summary>
        public override void ApplySweepToWeapon(EnemyWeaponMount mount)
        {
            if (mount == null || _sweepTable == null || _sweepTable.Length == 0) return;
            if (!(mount.Controller is RangedWeaponController ranged)) return;

            ranged.FixRot = TurretSweepMath.FixRot(_turretTip, Host.FacingDirection);

            // The starting angle: AS3 `:249` writes rot = forceRot = aRot[nRot] before the first tick,
            // so the barrel does not sweep in from 0.
            ranged.ForceRot = _sweepTable[_sweepIndex];
            ranged.Drot     = TurretSweepMath.WatchDrot(_turretTip);
        }

        /// <summary>
        /// Point this unit's sensors at one of the four half-planes, and turn the unit to match when
        /// the half has a horizontal side.
        ///
        /// <para><b>Both copies are written.</b> <c>ApplyFacing</c> only reaches the controller; the
        /// blackboard's <c>FacingDirection</c> is what the sensors read and it is written once, in
        /// <c>AttachController</c>/<c>Initialize</c> — before this runs. Writing only the controller
        /// would leave the sensor reading the pre-placement side, which is the same "written but never
        /// read at the right time" shape this project keeps finding.</para>
        /// </summary>
        void SetAim(EnemySensors.VisionCone cone, int facing)
        {
            Host.Sensors.Cone = cone;
            if (cone == EnemySensors.VisionCone.Horizontal)
            {
                Host.Blackboard.FacingDirection = facing;
                Host.ApplyFacing(facing);
            }
        }

        /// <summary>AS3 `hack(0)`'s dark-lamp half — `sleep = true; aiState = 0;`
        /// (<c>UnitTurret.as:385-393</c>). The blackboard clear and the <c>SetState(Idle)</c> stay on
        /// the brain, which owns the generic state.</summary>
        public override void OnDisabled()
        {
            _ai = TurretAIStateMath.Step.Initial(hidden: true);
        }

        /// <summary>
        /// <c>UnitTurret.alarma()</c> (<c>UnitTurret.as:343-362</c>) — a mount that is shot at or hears a
        /// neighbour jumps <b>straight to <c>aiState 3</c></b> with a full awareness budget, skipping the
        /// 30..39-tick spotted delay. The base-class alarm (which ran before this hook) promotes
        /// <c>Idle</c>/<c>Patrol</c> to <c>Alert</c>, which for a turret only ever moved the generic
        /// enum and left the ladder — and therefore the lamp — where it was.
        /// </summary>
        public override void OnDamaged()
        {
            if (!Host.Disabled && Host.Controller != null && Host.Controller.IsAlive)
            {
                _ai = TurretAIStateMath.Alarm(_ai);
            }
        }

        /// <summary>
        /// AS3 <c>UnitTurret.control()</c> — <c>UnitTurret.as:562-745</c>.
        ///
        /// <para><b>The weapon is a real Weapon, not a damage call.</b> The oracle's constructor is
        /// <c>currentWeapon = new Weapon(this, "turret" + this.tr)</c> (`UnitTurret.as:126-127</c>`)
        /// with <c>auto = true</c> (`:130</c>`), and the tick's only attack is
        /// <c>currentWeapon.attack()</c> when the mount is in <c>aiState 3</c> (`:737-740</c>`).
        /// The port's equivalent is the mount the controller equipped: aim it at the target and hold
        /// the trigger while the ladder says "attacking", and the mount's own cadence decides the
        /// shots.</para>
        ///
        /// <para><b>The five-state ladder replaced a boolean, and the boolean was the bug.</b> The
        /// port had "committed / not committed" and fired on commit, so a mount went from silent to
        /// shooting in one tick — no orange warning stage, no red stage distinct from the first shot,
        /// and no <c>vision = 0.35</c> when dormant. See <see cref="TurretAIStateMath"/> for the ladder
        /// and the lamp frame each state lights.</para>
        ///
        /// <para><b>The invented 400 px engagement radius is gone.</b> A second, shorter radius on top
        /// of <c>findCel()</c> meant a turret that had already acquired you kept sweeping its barrel
        /// and holding fire until you were inside 10 tiles, which is most of why it read as blind.</para>
        ///
        /// <para><b>The trigger is released before the target test, not in an else.</b> AS3's
        /// <c>attack()</c> is one call per frame that decides from scratch, so a frame in which no
        /// branch fires is a frame with the trigger up. <c>EnemyWeaponMount</c> latches
        /// <c>_firing</c> until told otherwise, and the brain ticks the mounts at the end of this
        /// tick — a turret that loses its target would keep shooting at where it was.</para>
        /// </summary>
        public override void Tick(int tickIndex)
        {
            EnemyWeaponMount mount = Host.TurretMount;

            if (mount != null)
            {
                mount.SetFiring(false);
            }

            EnemyBlackboard blackboard = Host.Blackboard;
            UnitController target = blackboard.TargetUnit;

            // `findCel()`'s answer as the oracle stores it: `celUnit != null`. NOT a distance test —
            // `setCel` is what committed it, and the sensor already applied the range, the cone and the
            // tile ray when it did.
            bool hasTarget = target != null && blackboard.HasLineOfSight;

            // ── The ladder ───────────────────────────────────────────────────────────────────────────
            //
            // One call covers both of `control()`'s blocks in the oracle's order: the cadence chain
            // (`:576-629`, every tick) and the perception block (`:638-674`, on `aiTCh % 10 == 1`).
            _ai = TurretAIStateMath.Advance(
                _ai, hasTarget, _hidden, _periodTicks, UnityEngine.Random.value, Host.LookedThisTick);

            if (_ai.AdvanceSweep && _sweepTable != null && _sweepTable.Length > 0)
            {
                _sweepIndex = TurretSweepMath.NextIndex(_sweepIndex, _sweepTable.Length);
            }

            if (_ai.RangAlarm)
            {
                // `budilo(750)` — UnitTurret.as:586. The room's alarm is what makes one turret spotting
                // you bring the neighbours.
                Host.Budilo(750f);
            }

            // ── What the state does to perception ────────────────────────────────────────────────────
            //
            // `UnitTurret.as:692-735` writes `vision` and `overLook` per state. `overLook` is `look()`'s
            // `param2`, i.e. "ignore my cone" — true while dormant and true for every state from 2 up, so
            // a mount that has engaged you tracks you through 360°.
            Host.Sensors.VisionPower = TurretAIStateMath.VisionScale(_ai.State, _hidden);
            Host.Sensors.Omnidirectional = TurretAIStateMath.Omnidirectional(_ai.State);

            // ── The barrel ───────────────────────────────────────────────────────────────────────────
            //
            // `Weapon.actions()` reads `findCel` and `drot` (Weapon.as:1087-1092): with `findCel` clear
            // it takes `rot2 = forceRot`; with it set it aims at `celX/celY`. Publishing both from one
            // place keeps the drawn barrel and the fired round on the same angle — the controller
            // consumes them, and the presenter draws the controller's `State.Rot`.
            RangedWeaponController ranged = mount != null ? mount.Controller as RangedWeaponController : null;
            bool aimsAtTarget = TurretAIStateMath.AimsAtTarget(_ai.State) && hasTarget;

            if (ranged != null && _sweepTable != null && _sweepTable.Length > 0)
            {
                ranged.Drot = TurretAIStateMath.Drot(_ai.State, _turretTip);

                if (aimsAtTarget)
                {
                    // `findCel = true` — the barrel aims at `celX/celY`, so the sweep value is unused.
                    ranged.ForceRot = null;
                }
                else
                {
                    // `findCel = false` — the barrel eases toward `forceRot`. A dormant mount parks it
                    // straight down (`:227`, `:599`); a watching one walks the table.
                    ranged.ForceRot = _ai.State == TurretAIStateMath.Dormant
                        ? TurretSweepMath.HiddenParkedRot
                        : _sweepTable[_sweepIndex];
                }
            }

            if (target == null) return;

            if (aimsAtTarget)
            {
                // Face target (AS3 `storona = celDX > 0 ? 1 : -1`, UnitTurret.as:720). Both copies are
                // written — see SetAim.
                //
                // **Except the arm mount**, which sets `noTurn = true` in putLoc (`:245`) and therefore
                // never runs that line: `:718-720` is `if(!this.noTurn) storona = …`. The arm turret is
                // bolted to a wall bracket and can only traverse ±30° from the bracket's side, so
                // turning its body to face the player would let it shoot through the wall it is
                // mounted on — and would also invalidate the `fixRot` 2/3 elevation limit, which is
                // chosen from the facing it is no longer allowed to change.
                bool noTurn = _turretTip == 3;
                if (!noTurn)
                {
                    float dx = blackboard.TargetDeltaX;
                    if (dx > 5f)
                    {
                        blackboard.FacingDirection = 1;
                        Host.ApplyFacing(1);
                    }
                    else if (dx < -5f)
                    {
                        blackboard.FacingDirection = -1;
                        Host.ApplyFacing(-1);
                    }
                }

                if (mount != null)
                {
                    // ── The target's MID-BODY, not its origin ────────────────────────────────────────
                    //
                    // AS3 `Unit.setCel` (:4707-4708) is `celX = X + scX/4 * storona`,
                    // `celY = Y - scY/2` — a quarter body along the target's facing and half a body
                    // up. A ported unit's transform sits on its FEET (the room anchor is the AS3
                    // `Y`), so aiming at `transform.position` points the barrel half a body too low.
                    //
                    // That is the reported "turrets really struggle to fire its projectiles at the
                    // player, something must be eating them": the round is fired from the barrel on a
                    // line to the player's feet, so on flat ground it clips the floor a metre short,
                    // and against a wall turret it buries itself in the wall's own ledge. Nothing was
                    // eating the projectile — it was aimed at the ground.
                    //
                    // `UnitTurret` has no `cel` of its own: it calls `setCel(World.w.gg)` (:531), so
                    // the turret takes the full point INCLUDING the quarter-width lead.
                    mount.SetAimTarget(EnemySensors.GetUnitAimWorld(target));

                    // `if(World.w.enemyAct >= 3 && aiState == 3) currentWeapon.attack()` — `:737-740`.
                    // A spotted mount (state 2) tracks but holds fire; that is the orange stage.
                    mount.SetFiring(TurretAIStateMath.Fires(_ai.State));
                }
                else if (TurretAIStateMath.Fires(_ai.State) && Host.FireCooldown <= 0)
                {
                    // No mount: a bare test spawn, or one whose weapon services never arrived. AS3's
                    // `currentWeapon.attack()` still happens, so the damage still lands — the direct
                    // hit is the fallback, not the mechanism.
                    Host.ExecuteAttackAction();
                    Host.FireCooldown = 30; // ~1 attack per second cadence
                }
            }

            // `attKorp(celUnit, 1)` — UnitTurret.as:741-744, the point-blank contact hit, which is
            // independent of the weapon and fires on every tick a target is in contact range.
            if (Host.Damage > 0 && blackboard.TargetDistance <= 50f)
            {
                Host.TryContactAttack(target, 1f);
            }
        }

        /// <summary>A turret's reach IS its sight: the oracle has no second radius, so <c>aiState 3</c>
        /// fires wherever <c>findCel()</c> committed. <c>_range</c> stays the answer for the damager,
        /// which has its own <c>distdam</c> in the oracle and is not this rule.</summary>
        public override bool IsTargetInAttackRange() => true;

        /// <summary>The state lamp's frame index — <c>vis.osn.light.gotoAndStop(aiState + 1)</c>
        /// (<c>UnitTurret.as:310-313</c>). See <see cref="EnemyBrain.LampStateIndex"/> for why this
        /// cannot be the generic brain state.</summary>
        public override bool TryGetLampStateIndex(out int lampStateIndex)
        {
            lampStateIndex = _ai.State;
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitTurret.command("shoot")</c> → <c>currentWeapon.attack()</c>
        /// (<c>UnitTurret.as:470-473</c>) — a scripted shot that ignores the AI ladder.
        ///
        /// <para><b>One trigger pulse, not a held trigger.</b> <c>currentWeapon.attack()</c> is the
        /// oracle's "the trigger is down this frame"; the weapon's own <c>t_attack</c> is what decides
        /// whether a round actually leaves, so a turret on cooldown still consumes the verb and still
        /// fires nothing. <see cref="EnemyWeaponMount.FireOnce"/> is the port's spelling of exactly
        /// that — a one-tick pulse kept deliberately apart from <c>SetFiring</c>, so it can neither
        /// cancel nor be cancelled by the ladder's own <c>SetFiring(false)</c> at the top of
        /// <see cref="Tick"/>. Calling <c>SetFiring(true)</c> here instead would be cleared before the
        /// mount was ever advanced on most ticks, and would hold the trigger down for a burst weapon
        /// on the rest.</para>
        ///
        /// <para><b>Aim is untouched.</b> The oracle's <c>attack()</c> resolves its direction from
        /// <c>celX/celY</c> when <c>findCel</c> is set and from <c>rot</c> otherwise — so an unalarmed
        /// turret fires along its barrel, and an engaged one fires at its target. Both are what the
        /// mount already holds; forcing an aim here would be inventing a direction the script never
        /// supplied.</para>
        ///
        /// <para><b>The no-mount fallback matches the tick's.</b> A turret whose weapon services never
        /// arrived still runs <c>attack()</c> in AS3, so the damage still lands — see the
        /// <c>else if (TurretAIStateMath.Fires(...))</c> arm in <see cref="Tick"/>. This deliberately
        /// does <b>not</b> arm <c>Host.FireCooldown</c>: that countdown paces the AI's own fire, and a
        /// scripted shot is not the AI firing.</para>
        /// </summary>
        public override bool TryShoot()
        {
            EnemyWeaponMount mount = Host.TurretMount;

            if (mount != null)
            {
                mount.FireOnce();
                return true;
            }

            Host.ExecuteAttackAction();
            return true;
        }
    }
}
