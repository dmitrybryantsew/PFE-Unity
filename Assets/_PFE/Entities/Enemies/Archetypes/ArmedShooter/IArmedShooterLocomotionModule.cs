namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The locomotion collaborator of <see cref="ArmedShooterBrain"/> — the flyer half of AS3
    /// <c>UnitRaider.control()</c> (<c>:938</c>, <c>:955-980</c>, <c>:1288-1334</c>), the jump
    /// request (<c>:1179-1182</c>), the drop-through decision, and the chase's two ground reactions
    /// (the ledge half-hop <c>:1372-1375</c> and the <c>turnX</c> wall turn-or-jump
    /// <c>:1379-1414</c>), extracted from the fused brain by thread K. One implementation per
    /// brain (<see cref="ArmedShooterLocomotionModule"/>).
    ///
    /// <para><b>What the module owns.</b> The runtime flight state (<c>isFly</c> and its
    /// acquisition/landing timers <c>t_fall</c>/<c>t_landing</c>, the hover bob's <c>t_float</c>)
    /// and the wall-turn patience timer (<c>aiTTurn</c>) — per-concern state no family state body
    /// reads. What it never owns: the family ladder and the movement-direction latch
    /// (<c>aiNapr</c>), which the brain's chase re-asserts and the wall reaction writes through
    /// <see cref="IArmedShooterModuleHost.MoveDirection"/>.</para>
    /// </summary>
    public interface IArmedShooterLocomotionModule
    {
        /// <summary>
        /// AS3 <c>isFly</c> — whether this unit is airborne under its own power right now. Read by
        /// the brain (<see cref="ArmedShooterBrain.IsFlying"/>, which turns gravity off through
        /// <c>ArmedShooterController.IsFlying</c>) and by the brain's chase (a flyer takes neither
        /// the ledge hop nor the wall reaction).
        /// </summary>
        bool IsFlying { get; }

        /// <summary>
        /// The flyer half of <c>control()</c> — acquisition, the bob, the hover, the steer. Runs
        /// before the state machine's own movement so this tick's steering reads a flight state
        /// decided this tick (the oracle's <c>forces()</c>-before-<c>control()</c> ordering).
        /// </summary>
        void TickFlight();

        /// <summary>The drop-through decision — target below and not near the room floor.</summary>
        void TickDropThrough();

        /// <summary>AS3's jump request — state gate, cooldown, <c>aiTCh</c> parity, target
        /// overhead, headroom.</summary>
        void TickJump(int tickIndex);

        /// <summary>
        /// The chase's ledge half-hop and wall turn-or-jump. Returns the direction to move this
        /// tick — usually <paramref name="moveDir"/>, flipped when the wall reaction commits to
        /// going around.
        /// </summary>
        int HandleChaseObstacles(int moveDir);

        /// <summary>
        /// AS3's <c>dx = …</c> — ASSIGN the horizontal velocity — expressed through a seam that
        /// only offers an acceleration-limited target speed. The state-4 flinch's whole retreat
        /// depends on the assignment semantics; see the implementation's remarks.
        /// </summary>
        void SetHorizontalVelocity(float speedPixelsPerFrame);

        /// <summary>
        /// AS3 <c>jump(param1)</c> — an impulse of <c>jumpdy * magnitude</c> plus the forward
        /// shove, and the cooldown the call itself arms (the oracle's FIRST line, so every jump
        /// site costs it, even one attempted in mid-air).
        /// </summary>
        void JumpScaled(float magnitude);
    }
}
