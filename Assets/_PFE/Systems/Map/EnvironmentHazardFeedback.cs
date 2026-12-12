using System;

namespace PFE.Systems.Map
{
    /// <summary>
    /// The seam between a room hazard that decides it has something to say and the HUD that draws it —
    /// today the electric floor's <c>electroOn</c> line
    /// (<c>UnitPlayer.as:671-674</c>, <c>Interact.as:1606-1620</c>).
    ///
    /// <para><b>Why a static, and why a second one.</b> Same reasoning as
    /// <c>ProbRoomFeedback</c>: the publisher is a unit or a room, neither of which has a resolver,
    /// and the subscriber is <c>HudBootstrapper</c>, which has one but comes up at a different time.
    /// The two are kept separate rather than merged because their <i>keys</i> come from different
    /// tables and their lifetimes differ — a prob room's feedback belongs to the prob driver, this
    /// belongs to the environment — and a single shared channel would make every future hazard
    /// argument about whether it is "really a prob message".</para>
    ///
    /// <para><b>Nothing subscribed is not an error.</b> A headless harness, an EditMode fixture and a
    /// scene with no <c>HudBootstrapper</c> all still have to run the electric floor — the damage is
    /// game state, the line is presentation — so this is a no-op with no listener. The floor would
    /// otherwise log once per room entry in every test that builds a player.</para>
    ///
    /// <para><b>Multiplayer.</b> A local presentation event, deliberately not replicated. Whether the
    /// floor is live is room data that both peers hold; the announcement is each peer's own HUD
    /// reacting to the room it is standing in.</para>
    /// </summary>
    public static class EnvironmentHazardFeedback
    {
        /// <summary>
        /// One <c>gui.infoText(key, null, null, true)</c> call — the resolved key, not a template. The
        /// listener does the <c>Res.txt("f", key)</c> lookup and the <c>@1</c>/<c>@2</c> substitution,
        /// exactly as <c>PickupFeedbackRules.InfoLine</c> does for the take path.
        /// </summary>
        public static event Action<string> InfoShown;

        /// <summary>How many listeners the stream has, for the F2 readout and for tests.</summary>
        public static int ListenerCount => InfoShown?.GetInvocationList().Length ?? 0;

        /// <summary>Announce one environment line.</summary>
        public static void ShowInfo(string infoKey) => InfoShown?.Invoke(infoKey);
    }
}
