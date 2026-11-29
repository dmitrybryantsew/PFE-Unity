namespace PFE.Sim.Units
{
    /// <summary>
    /// The Unity-bound half of the corpse dissolve — the effect surface
    /// <see cref="CorpseDissolvePass"/> commands. The pass owns the <b>decision</b> (advance the
    /// frame counter, which frame to draw, when the body is gone); the implementer owns the
    /// <b>effects</b> (the renderer/material writes, the particle spray, the removal teardown),
    /// because those are the only pieces that touch Unity objects.
    ///
    /// <para><b>Why this seam exists — the unit-step pipeline (thread J, Phase 4).</b> The dissolve
    /// used to be one method on <c>UnitController</c>, sim arithmetic interleaved with material
    /// writes. The pass split isolates the arithmetic into a pure static so the day a
    /// <c>UnitStepSystem</c> sweeps the dense <see cref="UnitWorld"/> slots, this interface is the
    /// only per-unit thing the sweep needs — an ECS or Burst job can sit behind it exactly as a
    /// <c>MonoBehaviour</c> does today. The implementer is looked up per unit by the caller; the
    /// pass itself never holds a reference.</para>
    ///
    /// <para><b>Why <see cref="Mass"/> is here.</b> AS3's per-frame emit gate is
    /// <c>massa &gt;= 0.25 || random() &lt; massa * 4</c> (<c>Desintegr.as:122</c>) — the rule is pure,
    /// but its input is unit state the pass does not own.</para>
    /// </summary>
    public interface ICorpseDissolveEffects
    {
        /// <summary>AS3 <c>massa</c> — the body's mass, already divided by 50; the emit gate's input.</summary>
        float Mass { get; }

        /// <summary>Push one frame of the dissolve onto the body's renderer — the tint, the erosion
        /// threshold and the glow (<c>Desintegr.as:112-135</c>).</summary>
        void ApplyDissolveFrame(int frame);

        /// <summary>The erosion frame's particle spray — <c>Emitter.emit(burnPart, …)</c>
        /// (<c>Desintegr.as:122-128</c>).</summary>
        void EmitDissolveParticles();

        /// <summary>Take the body out of the world — <c>exterminate()</c>, optionally preceded by the
        /// <c>expl()</c> blood burst (<c>Unit.as:4411-4448</c>). The dissolve path passes
        /// <c>false</c>: its removal is bare.</summary>
        void ExterminateCorpse(bool bloodBurst);
    }
}
