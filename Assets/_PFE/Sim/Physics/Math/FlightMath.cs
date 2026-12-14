using System;

namespace PFE.Systems.Physics
{
    /// <summary>
    /// The oracle's wing-flight arithmetic — <c>potion_fly</c>'s locomotion half.
    ///
    /// <para><b>What the oracle does when <c>isFly</c> is set.</b> Three things, and none of them is
    /// "apply gravity":</para>
    /// <list type="number">
    ///   <item><description><c>forces()</c> takes the <c>isFly</c> arm instead of the gravity arm
    ///     (<c>UnitPlayer.as:734-756</c>), so the vertical is <b>damped, never accelerated</b> —
    ///     <c>dy *= 0.96</c> while the run key is held (<c>:738</c>), <c>0.9</c> otherwise
    ///     (<c>:743</c>) — and a hover bob is added: <c>t_fly += 0.1; dy += sin(t_fly) / 5</c>
    ///     (<c>:746</c>, <c>:754</c>).</description></item>
    ///   <item><description><c>control()</c> gives free vertical: <c>keyBeUp</c> does
    ///     <c>dy -= levidy</c> and <c>keySit</c> does <c>dy += levidy</c> (<c>:2825-2835</c>), with
    ///     <c>levidy = accel * 0.25</c> (<c>:361</c>).</description></item>
    ///   <item><description><c>setSpeeds</c>'s movement block multiplies the horizontal ceiling by
    ///     <b>1.3</b> and the acceleration by <b>0.5</b> (<c>:2500-2515</c>) — faster, but slower to
    ///     reach that speed, which is what makes flight feel like drifting rather than running.</description></item>
    /// </list>
    ///
    /// <para><b>Unity-free on purpose</b> (it lives in <c>PFE.Sim</c>), so the offline wall can pin
    /// the constants against the oracle's own numbers. <c>PlayerLocomotionController</c> is the wiring
    /// half.</para>
    ///
    /// <para><b>What is deliberately NOT reproduced.</b> AS3's <c>dx *= 0.96</c> damping is the
    /// <i>whole</i> of its horizontal model, because <c>forces()</c> runs before the movement block
    /// adds <c>accel</c> — the port's motor owns horizontal drag itself (its <c>brake</c> term), and
    /// bolting AS3's per-frame multiplier on top would apply two drags in series. The damping
    /// constants are exported anyway so the divergence is a number rather than a shrug, and the
    /// <b>vertical</b> damping <i>is</i> applied — by <c>PlayerController.ApplyFlightBrakeToPixels</c>,
    /// the player's own <c>isFly</c> arm, which is damp-only (no speed cap, no brake deadzone: those
    /// belong to the NPC arm of <c>Unit.as:1934-1952</c>). Without it the bob's impulse accumulates
    /// with nothing to bleed it off and the player rises ~2 px per frame for ever. The <b>bob</b> —
    /// which is a content decision, not a physics one — <i>is</i> reproduced.</para>
    /// </summary>
    public static class FlightMath
    {
        /// <summary><c>maxSpeed *= 1.3</c> (<c>UnitPlayer.as:2502</c>).</summary>
        public const float SpeedMultiplier = 1.3f;

        /// <summary>
        /// <c>if(loc.sky) maxSpeed *= 3;</c> (<c>UnitPlayer.as:2463-2466</c>) — the sky room's walking
        /// ceiling multiplier. It sits BEFORE the <c>isFly</c> block, so a flying player in a sky room
        /// gets <c>walkSpeed * 3 * 1.3</c>; the Alicorn boost replaces the ceiling outright and applies
        /// its own <see cref="SkyBoostMultiplier"/> instead.
        /// </summary>
        public const float SkySpeedMultiplier = 3f;

        /// <summary>
        /// <c>if(loc.sky) maxSpeed *= 2;</c> inside the Alicorn boost arm (<c>UnitPlayer.as:2507-2510</c>).
        /// </summary>
        public const float SkyBoostMultiplier = 2f;

        /// <summary><c>_loc4_ = 0.5 * accel</c> (<c>:2514</c>) — the reduced acceleration.</summary>
        public const float AccelMultiplier = 0.5f;

        /// <summary>
        /// <c>_loc4_ = accel</c> (<c>:2505</c>) — the Alicorn boost's ramp. The boost arm sets the
        /// acceleration back to the FULL value; only the non-boost arm halves it.
        /// </summary>
        public const float AlicornBoostAccelMultiplier = 1f;

        /// <summary>
        /// The acceleration multiplier the <c>isFly</c> block leaves in <c>_loc4_</c>
        /// (<c>:2500-2516</c>): the boost arm restores full acceleration, the non-boost arm halves it.
        /// </summary>
        public static float AccelMultiplierFor(bool alicornBoostActive)
        {
            return alicornBoostActive ? AlicornBoostAccelMultiplier : AccelMultiplier;
        }

        /// <summary>
        /// The flying horizontal ceiling — AS3 <c>UnitPlayer.setSpeeds</c> <c>:2456-2516</c> as the
        /// ladder followed by the <c>isFly</c> multiply.
        ///
        /// <para><b>The ladder selects; the <c>isFly</c> block multiplies.</b> <c>:2463-2466</c>
        /// <c>if(loc.sky) maxSpeed *= 3;</c> runs first, then <c>:2472-2474</c>
        /// <c>if(isRun &amp;&amp; stay) maxSpeed = runSpeed;</c> — an <i>assignment</i>, so a grounded
        /// runner replaces the sky ×3 rather than compounding with it — and only then
        /// <c>:2500-2502</c> <c>if(isFly) maxSpeed *= 1.3;</c> scales whatever the ladder picked. A
        /// grounded flyer holding the run key therefore runs at <c>runSpeed * 1.3</c>; an airborne
        /// one (or a grounded one not running) flies at <c>walkSpeed * 1.3</c>, or
        /// <c>walkSpeed * 3 * 1.3</c> in a sky room.</para>
        ///
        /// <para><b>Why this is a function and not an inline ternary.</b> The port used to assign
        /// <c>walkSpeed * 1.3</c> in the flying branch outright, dropping the run term: for as long
        /// as <c>isFly</c> was set — the double-jump toggle, a potion, the Alicorn Armour, a sky
        /// room — Shift stopped sprinting even on the ground. The order (sky before run, run before
        /// the 1.3) is the whole content of the rule, so it is pinned on its own.</para>
        /// </summary>
        /// <param name="walkSpeed">AS3 <c>walkSpeed</c> — already multiplied by <c>allSpeedMult</c> and
        /// clamped to <c>pers.maxSpeed</c>.</param>
        /// <param name="runSpeed">AS3 <c>runSpeed</c> — <c>walkSpeed * runSpeedMult</c>, clamped the same way.</param>
        /// <param name="running">AS3 <c>isRun &amp;&amp; stay</c> — the run key held while standing on a support.</param>
        /// <param name="inSky"><c>loc.sky</c> — the Thunder Head arena.</param>
        public static float FlyingCeiling(float walkSpeed, float runSpeed, bool running, bool inSky)
        {
            float ladder = running
                ? runSpeed
                : walkSpeed * (inSky ? SkySpeedMultiplier : 1f);
            return ladder * SpeedMultiplier;
        }

        /// <summary><c>dy *= 0.96; dx *= 0.96</c> while the run key is held (<c>:738-739</c>).</summary>
        public const float RunDampPerFrame = 0.96f;

        /// <summary><c>dy *= 0.9; dx *= 0.9</c> otherwise (<c>:743-744</c>).</summary>
        public const float IdleDampPerFrame = 0.9f;

        /// <summary><c>this.t_fly += 0.1</c> per frame (<c>:746</c>) — the bob's phase step.</summary>
        public const float BobStepPerFrame = 0.1f;

        /// <summary><c>dy += Math.sin(t_fly) / 5</c> (<c>:754</c>).</summary>
        public const float BobDivisor = 5f;

        /// <summary>
        /// <c>levidy = accel * 0.25</c> (<c>:361</c>), expressed through the walk speed.
        ///
        /// <para><b>Derived from <c>walkSpeed</c>, not from
        /// <see cref="PFE.Data.Definitions.UnitDefinition.Acceleration"/>, for the same reason
        /// <see cref="SwimMath.UpImpulsePixelsPerFrame"/> is.</b> <c>AllData.as:22</c> authors
        /// littlepip as <c>&lt;move speed='7' accel='3.5'/&gt;</c>, so <c>levidy = 0.875</c>; the
        /// port's <c>UnitDef_Littlepip.asset</c> carries <c>acceleration: 2</c>, which would give
        /// 0.5 — a noticeably stiffer climb. <c>walkSpeed / 8</c> reproduces 0.875 from the value the
        /// asset does agree with (7), and stays correct if the acceleration field is ever fixed,
        /// because <c>accel == speed / 2</c> in that row.</para>
        /// </summary>
        public static float VerticalImpulsePixelsPerFrame(float walkSpeedPixelsPerFrame)
        {
            return walkSpeedPixelsPerFrame * 0.125f;
        }

        /// <summary>The hover bob for a given <c>t_fly</c>, in px per frame (<c>:754</c>).</summary>
        public static float Bob(float flightTime)
        {
            return (float)Math.Sin(flightTime) / BobDivisor;
        }

        /// <summary><c>t_fly += 0.1</c> (<c>:746</c>).</summary>
        public static float AdvanceFlightTime(float flightTime)
        {
            return AdvanceFlightTime(flightTime, 1f);
        }

        /// <summary>
        /// <c>t_fly += 0.1</c> per canonical 30 Hz frame (<c>:746</c>), advanced by the number of
        /// frames a motor step covers — the same <c>RateFramesPerStep</c> the motor scales the bob
        /// impulse by, so the two stay in step at any tick rate (one at 30 Hz, half a frame at 60 Hz).
        /// </summary>
        public static float AdvanceFlightTime(float flightTime, float frames)
        {
            return flightTime + BobStepPerFrame * frames;
        }

        /// <summary>The per-frame damping the oracle applies to both axes while flying.</summary>
        public static float DampPerFrame(bool runHeld)
        {
            return runHeld ? RunDampPerFrame : IdleDampPerFrame;
        }

        /// <summary>
        /// <see cref="DampPerFrame"/> re-expressed over a step of <paramref name="frames"/> canonical
        /// frames: <c>damp^frames</c>. One frame returns the factor untouched, so the 30 Hz sim path
        /// and the legacy path are bit-identical to a single per-frame multiply.
        /// </summary>
        public static float DampOverFrames(bool runHeld, float frames)
        {
            float damp = DampPerFrame(runHeld);
            return frames == 1f ? damp : (float)Math.Pow(damp, frames);
        }

        /// <summary>
        /// Whether a double-jump press becomes a flight toggle instead of a second jump —
        /// <c>if(this.dJump &amp;&amp; this.pers.ableFly &amp;&amp; loc.levitOn)</c>
        /// (<c>UnitPlayer.as:2713</c>).
        ///
        /// <para><b>The three terms, and which the port can answer.</b> <c>dJump</c> is "the
        /// double-jump is armed", which is exactly the port's <c>CanDoubleJump</c> air-jump branch —
        /// so the caller checks that first and this predicate only has to answer the other two.
        /// <c>ableFly</c> is <c>CharacterStats.ableFly</c>, written by <c>potion_fly</c>'s
        /// <c>&lt;sk id='ableFly' v1='1'/&gt;</c> (<c>AllData.as:6149</c>) and by an
        /// <c>ableFly</c> armour. <c>loc.levitOn</c> is a per-location permission the port does not
        /// model — every room allows it, which is the oracle's default for a normal interior, so it
        /// is not a term here rather than a silently assumed <c>true</c>.</para>
        /// </summary>
        public static bool TogglesFlight(int ableFly, bool submerged)
        {
            // Water wins (`:1364`, `isFly = false` on the submerged branch) — a swimmer who presses
            // jump twice must not take off under water.
            if (submerged) return false;
            return ableFly > 0;
        }

        // ── The Alicorn Armor's flight ────────────────────────────────────────────────────────
        //
        // The armour flies with the same `isFly` machinery and three overrides. Each is a separate
        // literal in the oracle, which is why they are separate here rather than one "alicorn flight"
        // constant.

        /// <summary>
        /// <c>levidy = accel * 0.5</c> in the armour versus <c>accel * 0.25</c> otherwise
        /// (<c>UnitPlayer.as:361-366</c>: the constructor doubles it <i>if</i>
        /// <c>World.w.alicorn</c>). <see cref="VerticalImpulsePixelsPerFrame"/> returns the
        /// quarter-accel form, so the armour's climb is that value times two.
        /// </summary>
        public const float AlicornClimbMultiplier = 2f;

        /// <summary>
        /// <c>maxSpeed = runSpeed * pers.alicornFlyMult</c> — the Shift-accelerated ceiling
        /// (<c>UnitPlayer.as:2503-2508</c>). <c>alicornFlyMult</c> is the <c>tele</c> skill's row
        /// (<c>AllData.as:5223</c>, <c>v0='1' vd='0.1'</c>), so a higher Telekinesis tier flies faster
        /// — the wiki's "the higher your skill level, the higher your maximum speed".
        /// </summary>
        public static float AlicornFlySpeed(float runSpeed, float alicornFlyMult)
        {
            return runSpeed * alicornFlyMult;
        }

        /// <summary>
        /// <c>World.w.alicorn &amp;&amp; ctr.keyRun &amp;&amp; mana &gt; 20</c> (<c>:2503</c>) — the
        /// Shift boost is only available with more than 20 points of the magic budget left, which is
        /// also the gate the mana drain shares (<c>:1333</c>).
        /// </summary>
        public static bool AlicornBoostActive(bool alicorn, bool runHeld, float mana)
        {
            return alicorn && runHeld && mana > AlicornBoostManaFloor;
        }

        /// <summary><c>mana &gt; 20</c> (<c>:2503</c>, <c>:1333</c>).</summary>
        public const float AlicornBoostManaFloor = 20f;

        /// <summary>
        /// <c>ctr.keyLeft || ctr.keyRight || ctr.keyBeUp</c> (<c>:1333</c>) — the drain needs a
        /// direction, so hovering with Shift held costs nothing.
        /// </summary>
        public static bool HasFlightDirection(float moveX, float moveY)
        {
            return moveX > 0.5f || moveX < -0.5f || moveY > 0.5f;
        }
    }
}
