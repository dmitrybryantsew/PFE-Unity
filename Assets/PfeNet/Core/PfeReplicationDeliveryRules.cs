using PFE.Sim.Replication;

namespace PFE.Net
{
    /// <summary>
    /// Which envelope kinds a transport is allowed to lose, stated once for the parts of the stack that
    /// are NOT FishNet.
    ///
    /// <para><b>Why this is a second table and not a call into <c>PfeFishNetWire</c>.</b> The FishNet
    /// adapter lives in an asmdef that only compiles when <c>FISHNET</c> is defined, and its routing
    /// table is <c>private static</c> because the only reader is its own <c>Send</c>. A fault
    /// injector that imported that table would either drag FishNet into the offline wall or force a
    /// public API onto the adapter for the benefit of a test. So the set is restated here, in the
    /// transport-free assembly, and a lint compares the two tables by name — the same arrangement the
    /// three netcheck step vocabularies use, and for the same reason: a single shared constant would
    /// let one side drift and the other agree with it, which is exactly the failure that has no
    /// witness.</para>
    ///
    /// <para><b>Why loss is only allowed here.</b> These three kinds are the ones the protocol repairs
    /// at the app layer: a lost snapshot is superseded by the next one (and the tile journal repeats
    /// unacked events), a lost command batch is re-sent by the redundant last-N window, and a lost
    /// heartbeat is answered by the next ping. Everything else — join, baseline chunks, acks, interest,
    /// room transitions, grants, land events — must arrive, and dropping one of those turns a
    /// simulated WAN into a broken session that blames the wrong layer.</para>
    /// </summary>
    public static class PfeReplicationDeliveryRules
    {
        /// <summary>
        /// True for the kinds that may be dropped in flight. Mirrors
        /// <c>PfeFishNetWire.RidesUnreliable</c>, which is asserted by
        /// <c>PfeNetCheckHarnessLintTests.Wire_FaultInjectionDropsOnlyTheLossTolerantKinds</c>.
        /// </summary>
        public static bool RidesUnreliable(SimReplicationMessageKind kind)
        {
            return kind == SimReplicationMessageKind.Snapshot
                || kind == SimReplicationMessageKind.PlayerCommandBatch
                || kind == SimReplicationMessageKind.Heartbeat;
        }
    }
}
