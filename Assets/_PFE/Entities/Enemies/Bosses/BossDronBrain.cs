using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Pets;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Bosses
{
    /// <summary>
    /// The Mega-Drone — the boss of <c>rooms_prob/bossdron1</c> — as a port of AS3 <c>UnitBossDron</c>
    /// (<c>fe/unit/UnitBossDron.as</c>): <c>control():180-269</c>, <c>attack():280-312</c>,
    /// <c>emit():164-178</c>, <c>animate():118-145</c> and <c>setLevel():76-99</c>.
    ///
    /// <para><b>What this replaced, and why it had to be replaced rather than tuned.</b> The previous
    /// class was an invention wearing the oracle's name: it overrode <c>TickCombatChase</c> with a
    /// base-machine chase, fired every 45 ticks at anything within 500 px, and dealt damage
    /// <i>directly</i> through <see cref="PendingDamage.Direct"/> with an <see cref="DamageType.Explosive"/>
    /// contact context. None of that is in <c>UnitBossDron</c>. The real fight is:</para>
    ///
    /// <list type="number">
    ///   <item><description><b>One binary state, not a ladder.</b> <c>aiState = loc.active ? 1 : 0</c>
    ///     (<c>:205-212</c>). There are no phases, no HP thresholds and no retreat: an active room means
    ///     "fly at the player", an inactive one means "hold".</description></item>
    ///   <item><description><b>A speed curve tied to its own health.</b> <c>walkSpeed * (2 - hp/maxhp) *
    ///     (1 - sin(aiTCh/12) * 0.3) * speedBonus</c> (<c>:249</c>) — twice as fast at zero HP, ±30 %
    ///     wobble, ×1.6 while the player is flying.</description></item>
    ///   <item><description><b>Two weapons on one timer.</b> <c>t_atk</c> expires, re-rolls to
    ///     <c>floor(random*60+40)</c>, and then <c>isrnd()</c> picks the rocket launcher or arms a
    ///     three-shot grenade burst (<c>:290-311</c>). Both are real mounts, so the damage comes from
    ///     projectiles rather than from a fabricated <c>PendingDamage</c>.</description></item>
    ///   <item><description><b>A drone spawner.</b> <c>emit_t</c> counts down from 120, and each expiry
    ///     creates a <c>dron</c> child at the hull and resets to 500 — up to five <i>alive</i> at once
    ///     (<c>:164-178</c>, <c>:263-267</c>). The child's death decrements the count
    ///     (<c>Unit.as:4384-4387</c>), so a kill frees a slot.</description></item>
    ///   <item><description><b>A 150-tick death.</b> <c>sost == 2</c> explodes at a ramping
    ///     <c>isrnd(0.3 - timerDie/500)</c> before the body goes (<c>:136-144</c>).</description></item>
    /// </list>
    ///
    /// <para><b>Why <c>SimTick</c> does not call <c>base</c>.</b> <see cref="EnemyBrain.SimTick"/> is a
    /// perception-driven Idle/Patrol/Alert/Chase machine; this boss has no such ladder — its
    /// <c>aiState</c> is the room's own active flag. Running the base machine and overriding
    /// <c>TickCombatChase</c> (what the previous class did) left two state machines writing the same
    /// velocity. Perception is still run, because the contact check and the weapons both need a target —
    /// but its <i>transitions</i> are not consulted.</para>
    ///
    /// <para><b>Every coordinate in this file is AS3 room-local pixels</b> — x from the left wall,
    /// <b>y downward from the ceiling</b> — because the oracle's arithmetic only means what it meant in
    /// the original when it is evaluated in the original's own space. The Y flip happens in exactly one
    /// place, <see cref="TickMovement"/>, where the vertical velocity crosses into the port's up-positive
    /// convention.</para>
    /// </summary>
    public class BossDronBrain : BossBrain
    {
        // ── the two weapons, from the constructor (:61-64) ───────────────────────────────────────

        /// <summary><c>currentWeapon</c> — the rocket launcher, fired by the <c>isrnd()</c> arm.</summary>
        public const string WeaponRocket = "dronmlau";

        /// <summary>
        /// <c>thWeapon</c> — the grenade launcher, armed for a three-shot burst by the other arm.
        /// Built with <c>kolAmmo = 100000</c> (<c>:63</c>), i.e. it never runs dry.
        /// </summary>
        public const string WeaponGrenade = "drongr";

        /// <summary>Every weapon this boss mounts.</summary>
        public static readonly string[] WeaponIds = { WeaponRocket, WeaponGrenade };

        /// <summary>The child a spawn creates — AS3 <c>loc.createUnit("dron", …)</c>.</summary>
        public const string ChildUnitId = "dron";

        // ── the oracle's fields (:13-66) ─────────────────────────────────────────────────────────

        /// <summary><c>aiTCh</c> (<c>:56</c>, initial 80) — the <b>free-running</b> counter.</summary>
        [SerializeField] int _aiTCh = BossDronRules.InitialAiTCh;

        /// <summary><c>emit_t</c> (<c>:25</c>, initial 120) — ticks until the next drone.</summary>
        [SerializeField] int _emitTimer = BossDronRules.InitialEmitTimer;

        /// <summary><c>t_atk</c> (<c>:31</c>, initial 100) — ticks until the next weapon beat.</summary>
        [SerializeField] int _attackTimer = BossDronRules.InitialAttackTimer;

        /// <summary><c>kolth</c> (<c>:35</c>) — grenade shots still owed in this burst.</summary>
        [SerializeField] int _grenadeBurst;

        /// <summary><c>kolChild</c> — <b>living</b> children. Decremented on a child's death
        /// (<c>Unit.as:4384-4387</c>), so a kill frees one of the five slots.</summary>
        [SerializeField] int _childrenSpawned;

        /// <summary>The spawned drones still alive, for unsubscribing their <c>Died</c> handlers.</summary>
        readonly List<UnitController> _children = new List<UnitController>();

        /// <summary><c>speedBonus</c> (<c>:37</c>) — 1.6 while the player is flying, else 1.</summary>
        [SerializeField] float _speedBonus = 1f;

        /// <summary><c>timerDie</c> counting <i>down</i> from 150 (<c>Unit.as:1792</c>).</summary>
        [SerializeField] int _deathThroes;

        /// <summary><c>moveX</c>/<c>moveY</c> (<c>:27-28</c>) in AS3 room-local pixels.</summary>
        Vector2 _moveAs3;

        /// <summary><c>celX</c>/<c>celY</c> — the point the weapons aim at.</summary>
        Vector2 _celAs3;

        /// <summary>Whether <see cref="_celAs3"/> has ever been written. AS3 starts it at (0,0).</summary>
        bool _hasCel;

        /// <summary>The grenade mount's shot counter as of the previous tick — AS3's <c>is_shoot</c>.</summary>
        int _lastGrenadeShots;

        // ── readbacks (the debug overlay and the fixtures) ────────────────────────────────────────

        public int AiTCh => _aiTCh;
        public int EmitTimerTicks => _emitTimer;
        public int AttackTimerTicks => _attackTimer;
        public int GrenadeBurstRemaining => _grenadeBurst;
        public int ChildrenSpawned => _childrenSpawned;
        public float SpeedBonus => _speedBonus;
        public int DeathThroesTicks => _deathThroes;

        /// <summary>The point the boss is flying at, in AS3 room-local pixels.</summary>
        public Vector2 MovePointPixels => _moveAs3;

        /// <summary>The aim point, in AS3 room-local pixels.</summary>
        public Vector2 AimPointPixels => _celAs3;

        /// <summary>
        /// AS3 <c>hp / maxhp</c>, read from the <b>live stats</b> rather than from
        /// <see cref="BossBrain.CurrentHpFraction"/>.
        /// </summary>
        /// <remarks>
        /// <b>Why not the base property.</b> <c>BossBrain</c> caches <c>_maxHp</c> from
        /// <c>Definition.health</c>, but <c>BossDronController.Initialize</c> multiplies the live maximum
        /// by the difficulty term — so on Very Hard the base property would read 1.0 until the boss drops
        /// below two thirds, and the speed curve (<c>2 - hp/maxhp</c>) would be flat for the first third
        /// of the fight. The oracle's <c>hp/maxhp</c> is the live pair.
        /// </remarks>
        protected float HpFraction
        {
            get
            {
                UnitStats stats = _controller != null ? _controller.UnitStats : null;
                if (stats != null && stats.MaxHp.Value > 0f)
                {
                    return Mathf.Clamp01(stats.CurrentHp.Value / stats.MaxHp.Value);
                }

                return CurrentHpFraction;
            }
        }

        /// <summary>This unit as its own controller, or <c>null</c> on a bare spawn.</summary>
        protected BossDronController Dron => _controller as BossDronController;

        /// <summary>This unit as an <see cref="EnemyController"/> — the weapon-mount lookup.</summary>
        protected EnemyController Enemy => _controller as EnemyController;

        /// <summary>The room, or <c>null</c> outside one.</summary>
        protected RoomInstance Room => _controller != null ? _controller.Room : null;

        /// <summary>Room height in tiles, for the AS3 Y mirror. <c>0</c> outside a room.</summary>
        int RoomHeightTiles => Room != null ? Room.height : 0;

        /// <summary>The room's origin in world pixels — <c>ITileQueryService.OriginPixel</c>.</summary>
        Vector2 OriginPixel => _tileQuery != null ? _tileQuery.OriginPixel : Vector2.zero;

        // ── construction ──────────────────────────────────────────────────────────────────────────

        protected override void Awake()
        {
            base.Awake();
            ApplyTuning();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyTuning();
        }

        /// <summary>
        /// The constructor's speed line — <c>walkSpeed = maxSpeed</c> (<c>:52</c>).
        /// </summary>
        /// <remarks>
        /// All three of the base's speed fields carry the definition's <c>moveSpeed</c> because the boss has
        /// no walk, run or patrol; its locomotion is <see cref="TickMovement"/>, which computes its own
        /// speed every tick from <see cref="BossDronRules.SpeedCurve"/>.
        /// </remarks>
        protected virtual void ApplyTuning()
        {
            if (_controller == null || _controller.Definition == null) return;

            float speed = _controller.Definition.moveSpeed > 0f ? _controller.Definition.moveSpeed : 3.7f;
            _patrolSpeed = speed;
            _alertSpeed = speed;
            _chaseSpeed = speed;

            // `<param overlook='1'>` (AllData.as:1612) — like the Ultra Sentinel, the megadrone
            // overlooks: `findCel` passes `overLook || param1` to `look()`, skipping the facing cone
            // and the vertical-angle penalty. Supplied here rather than read from the asset because
            // the importer never reads `<param overlook>`; `bossdron.asset` carries `canOverlook: 1`
            // for data clarity, and this is the runtime truth.
            _sensors.Omnidirectional = true;
        }

        // ── the tick ─────────────────────────────────────────────────────────────────────────────

        public override void SimTick(int tickIndex)
        {
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            if (_controller == null)
            {
                return;
            }

            // `if(sost == 3) return; if(sost == 2) { dx = 0; dy = 0; return; }` (:183-192). The port has
            // no `sost`, so `IsAlive == false` is the union of AS3's 2 and 3; the death throes are the
            // half that still runs.
            if (!_controller.IsAlive)
            {
                StopMovement();
                SetVerticalSpeed(0f);
                TickDeathThroes();
                UpdateAnimation();
                TickWeapons();
                return;
            }

            // `if(World.w.enemyAct <= 0) return;` (:197-200). The decision half stops; the weapons keep
            // stepping, because the oracle returns from `control()` and not from `run()`.
            if (EnemyActivity.IsFrozen)
            {
                UpdateAnimation();
                TickWeapons();
                return;
            }

            // `if(loc.gg.invulner) return;` (:193-196).
            //
            // **Deviation, recorded.** AS3 reads a global handle on the player; the port has no player
            // global, so this tests the current target — the same substitution `BossUltraBrain.Aim`
            // documents for its aim point. It is exact while the player is the target, which in a locked
            // boss room is the whole fight.
            UnitController target = _blackboard.TargetUnit;
            if (target != null && target.IsInvulnerable)
            {
                UpdateAnimation();
                TickWeapons();
                return;
            }

            UpdatePerception(tickIndex);

            TickControl();
            CheckQuarterHpThresholds();

            UpdateAnimation();
            TickWeapons();
            ClampToArenaBounds();
        }

        /// <summary><c>control():205-269</c>, in the oracle's order.</summary>
        void TickControl()
        {
            // `aiState = loc.active ? 1 : 0;` (:205-212).
            int aiState = Room == null || Room.isActive ? 1 : 0;

            // `++aiTCh;` (:213) — and it is never reset. See BossDronRules.InitialAiTCh.
            _aiTCh++;

            // `if(aiState == 1 && aiTCh % 10 == 1) setCel(...)` (:214-224).
            if (aiState == 1 && _aiTCh % BossDronRules.AimRefreshModulus == 1)
            {
                Aim();
            }

            // `celDX = celX - X; celDY = celY - Y; storona = celDX > 0 ? 1 : -1;` (:232-235). Every
            // tick, from the aim point rather than the movement target — the two differ by half a
            // body, and the strict `>` means a tie faces left exactly as in the oracle.
            Vector2 selfAs3 = ToAs3(_controller.transform.position);
            ApplyFacing(_celAs3.x > selfAs3.x ? 1 : -1);

            // `speedBonus = World.w.gg.isFly ? 1.6 : 1;` (:225-232).
            _speedBonus = TargetIsFlying(_blackboard.TargetUnit)
                ? BossDronRules.FlyingSpeedBonus
                : 1f;

            TickMovement(aiState);

            // `--emit_t; if(emit_t <= 0) emit();` (:263-267) — inside the state-1 arm, after the move.
            if (aiState == 1)
            {
                TickEmit();
            }

            Attack();
            PublishAim();
        }

        /// <summary>Whether the player is airborne — AS3 <c>World.w.gg.isFly</c>.</summary>
        /// <remarks>
        /// Read from the target's own flyer flag rather than from a player global, for the reason
        /// <see cref="SimTick"/> records. <c>UnitController.IsFlyingUnit</c> is the physics-facing read of
        /// the same AS3 field, so a player on a jetpack and a player standing on the floor answer
        /// differently here — which is the whole point of the ×1.6.
        /// </remarks>
        static bool TargetIsFlying(UnitController target) => target != null && target.IsFlyingUnit;

        // ── locomotion (:236-268) ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The oracle's two-arm locomotion: hold in state 0, seek the player in state 1.
        /// </summary>
        /// <remarks>
        /// <para><b>The velocity is ASSIGNED, not ramped.</b> AS3 writes <c>dx = spd.x</c> after clamping
        /// (<c>:252-256</c>), so the thrust is instantaneous; <c>MoveHorizontal</c> alone would reach it
        /// through the motor's <c>MoveTowards</c> and turn a dive into a glide. Assigning first makes the
        /// ramp a no-op, exactly as <c>FlyerBrain.Fly</c> documents.</para>
        ///
        /// <para><b>The damp is a multiply of the whole velocity.</b> <c>dx *= 0.8</c> (<c>:259-260</c>)
        /// is the oracle's own text and is what stops the drone at its target instead of orbiting it —
        /// the thrust is already shrinking with the square of the distance, and this takes a slice off
        /// whatever is left.</para>
        /// </remarks>
        void TickMovement(int aiState)
        {
            if (aiState == 0)
            {
                // `walk = 0;` (:238-241) — the room is not active, so there is no thrust. **The velocity
                // is NOT zeroed**: AS3 only stops asking for movement, and the flyer arm of `forces()`
                // coasts the drone down through its own brake. Zeroing here would be a hard stop the
                // oracle does not have. `MoveHorizontal` is still commanded, at the coasting speed, so
                // the motor's `MoveTowards` ramp has nothing to drag the value back toward.
                Vector2 coast = _controller.ApplyFlightBrakeToPixels(
                    _controller.VelocityPixelsPerFrame, 1f);
                _controller.SetVelocityPixelsPerFrame(coast);
                MoveHorizontal(coast.x);
                SetVerticalSpeed(coast.y);
                return;
            }

            Vector2 selfAs3 = ToAs3(_controller.transform.position);
            Vector2 targetAs3 = AimTargetAs3();

            _moveAs3 = targetAs3;
            Vector2 toTarget = targetAs3 - selfAs3;
            float distanceSquared = toTarget.x * toTarget.x + toTarget.y * toTarget.y;

            float acceleration = _controller.Definition != null
                ? _controller.Definition.acceleration
                : 2.5f;
            if (acceleration <= 0f) acceleration = 2.5f;

            // `maxSpeed = walkSpeed * (2 - hp/maxhp) * …` (:249) — computed BEFORE the brake, because
            // the brake clamps to this frame's cap. Without the cap the flyer arm trims every velocity to
            // the definition's `moveSpeed`, which would silently flatten the HP term: the whole point of
            // the curve is that a dying megadrone exceeds its walk speed, and the definition's number is
            // exactly that walk speed. `FlyerBrain.Fly` sets the same seam for the same reason.
            float maxSpeed = BossDronRules.SpeedCurve(_patrolSpeed, HpFraction, _aiTCh, _speedBonus);
            _controller.SetFlySpeedCapPixelsPerFrame(maxSpeed);

            // `forces()` runs before `control()` in AS3, so the cap and the brake deadzone act on the
            // velocity the previous frame left behind. See FlyerBrain.Fly for the ordering argument.
            Vector2 velocity = _controller.ApplyFlightBrakeToPixels(
                _controller.VelocityPixelsPerFrame, 1f);

            // `spd = (moveX - X, moveY - Y); norma(spd, min(accel, accel*d²/1000)); dx += spd.x; …`
            Vector2 thrust = BossDronRules.SeekThrust(toTarget, acceleration);
            velocity.x += thrust.x;
            // AS3's y grows down and the port's grows up: the one Y flip in this file.
            velocity.y -= thrust.y;

            // `spd = (dx, dy); norma(spd, maxSpeed); dx = spd.x; dy = spd.y;` (:249-256).
            velocity = BossDronRules.ClampLength(velocity, maxSpeed);

            // `if(d² < 1000) { dx *= 0.8; dy *= 0.8; }` (:257-261).
            velocity *= BossDronRules.ArrivalDamp(distanceSquared);

            _controller.SetVelocityPixelsPerFrame(velocity);
            MoveHorizontal(velocity.x);
            SetVerticalSpeed(velocity.y);
        }

        // ── aiming (:214-224) ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>setCel(...)</c> — the aim point, at the target's torso.
        /// </summary>
        /// <remarks>
        /// <para><b>The pet roll is real.</b> <c>if(loc.gg.pet &amp;&amp; loc.gg.pet.sost == 1 &amp;&amp;
        /// isrnd(0.2)) setCel(loc.gg.pet); else setCel(loc.gg);</c> (<c>:216-223</c>) — one aim
        /// refresh in five targets the player's live companion instead. Both <c>&amp;&amp;</c> terms
        /// short-circuit before the roll, so a room with no live pet never consumes a random draw.</para>
        ///
        /// <para><b>The point is the torso, not the feet.</b> <c>setCel</c> writes
        /// <c>celX = X + scX/4 * storona</c> and <c>celY = Y - scY/2</c> (<c>Unit.as:4707-4708</c>) — a
        /// quarter body forward and half a body up.</para>
        /// </remarks>
        void Aim()
        {
            UnitController pet = LivePet();
            if (pet != null && BossDronRules.RollsPetAim(UnityEngine.Random.value))
            {
                AimAt(pet);
                return;
            }

            UnitController target = _blackboard.TargetUnit;
            if (target != null)
            {
                AimAt(target);
                return;
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                _celAs3 = ToAs3(_blackboard.LastKnownTargetPosition);
                _hasCel = true;
            }
        }

        /// <summary><c>setCel(unit)</c> — the target's torso, half a body up (<c>Unit.as:4707-4708</c>).</summary>
        void AimAt(UnitController target)
        {
            Vector2 feetAs3 = ToAs3(target.transform.position);
            Vector2 size = target.SpriteSizePixels;

            _celAs3 = new Vector2(
                feetAs3.x + size.x * 0.25f * target.FacingDirection,
                feetAs3.y - size.y * 0.5f);
            _hasCel = true;
        }

        /// <summary>
        /// The player's live pet — AS3 <c>loc.gg.pet</c> with <c>sost == 1</c> (<c>:218</c>).
        /// </summary>
        /// <remarks>
        /// <b>Deviation, recorded: the oracle reads a player global.</b> The port has none, so this
        /// scans the live units for an out-of-body <see cref="PetController"/> in the same room. In a
        /// locked boss room that is the same companion the player global holds; a lone fight with no
        /// pet answers <c>null</c>, which is the oracle's own <c>loc.gg.pet == null</c> arm.
        /// </remarks>
        UnitController LivePet()
        {
            IReadOnlyList<UnitController> units = LiveUnits();
            for (int i = 0; i < units.Count; i++)
            {
                if (!(units[i] is PetController pet)) continue;
                if (!pet.IsAlive || pet.Sost != PetController.SostAlive) continue;
                if (Room != null && pet.Room != null && pet.Room != Room) continue;
                return pet;
            }

            return null;
        }

        /// <summary>The point locomotion flies at — AS3 <c>loc.gg.X/Y</c>.</summary>
        /// <remarks>
        /// <b>Movement and aim are two different points in the oracle.</b> Locomotion uses the player's
        /// feet (<c>:244-245</c>) and the weapons use <c>celX/celY</c> (<c>:233-235</c> reads them back
        /// for the facing). The port reads both from the same target, which is the closest it can get
        /// without a player global — and the difference is half a body, well inside the drone's 500 px
        /// weapon range.
        /// </remarks>
        Vector2 AimTargetAs3()
        {
            UnitController target = _blackboard.TargetUnit;
            if (target != null)
            {
                return ToAs3(target.transform.position);
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                return ToAs3(_blackboard.LastKnownTargetPosition);
            }

            return ToAs3(_controller.transform.position);
        }

        /// <summary>Push the aim point onto both mounts.</summary>
        void PublishAim()
        {
            if (!_hasCel) return;
            Enemy?.SetWeaponAimPoint(ToWorld(_celAs3));
        }

        // ── the attack (:280-312) ────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>attack()</c> — the body check, then the two-weapon cadence, then the burst.
        /// </summary>
        /// <remarks>
        /// <para><b>The body check runs only in state 1.</b> <c>if(aiState == 1 &amp;&amp; Boolean(celUnit))
        /// attKorp(celUnit, 1)</c> (<c>:286-289</c>) — full damage, and <c>attKorp</c> is a collision-box
        /// AABB test rather than a distance threshold. <see cref="UnitController.TryContactAttack"/> is
        /// that port.</para>
        ///
        /// <para><b>The weapon beat fires in both states.</b> <c>t_atk</c> is decremented and rolled
        /// regardless of <c>aiState</c> (<c>:290-302</c>), so a megadrone in an inactive room still
        /// shoots. That is the oracle's text, not an oversight to "fix".</para>
        /// </remarks>
        void Attack()
        {
            if (!_controller.IsAlive) return;

            UnitController target = _blackboard.TargetUnit;

            if (Room != null && Room.isActive && target != null)
            {
                _controller.TryContactAttack(target, 1f);
            }

            _attackTimer--;
            if (_attackTimer <= 0)
            {
                _attackTimer = BossDronRules.NextAttackTimer(UnityEngine.Random.value);

                if (BossDronRules.RollsRocket(UnityEngine.Random.value))
                {
                    FireOnce(WeaponRocket);
                }
                else
                {
                    _grenadeBurst = BossDronRules.GrenadeBurstShots;
                }
            }

            TickGrenadeBurst();
        }

        /// <summary>
        /// <c>if(kolth &gt; 0) { thWeapon.attack(); if(thWeapon.is_shoot) { --kolth; is_shoot = false; } }</c>
        /// (<c>:303-311</c>).
        /// </summary>
        /// <remarks>
        /// <b><c>is_shoot</c> is a real handshake, not a per-tick decrement.</b> The burst fires three
        /// <i>shots</i>, and the launcher's own reload paces them — so the counter is driven by the
        /// mount's shot count rather than by this tick's call. Reading it as "one shot per tick" would
        /// empty the burst in three frames and produce a single shotgun blast instead of a three-round
        /// lob.
        /// </remarks>
        void TickGrenadeBurst()
        {
            if (_grenadeBurst <= 0) return;

            EnemyWeaponMount mount = Enemy?.GetWeaponMount(WeaponGrenade);
            if (mount == null)
            {
                _grenadeBurst = 0;
                return;
            }

            FireOnce(WeaponGrenade);

            int shots = mount.ShotsFired;
            if (shots > _lastGrenadeShots)
            {
                _grenadeBurst--;
            }

            _lastGrenadeShots = shots;
        }

        /// <summary><c>weapon.attack()</c> — a <b>call</b>; the mount's own timer paces the rounds.</summary>
        void FireOnce(string weaponId)
        {
            Enemy?.GetWeaponMount(weaponId)?.FireOnce();
        }

        // ── the drone spawner (:164-178, :263-267) ───────────────────────────────────────────────

        /// <summary>
        /// <c>--emit_t; if(emit_t &lt;= 0) emit();</c> — called only from state 1.
        /// </summary>
        /// <remarks>
        /// <b>The reset happens inside <c>emit()</c>, not here.</b> AS3 writes <c>emit_t = 500</c> only
        /// when a child was actually created (<c>:177</c>), so at the cap the timer stays negative and the
        /// check re-fires every tick — harmless, because <c>emit()</c> returns early. Modelling the reset
        /// at the caller would make a capped boss stop testing its timer, which is invisible today and
        /// wrong the moment the cap ever changes.
        /// </remarks>
        void TickEmit()
        {
            _emitTimer--;

            if (!BossDronRules.ShouldEmitChild(_emitTimer, _childrenSpawned)) return;

            if (EmitChild())
            {
                _emitTimer = BossDronRules.EmitResetTicks;
            }
        }

        /// <summary>
        /// <c>emit()</c> — build a <c>dron</c> at the hull's own position, half a body up.
        /// </summary>
        /// <remarks>
        /// <para><b><c>Y - scY/2</c> is the hull's centre, not its feet.</b> The spawn point is in AS3
        /// y-down space, so "half a body up" is a subtraction; the conversion to world happens once, in
        /// <see cref="ToWorld"/>.</para>
        ///
        /// <para><b>The child inherits the caster's side.</b> <c>_loc1_.fraction = fraction</c>
        /// (<c>:171</c>) — a hostile megadrone's drones are hostile. The port passes the faction through
        /// <see cref="FlyerSpawner"/> because the unit row's own <c>fraction</c> is the family default and
        /// a scripted <c>fraction</c> override on the boss would otherwise not propagate.</para>
        ///
        /// <para><b>No alarm is raised.</b> Unlike <c>waveSpawn</c>, <c>emit()</c> never calls
        /// <c>alarma()</c> — the drone is born beside a boss that is already fighting, and its own brain
        /// picks the player up from the noise the fight is making.</para>
        /// </remarks>
        bool EmitChild()
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return false;

            RoomInstance room = Room;
            if (room == null) return false;

            Vector2 selfAs3 = ToAs3(_controller.transform.position);
            Vector2 size = _controller.SpriteSizePixels;
            Vector2 spawnAs3 = new Vector2(selfAs3.x, selfAs3.y - size.y * 0.5f);

            // `loc.createUnit("dron", …)` resolves the variant family (`dron1..3`) through
            // `Location.randomUnit`, which is the same rule `UnitVariantResolver` already owns.
            string unitId = UnitVariantResolver.ResolveSpawnId(
                ChildUnitId, 0f, null, UnitVariantResolver.NoContext);
            if (string.IsNullOrEmpty(unitId)) unitId = ChildUnitId + "1";

            UnitController child = FlyerSpawner.Spawn(room, unitId, ToWorld(spawnAs3), _controller.Faction);
            if (child == null) return false;

            TrackChild(child);
            return true;
        }

        /// <summary>
        /// <c>_loc1_.mother = this; … ++kolChild;</c> (<c>:172</c>, <c>:176</c>) — register a spawned
        /// drone so its death decrements the living count.
        /// </summary>
        void TrackChild(UnitController child)
        {
            if (child == null) return;

            _children.Add(child);
            child.Died += OnChildDied;
            _childrenSpawned++;
        }

        /// <summary>
        /// <c>--this.mother.kolChild</c> (<c>Unit.as:4384-4387</c>) — a dead child frees a slot.
        /// </summary>
        /// <remarks>
        /// Unsubscribed on the way out for the same reason <c>BossNecrBrain.OnSummonDied</c> does:
        /// <c>Died</c> is an event on the child's controller and nothing else drops the subscription
        /// when a child is destroyed without dying, so the brain would hold a dangling handler.
        /// </remarks>
        void OnChildDied(UnitController child)
        {
            if (child != null)
            {
                child.Died -= OnChildDied;
                _children.Remove(child);
            }

            if (_childrenSpawned > 0) _childrenSpawned--;
        }

        // ── death (:101-104, :118-145) ───────────────────────────────────────────────────────────

        /// <summary>
        /// <c>animate()</c>'s <c>sost == 2</c> block — the 150-tick death, exploding harder as it goes.
        /// </summary>
        /// <remarks>
        /// Each burst is three things at once: an <c>expl</c> particle within ±60 px of the hull, a
        /// <c>metal</c> debris part, and the <c>expl_e</c> sound (<c>:138-143</c>). The 22-part
        /// <c>expl()</c> burst is the controller's final-death hook, not this.
        /// </remarks>
        void TickDeathThroes()
        {
            if (_deathThroes <= 0)
            {
                _deathThroes = BossDronRules.DeathTimerTicks;
            }

            _deathThroes--;
            if (_deathThroes < 0)
            {
                return;
            }

            float chance = BossDronRules.DeathBurstChance(_deathThroes);
            if (chance <= 0f || UnityEngine.Random.value >= chance)
            {
                return;
            }

            Vector2 selfWorldPixels = ToWorldPixels(_controller.transform.position);
            Vector2 burst = selfWorldPixels + new Vector2(
                UnityEngine.Random.value * BossDronRules.DeathBurstRadius * 2f -
                    BossDronRules.DeathBurstRadius,
                // `Y - Math.random()*120` in AS3's y-down space is upward, so the port adds.
                UnityEngine.Random.value * BossDronRules.DeathBurstRadius * 2f);

            _controller.EmitParticle("expl", burst);
            _controller.EmitParticle("metal", burst);

            Enemy?.Sound?.Play("expl_e", transform.position);

            _replicatedEvents ^= PFE.Sim.State.SimUnitState.RobotEventBossBurst;
        }

        /// <summary>
        /// AS3 <c>animate():118-135</c> — the dome follows <c>shithp</c>, which is always zero.
        /// </summary>
        /// <remarks>
        /// <b>Nothing to drive.</b> <c>visshit</c> only becomes visible when <c>shithp &gt; 0</c>, and
        /// <c>castShit()</c> is never called — see <see cref="BossDronRules.ShieldIsDeadCode"/>. The
        /// oracle's other two lines are the death-throes burst (above) and hiding the grenade launcher's
        /// held sprite, which <c>EnemyWeaponMount</c> already does for a mount with no drawable row.
        /// </remarks>
        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;
            if (!_controller.IsAlive) return "die";
            return "stay";
        }

        // ── coordinate conversion ────────────────────────────────────────────────────────────────

        /// <summary>A Unity world position as AS3 room-local pixels (y down from the ceiling).</summary>
        protected Vector2 ToAs3(Vector3 worldPosition)
        {
            if (_tileQuery == null)
            {
                return new Vector2(worldPosition.x, worldPosition.y) * TileQueryConstants.UnitToPixel;
            }

            return WorldCoordinates.UnityWorldToAs3RoomLocal(
                worldPosition, OriginPixel, RoomHeightTiles);
        }

        /// <summary>The inverse of <see cref="ToAs3"/> — a Unity world position in <b>units</b>.</summary>
        protected Vector3 ToWorld(Vector2 as3Local)
        {
            if (_tileQuery == null)
            {
                return (Vector3)(as3Local * TileQueryConstants.PixelToUnit);
            }

            return WorldCoordinates.As3RoomLocalToUnityWorld(as3Local, OriginPixel, RoomHeightTiles);
        }

        /// <summary>A Unity world position in <b>world pixels</b> — the space <c>EmitParticle</c> takes.</summary>
        protected Vector2 ToWorldPixels(Vector3 worldPosition)
        {
            return new Vector2(worldPosition.x, worldPosition.y) * TileQueryConstants.UnitToPixel;
        }

        // ── base-machine seams ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>animate():230</c> — the drone never stops to attack; it flies through its target.
        /// </summary>
        protected override bool StopsToAttack => false;

        /// <summary>
        /// The base machine's Attack state is never entered — <see cref="SimTick"/> does not call
        /// <c>base</c>, so <c>TryEnterAttackState</c> is unreachable. An empty body is honest; putting
        /// the real attack here would give the boss a second firing path.
        /// </summary>
        protected override void ExecuteAttackAction()
        {
        }
    }
}
