using PFE.Sim.State;

namespace PFE.Entities.Units
{
    /// <summary>
    /// Host-side stamping and client-side presentation seam for the non-generic replication fields
    /// of a unit — robot/turret/transmitter/boss state that lives on the brain/module rather than on
    /// <c>UnitController</c> itself.
    ///
    /// <para><b>Why an interface.</b> <c>UnitController</c> is the one type every replicated unit has,
    /// but the state in question (a turret's shutter ladder, a roller's forced cell, a boss's phase
    /// two flag, a drone's lean angle) lives on one of several components. The controller resolves
    /// the first implementer under itself once and routes both directions through it, so the mirror
    /// path and the projector path cannot silently drift apart.</para>
    /// </summary>
    public interface IReplicatedUnitExtras
    {
        /// <summary>Host side: write this component's state into the outgoing unit record.</summary>
        void StampReplicatedExtras(ref SimUnitState state);

        /// <summary>Client side: apply the host record's robot fields to this component's visuals
        /// and local (non-authoritative) mode state.</summary>
        void ApplyReplicatedExtras(in SimUnitState state);

        /// <summary>Client side: the record transitioned from alive to dead, so play the replicated
        /// death presentation (weapon hide, mechanical burst, shield drop) without running any
        /// authoritative death logic.</summary>
        void ApplyMirroredDeath();
    }
}
