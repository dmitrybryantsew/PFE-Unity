using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// Controller for climber units (AS3 <c>fe/unit/UnitAnt.as</c>). Every ant id routes here; the
    /// family's wall-climb behaviour lives on <see cref="ClimberBrain"/>.
    /// </summary>
    [RequireComponent(typeof(ClimberBrain))]
    public class ClimberController : EnemyController
    {
        public const string ControllerId = "UnitAnt";
        public const string ControllerAlias = "ant";

        public new ClimberBrain Brain => _brain as ClimberBrain;

        protected override void Awake()
        {
            base.Awake();
            if (_brain == null)
            {
                _brain = GetComponent<ClimberBrain>();
            }
        }
    }

    /// <summary>
    /// The ant nest — AS3 routes <c>eant</c> through <see cref="FlyerKind.Emitter"/>; in the oracle
    /// <c>UnitBloatEmitter</c>'s constructor handles <c>id == "eant"</c> itself (ant art and
    /// <c>emitId = "ant"</c>, <c>UnitBloatEmitter.as:23-27</c>). This controller derives from
    /// <see cref="FlyerController"/> so the nest shares the flyer family's death children, death VFX
    /// and fixed-unit guards; the brain resolves the kind from the unit id (<c>eant</c> →
    /// <see cref="FlyerKind.Emitter"/>).
    /// </summary>
    [RequireComponent(typeof(FlyerBrain))]
    public class AntEmitterController : FlyerController
    {
        public const string ControllerId = "UnitAntEmitter";
        public const string ControllerAlias = "eant";

        protected override void Awake()
        {
            base.Awake();
            if (TryGetComponent(out FlyerBrain fb))
            {
                fb.Kind = FlyerKind.Emitter;
            }
        }
    }
}
