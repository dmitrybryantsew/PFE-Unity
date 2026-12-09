// Flags the harness sets from its own command line, and the shipping net code reads.
//
// WHY A SEAM AND NOT A DIRECT CALL
// The flags are parsed by PfeScenarioTest (PFE.View) and consumed by PfeNetCheck (PFE.View) and by
// the replication session (PFE.Net.FishNet). The net assembly references PFE.View, so this static
// class is the one place both halves can name - a direct dependency from the harness onto the
// session would be the wrong direction and would not compile.
//
// WHY STATIC AND NOT A LOOKUP PER FRAME
// The values are decided once at launch and never change. A per-frame scan of
// Environment.GetCommandLineArgs() (which allocates an array) inside a session Update would be a
// measurable cost added by the instrument that exists to measure cost.
//
// DEFAULTS ARE OFF, ALWAYS. A normal play session never runs the harness, so every read here is
// false and every guarded branch costs one static bool load. That is what makes the debug overlay
// and the perf pacing free when nobody asked for them.

namespace PFE.Core.Profiling
{
    public static class PfeNetHarnessFlags
    {
        /// <summary>
        /// True when the run asked for the in-world expected-vs-actual overlay
        /// (<c>-pfe-scenario-visual-debug</c>). A run with this set is NOT eligible as a perf
        /// baseline: the overlay allocates and draws, so it changes the frame it measures.
        /// </summary>
        public static bool VisualDebug;

        /// <summary>
        /// True when the run asked for unthrottled perf mode (<c>-pfe-scenario-perf</c>).
        /// <see cref="PFE.Core.Profiling.PfeNetCheck.EnforceFrameRate"/> must then leave the frame
        /// rate uncapped: the 60 Hz pin is right for a correctness run (a frame count has to be a
        /// duration) and wrong for a perf run (it hides every regression below 16.67 ms).
        /// </summary>
        public static bool PerfMode;

        /// <summary>Clears both flags. Called by the harness before it parses its own arguments so a
        /// re-launch inside one process (EditMode tests, a scene reload) cannot inherit them.</summary>
        public static void Reset()
        {
            VisualDebug = false;
            PerfMode = false;
        }
    }
}
