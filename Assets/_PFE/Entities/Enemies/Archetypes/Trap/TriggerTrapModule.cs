using PFE.Entities.Enemies;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The trigger family — a port of AS3 <c>UnitTrigger</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickTrigger</c> it replaced: a one-shot plate that raises a 1200-radius alarm.
    /// </summary>
    public sealed class TriggerTrapModule : TrapKindModuleBase
    {
        public TriggerTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Trigger;

        public override void Tick(int tickIndex)
        {
            if (!Host.Armed) return;

            if (Host.Blackboard.TargetUnit != null && Host.Blackboard.TargetDistance <= 50f)
            {
                Host.Armed = false; // One-shot latch
                Host.Budilo(1200f);
            }
        }
    }
}
