using System;
using UnityEngine;

namespace PFE.Sim.Units
{
    /// <summary>
    /// Pure arithmetic shared by the <c>UnitAIRobot</c> family — the sustained jet-jump fuel of
    /// <c>UnitProtect</c>/<c>UnitSentinel</c>, <c>UnitGutsy</c>'s hover damping and weak thrust, the
    /// AS3 <c>celDY</c> thresholds states 2/3 use for drop-through and jump decisions, and the
    /// <c>UnitPon.sndStep</c> footfall frame table.
    ///
    /// <para><b>Unity-free of scene state on purpose.</b> Every value is a literal transcribed from
    /// the oracle, so the rules can be asserted offline against the source rather than through a
    /// live <c>MonoBehaviour</c>.</para>
    ///
    /// <para><b>The sign convention here is AS3's where a threshold is named <c>celDY</c>.</b>
    /// AS3's <c>celDY = celY - Y + scY</c> grows downward, so a positive value means "the target is
    /// below this unit's top". <see cref="CelDy"/> returns that same signed number: in the port's
    /// y-up pixels it is <c>selfTop - targetAim</c>, which is the negation of the port-space target
    /// elevation and numerically equal to the oracle's <c>celDY</c>.</para>
    /// </summary>
    public static class RobotMovementRules
    {
        // ── Jet-jump fuel ───────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>internal var jump_n:int = 100;</c> — the field initialiser on
        /// <c>UnitProtect.as:8</c>, <c>UnitSentinel.as:9</c> and <c>UnitEqd.as:8</c>. It is the fuel
        /// a unit has before it first touches the ground.
        /// </summary>
        public const int JumpFuelInitial = 100;

        /// <summary>
        /// <c>internal var jump_m:int = 90;</c> (<c>UnitProtect.as:10</c>) — the fuel restored while
        /// the unit is grounded.
        /// </summary>
        public const int ProtectGroundFuel = 90;

        /// <summary>
        /// <c>if(hero == 1) { this.jump_m = 500; }</c> (<c>UnitProtect.as:41-44</c>) — the hero-tier
        /// ground recharge.
        /// </summary>
        public const int ProtectHeroGroundFuel = 500;

        /// <summary>
        /// <c>if(stay) { this.jump_n = 90; }</c> (<c>UnitSentinel.as:107</c>).
        /// </summary>
        public const int SentinelGroundFuel = 90;

        /// <summary>
        /// <c>UnitEqd.as:8</c> declares the same initial fuel, but <c>UnitEqd</c> overrides neither
        /// <c>jump()</c> nor consumes it — its jump is the inherited one-shot
        /// <c>UnitAIRobot.jump</c> (<c>UnitAIRobot.as:575-581</c>). Kept as the declaration's value
        /// for completeness rather than inventing a jet the oracle does not have.
        /// </summary>
        public const int EqdInitialFuel = 100;

        /// <summary>
        /// The <c>4</c> in <c>dy -= jumpdy * param1 / 4</c> (<c>UnitProtect.as:142</c>,
        /// <c>UnitSentinel.as:115</c>, <c>UnitGutsy.as:117</c>).
        /// </summary>
        public const float JetThrustDivisor = 4f;

        /// <summary>
        /// <c>if(dy &gt; -jumpdy &amp;&amp; this.jump_n &gt; 0)</c> (<c>UnitProtect.as:140</c>) — in
        /// the port's y-up sign this is <c>upwardVelocity &lt; jumpForce &amp;&amp; fuel &gt; 0</c>.
        /// </summary>
        public static bool CanApplyJetThrust(float upwardVelocityPixelsPerFrame, float jumpForce, int fuelRemaining)
        {
            return jumpForce > 0f && upwardVelocityPixelsPerFrame < jumpForce && fuelRemaining > 0;
        }

        /// <summary>One tick of the jet jump's additive upward velocity.</summary>
        public static float JetThrust(float jumpForce, float forceMultiplier)
            => jumpForce * forceMultiplier / JetThrustDivisor;

        /// <summary>
        /// <c>UnitProtect.as:38-45</c> — the ground recharge that <c>setHero</c> raises to 500 for
        /// hero tier <c>1</c>. Any other tier keeps the declared 90.
        /// </summary>
        public static int ProtectGroundFuelFor(int heroTier)
            => heroTier == 1 ? ProtectHeroGroundFuel : ProtectGroundFuel;

        /// <summary>
        /// <c>if(stay) { this.jump_n = jump_m; } else { --this.jump_n; }</c>
        /// (<c>UnitProtect.as:132-139</c>, <c>UnitSentinel.as:105-112</c>).
        /// </summary>
        public static int StepJumpFuel(int fuel, bool grounded, int groundFuel)
            => grounded ? groundFuel : fuel - 1;

        // ── Gutsy hover damping and weak jump ───────────────────────────────────────────────────

        /// <summary>
        /// <c>if(sost &lt; 3 &amp;&amp; dy &gt; 0) { dy *= 0.9; }</c> (<c>UnitGutsy.as:44-51</c>) — only a
        /// <i>falling</i> unit is damped. AS3's down-positive <c>dy &gt; 0</c> is the port's
        /// <c>velocity.y &lt; 0</c>.
        /// </summary>
        public const float GutsyFallDampingPerFrame = 0.9f;

        /// <summary>
        /// <c>UnitGutsy.forces()</c>'s fall damping over <paramref name="rateFrames"/> oracle frames,
        /// the same rate compensation <c>UnitController.ApplyFlightBrakeToPixels</c> uses.
        /// </summary>
        public static Vector2 ApplyGutsyHoverDamping(Vector2 velocityPixelsPerFrame, float rateFrames)
        {
            if (velocityPixelsPerFrame.y >= 0f) return velocityPixelsPerFrame;

            velocityPixelsPerFrame.y *= (float)Math.Pow(GutsyFallDampingPerFrame, rateFrames);
            return velocityPixelsPerFrame;
        }

        /// <summary>
        /// <c>UnitGutsy.jump()</c> (<c>UnitGutsy.as:113-119</c>):
        /// <c>if(dy &gt; -jumpdy) dy -= jumpdy * param1 / 4;</c> — no ground gate and no fuel; a
        /// Gutsy can always add the quarter-force thrust while below its jump cap.
        /// </summary>
        public static bool GutsyCanThrust(float upwardVelocityPixelsPerFrame, float jumpForce)
            => jumpForce > 0f && upwardVelocityPixelsPerFrame < jumpForce;

        // ── State 2/3 traversal thresholds ──────────────────────────────────────────────────────

        /// <summary>
        /// AS3's <c>celDY = celY - Y + scY</c> expressed with port-space y-up pixels:
        /// <c>selfFeet + scY - targetAimY</c> = <c>selfTop - targetAimY</c>. Positive means the target
        /// aim point is below this unit's top.
        /// </summary>
        public static float CelDy(float selfFeetPixelY, float selfHeightPixels, float targetAimPixelY)
            => selfFeetPixelY + selfHeightPixels - targetAimPixelY;

        /// <summary>
        /// <c>if(celDY &gt; 40) aiVNapr = 1; else if(celDY &lt; -40) aiVNapr = -1; else 0;</c>
        /// (<c>UnitAIRobot.as:291-302</c>). Positive <c>aiVNapr</c> is "target below".
        /// </summary>
        public const float VerticalAwarenessBandPixels = 40f;

        public static int VerticalDirection(float celDy)
        {
            if (celDy > VerticalAwarenessBandPixels) return 1;
            if (celDy < -VerticalAwarenessBandPixels) return -1;
            return 0;
        }

        /// <summary>
        /// <c>if(celDY &gt; 80) { throu = true; }</c> (<c>UnitAIRobot.as:379-382</c>) — the target is
        /// more than 80 px below this unit's top, so a one-way platform can be dropped through.
        /// </summary>
        public const float DropThroughBandPixels = 80f;

        public static bool ShouldDropThrough(float celDy) => celDy > DropThroughBandPixels;

        /// <summary>
        /// <c>if(Y &gt; loc.spaceY * World.tileY - 80) throu = false;</c>
        /// (<c>UnitAIRobot.as:486-489</c>). In the port's y-up room-local pixels the same line is
        /// <c>feetY &lt; 80</c> — the unit is within 80 px of the room floor.
        /// </summary>
        public const float FloorClearBandPixels = 80f;

        public static bool IsNearRoomFloor(float roomLocalFeetY) => roomLocalFeetY < FloorClearBandPixels;

        /// <summary><c>aiTTurn</c> initial value (<c>Unit.as:352</c>, declared <c>10</c>).</summary>
        public const int WallTurnDefaultTicks = 10;

        /// <summary><c>aiTTurn = Math.floor(Math.random() * 20) + 5;</c> (<c>UnitAIRobot.as:472</c>).</summary>
        public const int WallTurnResetMinTicks = 5;
        public const int WallTurnResetSpanTicks = 20;

        /// <summary><c>if(isrnd(0.03) || turnY &gt; 0) aiTTurn -= 10;</c> (<c>UnitAIRobot.as:461-464</c>).</summary>
        public const float WallTurnRushChance = 0.03f;
        public const int WallTurnRushTicks = 10;

        /// <summary><c>if(aiTCh % 15 == 1)</c> — the cadence of the state 2/3 pre-move block.</summary>
        public const int TraversalCadenceTicks = 15;

        /// <summary>Result of one wall-collision tick of <c>aiTTurn</c> (<c>UnitAIRobot.as:450-475</c>).</summary>
        public readonly struct WallTurnResult
        {
            public readonly int AiTTurn;
            public readonly bool Jump;
            /// <summary><c>turnX</c> when the timer expired and the committed direction flips, else 0.</summary>
            public readonly int NewDirection;

            public WallTurnResult(int aiTTurn, bool jump, int newDirection)
            {
                AiTTurn = aiTTurn;
                Jump = jump;
                NewDirection = newDirection;
            }
        }

        /// <summary>
        /// One tick of the AS3 state 2/3 <c>if(turnX != 0)</c> block: decrement the commitment timer,
        /// rush it by 10 on a 3 % roll or a ceiling bump (no jump), otherwise request a full jump,
        /// and when the timer goes under zero flip to <c>turnX</c> and re-roll 5..24.
        /// </summary>
        public static WallTurnResult StepWallTurn(int turnX, bool hitCeiling, int aiTTurn,
                                                  float rushRoll, int resetTicks)
        {
            if (turnX == 0)
            {
                return new WallTurnResult(aiTTurn, false, 0);
            }

            aiTTurn--;

            bool rush = rushRoll < WallTurnRushChance || hitCeiling;
            if (rush)
            {
                aiTTurn -= WallTurnRushTicks;
            }

            bool jump = !rush;
            int newDirection = 0;
            if (aiTTurn < 0)
            {
                newDirection = turnX;
                aiTTurn = resetTicks;
            }

            return new WallTurnResult(aiTTurn, jump, newDirection);
        }

        /// <summary>
        /// <c>if(stay &amp;&amp; isrnd(0.5) &amp;&amp; aiVNapr &lt;= 0 &amp;&amp; (shX1 &gt; 0.5 &amp;&amp;
        /// aiNapr &lt; 0 || shX2 &gt; 0.5 &amp;&amp; aiNapr &gt; 0)) _loc1_ = 0.5;</c>
        /// (<c>UnitAIRobot.as:446-449</c>) — the half-strength hop at a ledge the unit is about to
        /// walk off while its target is level or above it.
        /// </summary>
        public static bool ShouldEdgeJump(bool grounded, float roll, int aiVNapr, int aiNapr,
                                          float overhangLeft, float overhangRight)
        {
            if (!grounded || roll >= 0.5f || aiVNapr > 0) return false;

            return (aiNapr < 0 && overhangLeft > 0.5f) || (aiNapr > 0 && overhangRight > 0.5f);
        }

        // ── Mechanical footsteps (UnitPon.sndStep) ──────────────────────────────────────────────

        /// <summary>
        /// <c>UnitPon.sndStep(param1, param2)</c> (<c>UnitPon.as:82-206</c>): which of the four
        /// <c>metalstep1..4</c> samples a walk/trot/run frame triggers, or <c>0</c> when the frame is
        /// not a footfall. <paramref name="stateName"/> is the AS3 animation id; the group stride
        /// (<c>param2</c>) is 4 for <c>walk</c>, 1 for <c>trot</c> and 2 for <c>run</c>, the three
        /// arms <c>UnitProtect.animate</c> and <c>UnitEqd.animate</c> call.
        /// </summary>
        public static int FootstepVariant(string stateName, int frame)
        {
            int mod;
            int at0, at1, at2, at3;

            switch (stateName)
            {
                case "walk": // param2 = 4 : frame % 24
                    mod = 24; at0 = 4; at1 = 9; at2 = 16; at3 = 21;
                    break;
                case "trot": // param2 = 1 : frame % 16
                    mod = 16; at0 = 7; at1 = 5; at2 = 13; at3 = 15;
                    break;
                case "run": // param2 = 2 : frame % 8
                    mod = 8; at0 = 1; at1 = 2; at2 = 5; at3 = 6;
                    break;
                default:
                    return 0;
            }

            if (mod <= 0 || frame < 0) return 0;

            int phase = frame % mod;
            if (phase == at0) return 4;
            if (phase == at1) return 1;
            if (phase == at2) return 2;
            if (phase == at3) return 3;
            return 0;
        }
    }
}
