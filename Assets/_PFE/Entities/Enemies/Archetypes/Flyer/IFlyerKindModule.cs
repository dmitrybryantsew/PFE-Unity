namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// One flyer family's <b>decisions and state</b>, extracted from the fused <see cref="FlyerBrain"/>
    /// switch — thread K's "uber-brain" split, the same composition seam <c>ITrapKindModule</c> gave
    /// the trap family. The oracle ships <c>UnitBloat</c>, <c>UnitBat</c>, <c>UnitPhoenix</c> and
    /// <c>UnitBloatEmitter</c> as four separate classes; the port fused them behind one
    /// <see cref="FlyerKind"/> switch, and this interface gives each family its own file, state and
    /// test surface back without changing what any of them does.
    ///
    /// <para><b>What stays on the brain, and why.</b> Lifecycle (<c>Awake</c>/<c>Initialize</c>),
    /// the freeze gate, the <c>aiTCh</c> cadence decrement, the shared flight step (<c>Fly</c>/
    /// <c>ApplyStep</c>), the port-state mapping for the F3 panel, the spawn effects (<c>EmitOne</c>,
    /// <c>EmitOnDeath</c>, <c>SpawnDeathChildren</c>) and the animation resolver — those are per-UNIT
    /// concerns the oracle shares across the family. The module is the per-KIND half: the fused
    /// <c>BloatControl</c>/<c>BatControl</c>/<c>EmitterControl</c> bodies, owning only the fields its
    /// family's oracle class owned.</para>
    /// </summary>
    public interface IFlyerKindModule
    {
        /// <summary>The family this module implements — the factory dispatches on it.</summary>
        FlyerKind Kind { get; }

        /// <summary>The fused <c>Control(tickIndex)</c> body — runs after perception, under the
        /// brain's freeze/alive gates.</summary>
        void Tick(int tickIndex);

        /// <summary>The fused <see cref="FlyerBrain.IsTargetInAttackRange"/> body for this family —
        /// the bat's stall range, the bloat's attack range.</summary>
        bool IsTargetInAttackRange();

        /// <summary>The fused <see cref="FlyerBrain.ExecuteAttackAction"/> body for this family.
        /// Unreachable while <c>StopsToAttack</c> is false; kept so a future change cannot silently
        /// produce a second, different attack rule.</summary>
        void ExecuteAttackAction();

        /// <summary>Live spawned children — AS3 <c>kolChild</c>. The nest only; everyone else 0.</summary>
        int ChildCount { get; }

        /// <summary>AS3 <c>otbros</c> — a knockback releases the bloat's <c>gryz</c> latch.</summary>
        void OnKnockback();

        /// <summary>
        /// AS3 <c>alarma(sourceX, sourceY)</c> — a disturbance alerts this family (the bat's override
        /// raises its awareness and shouts within 250 px, <c>UnitBat.as:105-114</c>).
        /// </summary>
        void OnAlarm(float sourceX, float sourceY);

        /// <summary>AS3 <c>Unit.setNull(true)</c> — clear per-family transient state on reset.</summary>
        void OnSetNull(bool full);
    }

    /// <summary>
    /// No-op defaults for every hook a family does not use, plus the shared host reference.
    /// <b>The defaults are the old fused behavior:</b> the phoenix (and any unknown kind) answered
    /// "not in range", attacked never and had no children — so that is what the base returns.
    /// </summary>
    public abstract class FlyerKindModuleBase : IFlyerKindModule
    {
        protected readonly IFlyerModuleHost Host;

        protected FlyerKindModuleBase(IFlyerModuleHost host)
        {
            Host = host;
        }

        public abstract FlyerKind Kind { get; }

        public virtual void Tick(int tickIndex) { }

        public virtual bool IsTargetInAttackRange() => false;

        public virtual void ExecuteAttackAction() { }

        public virtual int ChildCount => 0;

        public virtual void OnKnockback() { }

        public virtual void OnAlarm(float sourceX, float sourceY) { }

        public virtual void OnSetNull(bool full) { }
    }
}
