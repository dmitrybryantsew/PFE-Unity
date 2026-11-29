namespace PFE.Entities.Enemies
{
    /// <summary>
    /// The <b>coarse external</b> alert status of an enemy brain — the four-value vocabulary every
    /// non-AI system (overlay markers, HUD, security, future UnitWorld domains) is allowed to read.
    ///
    /// <para><b>Why this exists next to <see cref="EnemyAIState"/>.</b> The full state enum is an
    /// AI-internal vocabulary: it carries AS3 <c>aiState</c> numbering, port-only constructs like
    /// <see cref="EnemyAIState.Attack"/>, and family-specific meanings (the flyer's <c>_familyState</c>
    /// is a different ladder that merely mirrors into it). Every consumer that only needs "is this unit
    /// a threat right now" had to import that whole vocabulary and re-decide what counts as dangerous —
    /// which is how "Alert" (searching) and "CombatChase" (attacking) get conflated by readers that
    /// only wanted a color. This enum is the one decision, made once, in
    /// <see cref="EnemyAlertLevelMath"/>.</para>
    ///
    /// <para><b>Deliberately minimal.</b> Four values, no "stunned", no "fleeing", no per-family
    /// flavors. A consumer that needs finer detail is a consumer that should be reading the brain's own
    /// vocabulary through <see cref="IEnemyBrain"/> — this enum is the floor, not the ceiling.</para>
    /// </summary>
    public enum EnemyAlertLevel
    {
        /// <summary>Unaware and not investigating — idle, patrolling, or dormant in ambush
        /// (<see cref="EnemyAIState.Idle"/>, <see cref="EnemyAIState.Patrol"/>,
        /// <see cref="EnemyAIState.Buried"/>).</summary>
        Calm = 0,

        /// <summary>Aware of something and closing on it — moving toward a heard sound or a last known
        /// position without a live target (<see cref="EnemyAIState.Alert"/>). Not yet attacking.</summary>
        Investigating = 1,

        /// <summary>Actively hostile this tick — pursuing, attacking, or in an attack sequence
        /// (<see cref="EnemyAIState.CombatChase"/>, <see cref="EnemyAIState.Attack"/>,
        /// <see cref="EnemyAIState.PrepareSuper"/>, <see cref="EnemyAIState.SuperAttack"/>,
        /// <see cref="EnemyAIState.Digging"/>).</summary>
        Engaged = 2,

        /// <summary>Dying or dead (<see cref="EnemyAIState.Dead"/>).</summary>
        Dead = 3,
    }
}
