namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The one place that maps a <see cref="TrapKind"/> to its module — the composition root of the
    /// split. <see cref="TrapBrain"/> calls this when the resolved kind changes; nothing else
    /// constructs modules.
    /// </summary>
    public static class TrapKindModules
    {
        public static ITrapKindModule Create(TrapKind kind, ITrapModuleHost host)
        {
            switch (kind)
            {
                case TrapKind.Turret:
                    return new TurretTrapModule(host);
                case TrapKind.BearTrap:
                    return new BearTrapModule(host);
                case TrapKind.Trigger:
                    return new TriggerTrapModule(host);
                case TrapKind.Damager:
                    return new DamagerTrapModule(host);
                case TrapKind.MagicWall:
                    return new MagicWallModule(host);
                case TrapKind.Transmitter:
                    return new TransmitterTrapModule(host);
                case TrapKind.Destructible:
                default:
                    // Destructible emplacements have no control() behavior in the oracle — the fused
                    // switch's empty arm. Unknown values land here rather than throw: a bad kind string
                    // is a content bug that reads as "inert prop", which is a safe failure.
                    return new DestructibleTrapModule(host);
            }
        }
    }
}
