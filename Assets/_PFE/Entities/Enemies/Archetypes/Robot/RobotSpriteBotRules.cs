using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// Pure rules for AS3 <c>UnitSpriteBot</c> (<c>fe/unit/UnitSpriteBot.as</c>) — the constants and
    /// state transitions the robot family needs without a live component.
    ///
    /// <para><b>Coast damping.</b> <c>UnitSpriteBot.forces()</c> (<c>:41-52</c>) overrides the base
    /// <c>isFly</c> arm outright: while flying it only multiplies <c>dx</c>/<c>dy</c> by <c>0.95</c>
    /// per frame — no <c>maxSpeed</c> cap and no <c>brake</c> dead-zone. That is why the seam is
    /// <see cref="PFE.Systems.Physics.UnitFlyPhysics.ApplyCoast"/> rather than
    /// <c>UnitFlyPhysics.ApplyBrake</c>: a spritebot's roll can reach
    /// <c>runSpeed = maxSpeed * 1.5</c> (≈ 15.6 px/f for the authored <c>speed='8'</c> plus the
    /// ±1 jitter, <c>:24-26</c>) and must not be trimmed back to <c>moveSpeed</c> 8, and a slow
    /// coast below <c>brake = 1</c> must keep decaying instead of being zeroed.</para>
    ///
    /// <para><b>Alarm and sleep.</b> <c>setNull(true)</c> (<c>:54-64</c>) sleeps the unit at
    /// <c>vision = 0.3</c>, <c>aiState = 0</c> and an <c>aiTCh</c> of <c>floor(rand * 50) + 5</c>;
    /// <c>alarma()</c> (<c>:72-80</c>) calls <c>zlo()</c> (<c>:86-94</c>) when the unit is alive
    /// (<c>sost == 1</c>), which raises <c>vision = 1</c>, sets <c>aiState = 1</c>, parks the visual
    /// on frame 2 and sets <c>aiTCh = 3</c>.</para>
    /// </summary>
    public static class RobotSpriteBotRules
    {
        /// <summary><c>dx *= 0.95; dy *= 0.95;</c> — <c>UnitSpriteBot.as:45-46</c>.</summary>
        public const float CoastDampingPerFrame = 0.95f;

        /// <summary><c>elast = 0.8</c> — <c>UnitSpriteBot.as:30</c>. Zeroed on death by <c>Unit.as:4371</c>.</summary>
        public const float WallElasticity = 0.8f;

        /// <summary><c>runSpeed = maxSpeed * 1.5</c> — <c>UnitSpriteBot.as:26</c>.</summary>
        public const float RunSpeedMultiplier = 1.5f;

        /// <summary><c>vision = 0.3</c> in <c>setNull(true)</c> — <c>UnitSpriteBot.as:60</c>.</summary>
        public const float AsleepVision = 0.3f;

        /// <summary><c>vision = 1</c> in <c>zlo()</c> — <c>UnitSpriteBot.as:88</c>.</summary>
        public const float AwakeVision = 1f;

        /// <summary><c>aiState = 0</c> in <c>setNull(true)</c> — <c>UnitSpriteBot.as:61</c>.</summary>
        public const int AsleepAiState = 0;

        /// <summary><c>aiState = 1</c> in <c>zlo()</c> — <c>UnitSpriteBot.as:89</c>.</summary>
        public const int AwakeAiState = 1;

        /// <summary><c>aiTCh = 3</c> after <c>alarma()</c> — <c>UnitSpriteBot.as:78</c>.</summary>
        public const int AlarmTimerTicks = 3;

        /// <summary><c>vis.osn.gotoAndStop(1)</c> in <c>setNull(true)</c> — <c>UnitSpriteBot.as:59</c>.</summary>
        public const int AsleepVisualFrame = 1;

        /// <summary><c>vis.osn.gotoAndStop(2)</c> in <c>zlo()</c> — <c>UnitSpriteBot.as:92</c>.</summary>
        public const int AwakeVisualFrame = 2;

        /// <summary><c>floor(Math.random() * 50) + 5</c> — <c>UnitSpriteBot.as:62</c>.</summary>
        public const int SetNullTimerMinTicks = 5;

        /// <summary>The <c>Math.random() * 50</c> roll range — <c>UnitSpriteBot.as:62</c>.</summary>
        public const int SetNullTimerRollRange = 50;

        /// <summary>
        /// <c>aiTCh = Math.floor(Math.random() * 50) + 5</c> (<c>UnitSpriteBot.as:62</c>) for a
        /// zero-based roll in <c>0..49</c>.
        /// </summary>
        public static int SetNullTimerTicks(int roll)
            => SetNullTimerMinTicks + Mathf.Clamp(roll, 0, SetNullTimerRollRange - 1);

        /// <summary>
        /// AS3 <c>Unit.vision</c> for a spritebot's <c>aiState</c>: asleep/awake holds the two values
        /// <c>setNull</c> and <c>zlo</c> write (<c>UnitSpriteBot.as:60</c>, <c>:88</c>).
        /// </summary>
        public static float VisionFor(int aiState)
            => aiState == AsleepAiState ? AsleepVision : AwakeVision;

        /// <summary>
        /// The <c>vis.osn</c> frame for an <c>aiState</c>: frame 1 while asleep, frame 2 after
        /// <c>zlo()</c> (<c>UnitSpriteBot.as:59</c>, <c>:90-93</c>).
        /// </summary>
        public static int VisualFrameFor(int aiState)
            => aiState == AsleepAiState ? AsleepVisualFrame : AwakeVisualFrame;
    }
}
