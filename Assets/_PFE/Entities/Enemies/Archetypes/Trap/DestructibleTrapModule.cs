namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The destructible-emplacement family — a port of AS3 <c>UnitDestr</c>, extracted from the
    /// fused <see cref="TrapBrain"/> switch (thread K). The oracle's <c>UnitDestr</c> has no
    /// <c>control()</c> behavior at all: it exists to be shot. Every hook is the base no-op, which
    /// is the fused switch's empty arm, now named.
    /// </summary>
    public sealed class DestructibleTrapModule : TrapKindModuleBase
    {
        public DestructibleTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Destructible;
    }
}
