// SneakEyeRules — the pure arithmetic behind the Oracle's sneak/detection eye, `vis.visibility`.
//
// Ports `GUI.setVisibility()` (`inter/GUI.as:971-984`), which is called once per frame from
// `GUI.step` (`:2033`):
//
//   if(World.w.pip.active || !this.gg.showObsInd || this.gg.obs < 3)
//      this.vis.visibility.visible = false;
//   else
//   {
//      this.vis.visibility.visible = true;
//      this.vis.visibility.gotoAndStop(Math.floor(this.gg.obs / this.gg.maxObs * 40 + 1));
//      World.w.cam.setKoord(this.vis.visibility,this.gg.X,this.gg.Y - 80);
//   }
//
// The meter it reads is already modelled — `NoiseMath.Observation`, fed by
// `NoiseMath.AddObservation` and drained by `NoiseMath.TickObservation`. What was missing is the
// *readout*: which frame of the eye the meter selects, and when the eye is on screen at all. Both
// are arithmetic, so both live here rather than in a MonoBehaviour, and both are pinned by
// `SneakEyeRulesTests` offline.
//
// **Why the frame count is 41 and not 81.** `maxObs` is 20 (`UnitPlayer.as:155`) and `obs` is
// clamped at `maxObs * 2` (`:3142-3144`), so `obs / maxObs` reaches 2 and the expression yields
// `floor(2 * 40 + 1) = 81`. The clip does not have 81 frames — `HudLayout` records it as the
// 41-frame sneak/detection eye — and `gotoAndStop` clamps to the last frame. So the eye is
// **saturated for the whole upper half of the meter**: any `obs >= maxObs` (which is exactly the
// commit threshold) shows the same full ring. Clamping here reproduces that, and clamping it any
// other way — say by dividing by `maxObs * 2` — would make the ring half-full at the moment the
// world has already spotted you.

using System;

namespace PFE.Sim.Units
{
    /// <summary>
    /// AS3's <c>vis.visibility</c> frame selection — <c>GUI.setVisibility()</c>
    /// (<c>inter/GUI.as:971-984</c>).
    /// </summary>
    public static class SneakEyeRules
    {
        /// <summary>
        /// Frames in the eye clip. Recorded in <c>HudLayout</c> as "the 41-frame sneak/detection
        /// eye"; the Oracle never states it in script, because the count is the SWF's.
        /// </summary>
        public const int FrameCount = 41;

        /// <summary>
        /// The <c>40</c> in <c>floor(obs / maxObs * 40 + 1)</c>. One less than
        /// <see cref="FrameCount"/>: frame 1 is the empty ring, frame 41 the full one, so the
        /// numerator spans 40 steps.
        /// </summary>
        public const float FrameSteps = 40f;

        /// <summary>
        /// <c>this.gg.obs &lt; 3</c> — below this the eye is hidden even when the player is allowed
        /// to see it. Consequence worth knowing: the eye never draws its emptiest six frames
        /// (<see cref="FrameIndex"/> at exactly 3 is 7), so it pops in already visibly filled. That
        /// is the Oracle's behaviour, not a rounding artefact here.
        /// </summary>
        public const float MinObservation = 3f;

        /// <summary>
        /// <c>!pip.active &amp;&amp; showObsInd &amp;&amp; obs &gt;= 3</c> — the whole visibility gate,
        /// inverted from the Oracle's hide condition so the caller reads positively.
        /// </summary>
        /// <param name="showObservationIndicator">
        /// AS3 <c>gg.showObsInd</c> — set by the <c>stealth</c> effect row and by any equipped plate
        /// that declares <c>@sneak</c> (see <c>CharacterStats.showObsInd</c>). Without it the player
        /// has no eye at all, which is why a sneak suit is what turns the HUD on.
        /// </param>
        /// <param name="observation">AS3 <c>obs</c>.</param>
        /// <param name="pipBuckActive">
        /// AS3 <c>World.w.pip.active</c> — the PipBuck overlays the world, so the eye is suppressed
        /// rather than drawn behind the device.
        /// </param>
        public static bool IsVisible(bool showObservationIndicator, float observation, bool pipBuckActive)
        {
            return showObservationIndicator && !pipBuckActive && observation >= MinObservation;
        }

        /// <summary>
        /// AS3 <c>Math.floor(obs / maxObs * 40 + 1)</c>, clamped to the clip's real frame range.
        /// </summary>
        /// <remarks>
        /// Clamped at both ends, and both ends matter. The upper clamp is the 41/81 saturation
        /// described in the file header. The lower clamp is for the meter's own drift: the decay in
        /// <see cref="NoiseMath.TickObservation"/> subtracts a flat 0.1 with only an
        /// <c>obs &gt; 0</c> guard, so after a long drain <c>obs</c> can sit a hair below zero — and
        /// <c>floor(-0.0001 * 40 + 1)</c> is <c>0</c>, which is not a frame.
        /// </remarks>
        /// <param name="observation">AS3 <c>obs</c>.</param>
        /// <param name="maxObservation">
        /// AS3 <c>maxObs</c> (<c>NoiseMath.DefaultMaxObservation</c>). A non-positive value would
        /// divide by zero; frame 1 is returned instead, because an authoring error must not produce
        /// a ring that claims detection.
        /// </param>
        public static int FrameIndex(float observation, float maxObservation)
        {
            if (maxObservation <= 0f)
            {
                return 1;
            }

            // Double, not float, because AS3's `Number` is a double and `Math.floor` lands on the
            // integer boundary. In single precision `1.5 / 20 * 40` evaluates to 2.9999998 on this
            // machine, and `floor(2.9999998 + 1)` is 3 where the oracle gives 4 — a one-frame error
            // that only shows up at exact halves, i.e. exactly where the ring's quarter marks are.
            double raw = (double)observation / maxObservation * FrameSteps + 1.0;

            if (raw <= 1.0)
            {
                return 1;
            }

            if (raw >= FrameCount)
            {
                return FrameCount;
            }

            return (int)Math.Floor(raw);
        }

        /// <summary>
        /// <see cref="FrameIndex"/> as a 0..1 fraction of a full ring — what a radial fill actually
        /// needs. Frame 1 is <c>0</c> and frame 41 is <c>1</c>, so the mapping is exact at both
        /// ends and linear between, which is the same shape the 41-frame artwork has.
        /// </summary>
        public static float FillFraction(int frame)
        {
            if (frame <= 1)
            {
                return 0f;
            }

            if (frame >= FrameCount)
            {
                return 1f;
            }

            return (frame - 1) / FrameSteps;
        }

        /// <summary>
        /// <see cref="FillFraction"/> straight from the meter — the call a renderer makes.
        /// </summary>
        public static float FillFractionFor(float observation, float maxObservation)
        {
            return FillFraction(FrameIndex(observation, maxObservation));
        }
    }

    /// <summary>
    /// The <c>(ʘ)</c> tag the Oracle appends to the look-at prompt when the object being looked at
    /// is an enemy that perceives the player better than average — <c>GUI.as:1446</c>:
    /// <code>
    /// if(this.gg.showObsInd &amp;&amp; this.celObj is Unit &amp;&amp; (this.celObj as Unit).fraction != Unit.F_PLAYER
    ///    &amp;&amp; !(this.celObj as Unit).doop &amp;&amp; (this.celObj as Unit).observ > this.gg.sneak + 1)
    ///    s += " &lt;span class = 'r1'&gt;(ʘ)&lt;/span&gt;";
    /// </code>
    ///
    /// <para><b>Status: rule ported, surface absent.</b> The port has no unit look-at prompt — the
    /// Oracle's <c>celObj</c> can be a <c>Unit</c>, but the port's <see cref="InteractionPromptView"/>
    /// targets <c>IInteractable</c> only, and <c>EliteNameplateView</c> deliberately covers heroes
    /// rather than every observer. So nothing draws this yet. It is implemented and pinned anyway
    /// because the gate has two traps that are silent when guessed, and because the presentation
    /// half becomes a one-line call the moment a unit prompt exists.</para>
    ///
    /// <para><b>Trap 1: <c>gg.sneak</c> is dead.</b> <c>UnitPlayer.sneak</c> is declared
    /// <c>= 0</c> (<c>:151</c>) and the only assignment anywhere in the oracle is
    /// <c>Armor.as:271 this.sneak = param1.@sneak</c>, which writes the <i>armour</i> object, not
    /// the player. So in play the gate is <c>observ &gt; 1</c>. The parameter is kept rather than
    /// folded into a constant so a fixture can prove the expression is not hardcoded.</para>
    ///
    /// <para><b>Trap 2: <c>observ</c> starts at 0.</b> <c>Unit.observ</c> is declared <c>= 0</c>
    /// (<c>Unit.as:482</c>) and the loader only ever adds (<c>:1194 this.observ += node.@observ</c>),
    /// so an unauthored unit is <b>0</b>, not 1, and shows no tag. The tag therefore means "this
    /// specific enemy was authored with sharp senses", not "this enemy is looking at me".</para>
    /// </summary>
    public static class PerceptionMarkerRules
    {
        /// <summary>
        /// Whether the look-at prompt should carry the <c>(ʘ)</c> tag.
        /// </summary>
        /// <param name="showObservationIndicator">AS3 <c>gg.showObsInd</c>.</param>
        /// <param name="targetIsPlayer">
        /// AS3 <c>(celObj as Unit).fraction != Unit.F_PLAYER</c>, inverted: the tag is for
        /// <i>other</i> units, never the player.
        /// </param>
        /// <param name="targetIsDoop">
        /// AS3 <c>(celObj as Unit).doop</c> — the Oracle's "not a real unit" flag
        /// (<c>Unit.as:436</c>), excluded because a decoy has no perception to report.
        /// </param>
        /// <param name="targetObservationPower">AS3 <c>(celObj as Unit).observ</c>.</param>
        /// <param name="playerSneak">
        /// AS3 <c>gg.sneak</c> — always 0 in play; see the type remarks.
        /// </param>
        public static bool ShouldMark(
            bool showObservationIndicator,
            bool targetIsPlayer,
            bool targetIsDoop,
            float targetObservationPower,
            float playerSneak)
        {
            if (!showObservationIndicator || targetIsPlayer || targetIsDoop)
            {
                return false;
            }

            // Strict `>`: at exactly sneak + 1 the Oracle does not tag, and `>=` is the natural
            // tidy-up. With sneak at its live value of 0 this is the `observ > 1` boundary.
            return targetObservationPower > playerSneak + 1f;
        }
    }
}
