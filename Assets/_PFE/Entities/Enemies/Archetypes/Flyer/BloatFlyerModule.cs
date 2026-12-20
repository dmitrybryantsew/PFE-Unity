using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The bloat family — a port of AS3 <c>UnitBloat</c>, extracted from the fused
    /// <see cref="FlyerBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>BloatControl</c>/<c>BloatDecide</c> methods it replaced; only the unit surface they touched
    /// moved behind <see cref="IFlyerModuleHost"/>, and the acid spit stayed on the brain as
    /// damage-system plumbing the module triggers through <see cref="IFlyerModuleHost.Spit"/>.
    ///
    /// <para><b>The bloat owns no extra state.</b> Everything it steers by (<c>aiTCh</c>,
    /// <c>aiState</c>, <c>aiDx</c>/<c>aiDy</c>, <c>aiRasst</c>) is the shared ladder the bat reads
    /// too, so those fields stay on the brain exactly as the oracle shares them between the two
    /// control() bodies.</para>
    /// </summary>
    public sealed class BloatFlyerModule : FlyerKindModuleBase
    {
        public BloatFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Bloat;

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

            if (!Host.IsActive || Host.Blackboard.TargetUnit == null)
            {
                return;
            }

            // `if(aiState == 1 && currentWeapon) if(isrnd(shootCh)) currentWeapon.attack();` (`:299-305`).
            // The port's bloat rows import no weapon (`weapons: []` on every `bloat*` asset), so this
            // falls back to the direct acid spit that stood here before. Recorded as a data gap, not as
            // the oracle's behaviour: AS3 fires a real projectile from `bloat1`/`ship`/`pinkbloat`.
            if (Host.FamilyState == FlyerControlMath.BloatStalk
                && FlyerControlMath.IsRnd(UnityEngine.Random.value, FlyerControlMath.BloatShootChance))
            {
                Host.Spit();
            }

            // `var _loc1_ = attKorp(celUnit);` (`:306`) — contact damage, every tick, self-gated on the
            // AABB overlap and the target's i-frames.
            Host.TryContactAttack(Host.Blackboard.TargetUnit, 1f);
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
                bool committed = false;
                if (Host.LastDecisionDistance < FlyerControlMath.BloatAttackRangePixels)
                {
                    committed = FlyerControlMath.IsRnd(
                        UnityEngine.Random.value, FlyerControlMath.BloatCommitChance);
                }

                Host.ApplyStep(FlyerControlMath.BloatDecideWithTarget(
                    Host.LastDecisionDistance, celDx, celDy, committed, timerRoll));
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
            return Host.LastDecisionDistance < FlyerControlMath.BloatAttackRangePixels;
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
