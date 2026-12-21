using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.Systems.Weapons;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// One trap family's <b>decisions and state</b>, extracted from the fused <see cref="TrapBrain"/>
    /// switch — thread K's "uber-brain" split. The oracle ships <c>UnitTurret</c>, <c>UnitTrap</c>,
    /// <c>UnitTrigger</c>, <c>UnitDamager</c>, <c>UnitMWall</c> and <c>UnitTransmitter</c> as six
    /// separate classes; the port fused them behind one <c>TrapKind</c> switch, and this interface is
    /// the composition seam that gives each family its own file, state and test surface back without
    /// changing what any of them does.
    ///
    /// <para><b>What stays on the brain, and why.</b> Lifecycle (<c>Awake</c>/<c>Initialize</c>),
    /// the freeze and disabled gates, the ten-tick perception cadence, the shared cooldown decrement
    /// and the <c>TickWeapons</c> tail — those are per-UNIT concerns the oracle shares across all
    /// emplacements. The module is the per-KIND half: it is stateless about Unity timing and owns
    /// only the fields its family's oracle class owned.</para>
    /// </summary>
    public interface ITrapKindModule
    {
        /// <summary>The family this module implements — the factory dispatches on it.</summary>
        TrapKind Kind { get; }

        /// <summary>The fused <c>ApplyDefinitionTuning</c> half that reads this family's fields off
        /// the definition (the damager's <c>&lt;un tip&gt;</c> is the only one today).</summary>
        void ApplyDefinitionTuning(UnitDefinition def);

        /// <summary>The fused <c>OnPlacementApplied</c> half that reads the placed node (the turret's
        /// sweep table and aim, the charge's initial visibility).</summary>
        void OnPlacementApplied(UnitInstance placement);

        /// <summary>The fused <c>Disabled</c>-setter half (the turret ladder's dark-lamp reset).</summary>
        void OnDisabled();

        /// <summary>
        /// <c>UnitTurret.hack(mode)</c>'s ladder half — <c>:385-414</c>: mode 0 resets to dormant,
        /// mode 1 resets to Watch with the target dropped. Other families ignore it.
        /// </summary>
        void OnHacked(int mode);

        /// <summary>The fused <c>OnDamaged</c> half (the turret's straight-to-alarm promotion).</summary>
        void OnDamaged();

        /// <summary>The fused <c>TickXxx</c> body — runs after perception, before weapons.</summary>
        void Tick(int tickIndex);

        /// <summary>
        /// Advance this family's timeline-driven visual by one 30 Hz display frame. Runs on every
        /// sim tick even when the freeze or disabled gate suppresses <see cref="Tick"/>, because
        /// AS3's <c>animate()</c> sits outside <c>control()</c> (<c>Unit.as:1806-1840</c>). Only the
        /// bear trap overrides this today: its <c>vismtrap</c> MovieClip playhead is a timeline, not
        /// a blit animation row.
        /// </summary>
        void TickVisual();

        /// <summary>The fused <see cref="TrapBrain.IsTargetInAttackRange"/> body for this family —
        /// the turret's reach IS its sight; everyone else uses <see cref="ITrapModuleHost.Range"/>.</summary>
        bool IsTargetInAttackRange();

        /// <summary>The turret's lamp frame — the only family whose frame is not the generic brain
        /// state. <c>false</c> for everyone else.</summary>
        bool TryGetLampStateIndex(out int lampStateIndex);

        /// <summary>Hand the equipped weapon its sweep and elevation limits (turret only).</summary>
        void ApplySweepToWeapon(EnemyWeaponMount mount);

        /// <summary>The fused <c>ActivateDamager</c> arm — what a room script's <c>act="dam"</c>
        /// reaches. Only the damager understands it; every other family returns <c>false</c>.</summary>
        bool TryActivate();

        /// <summary>
        /// AS3 <c>UnitTurret.command("shoot")</c> → <c>currentWeapon.attack()</c>
        /// (<c>UnitTurret.as:470-473</c>) — <b>pull the trigger once, this tick, regardless of what the
        /// AI wants.</b>
        ///
        /// <para><b>Why it is not <c>TryActivate</c>.</b> They are the same <i>shape</i> (a script verb a
        /// single family understands) but different verbs and different families: <c>dam</c> is the
        /// damager's fuse and <c>shoot</c> is the turret's trigger, and a turret told <c>dam</c> must
        /// still do nothing — which is exactly the gate <c>TrapController.Command</c> applies.</para>
        ///
        /// <para><b>Only the turret returns <c>true</c>.</b> <c>UnitTrap</c>, <c>UnitTrigger</c>,
        /// <c>UnitDamager</c>, <c>UnitMWall</c> and <c>UnitTransmitter</c> have no <c>shoot</c> branch at
        /// all, so a script addressing one of them is a content error and must fall through to the
        /// ordinary "no such verb" path rather than silently firing something.</para>
        /// </summary>
        bool TryShoot();
    }

    /// <summary>
    /// No-op defaults for every hook a small family does not use, plus the shared host reference.
    /// <b>The defaults are the old fused behavior:</b> a family that never overrode
    /// <c>IsTargetInAttackRange</c> answered "target within <c>_range</c>", and no family but the
    /// damager understood activation — so that is what the base returns.
    /// </summary>
    public abstract class TrapKindModuleBase : ITrapKindModule
    {
        protected readonly ITrapModuleHost Host;

        protected TrapKindModuleBase(ITrapModuleHost host)
        {
            Host = host;
        }

        public abstract TrapKind Kind { get; }

        public virtual void ApplyDefinitionTuning(UnitDefinition def) { }

        public virtual void OnPlacementApplied(UnitInstance placement) { }

        public virtual void OnDisabled() { }

        public virtual void OnHacked(int mode) { }

        public virtual void OnDamaged() { }

        public virtual void Tick(int tickIndex) { }

        public virtual void TickVisual() { }

        /// <summary>The fused default: <c>_blackboard.TargetDistance &lt;= _range</c>.</summary>
        public virtual bool IsTargetInAttackRange()
        {
            return Host.Blackboard.TargetDistance <= Host.Range;
        }

        public virtual bool TryGetLampStateIndex(out int lampStateIndex)
        {
            lampStateIndex = 0;
            return false;
        }

        public virtual void ApplySweepToWeapon(EnemyWeaponMount mount) { }

        public virtual bool TryActivate() => false;

        public virtual bool TryShoot() => false;
    }
}
