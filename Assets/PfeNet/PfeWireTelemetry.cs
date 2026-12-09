// Byte counters for the transport seam.
//
// WHY NOT ON THE WIRE INTERFACE
// <c>ISimReplicationWire</c> lives in PFE.Sim, which is deliberately transport-free and must not
// grow harness-shaped members. The wire is also decorated at runtime by
// <c>PfeFaultInjectingWire</c>, so a cast from the session to the concrete <c>PfeFishNetWire</c>
// would fail exactly on the runs that need the numbers most (the simulated-WAN ones). A static
// counter is updated by the concrete wire and read by whoever asks, which survives both.
//
// WHY CUMULATIVE BYTES AND NOT A RATE
// A rate needs a clock, and a clock in the hot path is a second thing to get wrong. The panel
// publishes the cumulative totals; the scenario's per-frame CSV carries the same totals and
// netcheck.py differences them. One place owns time, and it is the artifact reader.
//
// Reset is explicit rather than per-session-initialise: a host that tears down and rejoins in one
// process must not carry the dead session's bytes into the new one's totals.

namespace PFE.Net
{
    internal static class PfeWireTelemetry
    {
        /// <summary>Payload bytes handed to the transport (after encode).</summary>
        public static long SentBytes;

        /// <summary>Payload bytes received from the transport (before decode, so a malformed frame
        /// still counts: it was bandwidth).</summary>
        public static long ReceivedBytes;

        public static void Reset()
        {
            SentBytes = 0;
            ReceivedBytes = 0;
        }
    }
}
