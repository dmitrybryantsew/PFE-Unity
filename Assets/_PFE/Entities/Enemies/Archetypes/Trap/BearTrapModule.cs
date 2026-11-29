using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The bear-trap family — a port of AS3 <c>UnitTrap</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickBearTrap</c> it replaced: one shot, sprung by proximity, and the latch lives on the
    /// host because the trigger family shares it.
    /// </summary>
    public sealed class BearTrapModule : TrapKindModuleBase
    {
        public BearTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.BearTrap;

        public override void Tick(int tickIndex)
        {
            if (!Host.Armed) return;

            // UnitTrap.as: proximity overlap -> damage(35, D_INSIDE) once
            EnemyBlackboard blackboard = Host.Blackboard;
            if (blackboard.TargetUnit != null && blackboard.TargetDistance <= 30f)
            {
                Host.Armed = false; // Sprung
                Host.ReportDamage(PendingDamage.Direct(
                    DamageContext.Contact(35f, DamageType.PhysicalMelee),
                    blackboard.TargetUnit,
                    Host.Position));
            }
        }
    }
}
