using PFE.Systems.Combat;

namespace PFE.Sim.Units
{
    /// <summary>
    /// The corpse-dissolve pass of the unit-step pipeline (thread J, Phase 4) — the pure C# core
    /// of AS3's <c>Unit.step</c> dissolve block (<c>Unit.as:1836-1843</c>:
    /// <c>if(burn == null) animate(); else { burn.step(); if(burn.vse) exterminate(); }</c>),
    /// extracted from <c>UnitController.TickCorpse</c> so the arithmetic is offline-testable and
    /// the Unity effects sit behind <see cref="ICorpseDissolveEffects"/>.
    ///
    /// <para><b>Ordering is the contract.</b> The caller (<c>UnitController.TickCorpse</c>, from
    /// both the motor-less step and the motor's step) invokes this exactly where the fused method
    /// sat: after <c>TickEffects</c>, before the noise/move blocks. Keeping the call position is
    /// what preserves the same-tick burn→dissolve chain — a system at a different SimLoop bucket
    /// would see a fresh dissolve one tick late and shift every frame count by one.</para>
    ///
    /// <para><b>ECS/Burst readiness, stated once.</b> Everything here is a static over value types —
    /// no instance state, no captured references, no <c>UnityEngine</c> import. The random draw
    /// arrives as an argument (the oracle's <c>||</c> short-circuit consumes it only when the mass
    /// gate fails — see <see cref="PFE.Systems.Combat.DesintegrRules.ShouldEmit"/>), so a Burst job
    /// can pass a seeded stream value without touching <c>UnityEngine.Random</c>.</para>
    /// </summary>
    public static class CorpseDissolvePass
    {
        /// <summary>Whether the record needs the pass this tick — only a dissolving body burns
        /// (<c>burn != null</c>); a plain corpse or a removed one is inert.</summary>
        public static bool NeedsTick(CorpseState state) => state == CorpseState.Dissolving;

        /// <summary>Accumulate one step's worth of dissolve time — <c>burn.step()</c> at the sim
        /// clock's rate, so a 60 Hz build taking two half-steps advances the same canonical time,
        /// not two frames.</summary>
        public static float Advance(float frames, float stepScale) => frames + stepScale;

        /// <summary>
        /// The drawn frame index — <c>burnN</c> is seeded at 1 (<c>Desintegr.as:109</c>) and
        /// <c>step()</c> runs before the draw, so the index is the elapsed time floored and never
        /// below 1. Deliberately <c>System.Math</c>, not <c>Mathf</c>: the pass stays Unity-free.
        /// </summary>
        public static int FrameIndex(float frames)
        {
            int frame = (int)System.Math.Floor(frames);
            return frame < 1 ? 1 : frame;
        }

        /// <summary>
        /// The per-frame particle gate — the erosion phase only, drawn against the body's mass
        /// (<c>Desintegr.as:122-128</c>). The oracle emits on EVERY erosion frame; its own particle
        /// cap bounds the cost, and thinning it here was an invented divergence the port removed.
        /// </summary>
        public static bool ShouldEmitParticles(int frame, float mass, float roll01)
            => DesintegrRules.EmitsParticles(frame) && DesintegrRules.ShouldEmit(mass, roll01);

        /// <summary>Whether the burn has run its course — <c>burn.vse</c> (<c>Desintegr.as:130-133</c>).
        /// The removal that follows is bare: the particles WERE the effect.</summary>
        public static bool IsDissolveComplete(float frames) => frames >= CorpseDamageMath.DissolveFrames;

        /// <summary>
        /// One pass over one body — the exact body of the fused <c>TickCorpse</c>: advance, draw,
        /// spray, and remove when the burn is spent. The record is taken by <c>ref</c> so the world
        /// slot is mutated in place, exactly as the fused method mutated its own storage.
        /// </summary>
        /// <param name="data">The unit's corpse record — the world slot when a world is pushed, the
        /// caller's fallback otherwise. Untouched unless <see cref="NeedsTick"/> passes.</param>
        /// <param name="effects">The unit's effect surface. Called only while dissolving.</param>
        /// <param name="stepScale">The sim clock's <c>StepScale</c> — canonical-time rate, 1 when no
        /// clock is attached.</param>
        /// <param name="emitRoll">One draw for the mass gate, supplied by the caller so the pass
        /// never touches a random source.</param>
        public static void Tick(ref UnitCorpseData data, ICorpseDissolveEffects effects, float stepScale, float emitRoll)
        {
            if (!NeedsTick(data.State))
            {
                return;
            }

            data.DissolveFrames = Advance(data.DissolveFrames, stepScale);
            int frame = FrameIndex(data.DissolveFrames);

            effects.ApplyDissolveFrame(frame);

            if (ShouldEmitParticles(frame, effects.Mass, emitRoll))
            {
                effects.EmitDissolveParticles();
            }

            if (IsDissolveComplete(data.DissolveFrames))
            {
                // No burst: the oracle's dissolve path ends in a bare `exterminate()` — the
                // particles were the effect, and `expl()` only ever runs on the non-burning arm.
                effects.ExterminateCorpse(bloodBurst: false);
            }
        }
    }
}
