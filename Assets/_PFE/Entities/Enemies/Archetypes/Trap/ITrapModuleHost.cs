using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The surface a <see cref="ITrapKindModule"/> reads and commands its unit through — thread K's
    /// seam between the fused per-kind behaviors and the <see cref="TrapBrain"/> that owns the Unity
    /// object. The module holds the per-kind <b>decisions and state</b>; the brain keeps the
    /// <b>lifecycle, perception cadence and Unity effects</b>, and exposes exactly this bounded
    /// surface so the module never needs the brain's protected members.
    ///
    /// <para><b>Why an interface and not the brain itself.</b> A module that takes <see cref="TrapBrain"/>
    /// drags the whole MonoBehaviour surface into every kind (the 40-subclass problem one floor down),
    /// and a fixture that wants to drive one kind's logic has to build a GameObject to do it. The
    /// interface is the honest contract: <see cref="PFE.Tests.Editor.Entities.Enemies.TrapKindModuleTests"/>
    /// implements it with a plain fake and ticks the damager, the bear trap and the transmitter in
    /// complete isolation.</para>
    /// </summary>
    public interface ITrapModuleHost
    {
        /// <summary>The unit this module drives. Non-null whenever the module is ticking — the brain
        /// gates dispatch on it — but host implementations still null-guard every effect.</summary>
        UnitController Controller { get; }

        /// <summary>The shared situational data — the ONLY writer is <see cref="EnemySensors"/>, and
        /// modules read the same fields the fused methods used to.</summary>
        EnemyBlackboard Blackboard { get; }

        /// <summary>The shared perception engine — modules retune cone/vision flags the way the fused
        /// methods did.</summary>
        EnemySensors Sensors { get; }

        /// <summary>The equipped turret mount, or null when this unit is not a mounted turret — the
        /// host performs the <c>TurretController</c> cast so the module never references a controller
        /// subtype it is not.</summary>
        EnemyWeaponMount TurretMount { get; }

        /// <summary>The controller's facing, falling back to the blackboard seed before a controller
        /// exists.</summary>
        int FacingDirection { get; }

        /// <summary>The unit's world position — what the fused methods read as <c>transform.position</c>.</summary>
        Vector3 Position { get; }

        /// <summary>The GameObject name, for warning messages that name their unit.</summary>
        string UnitName { get; }

        /// <summary>Whether the sensors ran a look this tick — set by the brain's cadence gate, read
        /// by the turret ladder's perception promotions.</summary>
        bool LookedThisTick { get; }

        /// <summary>Whether the unit has been switched off by a hacked terminal.</summary>
        bool Disabled { get; }

        /// <summary>The definition's range — the damager's and transmitter's answer to
        /// "in attack range".</summary>
        float Range { get; }

        /// <summary>The definition's damage — what the direct-report kinds deal.</summary>
        float Damage { get; }

        /// <summary>The bear-trap / trigger latch — written once, on spring, exactly as the fused
        /// methods wrote <c>_isArmed</c>.</summary>
        bool Armed { get; set; }

        /// <summary>The magic wall's fractional-decay accumulator — the fused methods' private
        /// <c>_wallDecayAccumulator</c>, shared only because it predates the split; it belongs to the
        /// wall the way the latch belongs to the trap.</summary>
        float WallDecay { get; set; }

        /// <summary>The shared per-unit fire cooldown — decremented once per tick by the brain (before
        /// dispatch, as the fused SimTick did) and consumed by the damager and the mount-less turret
        /// fallback.</summary>
        int FireCooldown { get; set; }

        /// <summary>The brain's <c>ApplyFacing</c> — writes both the controller and the blackboard,
        /// because a facing write that reaches only one of the two leaves the sensors reading the
        /// pre-placement side (the same "written but never read at the right time" shape this
        /// project keeps finding).</summary>
        void ApplyFacing(int direction);

        /// <summary>Stop the unit's movement — emplacements never locomote, and the fused SimTick
        /// asserted it before dispatch.</summary>
        void StopMovement();

        /// <summary>The faction alarm shout — the trigger's 1200, the bomb's 1500, the turret's 750.</summary>
        void Budilo(float radius = NoiseMath.DefaultAlarmRadius);

        /// <summary>The controller's visibility flag — the damager's wake arm.</summary>
        void SetVisible(bool visible);

        /// <summary>Report a built <see cref="PendingDamage"/> through the unit's damage system —
        /// what the fused methods spelled as <c>_controller.DamageSystem?.Report(pending)</c>.</summary>
        void ReportDamage(PendingDamage pending);

        /// <summary>The direct-hit fallback the fused methods reached through
        /// <see cref="EnemyBrain"/>'s abstract attack action.</summary>
        void ExecuteAttackAction();

        /// <summary>The point-blank contact attack — the turret's <c>attKorp(celUnit, 1)</c>.</summary>
        void TryContactAttack(UnitController target, float damageScale);

        /// <summary>The satchel-charge blast — stays on the brain because it is Unity-bound
        /// (tile sweep, <c>Physics2D.OverlapCircleAll</c>, particle/sound emission); the damager
        /// module only decides WHEN.</summary>
        void DetonateSatchelCharge();

        /// <summary>Log a warning naming this unit.</summary>
        void Warn(string message);
    }
}
