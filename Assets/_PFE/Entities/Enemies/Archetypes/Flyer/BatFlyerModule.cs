using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The bat family — a port of AS3 <c>UnitBat</c>, extracted from the fused <see cref="FlyerBrain"/>
    /// switch (thread K). Behavior is byte-identical to the fused <c>BatControl</c>/
    /// <c>UpdateBatAwareness</c>/<c>BatDecide</c>/<c>ExecuteBatAttacks</c> methods it replaced; only
    /// the unit surface they touched moved behind <see cref="IFlyerModuleHost"/>.
    ///
    /// <para><b>Why the module owns <c>aiSpok</c>.</b> The awareness budget is <c>UnitBat</c>'s field
    /// and no other family's — the bloat never reads it and the nest uses its own probe cadence.
    /// Keeping it here is what lets the offline fixtures drive the same object the brain does without
    /// constructing a GameObject. The steering ladder (<c>aiTCh</c>/<c>aiState</c>/<c>aiDx</c>/
    /// <c>aiDy</c>/<c>aiRasst</c>) stays on the brain, shared with the bloat the way the oracle shares
    /// it between the two control() bodies.</para>
    /// </summary>
    public sealed class BatFlyerModule : FlyerKindModuleBase
    {
        /// <summary>AS3 <c>aiSpok</c> — the bat's awareness budget (<c>maxSpok</c> 30).</summary>
        int _awareness;

        public BatFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Bat;

        /// <summary>AS3 <c>aiSpok</c>, exposed for fixtures.</summary>
        public int Awareness => _awareness;

        // ── UnitBat.control() (UnitBat.as:116-291) ────────────────────────────────────────────────

        public override void Tick(int tickIndex)
        {
            UpdateAwareness(tickIndex);

            if (Host.DecisionTimer <= 0)
            {
                Decide();
            }

            float? cap = FlyerControlMath.BatMaxSpeed(Host.FamilyState, Host.MaxSpeed, Host.RunSpeed);
            if (cap.HasValue)
            {
                Host.SpeedCap = cap.Value;
            }

            ApplyTurnFeedback();

            if (FlyerControlMath.BatThrusts(Host.FamilyState))
            {
                // `dx += this.aiDx * accel + Math.random() * 2 - 1;` (`:259-260`), and `* 3` in the dive
                // (`:270-271`).
                float factor = FlyerControlMath.BatThrustFactor(Host.FamilyState);
                float jitterX = UnityEngine.Random.value * 2f - 1f;
                float jitterY = UnityEngine.Random.value * 2f - 1f;
                Host.Fly(Host.SteerX * Host.Accel * factor + jitterX,
                    -(Host.SteerY * Host.Accel * factor) + jitterY);
            }
            else
            {
                // States 0 and 5 add no thrust; the flight brake is what stops the unit. Calling Fly with
                // a zero thrust keeps the cap, the brake and the command in one place — the oracle's
                // `forces()` runs either way.
                Host.Fly(0f, 0f);
            }

            ExecuteAttacks();
        }

        /// <summary>
        /// <c>UnitBat.as:229-248</c> — consume the physics step's wall/floor/ceiling contacts. A
        /// wall reverses the steering vector and the facing; a floor or an ordinary ceiling
        /// reverses the vertical component; a <b>wandering</b> bat that hits the ceiling roosts
        /// instead — velocity zeroed and <c>aiSpok = aiState = 0</c>.
        /// </summary>
        void ApplyTurnFeedback()
        {
            int turnX = Host.ConsumeTurnX();
            int turnY = Host.ConsumeTurnY();
            if (turnX == 0 && turnY == 0)
            {
                return;
            }

            FlyerTurnResponse response = FlyerControlMath.BatTurn(
                turnX, turnY, Host.SteerX, Host.SteerY, Host.FamilyState);

            Host.SteerX = response.DirX;
            Host.SteerY = response.DirY;
            if (response.Facing != 0)
            {
                Host.ApplyFacing(response.Facing);
            }

            if (response.ClearVelocity)
            {
                Host.ClearVelocity();
            }

            if (response.Roost)
            {
                _awareness = 0;
                Host.FamilyState = FlyerControlMath.BatIdle;
            }
        }

        /// <summary>
        /// The <c>findCel()</c> block of <c>UnitBat.as:188-221</c>, on its own 3 Hz cadence.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the promotion lives here and not in the ladder.</b> A bat that spots the player is
        /// promoted to 4 (or 3 at full health) <i>immediately</i>, not when its <c>aiTCh</c> next expires
        /// — the expiry cycle is 100..199 ticks, so a ladder-only port would leave a bat hovering in state
        /// 2 for up to six seconds after it had already acquired the player. That is the difference
        /// between a bat that dives and a bat that drifts.</para>
        ///
        /// <para><b>Cadence.</b> The oracle gates on <c>aiTCh % 10 == 1</c>; this uses
        /// <c>tickIndex % 10 == 0</c>, the port's own phase (recorded in the family guide §5). The rate is
        /// the same 3 Hz.</para>
        /// </remarks>
        void UpdateAwareness(int tickIndex)
        {
            if (tickIndex % 10 != 0)
            {
                return;
            }

            if (Host.Blackboard.TargetUnit != null)
            {
                // `aiSpok = maxSpok + 10;` (`:192`).
                _awareness = FlyerControlMath.BatAwarenessOnSight;

                // `if(aiState < 5) aiState = hp < maxhp ? 4 : 3;` (`:193-196`).
                if (Host.FamilyState < FlyerControlMath.BatStall)
                {
                    Host.FamilyState = Host.IsWounded ? FlyerControlMath.BatPursue : FlyerControlMath.BatChase;
                }
            }
            else if (_awareness > 0)
            {
                _awareness--;
            }

            // `this.aiRasst = Math.sqrt(aiDx * aiDx + aiDy * aiDy);` and the direction re-derivation, for
            // aiState 2..5 (`:202-220`). One expression for both: the vector to the target.
            if (FlyerControlMath.BatSteersAtTarget(Host.FamilyState) && Host.Blackboard.TargetUnit != null)
            {
                float celDx = Host.Blackboard.TargetDeltaX;
                float celDy = -Host.Blackboard.TargetDeltaY;
                float length = Mathf.Sqrt(celDx * celDx + celDy * celDy);

                if (length > 0.0001f)
                {
                    Host.SteerX = celDx / length;
                    Host.SteerY = celDy / length;
                    Host.LastDecisionDistance = length;
                }

                if (Host.SteerX > 0f) Host.ApplyFacing(1);
                else if (Host.SteerX < 0f) Host.ApplyFacing(-1);
            }
        }

        /// <summary>
        /// The bat's <c>aiTCh</c> expiry — <c>UnitBat.as:130-187</c>, arm for arm, drawing exactly what
        /// each arm draws.
        /// </summary>
        void Decide()
        {
            // `else if(aiState == 6) { aiState = 4; aiTCh = random*100+100; }`
            if (Host.FamilyState == FlyerControlMath.BatDive)
            {
                Host.ApplyStep(FlyerControlMath.BatArms.DiveRecover(
                    UnityEngine.Random.Range(0, FlyerControlMath.BatReRollRollRange)));
                return;
            }

            // `else if(aiState == 5) { aiState = 6; aiTCh = 20; }` — no draw.
            if (Host.FamilyState == FlyerControlMath.BatStall)
            {
                Host.ApplyStep(FlyerControlMath.BatArms.StallBecomeDive());
                return;
            }

            // `else if(aiSpok == 0)` — it has lost track of everything.
            if (_awareness <= 0)
            {
                float wanderRoll = Host.FamilyState > FlyerControlMath.BatWander
                    ? UnityEngine.Random.value
                    : 0f;
                Host.ApplyStep(FlyerControlMath.BatArms.AwarenessLost(Host.FamilyState, wanderRoll));
                return;
            }

            // `else if(aiSpok >= maxSpok)`
            if (_awareness >= FlyerControlMath.BatMaxAwareness)
            {
                if (Host.LastDecisionDistance < FlyerControlMath.BatStallRangePixels)
                {
                    // `if(!isPlav && isrnd()) { … 5 … } else { … 4 … }` — one draw, in the coin.
                    Host.ApplyStep(FlyerControlMath.BatArms.AwareClose(
                        UnityEngine.Random.value < 0.5f,
                        UnityEngine.Random.Range(0, FlyerControlMath.BatReRollRollRange)));
                    return;
                }

                Host.ApplyStep(FlyerControlMath.BatArms.AwareFar(
                    Host.IsWounded, UnityEngine.Random.Range(0, FlyerControlMath.BatReRollRollRange)));
                return;
            }

            // `else { aiState = 2; }` — aware but not committed: go and look.
            Host.ApplyStep(FlyerControlMath.BatArms.Uncommitted(
                UnityEngine.Random.Range(0, FlyerControlMath.BatReRollRollRange)));
        }

        /// <summary>
        /// <c>UnitBat.as:273-290</c> — contact damage in states 3, 4 and 6, and the dive's bleed.
        /// </summary>
        /// <remarks>
        /// <para><b>The bleed is not applied, and this is a named gap rather than an omission.</b> The
        /// oracle's state-6 hit does <c>celUnit.cut += dam / 3</c> (<c>:287</c>), and <c>cut</c> ticks down
        /// into <c>damage(sqrt(cut), D_BLEED)</c> every 30 frames (<c>Unit.as:3160-3173</c>). The port has
        /// no <c>cut</c> field on <c>UnitController</c> and no bleed tick, so there is nothing to add to;
        /// inventing a one-shot bleed would be a different rule with the same name. The 2× damage <i>is</i>
        /// applied.</para>
        /// </remarks>
        void ExecuteAttacks()
        {
            if (!Host.IsActive) return;

            var target = Host.Blackboard.TargetUnit;
            if (target == null) return;

            bool staggered = Host.Blackboard.ShockTimerTicks > 0;

            if (Host.FamilyState == FlyerControlMath.BatChase && !staggered)
            {
                // `if(aiState == 3 && shok <= 0 && isrnd(0.1)) attKorp(celUnit);` — a healthy bat only
                // lands a contact every tenth tick or so; the state-4 bat lands one every tick.
                if (FlyerControlMath.IsRnd(UnityEngine.Random.value, FlyerControlMath.BatChaseContactChance))
                {
                    Host.TryContactAttack(target, 1f);
                }

                return;
            }

            if (Host.FamilyState == FlyerControlMath.BatPursue && !staggered)
            {
                Host.TryContactAttack(target, 1f);
                return;
            }

            if (Host.FamilyState == FlyerControlMath.BatDive)
            {
                // `if(attKorp(celUnit,2) && !celUnit.invulner)` — note the dive is NOT gated on `shok`.
                Host.TryContactAttack(target, 2f);
            }
        }

        public override bool IsTargetInAttackRange()
        {
            if (Host.Blackboard.TargetUnit == null) return false;
            return Host.LastDecisionDistance < FlyerControlMath.BatStallRangePixels;
        }

        public override void OnSetNull(bool full)
        {
            if (full) _awareness = 0;
        }

        public override void ExecuteAttackAction()
        {
            // Unreachable while `StopsToAttack` is false — see FlyerBrain's contract comment. Kept
            // pointed at the same method the fused body used.
            ExecuteAttacks();
        }
    }
}
