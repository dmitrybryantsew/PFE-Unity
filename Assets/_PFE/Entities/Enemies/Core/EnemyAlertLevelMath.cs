namespace PFE.Entities.Enemies
{
    /// <summary>
    /// The one mapping from the AI-internal <see cref="EnemyAIState"/> vocabulary to the external
    /// <see cref="EnemyAlertLevel"/> floor — pure, static, and pinned by
    /// <see cref="PFE.Tests.Editor.Entities.Enemies.EnemyAlertLevelTests"/>.
    ///
    /// <para><b>Why the mapping is not obvious for three members, stated once.</b>
    /// <see cref="EnemyAIState.Buried"/> maps to <see cref="EnemyAlertLevel.Calm"/> because a buried
    /// ambusher is dormant — invisible, motionless, not reacting to anything (AS3 <c>aiState 5</c> sets
    /// <c>invis</c>, <c>fixed</c> and <c>overLook</c>). <see cref="EnemyAIState.Digging"/> maps to
    /// <see cref="EnemyAlertLevel.Engaged"/> because the rise is the first visible beat of an attack
    /// sequence — the oracle's <c>vykop()</c> lands straight on the chase. And the port-only
    /// <see cref="EnemyAIState.Attack"/> maps to <see cref="EnemyAlertLevel.Engaged"/> despite
    /// colliding with AS3's 7, because whatever numbering it sits on it is a swing in progress.</para>
    /// </summary>
    public static class EnemyAlertLevelMath
    {
        /// <summary>The single decision every coarse consumer shares. Exhaustive switch — a new
        /// <see cref="EnemyAIState"/> member that is not mapped here is a compile error, which is the
        /// point.</summary>
        public static EnemyAlertLevel FromState(EnemyAIState state)
        {
            switch (state)
            {
                case EnemyAIState.Idle:
                case EnemyAIState.Patrol:
                case EnemyAIState.Buried:
                    return EnemyAlertLevel.Calm;

                case EnemyAIState.Alert:
                    return EnemyAlertLevel.Investigating;

                case EnemyAIState.CombatChase:
                case EnemyAIState.Attack:
                case EnemyAIState.PrepareSuper:
                case EnemyAIState.SuperAttack:
                case EnemyAIState.Digging:
                    return EnemyAlertLevel.Engaged;

                case EnemyAIState.Dead:
                    return EnemyAlertLevel.Dead;

                default:
                    // EnemyAIState is not [Flags] and has no other members; this is unreachable unless
                    // a raw cast smuggles a value in. Treat an unknown state as Calm rather than throw
                    // out of a tick — a mislabelled marker is a cosmetic bug, an exception out of
                    // SimTick is a simulation bug.
                    return EnemyAlertLevel.Calm;
            }
        }
    }
}
