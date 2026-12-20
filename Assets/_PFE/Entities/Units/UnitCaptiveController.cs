using PFE.Core;
using PFE.Data.Definitions;
using PFE.Systems.Campaign;
using PFE.Systems.Interaction;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Entities.Units
{
    /// <summary>
    /// The captive unit — the port of <c>UnitCaptive</c>'s <c>free()</c> interaction
    /// (<c>UnitCaptive.as:108-136</c>). Freeing a captive increments the placement's <c>qid</c>
    /// quest counter (<c>capt_raiders</c>) and leaves the opened cage in place.
    /// </summary>
    public class UnitCaptiveController : UnitController, IInteractable, IInteractableName
    {
        public const string ControllerId = "UnitCaptive";

        string _questId = "";
        UnitInstance _placement;
        bool _freed;

        public string QuestId => _questId;
        public bool IsFreed => _freed;

        public string DisplayName
        {
            get
            {
                UnitDefinition def = Definition;
                if (def == null || string.IsNullOrEmpty(def.id))
                {
                    return "captive";
                }

                return PFE.UI.Common.PfeTextTableProvider.Shared.Text("u", def.id);
            }
        }

        public string ActionText => "free";

        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);
            _placement = placement;
            _questId = placement != null ? (placement.GetAttribute("qid", string.Empty) ?? string.Empty) : string.Empty;
        }

        public bool CanInteract(GameObject user) => !_freed && IsAlive && IsVisible;

        public void Interact(GameObject user)
        {
            if (!CanInteract(user)) return;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client)
            {
                if (HasEntityId) SimInteractCommandLatch.RaiseUnitInteract(EntityId.Hash);
                return;
            }

            Free();
        }

        public void Free()
        {
            if (_freed) return;
            _freed = true;

            if (_placement != null)
            {
                _placement.isDead = true;
            }

            if (!string.IsNullOrEmpty(_questId))
            {
                CampaignManager campaign = CampaignManager.Current;
                if (campaign != null)
                {
                    campaign.IncQuests(_questId, 1, null, _ => false);
                }
            }
        }

        public override bool Command(string verb, string value)
        {
            if (string.Equals(verb, "free", System.StringComparison.OrdinalIgnoreCase))
            {
                Free();
                return true;
            }

            return base.Command(verb, value);
        }
    }
}
