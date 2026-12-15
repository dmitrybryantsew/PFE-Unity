using PFE.Core;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The host's simulated body for a remote player, extended with the same co-op downed model the
    /// local player runs.
    ///
    /// <para><b>Why a <see cref="UnitController"/> subclass instead of a second component.</b> A downed
    /// body is decided at the moment its health reaches zero, and that decision lives inside
    /// <c>UnitController.RaiseDeath</c> — before the death reaction (loot, XP, corpse) has run. A
    /// component that observed the death afterwards could only resurrect a corpse, never prevent one;
    /// and <c>IsDownedState</c>/<c>DebtProgressState</c> are protected precisely so the unit that owns
    /// the record writes them. Subclassing is the one seam that can intercept <c>OnDeath</c> with the
    /// body still alive and its record still its own.</para>
    ///
    /// <para><b>Symmetric with <c>PlayerController</c> by construction.</b> Every number and every
    /// branch comes from <see cref="CoopDeathRules"/>: the same 300-tick bleedout, the same
    /// <see cref="CoopDeathRules.ReviveHealth"/> floor, the same Debt gate and the same all-downed
    /// split. A host player and a host-simulated peer therefore answer "am I down", "can I be picked
    /// up" and "what happens when the timer runs out" with one implementation, rather than two that
    /// drift apart the first time a designer tunes the window.</para>
    ///
    /// <para><b>What it deliberately does not do.</b> It does not show the local banner
    /// (<see cref="CoopDeathFeedback"/>) — that is per-machine presentation and a peer's downing is
    /// not the viewer's. It does not rebuild a sheet on a reroll: the body is host-owned simulation of
    /// the peer's character, whose sheet lives on the peer, so the host lets the death take its normal
    /// path and the session reports it. The record is still host truth: <c>IsDown</c> and
    /// <c>DebtProgress</c> ride the snapshot to every client through the normal projector.</para>
    /// </summary>
    public sealed class PfeRemotePlayerUnit : UnitController
    {
        private CoopDownedPhase _coopPhase;

        /// <summary>Ticks left before the bleedout resolves. Counted by the session's per-tick drive.</summary>
        private int _bleedoutTicksLeft;

        /// <summary>Debt damage absorbed since the last revive — host-only truth.</summary>
        private float _debtCredited;

        /// <summary>The Debt total this revive has to absorb — host-only truth.</summary>
        private float _debtRequired;

        /// <summary>The peer slot this body belongs to. Lets the all-downed readback exclude the body
        /// that is asking, which is the same exclusion a local player gets for free by not being in
        /// the remote-body table.</summary>
        public byte Slot { get; private set; }

        /// <summary>Stamp the slot this body was built for. Called once by <c>PfeRemoteBody.TryCreate</c>.</summary>
        public void BindSlot(byte slot) => Slot = slot;

        /// <summary>Where this body is in the co-op death model.</summary>
        public CoopDownedPhase CoopPhase => _coopPhase;

        /// <summary>Whether this body is on the floor waiting for a teammate.</summary>
        public bool IsDowned => _coopPhase == CoopDownedPhase.Downed;

        /// <summary>Whether a teammate may pick this body up right now (downed and not carrying a Debt).</summary>
        public bool CanBeRevived => CoopDeathRules.CanRevive(_coopPhase, HasDebt);

        /// <summary>Ticks left in the bleedout, for readbacks and the host overlay.</summary>
        public int BleedoutTicksLeft => _bleedoutTicksLeft;

        /// <summary>Whether a Debt is currently on this character — the gate on a second revive.</summary>
        public bool HasDebt => DebtProgressState > 0;

        /// <summary>Remote bodies are players, not loot sources: a peer's death must not spawn a
        /// second copy of their gear on the host's floor.</summary>
        protected override bool DropsLootOnDeath => false;

        public override bool IsPlayer => true;

        /// <summary>0…1, the share of the Debt already paid. 1 when there is none.</summary>
        public float DebtPaidFraction
        {
            get
            {
                byte progress = DebtProgressState;
                return progress <= 0 ? 1f : 1f - progress / 255f;
            }
        }

        /// <summary>AS3 <c>Pers.hardcore</c> — the run rule the Debt and the reroll depend on.</summary>
        public bool IsHardcoreRun => RunRules.WeLiveOnce;

        /// <summary>
        /// Count the bleedout down one authoritative tick and clamp the body to the downed floor.
        ///
        /// <para><b>Why the clamp is here and not in the damage path.</b> A hit, radiation, a wound and
        /// drowning each reach the body through a different entry point; one clamp on the tick is the
        /// only version a fifth drain cannot slip past. The host player's ticker exists for the same
        /// reason.</para>
        /// </summary>
        public void TickCoopDowned()
        {
            if (_coopPhase != CoopDownedPhase.Downed) return;

            HoldDownedBody();

            if (_bleedoutTicksLeft > 0) _bleedoutTicksLeft--;
            if (_bleedoutTicksLeft > 0) return;

            ResolveBleedoutExpiry();
        }

        /// <summary>
        /// A teammate picked this peer up. Host-authoritative exactly like the local player's
        /// <c>TryRevive</c>, and gated by the same <see cref="CoopDeathRules.CanRevive"/> rule.
        /// </summary>
        public bool TryRevive()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            if (!CanBeRevived) return false;

            _coopPhase = CoopDownedPhase.Alive;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            if (_unitStats != null)
            {
                _unitStats.CurrentHp.Value = CoopDeathRules.ReviveHealth(_unitStats.MaxHp.Value);
            }

            if (IsHardcoreRun) BeginDebt();

            Debug.Log($"[PfeRemotePlayerUnit] slot body revived{(HasDebt ? " with a Debt of " + _debtRequired : string.Empty)}.");
            return true;
        }

        /// <summary>Host: bring this peer back with the host's party respawn / resurrection.</summary>
        public void ResurrectForParty()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            ResetDeathLatch();
            ReviveFromCorpse();
            _coopPhase = CoopDownedPhase.Alive;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            if (_unitStats != null)
            {
                float maxHp = _unitStats.MaxHp.Value;
                float targetHp = PFE.Core.Endgame.EndgameRules.ResurrectHp(maxHp);
                if (targetHp < CoopDeathRules.DownedHp) targetHp = CoopDeathRules.DownedHp;
                _unitStats.CurrentHp.Value = targetHp;
            }
        }

        public override void TakeDamage(float damage)
        {
            // A downed body is untouchable: the bleedout is the timer that decides this death, and a hit
            // that finished a downed peer would make the window decorative. The Debt still pays for it —
            // standing in fire is how it clears.
            if (_coopPhase == CoopDownedPhase.Downed)
            {
                CreditDebt(damage);
                return;
            }

            base.TakeDamage(damage);
            CreditDebt(damage);
        }

        public override bool ApplyDamage(in DamageOutcome outcome)
        {
            if (_coopPhase == CoopDownedPhase.Downed)
            {
                CreditDebt(outcome.HpDamage);
                return false;
            }

            bool broke = base.ApplyDamage(outcome);
            CreditDebt(outcome.HpDamage);
            return broke;
        }

        protected override void OnDeath()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // A body already on the floor is not dying again. Leaving it alive is what keeps
            // `RaiseDeath`'s once-only latch open so the bleedout can still resolve into a real death.
            if (_coopPhase == CoopDownedPhase.Downed)
            {
                HoldDownedBody();
                return;
            }

            if (TryEnterCoopDowned()) return;

            // Bleedout, reroll, party respawn and party wipe all reach here as a real death. A remote
            // body has no checkpoint restore of its own; the session reports the death and the host
            // player's party logic decides what the run does next.
            base.OnDeath();
        }

        private bool TryEnterCoopDowned()
        {
            int total = global::MapBridge.CoopPartyTotal?.Invoke() ?? 1;
            if (!CoopDeathRules.IsCoop(total)) return false;

            if (_coopPhase != CoopDownedPhase.Alive) return false;

            int othersOut = global::MapBridge.CoopOtherPlayersDownedOrDeadForSlot?.Invoke(Slot)
                ?? global::MapBridge.CoopOtherPlayersDownedOrDead?.Invoke() ?? 0;
            bool allDown = othersOut + 1 >= total;

            CoopDownedOutcome outcome = CoopDeathRules.ResolveDowned(IsHardcoreRun, HasDebt, allDown);

            switch (outcome)
            {
                case CoopDownedOutcome.BleedOut:
                    EnterDowned();
                    return true;

                case CoopDownedOutcome.Reroll:
                case CoopDownedOutcome.PartyRespawn:
                case CoopDownedOutcome.PartyWipe:
                default:
                    // The ordinary death path runs. The team-level consequence (party respawn or wipe)
                    // is the host player's to announce, and it counts this body through the shared
                    // `CoopOtherPlayersDownedOrDead` readback.
                    return false;
            }
        }

        private void EnterDowned()
        {
            _coopPhase = CoopDownedPhase.Downed;
            _bleedoutTicksLeft = CoopDeathRules.BleedoutTicks;
            IsDownedState = true;
            HoldDownedBody();

            int seconds = CoopDeathRules.BleedoutTicks / 30;
            Debug.Log($"[PfeRemotePlayerUnit] a peer is downed — {seconds} s to be revived.");
        }

        private void ResolveBleedoutExpiry()
        {
            // Every arm lands in a real death for a remote body: it has no checkpoint restore. The
            // phase leaves `Downed` first so the `OnDeath` this ends in is not read as a second
            // downing.
            _coopPhase = CoopDownedPhase.Resolving;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            if (_unitStats != null) _unitStats.CurrentHp.Value = 0f;

            Debug.Log("[PfeRemotePlayerUnit] a peer's bleedout expired — the body dies.");
            RaiseDeath();
        }

        private void HoldDownedBody()
        {
            if (_unitStats == null) return;
            if (_unitStats.CurrentHp.Value < CoopDeathRules.DownedHp)
            {
                _unitStats.CurrentHp.Value = CoopDeathRules.DownedHp;
            }
        }

        private void BeginDebt()
        {
            _debtRequired = CoopDeathRules.RequiredDebtDamage(
                _unitStats != null ? _unitStats.MaxHp.Value : 0f);
            _debtCredited = 0f;
            DebtProgressState = _debtRequired > 0f ? (byte)255 : (byte)0;
        }

        private void CreditDebt(float damage)
        {
            if (_debtRequired <= 0f || damage <= 0f) return;

            // A peer body has no per-hit boss classification on this path; ordinary hits use the cap,
            // which is the conservative answer (a boss hit pays at most the same tenth until the peer
            // announces its source).
            _debtCredited += CoopDeathRules.DebtCredit(damage, _debtRequired, fromBoss: false);

            if (CoopDeathRules.DebtCleared(_debtCredited, _debtRequired))
            {
                _debtCredited = 0f;
                _debtRequired = 0f;
                DebtProgressState = 0;
                return;
            }

            float remaining = 1f - _debtCredited / _debtRequired;
            int scaled = Mathf.RoundToInt(remaining * 255f);
            if (scaled < 1) scaled = 1;
            if (scaled > 255) scaled = 255;
            DebtProgressState = (byte)scaled;
        }
    }
}
