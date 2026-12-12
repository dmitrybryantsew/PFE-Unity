using System;

namespace PFE.Systems.Campaign
{
    /// <summary>
    /// The co-op death model's one-way line to the HUD: "this player is down", "revived", "the debt is
    /// paid".
    ///
    /// <para><b>Why a static event and not an injected publisher.</b> The same trade as
    /// <c>ItemPickupFeedback</c> and <c>ProbRoomFeedback</c>: the producer is an entity that a spawner
    /// builds with <c>AddComponent</c> and the consumer is a view rebuilt with the HUD, so there is no
    /// object that owns both. These are <b>local presentation only</b> — the authoritative decision is
    /// <c>SimUnitState.IsDown</c> on the record, which every machine already receives.</para>
    ///
    /// <para><b>Nothing here is replicated and nothing reads it back.</b> A subscriber that is absent
    /// (a headless run, a fixture) simply gets silence, which is why the producer never checks whether
    /// anyone is listening.</para>
    /// </summary>
    public static class CoopDeathFeedback
    {
        /// <summary>A banner to show the local player. <c>bottom</c> is AS3 <c>messText</c>'s
        /// <c>param3</c>.</summary>
        public static event Action<string, bool> MessageShown;

        /// <summary>Show <paramref name="text"/>. Safe with no subscriber.</summary>
        public static void Show(string text, bool bottom = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            MessageShown?.Invoke(text, bottom);
        }

        /// <summary>Drop every subscriber. Called by fixtures' <c>TearDown</c>.</summary>
        public static void ResetForTests()
        {
            MessageShown = null;
        }
    }
}
