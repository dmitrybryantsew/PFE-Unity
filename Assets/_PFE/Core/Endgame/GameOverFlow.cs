using System;

namespace PFE.Core.Endgame
{
    /// <summary>What was asked of the flow, for readbacks and for a headless run's log.</summary>
    public enum GameOverRequest
    {
        /// <summary>Nothing has been asked.</summary>
        None = 0,

        /// <summary>The player died — <c>UnitPlayer.die()</c>.</summary>
        Death = 1,

        /// <summary>The <c>gameover</c> script command — <c>World.endgame(1)</c>.</summary>
        GameOver = 2,

        /// <summary>The <c>endgame</c> script command — <c>World.endgame(0)</c>.</summary>
        Endgame = 3,
    }

    /// <summary>
    /// Whoever draws the game-over screen and performs its two actions.
    ///
    /// <para><b>Why the flow is asked through an interface rather than owned by the caller.</b>
    /// <c>PlayerController</c> and <c>ScriptRunner</c> are both in the simulation half: one is a unit
    /// body that must stay constructible with no canvas, and the other is a script interpreter that a
    /// fixture builds with three fakes. Neither can hold a <c>MonoBehaviour</c>, and neither should know
    /// whether an overlay exists. They state what happened; the UI decides what that looks like.</para>
    /// </summary>
    public interface IGameOverFlowSink
    {
        /// <summary>The player died. See <see cref="EndgameRules.OutcomeFor"/> for what follows.</summary>
        void OnDeath(in DeathContext context);

        /// <summary>The <c>gameover</c> script command — the bad ending, unconditionally.</summary>
        void OnGameOverCommand();

        /// <summary>The <c>endgame</c> script command — the good or normal ending, by reputation.</summary>
        void OnEndgameCommand();
    }

    /// <summary>
    /// The one place a death or an ending is announced — AS3's <c>World.endgame</c> /
    /// <c>World.t_die</c> pair, as a seam.
    ///
    /// <para><b>Why a static hub and not an injected service.</b> The two producers sit on opposite
    /// sides of a boundary the container cannot cross: <c>PlayerController</c> is created by a spawner
    /// with <c>AddComponent</c> and receives its dependencies through <c>InjectInterfaces</c>, while
    /// <c>ScriptRunner</c> is constructed by <c>ScriptSystem</c> for each room and takes optional fakes
    /// in a fixture. Threading a sixth dependency through both would touch every call site and every
    /// fixture for a channel that carries three signals in one direction. The project already answers
    /// this shape with statics — <c>CampaignManager.Current</c>, <c>GameBootData</c>,
    /// <c>ScriptSystem.Current</c>, <c>SettingsRuntime.Store</c> — and this is the same trade.</para>
    ///
    /// <para><b>A request is recorded even with no sink, and that is deliberate.</b> A headless run has
    /// no overlay, and "the player died and nothing happened" is indistinguishable from "the player
    /// never died" unless the request itself is observable. <see cref="LastRequest"/> and
    /// <see cref="RequestCount"/> make it a value a harness and a fixture can read, and the caller gets
    /// <c>false</c> so it can say so in the log exactly once.</para>
    /// </summary>
    public static class GameOverFlow
    {
        /// <summary>
        /// The registered overlay, or <c>null</c> when nothing is drawing one.
        ///
        /// <para><b>Named <c>Current</c> rather than <c>Sink</c> on purpose.</b>
        /// <c>NoAmbientSingletonLintTests</c> freezes every <c>public static … Current/Instance/Active/
        /// Shared</c> declaration behind an allowlist entry with a written reason, and this is one — the
        /// same trade as <c>CampaignManager.Current</c> and <c>ScriptSystem.Current</c>. Calling it
        /// something the lint's grammar cannot see would have kept the guard green while adding exactly
        /// the hidden global it exists to make deliberate.</para>
        /// </summary>
        public static IGameOverFlowSink Current { get; set; }

        /// <summary>The last thing that was asked of the flow.</summary>
        public static GameOverRequest LastRequest { get; private set; } = GameOverRequest.None;

        /// <summary>The context of the last death request, for readbacks.</summary>
        public static DeathContext LastDeathContext { get; private set; } = DeathContext.Ordinary;

        /// <summary>How many requests have been made since the last <see cref="Reset"/>.</summary>
        public static int RequestCount { get; private set; }

        /// <summary>True when something is listening. For a caller that wants to report the absence.</summary>
        public static bool HasSink => Current != null;

        /// <summary>Announce a death. Returns true when a sink took it.</summary>
        public static bool RequestDeath(in DeathContext context)
        {
            LastRequest = GameOverRequest.Death;
            LastDeathContext = context;
            RequestCount++;

            IGameOverFlowSink sink = Current;
            if (sink == null) return false;

            sink.OnDeath(context);
            return true;
        }

        /// <summary>Announce the <c>gameover</c> script command. Returns true when a sink took it.</summary>
        public static bool RequestGameOver()
        {
            LastRequest = GameOverRequest.GameOver;
            RequestCount++;

            IGameOverFlowSink sink = Current;
            if (sink == null) return false;

            sink.OnGameOverCommand();
            return true;
        }

        /// <summary>Announce the <c>endgame</c> script command. Returns true when a sink took it.</summary>
        public static bool RequestEndgame()
        {
            LastRequest = GameOverRequest.Endgame;
            RequestCount++;

            IGameOverFlowSink sink = Current;
            if (sink == null) return false;

            sink.OnEndgameCommand();
            return true;
        }

        /// <summary>
        /// Clear the hub. Called by every fixture's <c>TearDown</c> — a static that survives between
        /// tests would hand the next one a sink it never registered.
        /// </summary>
        public static void Reset()
        {
            Current = null;
            LastRequest = GameOverRequest.None;
            LastDeathContext = DeathContext.Ordinary;
            RequestCount = 0;
        }
    }
}
