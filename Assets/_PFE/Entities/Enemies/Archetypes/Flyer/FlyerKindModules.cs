namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The one place that maps a <see cref="FlyerKind"/> to its module — the composition root of the
    /// split. <see cref="FlyerBrain"/> calls this when the resolved kind changes; nothing else
    /// constructs modules.
    /// </summary>
    public static class FlyerKindModules
    {
        public static IFlyerKindModule Create(FlyerKind kind, IFlyerModuleHost host)
        {
            switch (kind)
            {
                case FlyerKind.Bloat:
                    return new BloatFlyerModule(host);
                case FlyerKind.Bat:
                    return new BatFlyerModule(host);
                case FlyerKind.Emitter:
                    return new EmitterFlyerModule(host);
                case FlyerKind.Phoenix:
                default:
                    // The phoenix is a tamed prop: `UnitPhoenix.control()` only watches for its own
                    // fall (`UnitPhoenix.as:145-161`), which is blocked on the taming system — standing
                    // still is the honest failure. Unknown values land here rather than throw: a bad
                    // kind is a content bug that reads as "inert prop", which is a safe failure.
                    return new PhoenixFlyerModule(host);
            }
        }
    }
}
