using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Enemies.Bosses
{
    /// <summary>
    /// Thunder Head — the scripted colossus of <c>rooms_*</c>' Thunder Head arena — as a port of AS3
    /// <c>UnitThunderHead</c> (<c>fe/unit/UnitThunderHead.as</c>): <c>putLoc():157-190</c>,
    /// <c>setUgolPos():241-255</c>, <c>control():288-395</c>, <c>vsos():499-526</c>,
    /// <c>emit():458-485</c> and <c>setLevel():257-271</c>, plus the <c>ttur</c> swarm's
    /// <c>UnitThunderTurret.control():71-102</c>.
    ///
    /// <para><b>What this replaced, and why.</b> The previous class invented a gravity well and an orbit
    /// around whatever <c>transform.position</c> happened to be when the component woke up. Neither is in
    /// the oracle. The real boss:</para>
    ///
    /// <list type="number">
    ///   <item><description><b>Has no weapon of its own.</b> <c>thWeapon</c> and <c>dopWeapon</c> are
    ///     declared (<c>:19-21</c>) and never created. Every point of damage the boss deals comes from
    ///     its 29 bound turrets or from the suction field.</description></item>
    ///   <item><description><b>Does not steer.</b> Its position is <i>computed</i> from an angle and a
    ///     radius (<c>setUgolPos</c>), on a track centred on a hard-coded 5760×3000 box. The opening
    ///     state pulls the radius in from 6000 at 20 px per tick and is never returned to.</description></item>
    ///   <item><description><b>Shoves the player, hard.</b> <c>vsos</c> writes the player's own
    ///     <c>dx</c>/<c>dy</c> along the <b>boss→player</b> vector — a repulsion, not the attraction the
    ///     old class implemented. Its strength is 3 for the last 120 ticks of every 450, 1 below a fifth
    ///     of health and 0.5 below half.</description></item>
    ///   <item><description><b>Emits drones on a damage budget.</b> <c>(maxhp-hp)/maxhp * max_emit &gt;
    ///     kol_emit</c> — each spawn increments the budget, so the boss sends at most
    ///     <c>max_emit - kol_emit</c> drones over the whole fight.</description></item>
    ///   <item><description><b>Carries a 29-turret swarm.</b> <c>putLoc</c> binds them to the head's own
    ///     transform, five of them <c>mega()</c> (invulnerable, ten times the health). They fire only
    ///     while the head is attacking and 200 px inside the room, and each loss stretches every
    ///     survivor's reload.</description></item>
    /// </list>
    ///
    /// <para><b>Why <c>SimTick</c> does not call <c>base</c>.</b> Same argument as
    /// <see cref="BossDronBrain"/>: the base machine's Idle/Patrol/Alert/Chase ladder has nothing to do
    /// with an <c>aiState</c> that is a rotation counter, and running both would put two writers on the
    /// same velocity. Perception is still run for the target and the aim.</para>
    /// </summary>
    public class ThunderHeadBrain : BossBrain
    {
        /// <summary>The unit a damage-budget emission creates — <c>createUnit("dron", …, "100")</c>.</summary>
        /// <remarks>
        /// <b><c>dront</c>, not <c>dron1..3</c>.</b> The sixth argument is the cid <c>"100"</c>, and
        /// <c>UnitDron.as:54-57</c> maps <c>tr == 100</c> to <c>id = "dront"</c> — the mega-drone variant.
        /// The megadrone boss emits the plain family; Thunder Head emits the heavy one.
        /// </remarks>
        public const string ChildUnitId = "dront";

        /// <summary>The bound turret's unit id — <c>createUnit("ttur", …)</c>.</summary>
        public const string TurretUnitId = "ttur";

        // ── the oracle's fields (:15-155) ─────────────────────────────────────────────────────────

        /// <summary><c>aiTCh</c> (<c>:152</c>, initial 150) — a countdown, unlike the megadrone's.</summary>
        [SerializeField] int _aiTCh = ThunderHeadRules.InitialAiTCh;

        /// <summary><c>aiState</c> (<c>:153</c>, initial 0) — 0 approach, 1 orbit, 2 aim, 3 attack.</summary>
        [SerializeField] int _aiState;

        /// <summary><c>ugol</c> (<c>:105</c>, initial 90) — the track angle, in degrees.</summary>
        [SerializeField] float _ugol = ThunderHeadRules.InitialUgol;

        /// <summary><c>distanc</c> (<c>:107</c>, initial 6000) — the track radius.</summary>
        [SerializeField] float _distanc = ThunderHeadRules.InitialDistance;

        /// <summary><c>t_vsos</c> (<c>:77</c>, initial 800) — the suction field's clock.</summary>
        [SerializeField] int _tVsos = ThunderHeadRules.VsosMax;

        /// <summary><c>kol_emit</c> (<c>:67</c>) — the drone budget, incremented by each spawn.</summary>
        [SerializeField] int _emitBudget = ThunderHeadRules.InitialEmitBudget;

        /// <summary><c>max_emit</c> (<c>:69</c>) — the budget's ceiling; 18/21 on the higher difficulties.</summary>
        [SerializeField] int _maxEmit = ThunderHeadRules.MaxEmit;

        /// <summary><c>isAtt</c> (<c>:65</c>) — the gate the bound turrets read.</summary>
        [SerializeField] bool _isAtt;

        /// <summary><c>vsosOn</c> (<c>:73</c>) — set by the <c>vsos</c> script command.</summary>
        [SerializeField] bool _vsosOn;

        /// <summary><c>t_die</c> (<c>:75</c>) — the death-shake clock.</summary>
        [SerializeField] int _deathShake;

        /// <summary><c>celX</c>/<c>celY</c> — the point the turrets aim at.</summary>
        Vector2 _celAs3;

        /// <summary>Whether <see cref="_celAs3"/> has ever been written.</summary>
        bool _hasCel;

        /// <summary>Whether the 29-turret swarm has been built. AS3 builds it in <c>putLoc</c>.</summary>
        bool _turretsSpawned;

        // ── readbacks ────────────────────────────────────────────────────────────────────────────

        public int AiState => _aiState;
        public int AiTCh => _aiTCh;
        public float Ugol => _ugol;
        public float Distance => _distanc;
        public int VsosTimerTicks => _tVsos;
        public int EmitBudget => _emitBudget;
        public int MaxEmit => _maxEmit;
        public bool IsAttacking => _isAtt;
        public bool VsosOn => _vsosOn;

        /// <summary>The track position, in AS3 room-local pixels.</summary>
        public Vector2 TrackPositionPixels => ThunderHeadRules.OrbitPosition(_ugol, _distanc);

        /// <summary>The aim point, in AS3 room-local pixels.</summary>
        public Vector2 AimPointPixels => _celAs3;

        /// <summary>This unit as its own controller, or <c>null</c> on a bare spawn.</summary>
        protected ThunderHeadController Head => _controller as ThunderHeadController;

        /// <summary>This unit as an <see cref="EnemyController"/> — the sound and weapon services.</summary>
        protected EnemyController Enemy => _controller as EnemyController;

        /// <summary>The room, or <c>null</c> outside one.</summary>
        protected RoomInstance Room => _controller != null ? _controller.Room : null;

        int RoomHeightTiles => Room != null ? Room.height : 0;

        int RoomWidthTiles => Room != null ? Room.width : 0;

        Vector2 OriginPixel => _tileQuery != null ? _tileQuery.OriginPixel : Vector2.zero;

        /// <summary>
        /// AS3 <c>hp / maxhp</c>, from the live stats rather than the base class's cached fraction —
        /// <c>BossDronBrain.HpFraction</c> records why the two disagree once the difficulty multiplier
        /// has been applied.
        /// </summary>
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

        // ── construction ─────────────────────────────────────────────────────────────────────────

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
        /// The constructor's speed block — <c>accel = 3</c>, <c>walkSpeed = maxSpeed</c>
        /// (<c>:134-135</c>).
        /// </summary>
        protected virtual void ApplyTuning()
        {
            if (_controller == null || _controller.Definition == null) return;

            float speed = _controller.Definition.moveSpeed > 0f ? _controller.Definition.moveSpeed : 40f;
            _patrolSpeed = speed;
            _alertSpeed = speed;
            _chaseSpeed = speed;
        }

        /// <summary>
        /// <c>setLevel()</c>'s drone budget (<c>:257-271</c>).
        /// </summary>
        /// <remarks>
        /// <b>Called from the controller's <c>Initialize</c>, not from <c>Awake</c>.</b> The difficulty is
        /// the run's, not the component's, and <c>Awake</c> can run before the run is configured.
        /// </remarks>
        public void SetEmitTuning(int budget, int maxEmit)
        {
            _emitBudget = budget;
            _maxEmit = maxEmit;
        }

        /// <summary>The <c>vsos</c> script command (<c>:452-455</c>) — <c>vsosOn = true</c>.</summary>
        public void EnableVsos() => _vsosOn = true;

        // ── the tick ─────────────────────────────────────────────────────────────────────────────

        public override void SimTick(int tickIndex)
        {
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            if (_controller == null)
            {
                return;
            }

            // `if(this.vsosOn) this.vsos();` (:290-293) — BEFORE the `sost` checks, so the scripted field
            // keeps pushing even while the boss is dying.
            if (_vsosOn)
            {
                ApplyVsos(0f, false);
            }

            if (!_controller.IsAlive)
            {
                TickDeathShake();
                UpdateAnimation();
                TickWeapons();
                TickTurrets();
                return;
            }

            if (EnemyActivity.IsFrozen)
            {
                UpdateAnimation();
                TickWeapons();
                TickTurrets();
                return;
            }

            UpdatePerception(tickIndex);

            EnsureTurretSwarm();

            TickControl();
            CheckQuarterHpThresholds();

            UpdateAnimation();
            TickWeapons();
            ClampToArenaBounds();
        }

        /// <summary><c>control():288-395</c>, in the oracle's order.</summary>
        void TickControl()
        {
            // `if(aiTCh > 0) --aiTCh; else { ++aiState; …; aiTCh = …; }` (:305-328).
            if (_aiTCh > 0)
            {
                _aiTCh--;
            }
            else
            {
                _aiState = ThunderHeadRules.AdvanceAiState(_aiState);
                _aiTCh = ThunderHeadRules.StateTicksFor(_aiState);
            }

            // `if(aiTCh % 10 == 1) setCel(loc.gg);` (:329-332).
            if (_aiTCh % ThunderHeadRules.AimRefreshModulus == 1)
            {
                Aim();
            }

            // `--this.attTur;` (:333) — a field written and never read anywhere in the oracle
            // (`attTur`'s only other mentions are the turret's write of 15 and this decrement). Not
            // modelled: a field with no reader is the decoy this port already refuses to carry.

            // `if(aiState == 0) {…} else if(aiState == 1) {…} else if(aiState >= 2) {…}` (:338-372).
            TickState();

            // `--this.t_vsos; if(t_vsos < porog) vsos(force, true); else if(hp < maxhp/5) … else if(…)`
            // (:373-385).
            _tVsos--;
            float force = ThunderHeadRules.VsosForceFor(_tVsos, HpFraction);
            if (force > 0f)
            {
                ApplyVsos(force, force >= ThunderHeadRules.VsosForce);
            }

            // `if(t_vsos < 0) t_vsos = vsos_max;` (:386-389).
            if (_tVsos < 0)
            {
                _tVsos = ThunderHeadRules.VsosMax;
            }

            // `if((maxhp-hp)/maxhp * max_emit > kol_emit) emit();` (:390-393).
            if (ThunderHeadRules.ShouldEmitDrone(HpFraction, _maxEmit, _emitBudget))
            {
                EmitDrone();
            }

            // `this.setUgolPos();` (:394) — the last line of control(), and the one that moves the body.
            ApplyTrack();
        }

        /// <summary>The three locomotion arms (<c>:338-372</c>).</summary>
        void TickState()
        {
            if (_aiState == 0)
            {
                // `if(aiTCh > 20) distanc -= 20; else distanc -= aiTCh; isAtt = false;` (:340-348).
                _distanc -= ThunderHeadRules.ApproachStep(_aiTCh);
                _isAtt = false;
            }
            else if (_aiState == 1)
            {
                // `ugol += 90/moveTime; if(ugol >= 360) ugol -= 360; isAtt = true;` (:350-357).
                _ugol = ThunderHeadRules.AdvanceUgol(_ugol);
                _isAtt = true;
            }
            else
            {
                // `dx *= 0.7; dy *= 0.7;` with the deadzone (:359-371). The body's position is assigned
                // by ApplyTrack, so this only bleeds off knockback — which is exactly what it does in the
                // oracle too, where `run()` overwrites X/Y after control().
                Vector2 damped = ThunderHeadRules.DampVelocity(_controller.VelocityPixelsPerFrame);
                _controller.SetVelocityPixelsPerFrame(damped);
                _isAtt = true;
            }
        }

        // ── the track (:241-255) ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>setUgolPos()</c> — assign the body's position from the track, then drag the swarm with it.
        /// </summary>
        /// <remarks>
        /// <para><b>The position is assigned, not steered.</b> <c>X = …; Y = …</c> is a teleport by the
        /// port's standards, which is why the velocity is zeroed first: leaving the previous frame's
        /// velocity in place would let the motor add a drift on top of a position that is about to be
        /// overwritten anyway, and a knockback would survive one tick and then be silently discarded —
        /// the worst of both.</para>
        ///
        /// <para><b>It has to go through the motor.</b> For a spawned unit the motor is the position
        /// authority: <c>TilePhysicsController.StepMotor</c> rebuilds the transform from
        /// <c>MotorData.Px/Py</c> on every step, and it runs at <c>SimTickOrder.UnitMotor</c> (25) —
        /// one tick <i>after</i> this brain (24). Writing <c>transform.position</c> alone was therefore
        /// overwritten with the stale spawn record before the frame was drawn: the head sat still at
        /// the arena's spawn tile while <see cref="SyncTurrets"/> — which positions the turrets from the
        /// computed <c>as3</c> point, not from the body's transform — carried all 29 mounts around the
        /// orbit without it. <c>IMovementMotor.TeleportTo</c> is the same seam
        /// <see cref="BossAlicornBrain.TeleportToMovePoint"/> uses: it writes the motor's pixel
        /// position, clears <c>dx</c>/<c>dy</c> and syncs the transform, and
        /// <see cref="ThunderHeadController.IsFixed"/> stops the motor from walking collision or
        /// clamping the track to the room rectangle afterwards.</para>
        ///
        /// <para>The <c>_motor == null</c> arm is the bare-spawn/test fallback and writes the transform
        /// directly, exactly as <c>BossAlicornBrain</c> does.</para>
        /// </remarks>
        void ApplyTrack()
        {
            Vector2 as3 = ThunderHeadRules.OrbitPosition(_ugol, _distanc);
            Vector3 world = ToWorld(as3);

            _controller.SetVelocityPixelsPerFrame(Vector2.zero);

            if (_motor != null)
            {
                Vector2 worldPixels = ToWorldPixels(world);
                _motor.TeleportTo(worldPixels.x, worldPixels.y);
            }
            else
            {
                _controller.transform.position = new Vector3(
                    world.x, world.y, _controller.transform.position.z);
            }

            SyncTurrets(as3);
        }

        // ── the swarm (:160-188, UnitThunderTurret.as) ───────────────────────────────────────────

        /// <summary>Build the 29 turrets once, on the first tick that has a room to build them in.</summary>
        /// <remarks>
        /// <b>Lazily, not from <c>Initialize</c>.</b> <c>putLoc</c> runs when the unit is placed, which in
        /// the port is inside <c>SpawnUnitNow</c> — re-entering the spawner from there is a risk with no
        /// upside, and the first <c>SimTick</c> is the same instant from the fight's point of view. The
        /// one-frame difference is invisible: the turrets have a <c>t_wait</c> of up to 100 ticks before
        /// they can fire anyway.
        /// </remarks>
        void EnsureTurretSwarm()
        {
            if (_turretsSpawned) return;

            ThunderHeadController head = Head;
            RoomInstance room = Room;
            if (head == null || room == null) return;

            _turretsSpawned = true;
            head.BuildTurretSwarm(room);
        }

        /// <summary>Place every turret on its bind offset and let it act.</summary>
        void SyncTurrets(Vector2 headAs3)
        {
            ThunderHeadController head = Head;
            if (head == null) return;

            UnitController player = ResolveCelTarget();
            float roomWidthPixels = RoomWidthTiles * TileQueryConstants.TileSize;
            float roomHeightPixels = RoomHeightTiles * TileQueryConstants.TileSize;
            float dt = _simLoop != null ? _simLoop.Clock.SimDt : 1f / 30f;

            for (int i = 0; i < head.Turrets.Count; i++)
            {
                ThunderTurretController turret = head.Turrets[i];
                if (turret == null) continue;

                Vector2 bind = ThunderHeadRules.BindOffsetPixels(i);
                Vector2 turretAs3 = new Vector2(headAs3.x + bind.x, headAs3.y + bind.y);

                turret.SyncToHead(ToWorld(turretAs3), turretAs3);
                turret.TickTurret(_isAtt, player, roomWidthPixels, roomHeightPixels, dt);
            }
        }

        /// <summary>Turret ticking for the frames the body does not move (death, frozen).</summary>
        void TickTurrets()
        {
            ThunderHeadController head = Head;
            if (head == null) return;

            UnitController player = ResolveCelTarget();
            float roomWidthPixels = RoomWidthTiles * TileQueryConstants.TileSize;
            float roomHeightPixels = RoomHeightTiles * TileQueryConstants.TileSize;
            float dt = _simLoop != null ? _simLoop.Clock.SimDt : 1f / 30f;

            for (int i = 0; i < head.Turrets.Count; i++)
            {
                head.Turrets[i]?.TickTurret(_isAtt, player, roomWidthPixels, roomHeightPixels, dt);
            }
        }

        // ── vsos (:499-526) ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>vsos(force, particles)</c> — push the player along the boss→player vector.
        /// </summary>
        /// <param name="force">
        /// The clamp; <c>0</c> is the scripted arm, which clamps to 5 and also turns the player to face
        /// its own drift (<c>:507-511</c>).
        /// </param>
        /// <param name="particles">Whether this call may emit the <c>vsos</c> stream.</param>
        /// <remarks>
        /// <para><b>It is a repulsion.</b> <c>p = boss - player</c> and <c>gg.dx += p.x</c> — the player is
        /// shoved <i>away</i>. The oracle's own method name says "suction", which is why the previous port
        /// pulled the player in; the vector is the authority.</para>
        ///
        /// <para><b>Deviation, recorded.</b> AS3 reads <c>World.w.gg</c> — a global handle on the player —
        /// and applies the push to him wherever he is. The port has no player global, so the push lands on
        /// <see cref="ResolveCelTarget"/> — the player whenever he is in the candidate pool, and the
        /// sensors' pick otherwise — and only while the room is active. In the locked arena the two agree;
        /// with the player out of sight the port's field is silent where the oracle's still pushes.</para>
        /// </remarks>
        void ApplyVsos(float force, bool particles)
        {
            RoomInstance room = Room;
            if (room != null && !room.isActive) return;

            UnitController player = ResolveCelTarget();
            if (player == null) return;

            Vector2 bossAs3 = ToAs3(_controller.transform.position);
            Vector2 playerAs3 = ToAs3(player.transform.position);
            Vector2 push = ThunderHeadRules.SuctionVector(bossAs3, playerAs3, force);

            if (force <= 0f)
            {
                // `World.w.gg.storona = World.w.gg.dx > 0 ? 1 : -1;` (:510).
                float dx = player.VelocityPixelsPerFrame.x;
                if (dx > 0f) player.SetFacing(1);
                else if (dx < 0f) player.SetFacing(-1);
            }

            if (particles && ThunderHeadRules.EmitsVsosParticles(_tVsos))
            {
                Vector2 playerWorldPixels = ToWorldPixels(player.transform.position);
                // `Y - 40` in AS3's y-down space is 40 px above the feet, so the port adds.
                _controller.EmitParticle(
                    "vsos",
                    new Vector2(playerWorldPixels.x, playerWorldPixels.y + 40f));
            }

            // AS3's y grows down; `AddVelocityPixelsPerFrame` takes the port's up-positive velocity.
            player.AddVelocityPixelsPerFrame(new Vector2(push.x, -push.y));
        }

        // ── drone emission (:458-485) ───────────────────────────────────────────────────────────

        /// <summary>
        /// <c>emit()</c> — one <c>dront</c> at the boss's own position, clamped 200 px inside the room.
        /// </summary>
        /// <remarks>
        /// <b>The budget is incremented here, not at the caller.</b> <c>++this.kol_emit</c> (<c>:484</c>)
        /// is what makes the condition a budget rather than a rate: every drone raises the bar for the
        /// next one.
        /// </remarks>
        void EmitDrone()
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;

            RoomInstance room = Room;
            if (room == null) return;

            float roomWidthPixels = RoomWidthTiles * TileQueryConstants.TileSize;
            float roomHeightPixels = RoomHeightTiles * TileQueryConstants.TileSize;

            Vector2 selfAs3 = ToAs3(_controller.transform.position);
            Vector2 spawnAs3 = new Vector2(
                Mathf.Clamp(selfAs3.x, ThunderHeadRules.TurretArenaMargin,
                    roomWidthPixels - ThunderHeadRules.TurretArenaMargin),
                Mathf.Clamp(selfAs3.y, ThunderHeadRules.TurretArenaMargin,
                    roomHeightPixels - ThunderHeadRules.TurretArenaMargin));

            UnitController child = FlyerSpawner.Spawn(
                room, ChildUnitId, ToWorld(spawnAs3), _controller.Faction);
            if (child == null) return;

            _emitBudget++;
        }

        // ── aiming ──────────────────────────────────────────────────────────────────────────────

        /// <summary><c>setCel(loc.gg)</c> — the target's torso.</summary>
        void Aim()
        {
            UnitController target = ResolveCelTarget();
            if (target != null)
            {
                Vector2 feetAs3 = ToAs3(target.transform.position);
                Vector2 size = target.SpriteSizePixels;

                _celAs3 = new Vector2(
                    feetAs3.x + size.x * 0.25f * target.FacingDirection,
                    feetAs3.y - size.y * 0.5f);
                _hasCel = true;
                return;
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                _celAs3 = ToAs3(_blackboard.LastKnownTargetPosition);
                _hasCel = true;
            }
        }

        /// <summary>
        /// AS3 <c>loc.gg</c> — <b>the player</b>, alive and admissible — or, failing that, whatever the
        /// sensors committed.
        /// </summary>
        /// <remarks>
        /// <para><b>Every one of this boss's four readers wants the player specifically.</b>
        /// <c>control()</c> aims with <c>setCel(loc.gg)</c> (<c>:331</c>), <c>vsos()</c> pushes
        /// <c>World.w.gg</c> (<c>:505-525</c>), and the turrets' <c>control()</c> aims with
        /// <c>setCel(World.w.gg)</c> (<c>UnitThunderTurret.as:79</c>) — the same global, three times.
        /// The port's <see cref="EnemyBlackboard.TargetUnit"/> is "whichever candidate the sensors liked
        /// best", and the pool is every unit of another faction, so a drone the boss emitted itself, a
        /// pet or a hacked turret can win it. Aiming the whole arena at a drone the boss just spawned is
        /// the defect this closes; <see cref="BossAlicornBrain.ResolveCelTarget"/> is the same fix for
        /// the same reason.</para>
        ///
        /// <para><b>The fallback is not "null".</b> <c>loc.gg</c> exists in every frame AS3 runs this
        /// code; a port that returns <c>null</c> the moment the player is out of sight would freeze
        /// <c>_celAs3</c> at its last value while <c>_isAtt</c> keeps the turrets firing at it. Returning
        /// the sensors' pick keeps the arena coherent — and it is what the drone-emission branch
        /// (<c>EmitDrone</c>) already assumes, because the sensors' pick is what makes
        /// <c>HpFraction</c>'s damage budget move at all.</para>
        ///
        /// <para><b>Host-only, by construction.</b> A client never runs this brain:
        /// <see cref="EnemyBrain"/>'s replicated-mirror path unregisters it from the drive lane, so the
        /// aim point and the turret fire gates are decided on one machine and the turrets' positions
        /// reach the client as view truth through <c>UnitRecordSyncSystem</c>.</para>
        /// </remarks>
        UnitController ResolveCelTarget()
        {
            UnitController target = _blackboard.TargetUnit;
            if (target != null && target.IsPlayer)
            {
                return target;
            }

            for (int i = 0; i < _targetCandidates.Count; i++)
            {
                UnitController candidate = _targetCandidates[i];
                if (candidate != null && candidate.IsPlayer)
                {
                    return candidate;
                }
            }

            return target;
        }

        // ── death (:397-403) ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>animate()</c>'s <c>sost &gt; 1</c> arm — <c>t_die &lt; 150</c> counts up while
        /// <c>vzdrzhne</c> shakes the sprite.
        /// </summary>
        /// <remarks>
        /// <b>The shake is a colour transform, and the port has none.</b> <c>vzdrzhne</c> (<c>:487-497</c>)
        /// writes <c>redMultiplier/greenOffset/blueOffset</c> on the vis <c>ColorTransform</c> — a
        /// per-channel flash with no <c>UnitAnimator</c> equivalent. The clock is still advanced so the
        /// window is modelled and a future presenter has something to read; nothing draws from it today,
        /// and this comment is the record rather than a silent no-op.
        /// </remarks>
        void TickDeathShake()
        {
            if (_deathShake < ThunderHeadRules.DeathShakeTicks)
            {
                _deathShake++;
            }
        }

        /// <summary>
        /// AS3's visual is a <c>Bitmap</c> plus two <c>ThunderHeadMoln</c> MovieClips and a colour
        /// transform (<c>:113-132</c>, <c>:397-435</c>) — there is no <c>animState</c> to resolve.
        /// </summary>
        protected override string ResolveAnimState() => null;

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

        /// <summary>The boss never stops; its position is computed, not chased.</summary>
        protected override bool StopsToAttack => false;

        /// <summary>
        /// Unreachable: <see cref="SimTick"/> never enters the base Attack state, and the boss has no
        /// weapon of its own to fire even if it did.
        /// </summary>
        protected override void ExecuteAttackAction()
        {
        }
    }
}
