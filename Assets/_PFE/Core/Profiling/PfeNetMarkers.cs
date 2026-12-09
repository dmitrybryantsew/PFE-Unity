// Shared ProfilerMarkers for the multiplayer replication path.
//
// WHY THIS EXISTS
// Assets/PfeNet/ had ZERO profiler scopes: the netcheck harness could prove the wire was CORRECT
// (snapshots arrived, ids matched, the peer moved) but could not say what any of it COST. The
// per-frame numbers in frames_*.csv therefore covered sim and view only, and "the client is slower
// in multiplayer" had no attributable owner between sim.tick and the render path.
//
// WHY MARKERS AND NOT ONLY PfeProfiler REGIONS
// PfeFrameSeriesRecorder samples per-frame deltas through ProfilerRecorder, and ProfilerRecorder
// can only see ProfilerMarkers - a Stopwatch region is invisible to it (see PfeViewMarkers.cs for
// the same reasoning, measured 2026-09-28). The net path needs per-frame columns, so it needs
// markers. They live in PFE.View rather than beside the code that uses them because the recorder
// (PFE.View) must reference the same instances it records, and PFE.View cannot reference
// PFE.Net.FishNet (that would be a cycle). The net assembly already references PFE.View.
//
// COST
// ProfilerMarker.Begin/End are [Conditional] on ENABLE_PROFILER and are compiled away entirely in
// a release build, so normal play pays nothing. In a Development build these are per-snapshot and
// per-frame scopes - a handful per tick - which is noise against the work they measure.
//
// NAMES ARE STATIC FIELDS, so the profiler's marker table stays a small fixed set and a
// ProfilerRecorder started by name cannot drift from the marker that is actually begun.

using Unity.Profiling;

namespace PFE.Core.Profiling
{
    public static class PfeNetMarkers
    {
        // Host: SimReplicationHost.Tick - build the snapshot and serialise it onto the wire.
        public static readonly ProfilerMarker SnapshotBuild =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.SnapshotBuild");

        // Client: decode an admitted snapshot and apply it (world applier + bodies + reconcile).
        public static readonly ProfilerMarker SnapshotApply =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.SnapshotApply");

        // PfeUnitMirror.ApplyRoomUnits - the NPC mirror pass over one room delta.
        public static readonly ProfilerMarker UnitMirror =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.UnitMirror");

        // PfeRemoteBody state application and display interpolation.
        public static readonly ProfilerMarker RemoteBody =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.RemoteBody");

        // PfeLocalPlayerReconciler.Reconcile - the client's own prediction correction.
        public static readonly ProfilerMarker Reconcile =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.Reconcile");

        // PfeFishNetWire.Send / TryReceive - the transport seam itself, both directions.
        public static readonly ProfilerMarker WireSend =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.WireSend");

        public static readonly ProfilerMarker WireReceive =
            new ProfilerMarker(ProfilerCategory.Scripts, "PFE.Net.WireReceive");
    }
}
