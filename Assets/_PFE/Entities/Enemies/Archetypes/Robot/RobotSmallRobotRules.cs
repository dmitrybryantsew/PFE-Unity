using System;
using PFE.Data.Definitions;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// Pure rules for the four bespoke <c>extends Unit</c> small robots — <c>UnitVortex</c>,
    /// <c>UnitMsp</c>, <c>UnitRoller</c>/<c>UnitRoller2</c> and <c>UnitSpriteBot</c>. Unity-free math
    /// taken line for line from their AS3 <c>control()</c>/<c>animate()</c>/<c>setLevel()</c> bodies so
    /// the thresholds and constants can be asserted without a scene.
    /// </summary>
    public static class RobotSmallRobotRules
    {
        // ── UnitVortex (UnitVortex.as:16-198) ─────────────────────────────────────────────────────

        /// <summary><c>destroy = 20</c> (<c>UnitVortex.as:31</c>) — the tile power of a wall hit.</summary>
        public const float VortexWallDestroyPower = 20f;

        /// <summary>The decal type the wall hit passes to <c>loc.hitTile</c>: 4, the impact mark.</summary>
        public const DecalType VortexWallDecal = DecalType.ImpactSmall;

        /// <summary>The wall bounce elasticity (<c>elast = 0.8</c>, <c>UnitVortex.as:27</c>).</summary>
        public const float VortexWallBounceElast = 0.8f;

        /// <summary><c>iskr.cast</c> particle id (<c>UnitVortex.as:29</c>).</summary>
        public const string VortexCutSparkId = "iskr_bul";

        /// <summary><c>Snd.ps("vortex_cut", …)</c> (<c>UnitVortex.as:183</c>).</summary>
        public const string VortexCutSoundId = "vortex_cut";

        /// <summary><c>Math.floor(Math.random() * 5 + 3)</c> — 3..7 sparks.</summary>
        public const int VortexCutSparkMin = 3;
        public const int VortexCutSparkMaxExclusive = 8;

        /// <summary><c>turnY != 0</c> vertical bounce: <c>dy = -dy * 0.5</c> (<c>UnitVortex.as:186-190</c>).</summary>
        public static float VortexBounceVerticalVelocity(float dy) => -dy * 0.5f;

        /// <summary><c>iskr.cast(loc, X + 15 * storona, Y - 15, …)</c> in port y-up pixels.</summary>
        public static Vector2 VortexCutSparkPosition(Vector2 feetPixels, int storona)
            => feetPixels + new Vector2(15f * (storona >= 0 ? 1f : -1f), 15f);

        /// <summary><c>if(turnX != 0) storona = turnX</c> — the wall bounce velocity with <c>elast</c>.</summary>
        public static float VortexWallBounceHorizontal(float dx, int turnX)
        {
            float magnitude = Mathf.Abs(dx) * VortexWallBounceElast;
            return turnX >= 0 ? magnitude : -magnitude;
        }

        /// <summary><c>attKorp(celUnit, 1)</c> (<c>UnitVortex.as:193-196</c>) — contact damage scale 1.0.</summary>
        public const float VortexContactDamageScale = 1f;

        /// <summary><c>alarma()</c>: <c>aiState = 2; aiTCh = 3;</c> (<c>UnitVortex.as:85-93</c>).</summary>
        public const int VortexAlarmState = 2;
        public const int VortexAlarmTimerTicks = 3;
        public const int VortexMaxSpok = 30;

        /// <summary><c>br += (dx * 2.5 - br) / 4</c> (<c>UnitVortex.as:97</c>).</summary>
        public static float StepVortexSpin(float br, float dx) => br + (dx * 2.5f - br) * 0.25f;

        /// <summary><c>vis.osn.rotation = br * storona</c> (<c>UnitVortex.as:98</c>), in degrees.</summary>
        public static float VortexVisualRotationDegrees(float br, int storona)
            => br * (storona >= 0 ? 1f : -1f);

        // ── UnitRoller / UnitRoller2 (UnitRoller.as:19-306) ───────────────────────────────────────

        /// <summary><c>id += tr</c> for <c>tr &gt;= 2</c> (<c>UnitRoller.as:46-49</c>).</summary>
        public const string Roller2Id = "roller2";

        public static bool IsRoller2(string unitId)
            => string.Equals(unitId, Roller2Id, StringComparison.Ordinal);

        /// <summary>
        /// <c>celDX &lt; optDistAtt &amp;&amp; celDX &gt; -optDistAtt &amp;&amp; celDY &lt; 80 &amp;&amp; celDY &gt; -80</c>
        /// (<c>UnitRoller.as:287-290</c>, <c>optDistAtt = 100</c> at <c>:27</c>).
        /// </summary>
        public static bool RollerAttackWindow(float celDx, float celDy)
            => celDx < 100f && celDx > -100f && celDy < 80f && celDy > -80f;

        /// <summary><c>attKorp(celUnit, 1)</c> (<c>UnitRoller.as:289</c>) — scale 1.0, not 1.2.</summary>
        public const float RollerAttackDamageScale = 1f;

        /// <summary><c>this.jump(0.3)</c> at the tail of <c>attack()</c> (<c>UnitRoller.as:291</c>).</summary>
        public const float RollerPostAttackJumpForce = 0.3f;

        /// <summary><c>if(isPlav) die()</c> (<c>UnitRoller.as:147-151</c>).</summary>
        public static bool RollerDiesInWater(bool inWater, bool fullySubmerged)
            => inWater || fullySubmerged;

        /// <summary><c>explosion(dam * 4, Unit.D_PLASMA, 150, 0, 20, 30, 9)</c> (<c>UnitRoller.as:82</c>).</summary>
        public const float Roller2PlasmaDamageScale = 4f;
        public const float Roller2ExplosionRadiusPixels = 150f;
        public const float Roller2ExplosionKnockback = 20f;
        public const float Roller2ExplosionDestroyTiles = 30f;
        public const DecalType Roller2ExplosionDecal = DecalType.Explosive;
        public const float Roller2AlarmRadiusPixels = 500f;

        /// <summary>
        /// <c>animate()</c> frame selection (<c>UnitRoller.as:88-113</c>): frame 1 while idle, frame 2
        /// once hostile and within 200 px of the player, returning to frame 1 beyond 600 px.
        /// </summary>
        public static int RollerFrameFor(int currentFrame, int aiState, float rasst2)
        {
            if (aiState == 0) return 1;
            if (rasst2 < 200f * 200f && currentFrame == 1) return 2;
            if (rasst2 > 600f * 600f && currentFrame == 2) return 1;
            return currentFrame;
        }

        /// <summary><c>rollDr = dx * 1.5</c> (<c>UnitRoller.as:108</c>).</summary>
        public static float RollerRollDr(float dx) => dx * 1.5f;

        // ── UnitMsp (UnitMsp.as:15-386) ──────────────────────────────────────────────────────────

        /// <summary>The <c>exp</c> arm: <c>explosion(dam, tipDamage, 150, 0, 20, 30, 9)</c> (<c>UnitMsp.as:151</c>).</summary>
        public const float MspExplosionRadiusPixels = 150f;
        public const float MspExplosionKnockback = 20f;
        public const float MspExplosionDestroyTiles = 30f;
        public const DecalType MspExplosionDecal = DecalType.Explosive;
        public const float MspAlarmRadiusPixels = 1500f;

        /// <summary><c>D_EXPL</c> — the fixed blast tip for the self-destruct (<c>UnitMsp.as:151</c>).</summary>
        public const DamageType MspExplosionDamageType = DamageType.Explosive;

        /// <summary>
        /// <c>(X - celUnit.X)^2 + (Y - celUnit.Y + celUnit.scY / 2)^2 &lt; 100 * 100</c>
        /// (<c>UnitMsp.as:368-374</c>) — the self-destruct trigger distance from this unit's feet to
        /// the target's body centre.
        /// </summary>
        public const float MspSelfDestructDistancePixels = 100f;

        public static bool MspShouldSelfDestruct(Vector2 selfFeetPixels, Vector2 targetCentrePixels)
        {
            Vector2 d = targetCentrePixels - selfFeetPixels;
            return d.x * d.x + d.y * d.y < MspSelfDestructDistancePixels * MspSelfDestructDistancePixels;
        }

        /// <summary><c>UnitMsp.setLevel</c> (<c>UnitMsp.as:154-164</c>): HP ×1.12, damage ×1.20, observation bonus.</summary>
        public const float MspHpPerLevel = 0.12f;
        public const float MspDamagePerLevel = 0.20f;
        public const float MspObservationPerLevel = 0.6f;
        public const float MspObservationCap = 15f;

        public static float MspHpScale(int level) => 1f + ClampLevel(level) * MspHpPerLevel;
        public static float MspDamageScale(int level) => 1f + ClampLevel(level) * MspDamagePerLevel;

        /// <summary><c>observ += Math.min(param1 * 0.6, 15) * (0.9 + Math.random() * 0.2)</c>.</summary>
        public static float MspObservationBonus(int level, float roll01)
        {
            float baseBonus = ClampLevel(level) * MspObservationPerLevel;
            if (baseBonus > MspObservationCap) baseBonus = MspObservationCap;
            return baseBonus * (0.9f + roll01 * 0.2f);
        }

        /// <summary>AS3 <c>UnitMsp.ceP</c> values (<c>UnitMsp.as:43-67</c>): 0 none, 1 ceiling, 2 left wall, 3 right wall.</summary>
        public const int MspMountNone = 0;
        public const int MspMountCeiling = 1;
        public const int MspMountLeft = 2;
        public const int MspMountRight = 3;

        public readonly struct MspMountResult
        {
            public readonly int Side;
            public readonly Vector2 OffsetPixels;

            public MspMountResult(int side, Vector2 offsetPixels)
            {
                Side = side;
                OffsetPixels = offsetPixels;
            }
        }

        /// <summary>
        /// <c>UnitMsp.putLoc</c>'s mount tests (<c>UnitMsp.as:43-67</c>). Probes are evaluated in the
        /// oracle's order: air below feet first, then ceiling, left wall, right wall. Offsets are
        /// room-local pixels in <b>port y-up</b> space.
        /// </summary>
        public static MspMountResult DetectMspMount(
            bool airBelowFeet,
            bool wallAtCeilingProbe,
            bool wallAtLeftProbe,
            bool wallAtRightProbe,
            float widthPixels,
            float heightPixels)
        {
            if (!airBelowFeet)
            {
                return new MspMountResult(MspMountNone, Vector2.zero);
            }

            if (wallAtCeilingProbe)
            {
                return new MspMountResult(MspMountCeiling,
                    new Vector2(0f, 40f - heightPixels - 1f));
            }

            if (wallAtLeftProbe)
            {
                return new MspMountResult(MspMountLeft,
                    new Vector2(-((40f - widthPixels) * 0.5f - 1f), 0f));
            }

            if (wallAtRightProbe)
            {
                return new MspMountResult(MspMountRight,
                    new Vector2((40f - widthPixels) * 0.5f - 1f, 0f));
            }

            return new MspMountResult(MspMountNone, Vector2.zero);
        }

        /// <summary>
        /// <c>UnitMsp.setVisPos</c>'s rotation (<c>UnitMsp.as:75-105</c>): AS3 uses clockwise-positive
        /// degrees, so the Unity z rotation mirrors the wall cases (90° → −90°, −90° → +90°).
        /// </summary>
        public static float MspMountVisualRotationUnityDegrees(int side)
        {
            switch (side)
            {
                case MspMountCeiling: return 180f;
                case MspMountLeft:    return -90f;
                case MspMountRight:   return 90f;
                default:              return 0f;
            }
        }

        /// <summary><c>UnitMsp.setVisPos</c>'s visual offset, relative to the unit's feet, port y-up pixels.</summary>
        public static Vector2 MspMountVisualOffsetPixels(int side, float widthPixels, float heightPixels)
        {
            switch (side)
            {
                case MspMountCeiling: return new Vector2(0f, heightPixels);
                case MspMountLeft:    return new Vector2(-widthPixels * 0.5f, heightPixels * 0.5f);
                case MspMountRight:   return new Vector2(widthPixels * 0.5f, heightPixels * 0.5f);
                default:              return Vector2.zero;
            }
        }

        /// <summary>
        /// <c>UnitMsp.animate()</c> (<c>UnitMsp.as:107-139</c>): stay for aiState 0/1, wake for 2/4,
        /// walk while grounded/levitated, else jump.
        /// </summary>
        public static string MspAnimState(int aiState, bool grounded, bool levitated)
        {
            if (aiState == 0 || aiState == 1) return "stay";
            if (aiState == 2 || aiState == 4) return "wake";
            if (grounded || levitated) return "walk";
            return "jump";
        }

        // ── UnitSpriteBot (UnitSpriteBot.as:17-177) ──────────────────────────────────────────────

        /// <summary><c>if(isrnd(0.1)) currentWeapon.attack()</c> (<c>UnitSpriteBot.as:172</c>).</summary>
        public const float SpriteBotAttackChance = 0.1f;

        /// <summary><c>vision = 1</c> in <c>zlo()</c>, <c>vision = 0.3</c> in <c>setNull(true)</c> (<c>:86-94, :54-61</c>).</summary>
        public const float SpriteBotHostileVisionPower = 1f;
        public const float SpriteBotCalmVisionPower = 0.3f;

        /// <summary><c>vis.osn.gotoAndStop(2)</c> hostile, frame 1 calm (<c>UnitSpriteBot.as:54-61, :86-94</c>).</summary>
        public const int SpriteBotCalmCell = 0;
        public const int SpriteBotHostileCell = 1;

        private static int ClampLevel(int level) => level > 0 ? level : 0;
    }
}
