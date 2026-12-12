using System;

namespace PFE.Systems.Map.Generation
{
    /// <summary>
    /// The seam between the prob-room driver and whatever draws its three pieces of feedback: the
    /// banner (<c>gui.messText</c>), the corner list (<c>gui.infoText</c>) and the room-cleared chime
    /// (<c>Snd.ps("quest_ok")</c>).
    ///
    /// <para><b>Why a static and not a delegate bound where the registry is built.</b> The registry is
    /// built by <c>RoomTransitionManager.BuildProbSessions</c>, a scene <c>MonoBehaviour</c> placed with
    /// inspector references and reachable only through its own <c>Instance</c> — it has no container, no
    /// resolver and no HUD reference, and it rebuilds the whole registry on every land build. The HUD is
    /// built by <c>HudBootstrapper</c>, which has the resolver but knows nothing about land builds, and
    /// either may come up first. A settable property on the manager would therefore have to be re-bound
    /// after every land build and would be null for the first one; a static that the HUD subscribes to
    /// once is order-independent and survives the rebuild. This is the same shape — and the same
    /// reasoning — <c>ItemPickupFeedback</c> documents for the take path, and <c>GlobalDifficulty</c>
    /// before it: <i>"the readers are spread across … none of which can resolve a container-scoped
    /// service."</i></para>
    ///
    /// <para><b>Nothing subscribed is not an error.</b> A headless harness, an EditMode fixture and a
    /// scene with no <c>HudBootstrapper</c> all still have to close prob rooms — the counter write, the
    /// door visibility, the prize unlock and the close script are game state, not presentation — so every
    /// entry point here is a no-op with no listener rather than a warning per call. The banner would
    /// otherwise log once a second for the whole length of a wave countdown.</para>
    ///
    /// <para><b>Multiplayer.</b> These are <i>local</i> presentation events, deliberately not
    /// replicated: the authoritative decisions (closed, doors, prizes, waves) travel through the room
    /// state, and each peer's own HUD reacts to them. That is why the enter banner's edge comes from the
    /// caller's reading of the local player's height rather than from the host's — AS3's <c>gg</c> is
    /// whichever character is local, so two players standing at different heights legitimately see the
    /// banner on different edges.</para>
    /// </summary>
    public static class ProbRoomFeedback
    {
        /// <summary>
        /// A <c>messText</c> line — the room's name on entry (<c>Probation.as:230</c>) or the wave
        /// countdown (<c>:396</c>).
        /// </summary>
        public static event Action<ProbBanner> BannerShown;

        /// <summary>
        /// One <c>infoText(key, firstArgument)</c> call — today only
        /// <c>infoText("closeProb", nazv)</c> (<c>Probation.as:209</c>). The listener resolves the
        /// template; see <see cref="ProbRoomSessions.NotifyInfo"/> for why the string is not resolved
        /// here.
        /// </summary>
        public static event Action<string, string> InfoShown;

        /// <summary>
        /// <c>Snd.ps("quest_ok")</c> (<c>Probation.as:210</c>) — a prob room was cleared.
        /// </summary>
        public static event Action RoomClosed;

        /// <summary>How many listeners each stream has, for the F2 readout and for tests.</summary>
        public static int BannerListenerCount => BannerShown?.GetInvocationList().Length ?? 0;

        /// <inheritdoc cref="BannerListenerCount"/>
        public static int InfoListenerCount => InfoShown?.GetInvocationList().Length ?? 0;

        /// <inheritdoc cref="BannerListenerCount"/>
        public static int ClosedListenerCount => RoomClosed?.GetInvocationList().Length ?? 0;

        /// <summary>Announce one banner line.</summary>
        public static void ShowBanner(ProbBanner banner) => BannerShown?.Invoke(banner);

        /// <summary>Announce one corner-list line, unresolved.</summary>
        public static void ShowInfo(string infoKey, string firstArgument)
            => InfoShown?.Invoke(infoKey, firstArgument);

        /// <summary>Announce a cleared room.</summary>
        public static void AnnounceRoomClosed() => RoomClosed?.Invoke();
    }
}
