namespace PFE.Sim.Replication
{
    /// <summary>
    /// The facing a host-side peer body should show, derived from the peer's own movement intent.
    ///
    /// <para><b>Why this rule has to exist at all.</b> Snapshots flow host → client only. A peer body
    /// is <i>built</i> on the host and driven by commands, so the <c>FacingDirection</c> the peer's own
    /// machine stamps into its unit record never reaches this machine — the host's copy of a peer body
    /// reports <c>samples=0</c> for exactly that reason, and that zero is structural, not a fault.
    /// Without this rule the body keeps the facing it was built with for the process lifetime, which is
    /// the reported symptom: a client that walks and fires to its left is drawn on the host facing
    /// right, while its rounds correctly fly left because the aim does ride the command.</para>
    ///
    /// <para><b>Movement, never aim.</b> Deriving facing from the aim angle was tried and reverted once
    /// already (<c>UnitController.CaptureSimState</c> carries the note): the local screen follows
    /// movement, so an aim-derived facing turns a peer toward the cursor while its own screen stays
    /// put. This reproduces the local rule from the same input the motor integrates, rather than
    /// inventing a second one.</para>
    ///
    /// <para><b>Pure and in the sim layer on purpose.</b> It is a rule, not wiring, and it is the part
    /// of the peer-body path with a real failure mode (a deadzone that is too small turns on a stick
    /// resting at centre; one that is too large never turns). Living here lets the offline wall execute
    /// it; the same function in <c>Assets/PfeNet</c> could only ever be pinned by a string lint.</para>
    /// </summary>
    public static class SimPeerFacingRules
    {
        /// <summary>
        /// The movement axis is "moving" past this many counts of the wire's ±127.
        ///
        /// <para><c>PlayerLocomotionController</c> calls an axis moving at <c>|input| &gt; 0.1</c> of full
        /// deflection, and the wire carries that input as an <c>sbyte</c> against 127 — so the same
        /// deadzone is <c>0.1 × 127 = 12.7</c>, i.e. 13 counts. Keeping the number derived rather than
        /// copied is what stops the two screens disagreeing at the edge of the stick.</para>
        /// </summary>
        public const int FacingDeadzone = 13;

        /// <summary>
        /// The facing to show for one movement axis, given the facing already showing.
        /// <paramref name="currentFacing"/> is returned unchanged inside the deadzone — the local rule
        /// holds its facing when there is no horizontal velocity to follow, and a body that snapped
        /// back to a default every time the stick centred would flicker whenever the player stopped.
        /// A zero or negative current facing normalises to +1, matching the record's default.
        /// </summary>
        public static int FacingFromIntent(int moveX, int currentFacing)
        {
            if (moveX > FacingDeadzone) return 1;
            if (moveX < -FacingDeadzone) return -1;
            return currentFacing >= 0 ? 1 : -1;
        }
    }
}
