namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The phoenix family — a port of AS3 <c>UnitPhoenix</c>, extracted from the fused
    /// <see cref="FlyerBrain"/> switch (thread K). The parked bird's <c>control()</c> watches for its
    /// own fall (<c>UnitPhoenix.as:145-161</c>) and latches the taming quest when the player targets
    /// it.
    /// </summary>
    public sealed class PhoenixFlyerModule : FlyerKindModuleBase
    {
        int _fallTicks;
        bool _questOk;

        public PhoenixFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Phoenix;

        public int FallTicks => _fallTicks;

        public bool QuestOk => _questOk;

        public override void Tick(int tickIndex)
        {
            Host.StopMovement();

            if (!Host.IsGrounded)
            {
                _fallTicks++;
            }

            if (FlyerControlMath.PhoenixHasFallen(_fallTicks, Host.VelocityXPixelsPerFrame))
            {
                Host.KillPhoenix();
                return;
            }

            if (!_questOk && Host.IsPhoenixInteractTargeted)
            {
                _questOk = true;
                Host.BeginPhoenixQuest();
            }
        }

        public override void OnSetNull(bool full)
        {
            if (full) _fallTicks = 0;
        }

        public override void OnAlarm(float sourceX, float sourceY)
        {
        }
    }
}
