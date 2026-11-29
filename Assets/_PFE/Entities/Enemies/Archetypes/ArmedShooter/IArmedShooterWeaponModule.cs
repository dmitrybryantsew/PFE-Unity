namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The weapon-engagement collaborator of <see cref="ArmedShooterBrain"/> — everything AS3
    /// <c>UnitRaider.attack()</c> (<c>UnitRaider.as:1483-1553</c>) and the per-frame
    /// <c>currentWeapon.rot</c> write (<c>:663-667</c>) did, extracted from the fused brain by
    /// thread K. One implementation per brain (<see cref="ArmedShooterWeaponModule"/>); the brain
    /// dispatches to it at the three seams the oracle's frame had: the top-of-tick trigger release,
    /// the post-state-machine aim, and the <c>TickWeapons</c> secondary countdown.
    ///
    /// <para><b>What the module owns.</b> The trigger latches (<c>_weaponTriggerHeld</c>,
    /// <c>_secondaryTimer</c>, <c>_secondaryFiring</c>) and every attack variant — contact, melee
    /// swing, ranged burst, thrown — plus the per-<c>attackerType</c> range test. What it never
    /// owns: the family ladder (the brain's state bodies decide WHEN an attack is legal; the module
    /// decides WHAT the held weapon does), and the burst counters the brain's freeze block
    /// decrements (<c>_aiAttackT</c>, behind <see cref="IArmedShooterModuleHost.BurstTimer"/>).</para>
    /// </summary>
    public interface IArmedShooterWeaponModule
    {
        /// <summary>
        /// The top-of-tick release — AS3's frame starting with the trigger up. Pushes
        /// <c>SetFiring(false)</c> to the primary mount and releases last tick's secondary, so a
        /// unit that stops attacking does not keep firing while it walks away. Runs outside the
        /// freeze guard on purpose: a frozen shooter must stop firing.
        /// </summary>
        void ReleaseTriggers();

        /// <summary>
        /// Point the held weapon at the unit's goal on every tick — AS3
        /// <c>UnitRaider.control()</c> <c>:663-667</c>. Runs after the state machine so the barrel
        /// tracks this tick's goal, not last tick's.
        /// </summary>
        void TickAim();

        /// <summary>
        /// The <c>TickWeapons</c> seam — decide this tick's secondary trigger BEFORE the mounts are
        /// advanced, then let the base advance them. AS3's <c>t_gren</c> tail
        /// (<c>UnitMerc.as:88-95</c>, <c>UnitEncl.as:103-114</c>, <c>UnitRanger.as:69-81</c>).
        /// </summary>
        void TickSecondary();

        /// <summary>
        /// AS3 <c>UnitRaider.attack()</c> — the contact arm, then the per-<c>attackerType</c>
        /// weapon arm. Called by the brain's combat states when the range test passes.
        /// </summary>
        void ExecuteAttack();

        /// <summary>
        /// The per-<c>attackerType</c> range test — melee's <c>|celDX| &lt; 120 &amp;&amp; |celDY|
        /// &lt; rapid*8</c>, contact/thrown's 200 px window, ranged's <c>aiDist</c> + line of sight.
        /// </summary>
        bool IsTargetInAttackRange();
    }
}
