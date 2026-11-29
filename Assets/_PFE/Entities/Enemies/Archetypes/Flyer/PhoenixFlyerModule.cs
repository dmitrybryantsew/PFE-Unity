namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The phoenix family — a port of AS3 <c>UnitPhoenix</c>, extracted from the fused
    /// <see cref="FlyerBrain"/> switch (thread K). The oracle's <c>UnitPhoenix.control()</c> only
    /// watches for its own fall (<c>UnitPhoenix.as:145-161</c>), which is blocked on the taming
    /// system — see the family guide's §11 — so the faithful body is <see cref="IFlyerModuleHost.StopMovement"/>
    /// and nothing else. The factory's default arm: an unknown kind is a content bug that reads as
    /// "inert prop", which is a safe failure.
    /// </summary>
    public sealed class PhoenixFlyerModule : FlyerKindModuleBase
    {
        public PhoenixFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Phoenix;

        public override void Tick(int tickIndex)
        {
            Host.StopMovement();
        }
    }
}
