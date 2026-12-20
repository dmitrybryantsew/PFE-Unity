namespace PFE.Systems.Interaction
{
    /// <summary>
    /// An <see cref="IInteractable"/> that can <b>name itself</b> for the world-anchored interaction
    /// prompt — the port's <c>celObj.nazv</c> (<c>GUI.as:1286-1299</c>).
    ///
    /// <para><b>Why a separate, additive interface.</b> <see cref="IInteractable"/> is deliberately
    /// minimal (an action text, a reach test, and the act itself) and adding a member to it would break
    /// every implementor and every test double at the point of declaration — the same reason
    /// <see cref="IHoldInteractable"/> is derived rather than folded in. A name is also genuinely
    /// optional: a thing can be interactable and anonymous, and the prompt then shows only the action
    /// text.</para>
    ///
    /// <para><b>What "the name" means.</b> AS3 reads <c>celObj.nazv</c> — the object's display name
    /// resolved through the localisation document by its constructor (<c>Box.as:256-376</c>,
    /// <c>CheckPoint.as:50</c>, <c>Unit.as:999</c>, <c>Mine.as:109</c>), with placement overrides where
    /// the Oracle honours them. The port resolves the same values at runtime through
    /// <c>MapObjectNameResolver</c> and <c>PipTextTable</c>, falling back to a raw key only where the
    /// Oracle itself would.</para>
    /// </summary>
    public interface IInteractableName
    {
        /// <summary>The name to float over the object. May be empty; the prompt then shows only the action text.</summary>
        string DisplayName { get; }
    }
}
