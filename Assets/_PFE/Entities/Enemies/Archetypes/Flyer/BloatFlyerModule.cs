using PFE.Entities.Units;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The bloat family — a port of AS3 <c>UnitBloat</c>, extracted from the fused
    /// <see cref="FlyerBrain"/> switch (thread K). The bloat's ranged attack is its imported weapon
    /// (<c>bloat</c>, <c>ship</c>, <c>pinkbloat</c>, <c>zombivenom</c>, <c>zombiacid</c>), fired through
    /// the host's <see cref="IFlyerModuleHost.TryFireBloatWeapon"/>; the module only decides WHEN,
    /// exactly as the fused <c>BloatControl</c> did.
    ///
    /// <para><b>The bloat's only per-family state is the <c>gryz</c> latch.</b> Everything it steers
    /// by (<c>aiTCh</c>, <c>aiState</c>, <c>aiDx</c>/<c>aiDy</c>, <c>aiRasst</c>) is the shared ladder
    /// the bat reads too, so those fields stay on the brain exactly as the oracle shares them between
    /// the two control() bodies.</para>
    /// </summary>
    public sealed class BloatFlyerModule : FlyerKindModuleBase
    {
        readonly FlyerControlMath.BloatGryzLatch _gryz = new FlyerControlMath.BloatGryzLatch();

        public BloatFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Bloat;

        /// <summary>AS3 <c>isGryz</c>, exposed for fixtures.</summary>
        public bool IsGryzLatched => _gryz.IsLatched;

        // ── UnitBloat.control() (UnitBloat.as:201-312) ────────────────────────────────────────────

        public override void Tick(int tickIndex)
        {
            if (Host.DecisionTimer <= 0)
            {
                Decide();
            }

            Host.SpeedCap = FlyerControlMath.BloatMaxSpeed(Host.FamilyState, Host.MaxSpeed, Host.RunSpeed);

            ApplyTurnFeedback();

            // `dx += this.aiDx * accel + Math.random() * 2 - 1;` and the same for dy (`:276-277`). The
            // jitter is ±1 px/frame against a thrust of `accel * 0.7` = 1.4, which is why a bloat wobbles
            // rather than tracking a line — it is the oracle's own noise, not a decoration.
            float jitterX = UnityEngine.Random.value * 2f - 1f;
            float jitterY = UnityEngine.Random.value * 2f - 1f;
            Host.Fly(Host.SteerX * Host.Accel + jitterX, -(Host.SteerY * Host.Accel) + jitterY);

            ApplyGryzPull();

            if (!Host.IsActive || Host.Blackboard.TargetUnit == null)
            {
                return;
            }

            // `if(World.w.enemyAct >= 3 && celUnit && shok <= 0)` (`:297`) gates both the weapon and
            // contact arms. Weaponless rows (bloat0/3/4/6/7) have no mount and never fire.
            if (!FlyerControlMath.BloatCanAct(true, hasTarget: true, Host.Blackboard.ShockTimerTicks))
            {
                return;
            }

            UnitController target = Host.Blackboard.TargetUnit;

            if (FlyerControlMath.BloatWeaponEligible(Host.FamilyState, Host.HasRangedWeapon))
            {
                float roll = UnityEngine.Random.value;
                if (FlyerControlMath.IsRnd(roll, Host.ShootChance))
                {
                    Host.TryFireBloatWeapon(target);
                }
            }

            // `var _loc1_ = attKorp(celUnit); if(_loc1_ && this.gryz) this.isGryz = true;` (`:306-310`).
            bool landed = Host.TryContactAttackLanded(target, 1f);
            if (landed && Host.BloatGryz)
            {
                _gryz.Latch(contactLanded: true, gryzEnabled: true);
            }
        }

        /// <summary><c>UnitBloat.as:278-296</c> — the <c>gryz</c> latch pull, applied after thrust.</summary>
        void ApplyGryzPull()
        {
            if (!_gryz.IsLatched)
            {
                return;
            }

            UnitController self = Host.Controller;
            UnitController target = Host.Blackboard.TargetUnit;
            bool hasTarget = target != null;
            bool targetAlive = hasTarget && target.IsAlive;

            float selfX = 0f, selfY = 0f, selfHeight = 0f;
            if (self != null)
            {
                Vector3 p = self.transform.position;
                selfX = p.x * 100f;
                selfY = p.y * 100f;
                selfHeight = self.SpriteSizePixels.y;
            }

            float targetX = 0f, targetY = 0f, targetHeight = 0f;
            if (hasTarget)
            {
                Vector3 p = target.transform.position;
                targetX = p.x * 100f;
                targetY = p.y * 100f;
                targetHeight = target.SpriteSizePixels.y;
            }

            bool pulling = _gryz.Step(
                hasTarget, targetAlive, Host.IsLevitated, Host.IsThrown,
                selfX, selfY, selfHeight, targetX, targetY, targetHeight,
                out float vx, out float vy);
            if (pulling)
            {
                Host.SetVelocity(vx, vy);
            }
        }

        public override void OnKnockback() => _gryz.Release();

        public override void OnSetNull(bool full)
        {
            if (full) _gryz.Release();
        }

        /// <summary>
        /// <c>UnitBloat.as:265-275</c> — consume the physics step's wall/floor/ceiling contacts,
        /// turn the drift vector into the surface, and let the facing follow the wall. Runs before
        /// the thrust, exactly as the oracle's <c>control()</c> does.
        /// </summary>
        void ApplyTurnFeedback()
        {
            int turnX = Host.ConsumeTurnX();
            int turnY = Host.ConsumeTurnY();
            if (turnX == 0 && turnY == 0)
            {
                return;
            }

            FlyerTurnResponse response =
                FlyerControlMath.BloatTurn(turnX, turnY, Host.SteerX, Host.SteerY);

            Host.SteerX = response.DirX;
            Host.SteerY = response.DirY;
            if (response.Facing != 0)
            {
                Host.ApplyFacing(response.Facing);
            }
        }

        /// <summary>
        /// The bloat's <c>aiTCh</c> expiry — <c>UnitBloat.as:220-252</c>.
        /// </summary>
        void Decide()
        {
            int timerRoll = UnityEngine.Random.Range(0, FlyerControlMath.BloatReRollRollRange);

            if (Host.Blackboard.TargetUnit != null)
            {
                // `this.aiRasst = Math.sqrt(celDX * celDX + celDY * celDY);` (`:225`). The deltas are the
                // port's `TargetDeltaX/Y`, which are measured eye-to-centre rather than
                // centre-to-centre — a bias of about half a body height, recorded rather than fixed.
                float celDx = Host.Blackboard.TargetDeltaX;
                float celDy = -Host.Blackboard.TargetDeltaY; // AS3's Y grows down
                Host.LastDecisionDistance = Mathf.Sqrt(celDx * celDx + celDy * celDy);

                // `isrnd(attCh)` is short-circuited behind the range test in the oracle, so the draw only
                // happens inside the range. Drawing it unconditionally would shift the stream.
                float attackRange = Host.BloatAttackRange;
                bool committed = false;
                if (FlyerControlMath.BloatInAttackRange(Host.LastDecisionDistance, attackRange))
                {
                    committed = FlyerControlMath.IsRnd(
                        UnityEngine.Random.value, Host.BloatCommitChance);
                }

                Host.ApplyStep(FlyerControlMath.BloatDecideWithTarget(
                    Host.LastDecisionDistance, celDx, celDy, committed, timerRoll, attackRange));
                return;
            }

            // `if(isrnd(0.1)) { aiDx = isrnd() ? 0.7 : -0.7; aiDy = isrnd() ? 0.7 : -0.7; }` (`:243-247`).
            // Both sign rolls are drawn only inside the 10 % arm.
            bool redraw = FlyerControlMath.IsRnd(
                UnityEngine.Random.value, FlyerControlMath.BloatDriftRedrawChance);
            float rollX = 0f;
            float rollY = 0f;
            if (redraw)
            {
                rollX = UnityEngine.Random.value;
                rollY = UnityEngine.Random.value;
            }

            Host.ApplyStep(FlyerControlMath.BloatDecideIdle(
                redraw, rollX, rollY, Host.SteerX, Host.SteerY, timerRoll));
        }

        public override bool IsTargetInAttackRange()
        {
            if (Host.Blackboard.TargetUnit == null) return false;
            return FlyerControlMath.BloatInAttackRange(Host.LastDecisionDistance, Host.BloatAttackRange);
        }

        public override void ExecuteAttackAction()
        {
            // Unreachable while `StopsToAttack` is false — see FlyerBrain's contract comment. Kept
            // pointed at the same contact attack the fused body used.
            if (Host.Blackboard.TargetUnit != null)
            {
                Host.TryContactAttack(Host.Blackboard.TargetUnit, 1f);
            }
        }
    }
}
