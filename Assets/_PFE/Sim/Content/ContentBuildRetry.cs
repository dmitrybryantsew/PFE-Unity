using System;

namespace PFE.Sim.Content
{
    /// <summary>
    /// The one rule every lazily-built content index needs: <b>an empty build is a timing fact, not
    /// an answer.</b>
    ///
    /// <para><b>Why this exists.</b> The content registry is created empty by <c>GameDatabase</c>'s
    /// constructor and populated by the mod loader afterwards. Every index built from it is built on
    /// first use, and the first use is a spawn path — which normally runs long after the load, but
    /// not always: a scene bootstrapped from the menu, a body built on the first snapshot, a
    /// projectile spawned during a load can all reach the index first. Caching that empty result
    /// turns a one-frame race into a permanent wrong answer, and it is invisible: the table is
    /// non-null, every lookup returns a valid-looking 0 / null, and the symptom appears somewhere
    /// else entirely (a weapon that will not arm, a projectile that draws nothing).</para>
    ///
    /// <para><b>Why a throttle and not a plain retry.</b> The consumers are hot: the interned weapon
    /// key is read once per command tick and once per projectile. Retrying an empty build on every
    /// access would run a sort over the whole content set hundreds of times a second for as long as
    /// the content stays missing — turning a correctness bug into a frame-time bug. Retrying at most
    /// once per <see cref="DefaultIntervalMilliseconds"/> bounds the cost to two builds per second
    /// while the content is absent, and to zero once it is there.</para>
    ///
    /// <para><b>Why <see cref="Environment.TickCount"/> and not a Unity clock.</b> These indexes are
    /// pure C# by design so the offline wall can execute them; taking <c>Time.unscaledTime</c> here
    /// would put the whole guard out of reach of the harness that has to prove it works.</para>
    /// </summary>
    public static class ContentBuildRetry
    {
        /// <summary>How long to wait before trying an empty index again. Long enough that a failed
        /// build cannot dominate a frame, short enough that the next spawn after the content loads
        /// sees the real set.</summary>
        public const int DefaultIntervalMilliseconds = 500;

        /// <summary>The clock. Injectable so a fixture can advance time without sleeping — a guard
        /// that can only be tested by waiting is a guard that will not be tested.</summary>
        private static Func<int> _clock = DefaultClock;

        private static int DefaultClock() => Environment.TickCount;

        /// <summary>Replace the clock. Test hook; pass null to restore the default.</summary>
        public static void SetClock(Func<int> clock)
        {
            _clock = clock ?? DefaultClock;
        }

        /// <summary>
        /// Whether an unresolved index may try to build again now. <c>retryAtMs == 0</c> is the
        /// never-attempted state and is always due, so the first access is never delayed.
        /// </summary>
        public static bool IsDue(int retryAtMs)
        {
            if (retryAtMs == 0) return true;
            return unchecked(_clock() - retryAtMs) >= 0;
        }

        /// <summary>Record a failed build: the next attempt is one interval away.</summary>
        public static int DeferFromNow(int intervalMilliseconds = DefaultIntervalMilliseconds)
        {
            return unchecked(_clock() + (intervalMilliseconds > 0 ? intervalMilliseconds : 1));
        }
    }
}
