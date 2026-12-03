using System.Collections.Generic;

namespace PFE.Core.Scripting
{
    /// <summary>
    /// The one hand-over point between the net session (<c>Assembly-CSharp</c>) and the character
    /// debug overlay (<c>PFE.View</c>) — the panel's <b>text</b> and its <b>"draw it" flag</b>.
    ///
    /// <para><b>Why a seam at all, and why not just a reference.</b> The producer,
    /// <c>PfeReplicationSession</c>, lives in <c>Assembly-CSharp</c>; the consumer,
    /// <see cref="PlayerDebugEditorOverlay"/>, lives in <c>PFE.View</c>, which <c>Assembly-CSharp</c>
    /// references and which therefore cannot reference it back. A static holder in <c>PFE.View</c> is
    /// the only direction that compiles: the session writes, the overlay reads, neither knows the
    /// other's type.</para>
    ///
    /// <para><b>Why the session publishes text rather than the tab reading counters.</b> Every value
    /// in the panel is a private field or a counter on a <c>MonoBehaviour</c>-owned object graph that
    /// the overlay has no route to — and giving it one would mean a second reader of the replication
    /// state, which is how two copies of a diagnostic start disagreeing. The session already formats
    /// these rows for its own box; the tab shows the same strings, so the tab and the box cannot
    /// drift.</para>
    ///
    /// <para><b>Why <see cref="DrawOverlay"/> is a plain flag the tab owns.</b> The floating box used
    /// to be toggled with <c>F2</c>, which the character editor already owns — so one tap opened two
    /// panels, and the session had to arbitrate the key. There is no key now: the box is drawn only
    /// while the Net tab's button says so, which is both unambiguous and discoverable (the button is
    /// visible; a hotkey is not). The flag is static rather than per-session so it survives the
    /// return-to-title / new-game rebuild inside one process, which is the only lifetime it has.</para>
    /// </summary>
    public static class NetReplicationDebugPanel
    {
        private static readonly List<string> _lines = new List<string>(48);

        /// <summary>The rows the session last published, newest first in the list's own order. Empty
        /// until a session initialises and never stale afterwards: <see cref="Clear"/> is called when
        /// the last session in this process goes away.</summary>
        public static IReadOnlyList<string> Lines => _lines;

        /// <summary>How many rows are published. Zero means "no net session has ever run here", which
        /// the tab states outright rather than showing an empty list that looks like a fault.</summary>
        public static int LineCount => _lines.Count;

        /// <summary>
        /// How many net sessions are alive in this process. A <b>counter, not a bool</b>: a session
        /// can be torn down and rebuilt in one process (return to title, then New Game), and a bool
        /// cleared by whichever teardown ran first would leave the panel claiming a session with no
        /// owner. Only ever incremented on claim and decremented on release, so it can be off by one
        /// in the middle of a rebuild but can never be stuck true.
        /// </summary>
        public static int PublisherCount { get; private set; }

        /// <summary>Whether the floating box is drawn. Owned by the Net tab's button; read by
        /// <c>PfeReplicationSession.OnGUI</c>.</summary>
        public static bool DrawOverlay;

        /// <summary>Called by the session once per rebuild (4 Hz), not per frame: the list is copied,
        /// so a caller's buffer stays its own.</summary>
        public static void Publish(List<string> lines)
        {
            _lines.Clear();
            if (lines == null) return;

            for (int i = 0; i < lines.Count; i++) _lines.Add(lines[i]);
        }

        /// <summary>Called when a session initialises, so the tab can tell "live" from "ran once and
        /// stopped".</summary>
        public static void Acquire()
        {
            PublisherCount++;
        }

        /// <summary>
        /// Called when a session is destroyed. The rows are cleared only when the <b>last</b> publisher
        /// goes away: tearing down one session while another is still running must not blank the other
        /// one's panel, and the tab must not keep showing a dead session's last numbers as if they were
        /// live.
        /// </summary>
        public static void Release()
        {
            if (PublisherCount > 0) PublisherCount--;
            if (PublisherCount == 0) _lines.Clear();
        }
    }
}
