using System;
using UnityEngine;

namespace PFE.Sim.Units
{
    /// <summary>
    /// Pure arithmetic for <c>UnitEqd</c>'s teleport (<c>UnitAIRobot.actPort</c>,
    /// <c>UnitAIRobot.as:496-573</c>): destination candidate generation, grid snapping, the three
    /// clamps and the charge/cooldown rolls. All coordinates are AS3 room-local pixels (x right,
    /// y <b>down</b>) until the final conversion, because every literal in the oracle is written in
    /// that space and converting early is how the Y mirror goes missing.
    /// </summary>
    public static class RobotTeleportRules
    {
        /// <summary><c>internal var kol_port:int = 5;</c> (<c>UnitAIRobot.as:22</c>).</summary>
        public const int DefaultCharges = 5;

        /// <summary><c>if(hero == 1) { this.kol_port = 20; }</c> (<c>UnitAIRobot.as:64-67</c>).</summary>
        public const int HeroCharges = 20;

        /// <summary><c>while(_loc5_ &lt;= 20)</c> (<c>UnitAIRobot.as:502</c>).</summary>
        public const int MaxAttempts = 20;

        /// <summary><c>this.t_port = Math.floor(Math.random() * 90 + 150);</c> (<c>:562</c>).</summary>
        public const int FoundTargetCooldownMin = 150;
        public const int CooldownRollSpan = 90;

        /// <summary><c>this.t_port = Math.floor(Math.random() * 90 + 30);</c> (<c>:566</c>).</summary>
        public const int NoTargetCooldownMin = 30;

        /// <summary><c>aiTCh = Math.floor(Math.random() * 30) + 20;</c> (<c>:561</c>).</summary>
        public const int AmbushPauseMinTicks = 20;
        public const int AmbushPauseSpanTicks = 30;

        /// <summary><c>{ "rx": scX, "ry": scY, "kol": 30 }</c> on the departure <c>tele</c> emit.</summary>
        public const int DepartureParticleCount = 30;

        /// <summary>
        /// The charge count a hero-tier placement starts with. AS3's <c>setHero</c> checks
        /// <c>hero == 1</c>; the port's <c>HeroTier</c> is the same value.
        /// </summary>
        public static int ChargesForHeroTier(int heroTier) => heroTier == 1 ? HeroCharges : DefaultCharges;

        /// <summary>Cooldown ticks <c>actPort</c> arms after a successful teleport.</summary>
        public static int CooldownAfterTeleport(bool foundTarget, int roll)
        {
            int clamped = ClampRoll(roll, CooldownRollSpan - 1);
            return (foundTarget ? FoundTargetCooldownMin : NoTargetCooldownMin) + clamped;
        }

        /// <summary>Ambush pause length when the teleport lands with a target in sight.</summary>
        public static int AmbushPauseTicks(int roll)
            => AmbushPauseMinTicks + ClampRoll(roll, AmbushPauseSpanTicks - 1);

        /// <summary>
        /// One candidate of <c>actPort</c>'s 20-iteration loop, in the oracle's own AS3 room-local
        /// pixels (y down). Attempts 1–4 try behind/in-front of the target, 5–9 a wider ring around it
        /// with a ±80 px vertical offset, and 10–20 anywhere in the room. The clamps match
        /// <c>:533-550</c> and are applied BEFORE the caller tests <c>collisionAll</c>.
        /// </summary>
        /// <param name="attempt">1-based loop index.</param>
        /// <param name="randomRoomOnly">
        /// <c>actPort(param1 = true)</c> — skips both target-relative arms and uses room-wide picks.
        /// </param>
        /// <param name="targetAs3">The target (player) position, AS3 room-local pixels.</param>
        /// <param name="targetFacing">AS3 <c>storona</c> — <c>+1</c> right, <c>-1</c> left.</param>
        /// <param name="limitX">AS3 <c>loc.limX</c> in pixels.</param>
        /// <param name="limitY">AS3 <c>loc.limY</c> in pixels.</param>
        /// <param name="selfWidth"><c>scX</c> in pixels.</param>
        /// <param name="selfHeight"><c>scY</c> in pixels.</param>
        /// <param name="tileSize">AS3 <c>World.tileX</c>/<c>tileY</c> — 40 px.</param>
        /// <param name="next01">Uniform <c>[0,1)</c> source; called in the oracle's draw order.</param>
        public static Vector2 PickDestinationAs3(
            int attempt,
            bool randomRoomOnly,
            Vector2 targetAs3,
            int targetFacing,
            float limitX,
            float limitY,
            float selfWidth,
            float selfHeight,
            float tileSize,
            Func<float> next01)
        {
            float x;
            float y;
            int facing = targetFacing < 0 ? -1 : 1;

            if (attempt < 5 && !randomRoomOnly)
            {
                float roll = next01();
                float distance = next01() * 300f + 200f;
                x = roll < 0.7f
                    ? targetAs3.x - facing * distance
                    : targetAs3.x + facing * distance;
                y = targetAs3.y;
            }
            else if (attempt < 10 && !randomRoomOnly)
            {
                float roll = next01();
                float distance = next01() * 800f + 200f;
                x = roll < 0.5f
                    ? targetAs3.x - facing * distance
                    : targetAs3.x + facing * distance;
                y = targetAs3.y + next01() * 160f - 80f;
            }
            else
            {
                x = next01() * limitX;
                y = next01() * limitY;
            }

            // Math.round(x / tileX) * tileX — Flash's half-up rounding.
            x = (float)Math.Floor(x / tileSize + 0.5f) * tileSize;
            // Math.ceil(y / tileY) * tileY - 1 — feet one pixel above a tile boundary.
            y = (float)Math.Ceiling(y / tileSize) * tileSize - 1f;

            if (x < selfWidth) x = selfWidth;
            if (y < selfHeight + 40f) y = selfHeight + 40f;
            if (x > limitX - selfWidth) x = limitX - selfWidth;
            if (y > limitY - 40f) y = limitY - 40f;

            return new Vector2(x, y);
        }

        /// <summary>
        /// Convert an AS3 room-local point (y down) to the port's room-local pixels (y up). The
        /// mirror is <c>limitY - as3Y</c>, the same relation as
        /// <c>WorldCoordinates.As3YToUnityLocalY</c>.
        /// </summary>
        public static Vector2 As3ToPortLocal(Vector2 as3, float limitY)
            => new Vector2(as3.x, limitY - as3.y);

        /// <summary>The inverse of <see cref="As3ToPortLocal"/>.</summary>
        public static Vector2 PortToAs3Local(Vector2 portLocal, float limitY)
            => new Vector2(portLocal.x, limitY - portLocal.y);

        static int ClampRoll(int roll, int max)
        {
            if (roll < 0) return 0;
            return roll > max ? max : roll;
        }
    }
}
