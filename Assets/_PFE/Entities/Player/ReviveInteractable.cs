using UnityEngine;
using PFE.Core;
using PFE.Systems.Interaction;

namespace PFE.Entities.Player
{
    /// <summary>
    /// The "pick a teammate up" verb: an interactable that lives on a player's own body and is only
    /// available while that body is downed.
    ///
    /// <para><b>Why it is on the downed body rather than on the rescuer.</b> The cursor probe
    /// (<c>PlayerController.FindCursorTarget</c>) walks the colliders under the mouse and skips the
    /// caller's own GameObject, so putting the verb on the body answers both questions for free: a
    /// teammate can find it, and the downed player cannot revive themselves. A verb that lived on the
    /// rescuer would have to re-implement both tests.</para>
    ///
    /// <para><b>Why it is a tap and not a hold.</b> The ten-second bleedout is already the timer, and a
    /// hold on top of it would be two timers measuring the same tension. <c>HoldFrames</c> is therefore
    /// 0 — the documented "acts on the press" answer.</para>
    ///
    /// <para><b>The client half rides the command channel.</b> A revive names a <i>person</i>, and the
    /// interact uplink is keyed on room objects (a room hash and a spawn index), so a player body has
    /// neither. It therefore travels as its own <c>PlayerCommand.Button.RevivePressed</c> bit: the
    /// client records the press on <see cref="SimInteractCommandLatch"/> and the host resolves
    /// "whichever downed teammate is at that peer's feet". Both directions of the verb measure the same
    /// distance (<c>WorldConstants.ACTION_REACH</c>), so pointing at a body and pressing E means the
    /// same thing on either machine.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ReviveInteractable : MonoBehaviour, IHoldInteractable
    {
        private PlayerController _owner;

        /// <summary>Binds the body this verb acts on. Called once, by the controller's <c>Awake</c>.</summary>
        public void Construct(PlayerController owner)
        {
            _owner = owner;
        }

        /// <summary>The prompt AS3 would draw for an <c>allact</c> with no authored text.</summary>
        public string ActionText => "Revive";

        /// <summary>Tap, not hold — see the type's remarks.</summary>
        public int HoldFrames => 0;

        /// <summary>The body's own position: the anchor the "walked away" guard measures against.</summary>
        public Vector3 WorldPosition => transform.position;

        /// <summary>
        /// Whether <paramref name="user"/> may pick this body up: the body is downed, and the user is
        /// somebody else.
        /// </summary>
        public bool CanInteract(GameObject user)
        {
            if (_owner == null || user == null) return false;
            if (user == _owner.gameObject) return false;
            return _owner.IsDowned && !_owner.HasDebt;
        }

        /// <summary>
        /// Runs the revive on the host, or sends the press to the host from a joined client.
        /// </summary>
        public void Interact(GameObject user)
        {
            if (_owner == null) return;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client)
            {
                // The press becomes this frame's RevivePressed bit on the next PlayerCommand; the host
                // runs the one authoritative revive. Running it here too would throw on the host write
                // and, worse, would revive on this machine only.
                SimInteractCommandLatch.RaiseRevive();
                return;
            }

            _owner.TryRevive();
        }
    }
}
