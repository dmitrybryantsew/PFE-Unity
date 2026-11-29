using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The transmitter family — a port of AS3 <c>UnitTransmitter</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickTransmitter</c> it replaced: a 30-tick acid pulse whose damage falls off linearly
    /// toward the oracle's 400 px <c>distdam</c>.
    /// </summary>
    public sealed class TransmitterTrapModule : TrapKindModuleBase
    {
        public TransmitterTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Transmitter;

        public override void Tick(int tickIndex)
        {
            // UnitTransmitter.as: damage every 30 ticks within radius
            EnemyBlackboard blackboard = Host.Blackboard;
            if (tickIndex % 30 == 1 && blackboard.TargetUnit != null)
            {
                float dist = blackboard.TargetDistance;
                if (dist <= 400f) // distdam 400
                {
                    float factor = 1f - (dist / 400f);
                    float dmg = Mathf.Max(1f, Host.Damage * factor);
                    Host.ReportDamage(PendingDamage.Direct(
                        DamageContext.Contact(dmg, DamageType.Acid),
                        blackboard.TargetUnit,
                        Host.Position));
                }
            }
        }
    }
}
