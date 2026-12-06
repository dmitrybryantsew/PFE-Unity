using UnityEngine;
using PFE.Systems.Map;

namespace PFE.Tests.Editor.Map.Actions
{
    /// <summary>
    /// Test double for <see cref="IRoomLayerTransition"/>.
    ///
    /// <para>It records what it was asked to do, which is the point: the interesting assertion about
    /// <c>comein</c> is not "a toggle happened" but "the toggle was asked for the <i>trigger's</i>
    /// position, not the player's". A double that only returned <c>true</c> could not tell the two
    /// apart, and the real manager is a MonoBehaviour running a coroutine, so it cannot be used here.
    /// </para>
    /// </summary>
    internal sealed class FakeLayerTransition : IRoomLayerTransition
    {
        /// <summary>What <see cref="CanToggleLayer"/> reports.</summary>
        public bool CanToggleLayerValue = true;

        /// <summary>What <see cref="ToggleLayer"/> returns.</summary>
        public bool ToggleResult = true;

        public int ToggleCalls;

        public GameObject LastPlayer;

        public Vector3 LastWorldPosition;

        public bool CanToggleLayer => CanToggleLayerValue;

        public bool ToggleLayer(GameObject player, Vector3 worldPosition)
        {
            ToggleCalls++;
            LastPlayer = player;
            LastWorldPosition = worldPosition;
            return ToggleResult;
        }

        /// <summary>What <see cref="CanStepLayer"/> reports.</summary>
        public bool CanStepLayerValue = true;

        /// <summary>What <see cref="StepLayer"/> returns.</summary>
        public bool StepResult = true;

        /// <summary>
        /// The deltas <see cref="StepLayer"/> was called with, in order. A list rather than a last-value
        /// field: the assertion that matters for a band door is <i>which direction</i> it asked for, and a
        /// single field would hide a door that asked for +1 and then -1.
        /// </summary>
        public readonly System.Collections.Generic.List<int> StepDeltas = new System.Collections.Generic.List<int>();

        public int StepCalls => StepDeltas.Count;

        /// <summary>
        /// Whether a zero delta is refused, as <see cref="IRoomLayerTransition.CanStepLayer"/> documents.
        /// Set this to <c>false</c> to model an implementation that ignores that rule — the only way to
        /// observe that <c>ComeInAction</c> refuses a malformed <c>zstep</c> on its own authority rather
        /// than delegating the refusal.
        /// </summary>
        public bool RefuseZeroDelta = true;

        /// <summary>
        /// Mirrors <see cref="IRoomLayerTransition.CanStepLayer"/>'s documented zero rule as well as the
        /// switch. A double that returned <see cref="CanStepLayerValue"/> for a zero delta would let a
        /// caller "step by 0" and report success — which is exactly how a malformed <c>zstep</c> first
        /// slipped through as a working door.
        /// </summary>
        public bool CanStepLayer(int delta) => CanStepLayerValue && (!RefuseZeroDelta || delta != 0);

        public bool StepLayer(GameObject player, Vector3 worldPosition, int delta)
        {
            StepDeltas.Add(delta);
            LastPlayer = player;
            LastWorldPosition = worldPosition;
            return StepResult;
        }
    }
}
