using System;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.State;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Enemies.Bosses
{
    /// <summary>
    /// Base brain for boss encounters.
    /// Manages phase transitions, HP threshold events, arena bounds, and custom encounter state machines.
    /// </summary>
    public abstract class BossBrain : EnemyBrain, IReplicatedUnitExtras
    {
        [SerializeField] protected int _phaseIndex = 1;
        [SerializeField] protected Rect _arenaBounds;
        [SerializeField] protected bool _hasArenaBounds;

        // ── Boss replication (ROBOT-10) ───────────────────────────────────────────────────────
        protected byte _replicatedEvents;
        int _lastReplicatedBossShots;
        byte _lastMirroredBossEvents;
        bool _mirroredBossEventsInitialized;
        int _mirroredBossPhase = -1;

        protected float _maxHp;
        protected int _quarterHpEventsTriggered;
        protected bool _isSecondLifeActive;

        public int PhaseIndex => _phaseIndex;
        public bool IsSecondLifeActive => _isSecondLifeActive;
        public Rect ArenaBounds => _arenaBounds;
        public bool HasArenaBounds => _hasArenaBounds;

        public event Action<int> OnPhaseChanged;
        public event Action<int> OnQuarterHpThreshold;

        public float CurrentHpFraction
        {
            get
            {
                if (_controller == null) return 1f;

                // AS3's `hp / maxhp` is the LIVE pair. `_maxHp` is only the authored definition
                // value, while every boss's `setLevel` multiplies the live maximum by the room level
                // and its own difficulty term (`UnitBossUltra.as:126` `hp < maxhp / 2` and
                // `UnitBossUltra.as:449` `hp < maxhp / 2` both read the scaled ceiling). Dividing by
                // `_maxHp` made the 50 % phase and the Hard-mode shield gate fire at ~20 % on a
                // level-10 Hard room (live max 9072 against a stale 3600).
                UnitStats stats = _controller.UnitStats;
                if (stats != null && stats.MaxHp.Value > 0f)
                {
                    return Mathf.Clamp01(stats.CurrentHp.Value / stats.MaxHp.Value);
                }

                if (_maxHp > 0f)
                {
                    return Mathf.Clamp01(_controller.CurrentHealth / _maxHp);
                }
                return 1f;
            }
        }

        protected override void Awake()
        {
            base.Awake();
            InitializeBossStats();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            InitializeBossStats();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            InitializeBossStats();
        }

        /// <summary>
        /// Latch the boss's HP ceiling from the live <see cref="UnitStats"/> the spawner built, not the
        /// raw <see cref="UnitDefinition.health"/> row.
        ///
        /// <para><b>Why <c>UnitStats.MaxHp</c>.</b> AS3's <c>Location.createUnit</c> calls
        /// <c>setLevel(enemyLevel)</c> after the unit's constructor, so the oracle's <c>maxhp</c> —
        /// the value every quarter-HP formula and <c>CurrentHpFraction</c> divides by — is <b>already
        /// scaled</b> by <c>1 + level * 0.11</c> (<c>Unit.as:1605</c>), by the difficulty cut in the
        /// constructor and, for several bosses, by their own <c>setLevel</c> override. The port's
        /// <c>UnitController.Initialize</c> runs <c>ApplySpawnLevel</c> before
        /// <c>EnemyController.Initialize</c> calls <c>OnDefinitionAssigned</c>, so
        /// <c>UnitStats.MaxHp.Value</c> is the oracle's <c>maxhp</c> at this moment. Reading
        /// <c>Definition.health</c> here gave the flamer boss a raw 2000 and made its 25/50/75%
        /// reinforcement waves fire at the last few percent of a level-10 spawn (<c>RAID-19</c>).</para>
        /// </summary>
        protected virtual void InitializeBossStats()
        {
            if (_controller == null) return;

            UnitStats stats = _controller.UnitStats;
            if (stats != null && stats.MaxHp.Value > 0f)
            {
                _maxHp = stats.MaxHp.Value;
                return;
            }

            if (_controller.Definition != null && _controller.Definition.health > 0f)
            {
                _maxHp = _controller.Definition.health;
            }
        }

        /// <summary>
        /// Re-read the HP ceiling after an instance-level scale has been applied to
        /// <see cref="UnitController.UnitStats"/> (the raider boss's global-difficulty 1.2 / 1.5 and
        /// the hero tier's ×2.5). Keeps <c>_maxHp</c>, <see cref="CurrentHpFraction"/> and the
        /// quarter-HP latch on the same ceiling the player's damage actually reduces.
        /// </summary>
        public void RefreshBossMaxHp() => InitializeBossStats();

        public virtual void SetArenaBounds(Rect bounds)
        {
            _arenaBounds = bounds;
            _hasArenaBounds = true;
        }

        public virtual void SetPhase(int newPhase)
        {
            if (_phaseIndex != newPhase)
            {
                _phaseIndex = newPhase;
                OnPhaseChanged?.Invoke(_phaseIndex);
            }
        }

        public override void OnDamaged(float amount, Vector2 damageSourcePx)
        {
            if (PFE.Core.SimAuthorityContext.IsHostPeer)
            {
                _replicatedEvents ^= SimUnitState.RobotEventHit;
            }

            base.OnDamaged(amount, damageSourcePx);
        }

        public override void SimTick(int tickIndex)
        {
            if (PFE.Core.SimAuthorityContext.IsClientPeer) return;

            CheckQuarterHpThresholds();
            base.SimTick(tickIndex);
            ClampToArenaBounds();
        }

        protected virtual void CheckQuarterHpThresholds()
        {
            if (_controller == null || !_controller.IsAlive || _maxHp <= 0f) return;

            float missingFrac = 1f - CurrentHpFraction;
            int quartersPassed = Mathf.FloorToInt(missingFrac * 4f);

            while (_quarterHpEventsTriggered < quartersPassed && _quarterHpEventsTriggered < 4)
            {
                _quarterHpEventsTriggered++;
                OnQuarterHpPassed(_quarterHpEventsTriggered);
                RaiseQuarterHpThreshold(_quarterHpEventsTriggered);
            }
        }

        /// <summary>
        /// Raises <see cref="OnQuarterHpThreshold"/> for a subclass that owns its own latch loop.
        ///
        /// <para><b>Why this exists.</b> A C# event can only be raised from the type that declares it,
        /// so an override of <see cref="CheckQuarterHpThresholds"/> — which
        /// <c>BossRaiderBrain</c> needs, to claim the quarter that a killing blow crosses — could not
        /// fire the event without this. The alternative was a second event declared on the subclass,
        /// which would leave two subscriptions that a caller has to know to attach both of.</para>
        /// </summary>
        protected void RaiseQuarterHpThreshold(int quarter) => OnQuarterHpThreshold?.Invoke(quarter);

        protected virtual void OnQuarterHpPassed(int quarter)
        {
        }

        protected virtual void ClampToArenaBounds()
        {
            if (!_hasArenaBounds || _controller == null) return;

            Vector3 pos = transform.position;
            // Note: Bounds stored in pixel or unit coordinates
            float clampedX = Mathf.Clamp(pos.x, _arenaBounds.xMin, _arenaBounds.xMax);
            float clampedY = Mathf.Clamp(pos.y, _arenaBounds.yMin, _arenaBounds.yMax);

            if (pos.x != clampedX || pos.y != clampedY)
            {
                transform.position = new Vector3(clampedX, clampedY, pos.z);
            }
        }

        /// <summary>
        /// Handles death or revival for multi-stage bosses.
        /// Returns true if the boss revived into a subsequent phase.
        /// </summary>
        public virtual bool TryReviveSecondLife()
        {
            return false;
        }

        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;
            if (!_controller.IsAlive) return "die";
            return "stay";
        }

        // ── IReplicatedUnitExtras (ROBOT-10) ─────────────────────────────────────────────────────────

        public virtual void StampReplicatedExtras(ref SimUnitState state)
        {
            if (_phaseIndex >= 2) state.RobotFlags |= SimUnitState.RobotFlagBossPhaseTwo;
            state.RobotState = (byte)Mathf.Clamp(_phaseIndex, 0, 255);
            state.RobotLamp = state.RobotState;

            EnemyController enemy = _controller as EnemyController;
            int shots = enemy != null ? enemy.TotalShotsFired : 0;
            if (shots > _lastReplicatedBossShots)
            {
                _replicatedEvents ^= SimUnitState.RobotEventMuzzle;
            }
            _lastReplicatedBossShots = shots;

            state.RobotEvents = _replicatedEvents;
        }

        public virtual void ApplyReplicatedExtras(in SimUnitState state)
        {
            byte changed = _mirroredBossEventsInitialized
                ? (byte)(state.RobotEvents ^ _lastMirroredBossEvents)
                : (byte)0;
            _mirroredBossEventsInitialized = true;
            _lastMirroredBossEvents = state.RobotEvents;

            int phase = Mathf.Clamp(state.RobotState, 1, 255);
            if (_mirroredBossPhase != phase)
            {
                _mirroredBossPhase = phase;
                SetPhase((state.RobotFlags & SimUnitState.RobotFlagBossPhaseTwo) != 0 ? 2 : phase);
            }

            if ((changed & SimUnitState.RobotEventMuzzle) != 0) PlayMirroredBossMuzzleCue();
            if ((changed & SimUnitState.RobotEventBossBurst) != 0) PlayMirroredBossBurst();
            if ((changed & SimUnitState.RobotEventHit) != 0) PlayMirroredBossHitCue();
        }

        public virtual void ApplyMirroredDeath()
        {
            if (_controller == null) return;

            (_controller as EnemyController)?.HideAllHeldWeaponVisuals();

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);

            if (this is BossUltraBrain || this is BossDronBrain)
            {
                for (int i = 0; i < 22; i++) _controller.EmitParticle("metal", centre);
                _controller.EmitParticle("baleblast", centre);
                (_controller as EnemyController)?.Sound?.Play("bale_e", transform.position);
            }
            else if (this is ThunderHeadBrain)
            {
                for (int i = 0; i < 4; i++) _controller.EmitParticle("metal", centre);
                _controller.EmitParticle("expl", centre);
            }
        }

        protected void PlayMirroredBossMuzzleCue()
        {
            if (_controller == null) return;

            string flare = (_controller as EnemyController)?.FirstMuzzleFlareId;
            if (string.IsNullOrEmpty(flare)) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle(flare, centre);
        }

        protected void PlayMirroredBossBurst()
        {
            if (_controller == null) return;

            Vector2 centrePixels = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            Vector2 burst = centrePixels + new Vector2(
                UnityEngine.Random.value * 120f - 60f,
                UnityEngine.Random.value * 120f);
            _controller.EmitParticle("expl", burst);
            _controller.EmitParticle("metal", burst);
            (_controller as EnemyController)?.Sound?.Play("expl_e", transform.position);
        }

        protected void PlayMirroredBossHitCue()
        {
            if (_controller == null) return;

            Vector2 centre = (Vector2)_controller.transform.position * TileQueryConstants.UnitToPixel
                + new Vector2(0f, _controller.SpriteSizePixels.y * 0.5f);
            _controller.EmitParticle("iskr_bul", centre);
            (_controller as EnemyController)?.Sound?.Play("hit_metal", transform.position);
        }
    }
}
