namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The one place that constructs the <see cref="ArmedShooterBrain"/> collaborators — the
    /// composition root of thread K's split. <see cref="ArmedShooterBrain.SyncModules"/> calls
    /// these; nothing else constructs the modules, so the seam the wiring lint pins
    /// (<c>ArmedShooterModuleWiringLintTests</c>) has exactly one site to guard.
    ///
    /// <para>Unlike <see cref="FlyerKindModules"/> there is no kind dispatch: every armed shooter
    /// runs the same two concerns, so the factory's job is not selection but singularity — one
    /// construction site per collaborator, which is what keeps a second, divergent weapon rule from
    /// growing beside the first.</para>
    /// </summary>
    public static class ArmedShooterModules
    {
        public static IArmedShooterWeaponModule CreateWeapon(IArmedShooterModuleHost host)
        {
            return new ArmedShooterWeaponModule(host);
        }

        public static IArmedShooterLocomotionModule CreateLocomotion(IArmedShooterModuleHost host)
        {
            return new ArmedShooterLocomotionModule(host);
        }
    }
}
