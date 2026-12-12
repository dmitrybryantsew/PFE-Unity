using System;

namespace PFE.Sim.RPG
{
    /// <summary>
    /// The organ <b>trauma stage</b> — AS3 <c>Pers.headSt / torsSt / legsSt / bloodSt / manaSt</c>,
    /// the 0..4 number every <c>trauma_*</c> perk row is ranked against.
    ///
    /// <para><b>One expression, eight call sites, and that was the bug.</b> The formula
    /// <c>4 - ceil(hp / max * 4)</c> was written out by hand at each of the five organ writes and at
    /// each of the three reads that only need to know whether the stage <i>changed</i>
    /// (<c>CharacterStats</c>, damage paths and <c>HealOrgan</c>). Every one of them is the same
    /// question, so a copy that drifts is invisible until someone compares two of them — which is
    /// exactly what happened on the save-load path: <c>ApplyRpgSaveData</c> restored the organ
    /// <i>health</i> and never re-derived a single <i>stage</i>, so a head-injured character came back
    /// with <c>headSt = 0</c> and lost the <c>trauma_head</c> perk's <c>mazilAdd</c> — the whole of the
    /// "my shots are tighter on my screen than on the host's" divergence for an injured peer.</para>
    ///
    /// <para><b>Why it is here rather than on <c>CharacterStats</c>.</b> <c>CharacterStats</c> is a
    /// <c>MonoBehaviour</c> in <c>PFE.View</c>: an offline fixture cannot instantiate it
    /// (<c>AddComponent</c> is an ECall), so a rule that only lives there can never be pinned by
    /// anything that runs without the editor. This file is Unity-free and lives in <c>PFE.Sim</c>, so
    /// the arithmetic is executed by the wall and the <c>MonoBehaviour</c> keeps only the plumbing.</para>
    ///
    /// <para><b>Deliberately unclamped, and deliberately signed like the oracle.</b> The stage is
    /// <c>0</c> at full health, <c>2</c> at half, and <c>4</c> at zero; a negative organ value (which
    /// the damage paths can produce before a death latch runs) yields <c>&gt; 4</c> exactly as AS3's own
    /// expression does. <c>ApplyTraumaModifiers</c> is the place that clamps the rank it hands a perk
    /// (<c>Mathf.Min(stage, 3)</c>), and clamping here instead would silently change what the damage
    /// paths compare when they ask "did the stage move".</para>
    /// </summary>
    public static class OrganStageRules
    {
        /// <summary>
        /// The stage for an organ at <paramref name="hp"/> out of <paramref name="max"/> — AS3's
        /// <c>4 - Mathf.CeilToInt(hp / max * 4f)</c>, with the one guard the callers all relied on
        /// implicitly: a non-positive ceiling has no fraction, so it reads as stage 0 rather than as a
        /// division by zero.
        /// </summary>
        public static int StageFor(float hp, float max)
        {
            if (!(max > 0f)) return 0;
            return 4 - (int)Math.Ceiling(hp / max * 4f);
        }
    }
}
