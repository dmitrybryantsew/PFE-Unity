using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The magic-wall family — a port of AS3 <c>UnitMWall</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickMagicWall</c> it replaced: fractional self-decay accumulated at 0.2 hp per tick and
    /// reported in whole points, so the wall exterminates itself on the same tick the oracle's
    /// does.
    /// </summary>
    public sealed class MagicWallModule : TrapKindModuleBase
    {
        public MagicWallModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.MagicWall;

        public override void Tick(int tickIndex)
        {
            // UnitMWall.as: hp -= 0.2 per tick; exterminate at 0
            float accumulator = Host.WallDecay + 0.2f;
            if (accumulator >= 1f)
            {
                int dmg = (int)accumulator;
                accumulator -= dmg;
                Host.ReportDamage(PendingDamage.Direct(
                    DamageContext.Contact(dmg, DamageType.PhysicalMelee),
                    Host.Controller,
                    Host.Position));
            }

            Host.WallDecay = accumulator;
        }
    }
}
