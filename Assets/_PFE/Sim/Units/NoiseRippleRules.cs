// NoiseRippleRules + ShadowFormRules — the two perception readouts the port still owed.
//
// Both are pure: no UnityEngine, no PFE.View types, no mutable state. The display half of each lives
// in the view layer and does nothing but apply what these decide, which is the split this project
// keeps getting wrong in the other direction (logic hiding inside a MonoBehaviour).

using System;
using System.Collections.Generic;
using PFE.Sim.Combat.Sats;

namespace PFE.Sim.Units
{
    /// <summary>
    /// AS3's in-world noise ripple — <c>Unit.makeNoise</c> (<c>unit/Unit.as:3240-3265</c>):
    /// <code>
    /// if(this.noise_t == 0 || param2 &amp;&amp; this.noise_t &lt;= 20)
    /// {
    ///    this.noise_t = 30;
    ///    if(loc &amp;&amp; loc.active &amp;&amp; !this.getTileVisi())
    ///       if(!this.player)
    ///          Emitter.emit("noise", loc, X, Y, {"rx":40, "ry":40, "alpha":Math.min(1, param1/500)});
    /// }
    /// </code>
    ///
    /// <para><b>This is a "you heard it, you did not see it" cue, and both gates matter.</b> The ripple
    /// is drawn <b>only for non-player units</b> (<c>!this.player</c>) and <b>only when the source's own
    /// tile is not visible</b> (<c>!getTileVisi()</c>). Reading either gate as optional inverts the
    /// feature: dropping the player test draws a ripple around the player's own feet on every
    /// footstep, and dropping the visibility test draws one over an enemy already on screen, where it
    /// is pure noise. Together they mean exactly one thing — <i>something off-screen just made a
    /// sound</i>.</para>
    ///
    /// <para><b>The cooldown is not tested here.</b> <c>noise_t</c> is already modelled
    /// (<see cref="NoiseMath.ShouldRefreshNoiseRipple"/>) and the caller reaches this only on the tick
    /// that gate fires — that is where AS3 puts the emit, inside the <c>noise_t</c> block rather than
    /// beside it. Duplicating the test here would let the two disagree.</para>
    ///
    /// <para><b>The sample point is the unit's centre, not its feet.</b> <c>getTileVisi</c> reads
    /// <c>getAbsTile(X, Y - scY/2)</c> (<c>Unit.as:4527-4530</c>), and AS3's Y runs down, so
    /// <c>Y - scY/2</c> is half a sprite height <i>up</i> from the origin.</para>
    /// </summary>
    public static class NoiseRippleRules
    {
        /// <summary>The particle definition this emits. Authored in <c>ParticleDefinitions.asset</c>.</summary>
        public const string ParticleId = "noise";

        /// <summary>AS3 <c>rx</c>/<c>ry</c> — the spawn jitter, in pixels, and therefore the ring's radius.</summary>
        public const float RadiusPixels = 40f;

        /// <summary>AS3 <c>param1 / 500</c> — the divisor that turns a noise amount into an opacity.</summary>
        public const float FullAlphaNoise = 500f;

        /// <summary>
        /// <c>getTileVisi</c>'s default threshold (<c>Unit.as:4527</c>), and the reason this class
        /// takes a raw mask value rather than a bool.
        /// </summary>
        public const float TileVisibilityThreshold = 0.3f;

        /// <summary>
        /// <c>Unit.getTileVisi()</c> — <c>loc.getAbsTile(X, Y - scY/2).visi &gt; 0.3</c>.
        ///
        /// <para>Delegates to <see cref="SatsRules.FogAdmitsTarget"/> because it is literally the same
        /// oracle method, and that copy already encodes the two traps: a failed read-back is
        /// <b>visible</b> rather than dark, and the comparison is strict <c>&gt;</c>. A second
        /// implementation here would be a second chance to get both wrong.</para>
        /// </summary>
        public static bool IsTileVisible(bool fogMaskReadBack, float tileVisibility)
        {
            return SatsRules.FogAdmitsTarget(fogMaskReadBack, tileVisibility, TileVisibilityThreshold);
        }

        /// <summary>
        /// Whether <c>makeNoise</c> should emit the ripple this tick — every gate in the oracle's
        /// <c>if</c> except the cooldown, which the caller owns.
        /// </summary>
        /// <param name="isPlayer">AS3 <c>this.player</c>, inverted: the player never ripples.</param>
        /// <param name="roomActive">AS3 <c>loc.active</c> — the room is the one being simulated.</param>
        /// <param name="fogMaskReadBack">False when there is no mask to sample; see <see cref="IsTileVisible"/>.</param>
        /// <param name="tileVisibility">The mask value at the unit's centre.</param>
        /// <param name="noise">The sound's amount; the oracle has already returned on <c>&lt;= 0</c>.</param>
        public static bool ShouldEmit(
            bool isPlayer,
            bool roomActive,
            bool fogMaskReadBack,
            float tileVisibility,
            int noise)
        {
            if (isPlayer || !roomActive || noise <= 0)
            {
                return false;
            }

            return !IsTileVisible(fogMaskReadBack, tileVisibility);
        }

        /// <summary>
        /// <c>Math.min(1, param1 / 500)</c> — the emitted alpha. A 300-noise gunshot is 0.6; anything at
        /// or above 500 saturates.
        /// </summary>
        public static float Alpha(int noise)
        {
            if (noise <= 0)
            {
                return 0f;
            }

            return Math.Min(1f, noise / FullAlphaNoise);
        }
    }

    /// <summary>
    /// AS3's <c>UnitPlayer.f_shad</c> — the <c>potion_shadow</c> silhouette
    /// (<c>Effect.as:260</c>/<c>:360</c>, read at <c>UnitPlayer.as:4119-4122</c>).
    ///
    /// <para><b>What the oracle actually draws.</b> <c>f_shad</c> pushes
    /// <c>DropShadowFilter(0, 90, 0x000000, 0.5, 3, 3, 1, 3, false, false, true)</c>
    /// (<c>UnitPlayer.as:375</c>) — distance 0, black, alpha 0.5, blur 3×3, and crucially
    /// <b><c>hideObject = true</c></b>. The body is <i>not drawn at all</i>; only its blurred black
    /// shadow is. A shadow-potioned player is a dark smudge, not a dimmed pony.</para>
    ///
    /// <para><b>Why a predicate over ids rather than a stored bool.</b> AS3 keeps a mutable
    /// <c>f_shad</c> and has to clear it by hand in <c>visDeEff</c>; a missed clear leaves a player
    /// permanently silhouetted. The port's <see cref="PFE.Systems.Effects.ActiveEffectSet"/> already
    /// knows which effects are live, so "is the shadow form on" is <i>derivable</i> and cannot go
    /// stale. Same reasoning as <c>showObsInd</c> being recomputed in <c>Pers.setParameters</c>.</para>
    ///
    /// <para><b>Ids, not <c>ActiveEffect</c>.</b> <c>ActiveEffect</c> lives in <c>PFE.View</c>, and this
    /// assembly is the Unity-free one. Taking <c>IEnumerable&lt;string&gt;</c> keeps the rule on the
    /// logic side of the seam; the view flattens its effect set and passes the ids.</para>
    /// </summary>
    public static class ShadowFormRules
    {
        /// <summary>The effect that turns the silhouette on (<c>Effect.as:260</c>).</summary>
        public const string EffectId = "potion_shadow";

        /// <summary>
        /// The filter's own alpha — <c>DropShadowFilter(…, 0.5, …)</c> (<c>UnitPlayer.as:375</c>).
        /// This multiplies the body alpha the cloak already applies, so the composite is darker than
        /// either alone.
        /// </summary>
        public const float ShadowAlpha = 0.5f;

        /// <summary>
        /// Whether one effect id is the shadow potion — the allocation-free primitive. The view walks
        /// its live effect list with this rather than materialising a list of ids every frame.
        /// </summary>
        public static bool IsShadowFormId(string effectId)
        {
            return string.Equals(effectId, EffectId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether any live effect is the shadow potion. Null or empty is <c>false</c>, which is the
        /// state of every unit that has never been shadowed.
        /// </summary>
        public static bool IsShadowForm(IEnumerable<string> activeEffectIds)
        {
            if (activeEffectIds == null)
            {
                return false;
            }

            foreach (string id in activeEffectIds)
            {
                if (IsShadowFormId(id))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
