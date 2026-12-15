using PFE.Core;
using PFE.Systems.Campaign;
using PFE.Systems.Interaction;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The revive prompt on a remote player body. Same verb as <c>ReviveInteractable</c> on the local
    /// <c>PlayerController</c>, but the body it hangs off is a simulated peer unit on the host or a
    /// display-only ghost on a client.
    ///
    /// <para><b>Host side.</b> The host's simulated body is a real
    /// <see cref="PFE.Entities.Units.UnitController"/> with a collider, so the local host player's
    /// cursor probe finds this component and pressing E calls the body's own authoritative
    /// <see cref="PfeRemotePlayerUnit.TryRevive"/>.</para>
    ///
    /// <para><b>Client side.</b> A display body has no <c>UnitController</c>; it mirrors
    /// <c>SimUnitState.IsDown</c>/<c>DebtProgress</c> from the snapshot instead. Pressing E raises the
    /// same <c>RevivePressed</c> command bit an ordinary client revive uses, and the host's
    /// <c>PfeInteractSink</c> resolves the target by proximity — one rule for every rescuer.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PfeRemoteReviveInteractable : MonoBehaviour, IHoldInteractable
    {
        private PfeRemotePlayerUnit _unit;
        private PfeRemoteBody _body;
        private bool _clientMode;

        /// <summary>Host side: bind the simulated body this prompt calls into.</summary>
        public void Construct(PfeRemotePlayerUnit unit)
        {
            _unit = unit;
            _body = null;
            _clientMode = false;
        }

        /// <summary>Client side: bind the display body whose replicated state answers the prompt.</summary>
        public void ConstructClient(PfeRemoteBody body)
        {
            _body = body;
            _unit = null;
            _clientMode = true;
        }

        public string ActionText => "Revive";

        /// <summary>Tap, not hold — the bleedout is the timer.</summary>
        public int HoldFrames => 0;

        public Vector3 WorldPosition => transform.position;

        public bool CanInteract(GameObject user)
        {
            if (user == null || user == gameObject) return false;

            if (_clientMode)
            {
                if (_body == null) return false;
                return _body.ClientDowned && !_body.ClientHasDebt;
            }

            if (_unit == null) return false;
            return CoopDeathRules.CanRevive(_unit.CoopPhase, _unit.HasDebt);
        }

        public void Interact(GameObject user)
        {
            if (!CanInteract(user)) return;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client)
            {
                SimInteractCommandLatch.RaiseRevive();
                return;
            }

            if (_unit != null) _unit.TryRevive();
        }
    }
}
