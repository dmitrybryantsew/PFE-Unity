using System.Collections.Generic;
using PFE.Entities.Units;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The nest family — a port of AS3 <c>UnitBloatEmitter</c>, extracted from the fused
    /// <see cref="FlyerBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>EmitterControl</c>/<c>PruneChildren</c> methods it replaced; the spawn itself stays on the
    /// brain (<see cref="IFlyerModuleHost.EmitChild"/>, the Unity-bound <c>FlyerSpawner.Spawn</c> plus
    /// the difficulty variant roll) and the module owns the countdown and the child list.
    ///
    /// <para><b>Why the module owns <c>emit_t</c> and <c>kolChild</c>.</b> Both are
    /// <c>UnitBloatEmitter</c>'s fields and no other family's — the bloat and the bat never emit.
    /// Keeping them here is what lets the offline fixtures drive the same object the brain does
    /// without constructing a GameObject. The probe's <c>aiTCh</c>/<c>aiState</c> writes go through
    /// the shared ladder on the host, the way the fused body wrote the brain's fields.</para>
    /// </summary>
    public sealed class EmitterFlyerModule : FlyerKindModuleBase
    {
        /// <summary>AS3 <c>emit_t</c> — the nest's emit countdown (<c>UnitBloatEmitter.as:10</c>).</summary>
        int _emitTimer;

        /// <summary>
        /// The nest's live children — AS3 <c>kolChild</c>, which is incremented by <c>emit(true)</c>
        /// (<c>UnitBloatEmitter.as:82</c>) and decremented by the child's own death
        /// (<c>Unit.as:4384-4387</c>). Pruned by liveness rather than by a callback, because the port has
        /// no per-child hook and a dead <c>UnitController</c> is the same information.
        /// </summary>
        readonly List<UnitController> _children = new List<UnitController>();

        public EmitterFlyerModule(IFlyerModuleHost host) : base(host) { }

        public override FlyerKind Kind => FlyerKind.Emitter;

        // ── UnitBloatEmitter.control() (UnitBloatEmitter.as:111-146) ──────────────────────────────

        public override void Tick(int tickIndex)
        {
            // `if(aiTCh > 0) --aiTCh; if(enemyAct > 1 && aiTCh == 0) { aiTCh = 10; aiState = findCel() ? 2 : 1; }`
            if (Host.DecisionTimer == 0 && Host.RunsCadence)
            {
                Host.DecisionTimer = FlyerControlMath.EmitterProbeTicks;
                Host.FamilyState = Host.Blackboard.TargetUnit != null ? 2 : 1;
            }

            PruneChildren();

            if (_emitTimer > 0)
            {
                _emitTimer--;
            }
            else if (FlyerControlMath.EmitterShouldEmit(_emitTimer, Host.FamilyState, _children.Count))
            {
                // `this.emit(true); this.emit_t = 100;` — the emit is NOT gated on `enemyAct`; only the
                // probe above is. A frozen nest never reaches here anyway (the brain's SimTick gates).
                UnitController child = Host.EmitChild();
                if (child != null)
                {
                    _children.Add(child);
                }

                _emitTimer = FlyerControlMath.EmitterEmitTicks;
            }

            if (Host.IsActive && Host.Blackboard.TargetUnit != null)
            {
                Host.TryContactAttack(Host.Blackboard.TargetUnit, 1f);
            }
        }

        public override int ChildCount => _children.Count;

        void PruneChildren()
        {
            for (int i = _children.Count - 1; i >= 0; i--)
            {
                UnitController child = _children[i];
                if (child == null || !child.IsAlive)
                {
                    _children.RemoveAt(i);
                }
            }
        }
    }
}
