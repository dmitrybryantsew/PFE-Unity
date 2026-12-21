using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The weapon-engagement collaborator of <see cref="ArmedShooterBrain"/> — a port of AS3
    /// <c>UnitRaider.attack()</c> (<c>UnitRaider.as:1483-1553</c>) and the per-frame
    /// <c>currentWeapon.rot</c> write (<c>:663-667</c>), extracted from the fused brain by thread K.
    /// Behavior is identical to the fused methods it replaced; only the unit surface they touched
    /// moved behind <see cref="IArmedShooterModuleHost"/>.
    ///
    /// <para><b>Every attack branch calls <c>currentWeapon.attack()</c>, and the port's equivalent
    /// is <see cref="SetWeaponTrigger"/></b> — holding the mount's trigger for this tick and aiming
    /// it. The weapon controller's own <c>t_attack</c> paces the individual rounds, exactly as in
    /// the oracle, so nothing here decides when a bullet leaves.</para>
    ///
    /// <para><b>The trigger latch is per-tick, not persistent.</b> AS3 calls
    /// <c>currentWeapon.attack()</c> from <c>UnitRaider.attack()</c>, which the state machine runs
    /// every frame. The weapon's own <c>t_attack</c> is what paces the rounds; the caller only
    /// decides whether the trigger is down <i>this</i> frame. So <see cref="ReleaseTriggers"/> runs
    /// at the top of every tick and the attack arms re-hold within the same tick — exactly one
    /// frame of "held".</para>
    /// </summary>
    public sealed class ArmedShooterWeaponModule : IArmedShooterWeaponModule
    {
        /// <summary>AS3 UnitRaider.optDistAtt default window (200 px).</summary>
        const float OptDistAttackPixels = 200f;

        readonly IArmedShooterModuleHost _host;

        /// <summary>
        /// AS3's "the trigger is held right now" — a per-tick latch, cleared by
        /// <see cref="ReleaseTriggers"/> and re-armed by the attack arms. Never read outside this
        /// module; the operative half of the protocol is the push-release to the mount.
        /// </summary>
        bool _triggerHeld;

        /// <summary>
        /// AS3 <c>t_gren</c> (<c>UnitMerc.as:17</c>, <c>UnitEncl.as:13</c>, <c>UnitRanger.as:14</c>) —
        /// the countdown before the family's secondary weapon is thrown. <c>-1</c> means "not seeded
        /// yet"; the oracle seeds it in the constructor with <c>round(random * span + 50)</c>, which
        /// the first tick does here because the span is the family's and the module only learns it
        /// from the controller.
        /// </summary>
        /// <remarks>
        /// An <c>int</c>, not a <c>float</c>: the oracle declares <c>int</c> and decrements with
        /// <c>--</c>, and the countdown is a tick count, not a duration. The re-arm range is a
        /// <i>different</i> pair of bounds from the initial one on the ranger — see
        /// <c>ArmedShooterController.SecondaryRearmMinTicks</c>.
        /// </remarks>
        int _secondaryTimer = -1;

        /// <summary>
        /// The secondary weapon that fires this tick, or <c>-1</c>.
        ///
        /// <para>A latch rather than a direct call for the same reason as
        /// <see cref="_triggerHeld"/>: <c>EnemyWeaponMount</c> holds its trigger until told
        /// otherwise, and <see cref="ReleaseSecondaryTrigger"/> is what tells it.</para>
        /// </summary>
        int _secondaryFiring = -1;

        public ArmedShooterWeaponModule(IArmedShooterModuleHost host)
        {
            _host = host;
        }

        /// <summary>
        /// The top-of-tick release. This has to PUSH the release, not merely clear a local flag.
        /// <c>EnemyWeaponMount</c> latches <c>_firing</c> until told otherwise, and the brain's
        /// <c>base.SimTick</c> ends with <c>TickWeaponMounts</c> — so a unit that stops attacking
        /// (target lost, state drops to Alert/Patrol) would otherwise leave the trigger held forever
        /// and keep shooting while it walks away. The attack arms re-hold within the same tick,
        /// before the mount is advanced.
        ///
        /// <para>It stays OUTSIDE the brain's freeze guard on purpose: a frozen shooter must stop
        /// firing, and this is the line that says so.</para>
        /// </summary>
        public void ReleaseTriggers()
        {
            _triggerHeld = false;
            SetWeaponTrigger(false);
            ReleaseSecondaryTrigger();
        }

        /// <summary>
        /// Hold or release the rolled weapon's trigger, and keep its aim on the target.
        /// </summary>
        /// <remarks>
        /// <para><b>Aim is in Unity world units and must not be scaled.</b> The value feeds
        /// <c>WeaponHoldPointMath.Inputs.AimX</c> and <c>RangedWeaponController</c>'s rotation, both of
        /// which speak world units — the alicorn's <c>UpdateWeaponFire</c> documents the 45°-off bug a
        /// <c>* 100f</c> here produces. The <c>TargetDeltaX/Y</c> family really is in pixels; those are
        /// for the AI's range tests and never for the weapon.</para>
        ///
        /// <para><b>Re-read every firing tick</b>, not latched at the decision, so a shot follows a
        /// moving player — which is what the oracle does, since <c>attack()</c> resolves its direction
        /// from the unit's current target each frame.</para>
        /// </remarks>
        void SetWeaponTrigger(bool firing)
        {
            ArmedShooterController ctrl = _host.Shooter;
            if (ctrl == null) return;

            EnemyWeaponMount mount = ctrl.WeaponMount;
            if (mount == null) return;

            if (firing)
            {
                if (_host.Blackboard.TargetUnit != null)
                {
                    // `setCel`'s point, not the target's origin. AS3's `celY` is `param1.Y - param1.scY/2`
                    // (`Unit.as:4708`), i.e. mid-body, plus a quarter-width bias along the target's facing
                    // (`:4707`); a unit's transform sits on its feet, so aiming at `transform.position`
                    // points the barrel half a body too low — visible as a gun that fires into the floor
                    // when the shooter is a griffin hovering at head height.
                    mount.SetAimTarget(EnemySensors.GetUnitAimWorld(_host.Blackboard.TargetUnit));
                }
                else
                {
                    // No live target: the oracle's `celX`/`celY` is the last-known/noise point, so a
                    // ranged raider firing while hunting aims there (`ResolveAimWorldPoint`).
                    mount.SetAimTarget(ResolveAimWorldPoint());
                }
            }

            mount.SetFiring(firing);
        }

        /// <summary>
        /// Point the held weapon at the unit's goal on <b>every</b> tick — AS3 <c>UnitRaider.control()</c>
        /// <c>:663-667</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle writes <c>currentWeapon.rot</c> every frame, not only on a firing
        /// frame.</b> <c>if(currentWeapon &amp;&amp; currentWeapon.drot &gt; 0) currentWeapon.rot =
        /// Math.atan2(celY - currentWeapon.Y, Math.abs(celX - currentWeapon.X) * storona)</c>, from the
        /// same <c>celX</c>/<c>celY</c> the movement uses. The port published an aim only from
        /// <see cref="SetWeaponTrigger"/>, i.e. on the ticks the trigger was held — so between shots the
        /// gun snapped back to <c>EnemyWeaponMount</c>'s facing-only fallback and never followed the
        /// player, which is the reported "its weapon does not turn".</para>
        ///
        /// <para><b>Cheap and idempotent.</b> <c>SetAimTarget</c> is two field writes; the mount reads
        /// the value once per tick and the presenter once per frame.</para>
        /// </remarks>
        public void TickAim()
        {
            if (_host.Controller == null || !_host.Controller.IsAlive) return;

            ArmedShooterController ctrl = _host.Shooter;
            if (ctrl == null) return;

            EnemyWeaponMount mount = ctrl.WeaponMount;
            if (mount == null) return;

            mount.SetAimTarget(ResolveAimWorldPoint());
        }

        /// <summary>
        /// The world point the held weapon should point at — the port's <c>celX</c>/<c>celY</c>, in
        /// <b>world units</b> (the unit the mount, the presenter and the ranged controller all speak).
        /// </summary>
        /// <remarks>
        /// <para><b>Three cases, all the oracle's.</b> A live target gets <c>setCel(unit)</c>'s point —
        /// half a body up and a quarter body along the target's facing (<c>Unit.as:4707-4708</c>) — and
        /// that is <b>not</b> the same as the centre <see cref="EnemySensors.GetUnitCenterPixels"/>
        /// returns: the lead is part of the aim. A remembered point (a sound, or the last sighting)
        /// gets that point as-is, because the oracle's <c>setCel(null, x, y)</c> stores raw numbers.
        /// With no goal at all the weapon points at the ahead-point <c>control()</c> maintains for an
        /// idle unit: <c>celY = Y - scY; celX = X + scX * storona * 2;</c> (<c>:682-683</c>), i.e. two
        /// body widths forward at head height — <see cref="EnemyAimMath.AheadCel"/>.</para>
        /// </remarks>
        Vector2 ResolveAimWorldPoint()
        {
            if (_host.Blackboard.TargetUnit != null)
            {
                return EnemySensors.GetUnitAimWorld(_host.Blackboard.TargetUnit);
            }

            if (_host.TryResolveCelPixels(out Vector2 goalPx, out _))
            {
                return goalPx * TileQueryConstants.PixelToUnit;
            }

            return EnemyAimMath.AheadCel(
                (Vector2)_host.Controller.transform.position * 100f,
                _host.Controller.SpriteSizePixels,
                _host.Controller.FacingDirection) * TileQueryConstants.PixelToUnit;
        }

        /// <summary>
        /// AS3's secondary weapon countdown — <c>UnitMerc.attack()</c>'s <c>t_gren</c> tail
        /// (<c>UnitMerc.as:88-95</c>, identical in <c>UnitEncl.as:103-114</c>) and
        /// <c>UnitRanger.attack()</c>'s (<c>UnitRanger.as:69-81</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Three differences between the two families, all in the oracle's text:</b></para>
        /// <list type="bullet">
        /// <item><description><b>Merc / encl</b> — one weapon (<c>mercgr</c>), re-armed to
        /// <c>round(random*150+50)</c>, and it only throws when there is a target <i>and</i> a 50 % roll
        /// passes: <c>if(Boolean(celUnit) &amp;&amp; isrnd()) this.thWeapon.attack();</c>.</description></item>
        /// <item><description><b>Ranger</b> — two weapons, re-armed to <c>round(random*90+50)</c>, and it
        /// always throws one: <c>robomlau</c> with a target, <c>robogas</c> without.</description></item>
        /// <item><description><b>The timer re-arms whether or not the throw happened.</b> The re-arm is
        /// outside the <c>if</c> in both classes, so a mercenary that failed its roll waits a full period
        /// rather than retrying next frame. Moving it inside the guard would make the rocket fire on the
        /// first frame a target appeared, every time.</description></item>
        /// </list>
        ///
        /// <para><b>Gated on the combat states.</b> AS3 sets <c>aiAttack = 1</c> for states 3, 4, 6 and 8
        /// and calls <c>attack()</c> only then (<c>:1442-1452</c>); <c>attack()</c> is not called while
        /// patrolling, so a griffin does not lob rockets at nothing.</para>
        ///
        /// <para><b>Why this runs on the <c>TickWeapons</c> seam.</b> The countdown reads
        /// <c>FamilyState</c>, which the state machine inside the brain's <c>base.SimTick</c> decides.
        /// Sitting on the <c>TickWeapons</c> seam keeps that read <i>this</i> tick's — the same tick the
        /// mount consumes — which is the oracle's ordering: <c>attack()</c> runs from the state machine's
        /// combat arms and the weapon's own step follows in the same frame. Run after
        /// <c>base.SimTick</c> instead, the trigger was released at the top of the next tick before any
        /// mount could consume it, and <c>mercgr</c>, <c>robomlau</c> and <c>robogas</c> never fired at
        /// all. Nothing threw and nothing logged.</para>
        /// </remarks>
        public void TickSecondary()
        {
            ArmedShooterController ctrl = _host.Shooter;
            if (ctrl == null) return;
            if (ctrl.SecondaryWeaponIds.Count == 0) return;

            // `UnitRaider.control()` returns at `:684` when `World.w.enemyAct <= 0`, and `attack()` is
            // called from the tail of `control()` — so a frozen shooter's `t_gren` does not advance and
            // cannot throw. This runs on the `TickWeapons` seam, which is outside `SimTick`'s own freeze
            // block (the base returns from `SimTick` only), so the guard has to be repeated here.
            if (_host.IsFrozen) return;

            if (_host.FamilyState != 3 && _host.FamilyState != 4 && _host.FamilyState != 6 && _host.FamilyState != 8)
            {
                return;
            }

            if (_secondaryTimer < 0)
            {
                _secondaryTimer = UnityEngine.Random.Range(
                    ctrl.SecondaryPeriodMinTicks, ctrl.SecondaryPeriodMaxTicks + 1);
            }

            if (--_secondaryTimer > 0) return;

            bool hasTarget = _host.Blackboard.TargetUnit != null;

            bool mayFire = !ctrl.SecondaryFiresOnlyWithTarget
                || (hasTarget && UnityEngine.Random.value < 0.5f);

            if (mayFire)
            {
                // Ranger: `if(celUnit) dopWeapon1.attack(); else dopWeapon2.attack();`
                int index = hasTarget || ctrl.SecondaryWeaponIds.Count < 2 ? 0 : 1;

                EnemyWeaponMount mount = ctrl.GetSecondaryMount(index);
                if (mount != null)
                {
                    // The same `celX`/`celY` the primary reads — AS3 maintains ONE aim point per unit
                    // and both `currentWeapon` and `thWeapon` read it (`WThrow.shoot()` uses
                    // `owner.celX`/`celY`, `Unit.as:4707-4708`). Aiming the rocket at
                    // `transform.position` pointed it at the target's feet, i.e. half a body low, and
                    // left the ranger's no-target `robogas` throw with a stale point instead of the
                    // oracle's ahead-of-the-body idle aim.
                    mount.SetAimTarget(ResolveAimWorldPoint());
                    mount.SetFiring(true);
                    _secondaryFiring = index;
                }
            }

            // Outside the `mayFire` guard, exactly as in the oracle — and on the RE-ARM range, which
            // is not the initial one for the ranger (`UnitRanger.as:80` = `random*90+50`).
            _secondaryTimer = UnityEngine.Random.Range(
                ctrl.SecondaryRearmMinTicks, ctrl.SecondaryRearmMaxTicks + 1);
        }

        /// <summary>
        /// Release last tick's secondary trigger. Called at the top of every tick, beside
        /// <see cref="SetWeaponTrigger"/>'s release.
        /// </summary>
        void ReleaseSecondaryTrigger()
        {
            if (_secondaryFiring < 0) return;

            _host.Shooter?.GetSecondaryMount(_secondaryFiring)?.SetFiring(false);
            _secondaryFiring = -1;
        }

        /// <summary>
        /// The per-<c>attackerType</c> range test — AS3 <c>UnitRaider.attack()</c>'s gates.
        /// </summary>
        public bool IsTargetInAttackRange()
        {
            EnemyBlackboard bb = _host.Blackboard;
            int attackerType = _host.AttackerType;

            if (attackerType == 1)
            {
                if (bb.TargetUnit == null) return false;

                // AS3 `UnitRaider.attack()`'s melee-weapon gate (`:1496-1499`):
                // `Math.abs(celDX) < 120 && Math.abs(celDY) < currentWeapon.rapid * 8`.
                //
                // The vertical term is the WEAPON's own swing duration times 8 px, not a constant —
                // which is the whole reason a knife (rapid 12 → 96 px) reaches higher and lower than a
                // slow club (rapid 24 → 192 px). The port used a flat 60 px for both. 60 is kept as the
                // fallback for a unit whose mount could not be built (a bare test spawn), so the range
                // test never depends on weapon services existing.
                float rapid = _host.Shooter != null && _host.Shooter.WeaponMount != null
                              && _host.Shooter.WeaponMount.Definition != null
                    ? _host.Shooter.WeaponMount.Definition.rapid
                    : 0f;
                float yLimit = rapid > 0f ? rapid * 8f : 60f;

                return Mathf.Abs(bb.TargetDeltaX) <= 120f
                    && Mathf.Abs(bb.TargetDeltaY) <= yLimit;
            }

            if (attackerType == 0)
            {
                return bb.TargetUnit != null
                    && bb.TargetDistance <= OptDistAttackPixels
                    && Mathf.Abs(bb.TargetDeltaY) <= 80f;
            }

            if (attackerType == 3)
            {
                // AS3 `UnitRaider.attack()`'s thrown arm (`:1542-1556`) has no range gate: only
                // `Boolean(celUnit)`. `raider9`'s `<un dist='700'>` is never consulted for a throw,
                // and `raider8`'s molotov is the same arm. The old 200 px / 80 dy cap was invented
                // (RAID-10).
                return bb.TargetUnit != null;
            }

            // Ranged (`attackerType == 2`): AS3 `attack()` (`:1507-1541`) has NO `dist <= aiDist` gate
            // and NO live-line-of-sight gate — `aiDist` only chooses state 4 at the re-roll (`:756`).
            // Firing is unbounded (sight range) and continues while hunting a last-known `cel`
            // (`celUnit == null`). The one target-dependent arm is a sniper's burst cadence:
            // `if(aiAttackOch > 0 && (!sniper || celUnit))` (`:1525`), so a row-flagged sniper with a
            // burst needs a live target (RAID-09).
            bool hasCel = bb.TargetUnit != null
                || bb.HasLastKnownTargetPosition
                || bb.HasHeardNoise;
            if (!hasCel) return false;

            if (_host.BurstCadence > 0 && _host.IsSniper && bb.TargetUnit == null)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// AS3 <c>UnitRaider.attack()</c> (<c>UnitRaider.as:1483-1553</c>), branch for branch.
        /// </summary>
        /// <remarks>
        /// <para><b>What the fused body replaced, kept as the warning it was.</b> An older body called
        /// <c>TryContactAttack</c> for attackerType 1 (so a spear-armed <c>raider2</c> body-slammed
        /// instead of swinging) and, for 2 and 3, fabricated the damage outright with
        /// <c>PendingDamage.Direct</c> — no projectile, no flare, no report, and a damage number
        /// invented from <c>UnitDefinition.damage</c>. The <c>Direct</c> calls survive only as the
        /// fallback for a unit with no mount.</para>
        /// </remarks>
        public void ExecuteAttack()
        {
            if (_host.Controller == null || !_host.Controller.IsAlive) return;

            EnemyBlackboard bb = _host.Blackboard;

            // AS3 `UnitRaider.attack()`'s first arm (`:1486-1495`):
            // `if((attackerType == 0 || aiState == 8) && celUnit && shok <= 0)`.
            //
            // It is the first `if` of an `else if` ladder: when the condition fails (no live target, or
            // staggering) an attackerType 1/2/3 unit still falls through to its own arm below — which
            // is why the body sub-hits and thrown arm stay reachable while `shok > 0` (RAID-11).
            if ((_host.AttackerType == 0 || _host.FamilyState == 8)
                && bb.TargetUnit != null
                && !StaggerMath.BlocksAttack(bb.ShockTimerTicks))
            {
                // `attKorp(celUnit, Math.abs(dx) > 8 ? 1 : 0.5)` — a body moving faster than 8 px/frame
                // hits for full scale, a standing one for half. `dx` is the unit's own per-frame x
                // velocity, which is what the motor's State.Velocity carries.
                float speed = Mathf.Abs(_host.Motor != null ? _host.Motor.State.Velocity.x : 0f);
                bool connected = _host.Controller.TryContactAttack(
                    bb.TargetUnit, speed > 8f ? 1f : 0.5f);

                // `if(attKorp(...)) { if(aiState == 8) aiTCh = 5; }` (`:1486-1493`) — a landed charge hit
                // cuts the remaining charge short. Without it the zebra keeps ploughing through the
                // player for the whole 35 ticks however many times it connects, instead of bouncing off
                // and re-deciding, which is the difference between a charge and a wall.
                if (connected && _host.FamilyState == ArmedShooterStateMath.Charge)
                {
                    _host.StateTimer = ArmedShooterStateMath.ChargeHitTicks;
                }

                return;
            }

            switch (_host.AttackerType)
            {
                case 1: AttackWithMeleeWeapon(); break;
                case 2: AttackWithRangedWeapon(); break;
                case 3: AttackWithThrownWeapon(); break;
            }
        }

        /// <summary>
        /// AS3's <c>attackerType == 1</c> arm (<c>:1496-1506</c>) — swing the held <c>tip == 1</c> weapon,
        /// then take the independent point-blank body hit.
        /// </summary>
        /// <remarks>
        /// <code>
        /// if(Math.abs(celDX) &lt; 120 &amp;&amp; Math.abs(celDY) &lt; currentWeapon.rapid * 8 &amp;&amp; shok &lt;= 0 &amp;&amp; isrnd(0.3))
        ///    currentWeapon.attack();
        /// if(isrnd(0.1))
        ///    attKorp(celUnit, 0.5);
        /// </code>
        ///
        /// <para><b>The 0.3 is a per-frame trigger probability, not a fire rate.</b> The oracle calls
        /// <c>attack()</c> every frame and lets a 30 % roll decide whether the trigger is down; the
        /// weapon's own <c>rapid_act</c> is what paces the swings. So this must be a per-tick roll — a
        /// one-shot decision would swing once per approach.</para>
        /// </remarks>
        void AttackWithMeleeWeapon()
        {
            EnemyBlackboard bb = _host.Blackboard;

            if (_host.Shooter == null || _host.Shooter.WeaponMount == null)
            {
                // A unit whose mount could not be built (a bare test spawn, or a missing WeaponDefinition)
                // keeps a body hit rather than becoming harmless — but on AS3's per-frame probabilities
                // (30 % swing-equivalent, 10 % body sub-hit), never a per-tick damage aura (SLAV-20#3).
                if (!StaggerMath.BlocksAttack(bb.ShockTimerTicks)
                    && IsTargetInAttackRange()
                    && UnityEngine.Random.value < 0.3f)
                {
                    _host.Controller.TryContactAttack(bb.TargetUnit, 1f);
                }

                if (UnityEngine.Random.value < 0.1f)
                {
                    _host.Controller.TryContactAttack(bb.TargetUnit, 0.5f);
                }
                return;
            }

            // `if(Math.abs(celDX) < 120 && Math.abs(celDY) < currentWeapon.rapid * 8 && shok <= 0 &&
            // isrnd(0.3)) currentWeapon.attack();` — `shok` gates this swing roll ONLY (RAID-11).
            if (!StaggerMath.BlocksAttack(bb.ShockTimerTicks)
                && IsTargetInAttackRange()
                && UnityEngine.Random.value < 0.3f)
            {
                _triggerHeld = true;
                SetWeaponTrigger(true);
            }

            // The body hit rides alongside the swing and is not gated on the swing's roll, range or `shok`.
            if (UnityEngine.Random.value < 0.1f)
            {
                _host.Controller.TryContactAttack(bb.TargetUnit, 0.5f);
            }
        }

        /// <summary>
        /// AS3's <c>attackerType == 2</c> arm (<c>:1507-1541</c>) — fire the held weapon on an
        /// <c>aiAttackOch</c> duty cycle.
        /// </summary>
        /// <remarks>
        /// <code>
        /// if(!this.sniper) mazil = aiState == 4 ? 5 : 16;
        /// if(this.aiAttackOch == 0 &amp;&amp; shok &lt;= 0 &amp;&amp; (celUnit != null &amp;&amp; isrnd(0.1) || celUnit == null &amp;&amp; isrnd(0.03)))
        ///    currentWeapon.attack();
        /// if(this.aiAttackOch &gt; 0 &amp;&amp; (!this.sniper || celUnit)) {
        ///    if(this.aiAttackT &lt;= 0) this.aiAttackT = Math.round((Math.random() * 0.4 + 0.8) * this.aiAttackOch);
        ///    if(this.aiAttackT &gt; this.aiAttackOch * 0.25) currentWeapon.attack();
        ///    --this.aiAttackT;
        /// }
        /// if(dist² &lt; 100² &amp;&amp; isrnd(0.1)) attKorp(celUnit, 0.5);
        /// </code>
        ///
        /// <para><b>The <c>aiAttackT &gt; och * 0.25</c> test is a duty cycle, and it is what the port
        /// was missing.</b> <c>aiAttackT</c> is re-armed to 0.8–1.2 × <c>aiAttackOch</c> and then counts
        /// down, so the trigger is held for the top ~75 % of each window and released for the bottom
        /// quarter. The port fired a single fabricated hit at the window's start instead, which is both
        /// the wrong shape and the wrong delivery.</para>
        ///
        /// <para><b><c>mazil</c> reaches the shot through <see cref="EnemyMazilRules"/>.</b>
        /// The oracle raises the shooter's inaccuracy to 16 px (5 while holding position, 25 while
        /// levitating), but only <c>if(!this.sniper)</c>: <c>Unit.mazil</c> is declared <c>0</c>
        /// (<c>Unit.as:318</c>) and a sniper never overwrites it except through the separate levitation
        /// write. The family rules live in <c>EnemyMazilRules.ArmedShooter</c>; <c>EnemyController</c>
        /// hands every enemy mount an <c>EnemyWeaponStatSource</c> whose <c>MazilAdd</c> reads the
        /// controller's live value, so the spread comes from the same unit state the AI does.</para>
        ///
        /// <para><b>The <c>sniper</c> reader.</b> <c>if(this.aiAttackOch &gt; 0 &amp;&amp; (!this.sniper ||
        /// celUnit))</c> (<c>:1525</c>) means a row-flagged sniper needs a live target for its burst
        /// cadence, while every other ranged raider/slaver keeps firing while hunting a last-known
        /// <c>cel</c>; the <c>och == 0</c> arm is gated on <c>shok &lt;= 0</c> (<c>:1521</c>), not on the
        /// sniper flag.</para>
        /// </remarks>
        void AttackWithRangedWeapon()
        {
            EnemyBlackboard bb = _host.Blackboard;

            // AS3 `:1513-1520`: `if(levit > 0 && levitAttack < 1 && (levitAttack == 0 ||
            // Math.random() > levitAttack)) return;`. Raider/slaver family authors `levitatk='0'`, so a
            // held raider/slaver is silenced for as long as the levitation lasts (RAID-17 / SLAV-05).
            if (IsLevitationBlockingFire()) return;

            bool hasLiveTarget = bb.TargetUnit != null;

            if (_host.Shooter == null || _host.Shooter.WeaponMount == null)
            {
                // No mount to fire through. Keep the old direct report, but on AS3's own cadence /
                // probabilities: `BurstCadence == 0` used to re-arm the timer to 0 and fire every tick
                // — a per-tick damage aura (SLAV-20#3).
                if (_host.BurstCadence > 0)
                {
                    if (!_host.IsSniper || hasLiveTarget)
                    {
                        if (_host.BurstTimer <= 0)
                        {
                            _host.BurstTimer = Mathf.RoundToInt(
                                (UnityEngine.Random.value * 0.4f + 0.8f) * _host.BurstCadence);
                            FireRangedAttack();
                        }
                    }
                }
                else if (!StaggerMath.BlocksAttack(bb.ShockTimerTicks))
                {
                    float chance = hasLiveTarget ? 0.1f : 0.03f;
                    if (UnityEngine.Random.value < chance) FireRangedAttack();
                }

                RangedContactSubHit(bb);
                return;
            }

            if (_host.BurstCadence > 0)
            {
                // AS3 `:1525` — `if(this.aiAttackOch > 0 && (!this.sniper || celUnit))`. A sniper needs
                // a live target; every other ranged raider/slaver keeps its duty cycle on a last-known
                // cel as well. No `shok` gate on this arm (`:1525-1535`) — only the `och == 0` arm is
                // gated at `:1521`.
                if (!_host.IsSniper || hasLiveTarget)
                {
                    if (_host.BurstTimer <= 0)
                    {
                        // AS3's formula, verbatim: round((rand * 0.4 + 0.8) * aiAttackOch).
                        _host.BurstTimer = Mathf.RoundToInt(
                            (UnityEngine.Random.value * 0.4f + 0.8f) * _host.BurstCadence);
                    }

                    if (_host.BurstTimer > _host.BurstCadence * 0.25f)
                    {
                        _triggerHeld = true;
                        SetWeaponTrigger(true);
                    }
                }
            }
            else if (!StaggerMath.BlocksAttack(bb.ShockTimerTicks))
            {
                // `aiAttackOch == 0 && shok <= 0 && (celUnit != null && isrnd(0.1) ||
                // celUnit == null && isrnd(0.03))` (`:1521`).
                float chance = hasLiveTarget ? 0.1f : 0.03f;
                if (UnityEngine.Random.value < chance)
                {
                    _triggerHeld = true;
                    SetWeaponTrigger(true);
                }
            }

            RangedContactSubHit(bb);
        }

        /// <summary>
        /// AS3 <c>:1537-1539</c> — <c>if(celDX² + celDY² &lt; 100² &amp;&amp; isrnd(0.1)) attKorp(celUnit, 0.5);</c>.
        /// Deliberately NOT gated on <c>shok</c>; the ranged stagger gate covers the firing arm only.
        /// </summary>
        void RangedContactSubHit(EnemyBlackboard bb)
        {
            if (bb.TargetDistance <= 100f && UnityEngine.Random.value < 0.1f)
            {
                _host.Controller.TryContactAttack(bb.TargetUnit, 0.5f);
            }
        }

        /// <summary>
        /// AS3 <c>UnitRaider.attack()</c> <c>:1513-1520</c>: a levitated unit with
        /// <c>levitAttack &lt; 1</c> may not fire — always when it is 0, otherwise on a
        /// <c>Math.random() &gt; levitAttack</c> roll. <c>levitAttack == 1</c> is unrestricted.
        /// </summary>
        bool IsLevitationBlockingFire()
        {
            UnitController controller = _host.Controller;
            if (controller == null || !controller.IsLevitated) return false;

            UnitDefinition def = controller.Definition;
            float levitAttack = def != null ? def.levitAttack : 1f;
            if (levitAttack >= 1f) return false;
            if (levitAttack <= 0f) return true;
            return UnityEngine.Random.value > levitAttack;
        }

        /// <summary>
        /// AS3's <c>attackerType == 3</c> arm (<c>:1542-1552</c>) — throw, then take the point-blank body
        /// hit.
        /// </summary>
        /// <remarks>
        /// <code>
        /// if(Boolean(celUnit) &amp;&amp; isrnd(0.02)) {
        ///    currentWeapon.attack();
        ///    if(currentWeapon is WThrow &amp;&amp; (currentWeapon as WThrow).kolAmmo &lt;= 0) this.attackerType = 0;
        /// }
        /// if(dist² &lt; 100² &amp;&amp; isrnd(0.1)) attKorp(celUnit, Math.abs(dx) &gt; 8 ? 1 : 0.5);
        /// </code>
        ///
        /// <para><b>The reclassification is ported, and it is why <c>RemainingThrows</c> exists.</b> An NPC
        /// thrower carries four rounds (<c>WThrow.kolAmmo</c>); once they are gone AS3 demotes it to a
        /// contact attacker, so it charges instead of standing at range holding nothing. Note the oracle
        /// checks the counter immediately after <c>attack()</c>, in the same frame — <c>getAmmo()</c> has
        /// already decremented it by then, so a throw that spends the last round flips the branch on the
        /// spot.</para>
        /// </remarks>
        void AttackWithThrownWeapon()
        {
            EnemyBlackboard bb = _host.Blackboard;

            // AS3 `:1544` — `if(Boolean(celUnit) && isrnd(0.02))`. The whole thrown arm is NOT gated
            // by `shok` (RAID-10 / RAID-11).
            if (bb.TargetUnit == null) return;

            float speed = Mathf.Abs(_host.Motor != null ? _host.Motor.State.Velocity.x : 0f);

            if (_host.Shooter == null || _host.Shooter.WeaponMount == null)
            {
                // No mount: the old direct report, on the port's own 60–100 tick cadence (there is no
                // oracle cadence to copy for a throw that has no weapon object to throw).
                if (_host.BurstTimer <= 0)
                {
                    _host.BurstTimer = UnityEngine.Random.Range(60, 100);
                    FireThrownAttack();
                }
            }
            else if (UnityEngine.Random.value < 0.02f)
            {
                _triggerHeld = true;
                SetWeaponTrigger(true);

                if (_host.Shooter.RemainingThrows == 0)
                {
                    _host.AttackerType = 0;
                }
            }

            // `if(celDX * celDX + celDY * celDY < 100 * 100 && isrnd(0.1)) attKorp(celUnit, ...)`
            // (`:1552-1555`) — not gated on `shok` and runs with or without a mount.
            if (bb.TargetDistance <= 100f && UnityEngine.Random.value < 0.1f)
            {
                _host.Controller.TryContactAttack(bb.TargetUnit, speed > 8f ? 1f : 0.5f);
            }
        }

        /// <summary>
        /// Fallback ranged report for a unit whose weapon mount could not be built — a bare test spawn, or
        /// an id with no <see cref="WeaponDefinition"/>.
        /// </summary>
        /// <remarks>
        /// <b>This is no longer the attack.</b> The real path is the rolled weapon's mount, fired through
        /// <see cref="SetWeaponTrigger"/> — a projectile with its own visual, flare and report. This
        /// fabricated <c>PendingDamage.Direct</c> used to BE the ranged attack for every ArmedShooter,
        /// which is why "shooting enemies do not have a weapon" was literally true: nothing was drawn or
        /// played, only a damage number applied. Kept only so a unit whose weapon failed to equip is not
        /// harmless, and gated on the weapon window's cadence so it cannot become a per-tick damage aura.
        /// </remarks>
        void FireRangedAttack()
        {
            if (_host.Blackboard.TargetUnit == null || _host.Controller == null) return;

            // No noise here. A real shot is announced by ProjectileSpawner.AnnounceShot from the
            // weapon's own `<snd noise>` (AS3 `Weapon.as:1581`); this path exists only for a unit
            // whose mount failed to build, and it spawns no projectile, so there is no weapon to
            // take a radius from. `MakeNoise(250, true)` was invented.
            // See docs/EnemyImplementationGuides/AUDIT_noise_sources_2026-10-19.md.

            // Directly report simulated ranged combat or contact impact
            // `MeleeDamage`, not `Definition.damage`: a starred enemy's `dam` is multiplied per instance
            // (Unit.as:1650-1669) and the definition is shared by every unit of this id.
            float baseDamage = _host.Controller.MeleeDamage;
            DamageType dType = _host.Controller.Definition != null ? _host.Controller.Definition.damageType : DamageType.PhysicalBullet;

            Vector2 targetPos = (Vector2)_host.Blackboard.TargetUnit.transform.position * 100f;

            var pending = PendingDamage.Direct(
                DamageContext.Contact(baseDamage, dType),
                _host.Blackboard.TargetUnit,
                targetPos);

            if (_host.Controller.DamageSystem != null)
            {
                _host.Controller.DamageSystem.Report(pending);
            }
            else
            {
                _host.Controller.TryContactAttack(_host.Blackboard.TargetUnit, 1f);
            }
        }

        /// <summary>
        /// Fallback thrown report for a unit whose weapon mount could not be built. See
        /// <see cref="FireRangedAttack"/> — same status, same reason.
        /// </summary>
        void FireThrownAttack()
        {
            if (_host.Blackboard.TargetUnit == null || _host.Controller == null) return;
            // No noise — same reason as FireRangedAttack: this is the no-mount fallback, and the
            // thrown weapon's own `<snd noise>` is what the oracle charges when it actually lands.

            float baseDamage = _host.Controller.Definition != null ? _host.Controller.MeleeDamage * 1.5f : 15f;
            Vector2 targetPos = (Vector2)_host.Blackboard.TargetUnit.transform.position * 100f;

            var pending = PendingDamage.Direct(
                DamageContext.Contact(baseDamage, DamageType.Explosive),
                _host.Blackboard.TargetUnit,
                targetPos);

            if (_host.Controller.DamageSystem != null)
            {
                _host.Controller.DamageSystem.Report(pending);
            }
            else
            {
                _host.Controller.TryContactAttack(_host.Blackboard.TargetUnit, 1f);
            }
        }
    }
}
