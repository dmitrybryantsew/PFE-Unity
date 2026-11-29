using PFE.Sim.State;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// The consumer of the unit half of a room delta. <c>SimRoomDelta.Units</c> has ridden the wire
    /// since protocol v1, but until now the only consumer was the remote-<i>player</i> body, which
    /// filters on player-slot hashes — so every NPC record was decoded, paid for, and thrown away.
    /// This seam is where a client turns those records into visible enemy state.
    ///
    /// <para><b>Why an interface in <c>PFE.Sim</c> rather than a direct call.</b> The applier lives in
    /// <c>Assembly-CSharp</c> (it needs <c>RoomInstance</c>, <c>ObjectInstance</c> and the Unity
    /// presentation layer), while the decision "which records are safe to write" is pure. Keeping the
    /// sink abstract lets the offline wall exercise the applier's unit pass with a fake sink — no
    /// <c>MonoBehaviour</c>, no scene — which is the only way this path gets any coverage at all
    /// before a two-process play-test.</para>
    ///
    /// <para><b>Contract: one call per room present on the wire, in snapshot order.</b> A room that
    /// is absent from the snapshot must NOT be passed here — absence means "the host has no delta
    /// for this room", which is not the same claim as "this room is empty". The sink therefore sees
    /// <see cref="SimRoomDelta.Units"/> as a full replace <i>for the rooms it is called with</i>,
    /// and is responsible for its own end-of-snapshot pass.</para>
    ///
    /// <para><b>Two ways a unit goes away, and both must be handled.</b>
    /// <see cref="SimRoomDelta.RemovedEntityHashes"/> is the <i>explicit</i> despawn: the host named
    /// the hash, so the sink can act on this snapshot. <see cref="EndSnapshot"/> is the
    /// <i>implicit</i> one: a unit the room no longer lists and never named, which is what a lost
    /// snapshot looks like. The explicit set is a latency optimisation over the implicit rule, never
    /// a replacement for it — a sink that only honoured the set would keep a ghost forever after one
    /// dropped packet.</para>
    /// </summary>
    public interface ISimUnitStateSink
    {
        /// <summary>Mirror one room's authoritative unit set. Called inside
        /// <c>SimAuthorityContext.EnterSnapshotApplication()</c>, so an implementation may call
        /// restore surfaces that assert on their context.</summary>
        void ApplyRoomUnits(in SimRoomDelta room);

        /// <summary>
        /// Called once after every room of one snapshot has been applied. The place to reconcile
        /// what is <i>missing</i>: a unit this machine still shows, in a room the snapshot did
        /// carry, that the host no longer reports. Splitting this out of
        /// <see cref="ApplyRoomUnits"/> is what lets the per-room call stay a pure full replace.
        /// </summary>
        void EndSnapshot();
    }
}
