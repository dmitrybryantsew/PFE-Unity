using System;
using UnityEngine;

namespace PFE.Sim.Units
{
    /// <summary>
    /// Pure rules for AS3 <c>UnitDron</c> (<c>fe/unit/UnitDron.as:47-354</c>) — the four flying robots
    /// <c>dron1</c>, <c>dron2</c>, <c>dron3</c> and the mega-drone <c>dront</c> (<c>tr == 100</c>).
    ///
    /// <para><b>Unity-free of scene state on purpose.</b> Every threshold and formula is transcribed
    /// from the oracle's <c>control()</c>/<c>forces()</c>/<c>animate()</c>/<c>udarBullet()</c> bodies so
    /// they can be asserted offline instead of only through a live <c>MonoBehaviour</c>.</para>
    ///
    /// <para><b>Sign convention.</b> Functions whose name says <c>As3</c> or whose arguments are the
    /// oracle's <c>celDX</c>/<c>celDY</c>/<c>celY</c> work in AS3's <b>y-down</b> pixel frame
    /// (<see cref="RobotMovementRules.CelDy"/> does the same). Functions that take or return a whole
    /// velocity vector take the port's <b>y-up</b> pixels-per-30-Hz-frame frame — the frame
    /// <c>UnitController.VelocityPixelsPerFrame</c> uses — and say so in their remarks.</para>
    /// </summary>
    public static class DroneRules
    {
        // ── Identity (UnitDron.as:47-81) ────────────────────────────────────────────────────────

        /// <summary><c>if(this.tr == 100) id = "dront";</c> (<c>UnitDron.as:54-57</c>).</summary>
        public const string MegaDronUnitId = "dront";

        /// <summary><c>if(this.tr == 100) vis = visualMegaDron;</c> (<c>UnitDron.as:60-63</c>).</summary>
        public const string MegaDronVisualClass = "visualMegaDron";

        /// <summary><c>if(this.tr == 100)</c> — the mega-drone variant (<c>UnitDron.as:51, 54, 60, 72</c>).</summary>
        public const int MegaDronTr = 100;

        /// <summary><c>if(this.tr == 2) this.aiAgr = true;</c> (<c>UnitDron.as:79-81</c>).</summary>
        public const int AggressiveTr = 2;

        /// <summary>The only variant that deflects bullets in <c>udarBullet</c> (<c>UnitDron.as:323</c>).</summary>
        public const int DeflectorTr = 3;

        /// <summary><c>vis.osn.scaleX = vis.osn.scaleY = 1.5;</c> (<c>UnitDron.as:74</c>).</summary>
        public const float MegaDronVisualScale = 1.5f;

        /// <summary><c>this.tr</c> recovered from the unit id the spawner composed.</summary>
        public static int VariantFor(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return 0;
            if (string.Equals(unitId, MegaDronUnitId, StringComparison.Ordinal)) return MegaDronTr;
            if (!unitId.StartsWith("dron", StringComparison.Ordinal)) return 0;

            int value = 0;
            bool any = false;
            for (int i = 4; i < unitId.Length; i++)
            {
                char c = unitId[i];
                if (c < '0' || c > '9') return 0;
                value = value * 10 + (c - '0');
                any = true;
            }

            return any ? value : 0;
        }

        /// <summary><c>this.aiAgr</c> — true only for <c>dron2</c> (<c>tr == 2</c>) and <c>dront</c> (<c>tr == 100</c>).</summary>
        public static bool IsAggressive(int tr) => tr == AggressiveTr || tr == MegaDronTr;

        /// <summary><c>tr &gt;= 100</c> — the mega-drone's hold point and 1.5× body scale (<c>UnitDron.as:72-77, 173-181</c>).</summary>
        public static bool IsMegaDron(int tr) => tr >= MegaDronTr;

        /// <summary><c>this.tr == 3</c> — the Enclave drone that deflects bullets.</summary>
        public static bool HasBulletDeflection(int tr) => tr == DeflectorTr;

        /// <summary>
        /// <c>if(this.tr == 100) nazv = "";</c> (<c>UnitDron.as:76</c>) — the mega-drone is the one
        /// robot with no nameplate, so its display name resolves to empty rather than the raw id.
        /// </summary>
        public static bool HidesUnitName(string unitId)
            => string.Equals(unitId, MegaDronUnitId, StringComparison.Ordinal);

        // ── Speeds and state ladder (UnitDron.as:65-66, 152-186, 269-276) ────────────────────────

        /// <summary><c>walkSpeed = maxSpeed;</c> (<c>UnitDron.as:65</c>).</summary>
        public static float WalkSpeed(float maxSpeed) => maxSpeed;

        /// <summary><c>runSpeed = maxSpeed * 3;</c> (<c>UnitDron.as:66</c>).</summary>
        public static float RunSpeed(float walkSpeed) => walkSpeed * RunSpeedRatio;

        /// <summary><c>walkSpeed = maxSpeed; runSpeed = maxSpeed * 3;</c> (<c>UnitDron.as:65-66</c>).</summary>
        public const float RunSpeedRatio = 3f;

        /// <summary>
        /// <c>if(aiState == 0) maxSpeed = walkSpeed; else maxSpeed = runSpeed;</c>
        /// (<c>UnitDron.as:269-276</c>) — only the idle state walks; aggro, investigate and retreat
        /// all fly at run speed.
        /// </summary>
        public static float MaxSpeedForState(float walkSpeed, float runSpeed, int aiState)
            => aiState == 0 ? walkSpeed : runSpeed;

        /// <summary><c>internal var maxSpok:int = 30;</c> (<c>Unit.as:362</c>).</summary>
        public const int MaxSpok = 30;

        /// <summary>AS3 state 0 — idle, drifting at walk speed.</summary>
        public const int StateIdle = 0;
        /// <summary>AS3 state 1 — aggro, chasing and firing.</summary>
        public const int StateAggro = 1;
        /// <summary>AS3 state 2 — investigate, flying at run speed without firing.</summary>
        public const int StateInvestigate = 2;
        /// <summary>AS3 state 3 — retreat, the post-contact knock-back state.</summary>
        public const int StateRetreat = 3;

        /// <summary>
        /// <c>if(aiSpok == 0) aiState = 0; else if(aiSpok &gt;= maxSpok) aiState = 1; else aiState = 2;</c>
        /// (<c>UnitDron.as:163-172</c>).
        /// </summary>
        public static int StateFromSpok(int aiSpok)
        {
            if (aiSpok == 0) return StateIdle;
            return aiSpok >= MaxSpok ? StateAggro : StateInvestigate;
        }

        /// <summary><c>aiTCh = Math.floor(Math.random() * 100) + 100;</c> (<c>UnitDron.as:173</c>).</summary>
        public const int StateTimerMin = 100;
        public const int StateTimerSpan = 100;

        /// <summary><c>internal var aiTCh:int = Math.floor(Math.random() * 10);</c> (<c>Unit.as:358</c>).</summary>
        public const int InitialTimerRollSpan = 10;

        /// <summary>
        /// <c>alarma()</c>: <c>if(sost == 1) { aiState = 2; aiTCh = 3; }</c> (<c>UnitDron.as:142-150</c>).
        /// </summary>
        public const int AlarmState = StateInvestigate;
        public const int AlarmTimerTicks = 3;

        /// <summary><c>aiTCh % 10 == 1</c> — the sighting / steering cadence (<c>UnitDron.as:226</c>).</summary>
        public const int CadenceTicks = 10;

        // ── Steering (UnitDron.as:189-302) ──────────────────────────────────────────────────────

        /// <summary><c>internal var atkDist:Number = 250;</c> (<c>UnitDron.as:21</c>).</summary>
        public const float AttackDistancePixels = 250f;

        /// <summary><c>aiState == 0 ? accel / 2 : accel</c> (<c>UnitDron.as:237</c>).</summary>
        public const float IdleAccelerationScale = 0.5f;

        /// <summary><c>this.t_float += 0.97;</c> (<c>UnitDron.as:260</c>).</summary>
        public const float FloatPhaseStep = 0.97f;

        /// <summary><c>celX = X + (Math.random() * 300 + 400) * (isrnd() ? 1 : -1);</c> (<c>UnitDron.as:178-181</c>).</summary>
        public const float IdleWanderMinPixels = 400f;
        public const float IdleWanderSpanPixels = 300f;

        /// <summary>
        /// <c>setCel(null, celX + Math.random() * 80 - 40, celY + Math.random() * 80 - 40);</c>
        /// (<c>UnitDron.as:233</c>, and the same ±40 pair in the wall-bump re-roll at <c>:294</c>).
        /// </summary>
        public const float CelJitterHalfPixels = 40f;

        /// <summary><c>if(aiState == 0) celX = X + 400 * storona;</c> (<c>UnitDron.as:288-291</c>).</summary>
        public const float WallTurnIdleCelOffsetPixels = 400f;

        /// <summary><c>if(this.stuk &gt; 5) setCel(null, celX + (Math.random() * 80 + 40) * storona, …);</c> (<c>UnitDron.as:292-295</c>).</summary>
        public const int WallStukThreshold = 5;
        public const float WallTurnJitterMinPixels = 40f;
        public const float WallTurnJitterSpanPixels = 80f;

        /// <summary>
        /// <c>if(turnY &lt; 0) dy = -6;</c> (<c>UnitDron.as:297-301</c>) — a ceiling bump gives a 6
        /// px/frame upward impulse. AS3's <c>dy</c> is down-positive, so the port's upward speed is
        /// <b>+6</b>.
        /// </summary>
        public const float CeilingTurnUpVelocityPixelsPerFrame = 6f;

        /// <summary><c>celY += 20;</c> on a landed contact attack (<c>UnitDron.as:311</c>), AS3 y-down px.</summary>
        public const float RetreatCelYOffset = 20f;

        /// <summary><c>aiTCh = Math.floor(Math.random() * 20) + 20;</c> (<c>UnitDron.as:312</c>).</summary>
        public const int RetreatTimerMin = 20;
        public const int RetreatTimerSpan = 20;

        /// <summary><c>aiSpok = maxSpok + 10;</c> on a sighting (<c>UnitDron.as:228</c>).</summary>
        public const int SightingSpok = MaxSpok + 10;

        /// <summary><c>celY = Y - scY / 2;</c> — the cel point is the body centre, half a height up.</summary>
        public const float BodyCentreFraction = 0.5f;

        /// <summary>
        /// <c>atkRasst = celDX² + celDY²</c> (<c>UnitDron.as:243</c>), where <c>celDX = celX - X</c> and
        /// <c>celDY = celY - Y + scY</c> (<c>Unit.as:4733-4734</c>) — measured from this unit's body
        /// <b>top</b>, not its centre.
        /// </summary>
        public static float AttackDistanceSq(float celDx, float celDyFromTop)
            => celDx * celDx + celDyFromTop * celDyFromTop;

        /// <summary>
        /// <c>atkRasst &gt; atkDist * atkDist</c> (<c>UnitDron.as:309</c>) — the firing gate is
        /// strictly beyond 250 px.
        /// </summary>
        public static bool IsBeyondAttackDistance(float atkRasst)
            => atkRasst > AttackDistancePixels * AttackDistancePixels;

        /// <summary>
        /// The steering branch of <c>UnitDron.control()</c> (<c>UnitDron.as:250-267</c>): the drone
        /// closes on the cel when aggressive, inside 250 px, or investigating; it adds the sinusoidal
        /// float drift otherwise; and it flies <b>away</b> in the retreat state. This predicate is the
        /// "close" arm — the caller handles <see cref="StateRetreat"/> first.
        /// </summary>
        public static bool ShouldCloseIn(bool aggressive, float atkRasst, int aiState)
            => aggressive || atkRasst < AttackDistancePixels * AttackDistancePixels || aiState == StateInvestigate;

        /// <summary>
        /// AS3 <c>norma(spd, …)</c> for the steering thrust: the vector is shortened to
        /// <paramref name="maxLength"/> if it is longer and left alone otherwise (it is a clamp, not a
        /// normalise-to-unit).
        /// </summary>
        public static Vector2 ClampThrust(Vector2 direction, float maxLength)
        {
            float sq = direction.x * direction.x + direction.y * direction.y;
            if (sq <= maxLength * maxLength || sq <= 0f) return direction;

            float length = Mathf.Sqrt(sq);
            return direction * (maxLength / length);
        }

        /// <summary>
        /// <c>t_float += 0.97; floatX = sin(t_float); floatY = cos(t_float); dx += floatX * accel;
        /// dy += floatY * accel;</c> (<c>UnitDron.as:260-267</c>). Returns the <b>AS3 y-down</b>
        /// acceleration pair for the given stepped <paramref name="tFloat"/>.
        /// </summary>
        public static Vector2 FloatDrift(float tFloat, float accel)
            => new Vector2(Mathf.Sin(tFloat) * accel, Mathf.Cos(tFloat) * accel);

        // ── UnitDron.forces() (UnitDron.as:118-140) ──────────────────────────────────────────────

        /// <summary><c>if(isPlav) { dy *= 0.9; dx *= 0.9; }</c> (<c>UnitDron.as:132-136</c>).</summary>
        public const float WaterFloatDampingPerFrame = 0.9f;

        /// <summary>
        /// AS3 <c>UnitDron.forces()</c>'s flyer arm (<c>UnitDron.as:118-140</c>) in the port's
        /// <b>y-up</b> pixels-per-frame frame.
        ///
        /// <para><b>The deadzone is the whole point.</b> <c>UnitDron</c> overrides <c>forces()</c> and
        /// never calls <c>super.forces()</c>, so its flyer arm has <b>no</b> <c>brake</c> deadzone — it
        /// only clamps the whole speed vector to <c>maxSpeed</c> with <c>norma</c>, then damps both
        /// axes by 0.9 while the upper body is submerged. Running the generic
        /// <c>UnitFlyPhysics.ApplyBrake</c> here (whose deadzone is the unit's <c>brake</c>) is what
        /// erased a <c>dron3</c>'s 0.5 px/frame bob against its <c>brake = 2</c>.</para>
        /// </summary>
        public static Vector2 ApplyDroneForces(
            Vector2 velocityPixelsPerFrame, float maxSpeedPixelsPerFrame, bool isPlav, float rateFrames)
        {
            float dx = velocityPixelsPerFrame.x;
            float dy = velocityPixelsPerFrame.y;

            // `if(t_throw <= 0 && dx*dx + dy*dy > maxSpeed*maxSpeed) { … norma(spd, maxSpeed); dx = …; dy = …; }`
            float speedSq = dx * dx + dy * dy;
            if (speedSq > maxSpeedPixelsPerFrame * maxSpeedPixelsPerFrame && speedSq > 0f)
            {
                float scale = maxSpeedPixelsPerFrame / Mathf.Sqrt(speedSq);
                dx *= scale;
                dy *= scale;
            }

            if (isPlav)
            {
                float damp = Mathf.Pow(WaterFloatDampingPerFrame, Mathf.Max(0f, rateFrames));
                dx *= damp;
                dy *= damp;
            }

            return new Vector2(dx, dy);
        }

        // ── animate() (UnitDron.as:152-171) ──────────────────────────────────────────────────────

        /// <summary><c>br += (dx * 1.5 - br) / 4;</c> (<c>UnitDron.as:154</c>).</summary>
        public const float LeanDxScale = 1.5f;
        public const float LeanDivisor = 4f;

        public static float StepLean(float br, float dx)
            => br + (dx * LeanDxScale - br) / LeanDivisor;

        /// <summary>
        /// <c>vis.osn.rotation = br * storona;</c> (<c>UnitDron.as:155</c>) — the port's existing
        /// <c>UnitVortex</c> animation uses the same direct degree mapping
        /// (<c>RobotSmallRobotRules.VortexVisualRotationDegrees</c>).
        /// </summary>
        public static float VisualRotationDegrees(float br, int storona)
            => br * (storona >= 0 ? 1f : -1f);

        /// <summary><c>aiTCh % 15 == 1</c> — the cadence of the <c>vis.dis</c> spinner flash (<c>UnitDron.as:157</c>).</summary>
        public const int DisIndicatorCadenceTicks = 15;
        public const float DisAlphaStep = 0.2f;
        public const float DisHideThreshold = 0.1f;
        public const int DisFrameCount = 4;

        /// <summary>
        /// <c>if(Boolean(celUnit) &amp;&amp; aiTCh % 15 == 1)</c> (<c>UnitDron.as:157</c>) — the
        /// spinner is re-armed (visible, alpha 1, random rotation, random frame 1..4) on this tick.
        /// </summary>
        public static bool DisSpinnerTriggers(bool hasCelUnit, int aiTCh)
            => hasCelUnit && aiTCh % DisIndicatorCadenceTicks == 1;

        /// <summary><c>if(vis.dis.alpha &gt; 0.1) vis.dis.alpha -= 0.2;</c> (<c>UnitDron.as:163-166</c>).</summary>
        public static float StepDisAlpha(float alpha)
            => alpha > DisHideThreshold ? alpha - DisAlphaStep : alpha;

        // ── UnitDron.udarBullet() (UnitDron.as:319-354) ──────────────────────────────────────────

        /// <summary><c>this.t_krut = 45;</c> (<c>UnitDron.as:353</c>) — the 45-tick deflection immunity.</summary>
        public const int BulletDeflectionCooldownTicks = 45;

        /// <summary><c>param1.vel &gt;= 1000</c> (<c>UnitDron.as:323</c>) — a fast round cannot be deflected.</summary>
        public const float BulletDeflectionSpeedLimitPxPerFrame = 1000f;

        /// <summary><c>tipBullet == 1 &amp;&amp; weap &amp;&amp; Math.random() &lt; 6 / weap.rapid</c> (<c>UnitDron.as:323</c>).</summary>
        public const float BulletDeflectionMeleeBypassConstant = 6f;

        /// <summary><c>tipBullet == 0 &amp;&amp; Math.random() &lt; param1.vel / 300</c> (<c>UnitDron.as:323</c>).</summary>
        public const float BulletDeflectionRangedBypassDivisor = 300f;

        /// <summary>
        /// <c>norma(_loc3_, maxSpeed * 3)</c> (<c>UnitDron.as:333</c>) — the perpendicular slip has a
        /// ceiling of three times the drone's current <c>maxSpeed</c>.
        /// </summary>
        public const float BulletDeflectionImpulseSpeedMultiplier = 3f;

        /// <summary>
        /// The deflection gate of <c>UnitDron.udarBullet()</c> (<c>UnitDron.as:323-329</c>), minus
        /// the short-circuiting <c>Math.random()</c> calls which are drawn lazily through
        /// <paramref name="nextRoll"/> in the oracle's exact order.
        ///
        /// <para>Returns <c>true</c> when the drone <b>deflects</b> the shot (the oracle returns
        /// <c>-1</c>: no damage, no avoidance roll, the round flies on). <c>false</c> means the shot
        /// lands normally through <c>super.udarBullet</c>.</para>
        /// </summary>
        /// <param name="tr">The drone variant — only <c>dron3</c> deflects.</param>
        /// <param name="tKrut">Remaining deflection cooldown ticks.</param>
        /// <param name="isTargetBullet"><c>param1.targetObj == this</c> — an explosion's child round already aimed at this unit.</param>
        /// <param name="bulletSpeedPixelsPerFrame"><c>param1.vel</c> — the round's speed, px/frame.</param>
        /// <param name="isMelee"><c>param1.tipBullet == 1</c> — a melee swing rather than a flying round.</param>
        /// <param name="hasWeapon"><c>param1.weap != null</c>.</param>
        /// <param name="weaponRapid"><c>param1.weap.rapid</c> — the melee bypass divisor.</param>
        /// <param name="nextRoll"><c>Math.random()</c>; only invoked when the gates reach a roll.</param>
        public static bool ShouldDeflectBullet(
            int tr, int tKrut, bool isTargetBullet, float bulletSpeedPixelsPerFrame,
            bool isMelee, bool hasWeapon, float weaponRapid, Func<float> nextRoll)
        {
            // `this.t_krut > 0 || this.tr != 3 || param1.targetObj == this || param1.vel >= 1000`
            if (tr != DeflectorTr) return false;
            if (tKrut > 0) return false;
            if (isTargetBullet) return false;
            if (bulletSpeedPixelsPerFrame >= BulletDeflectionSpeedLimitPxPerFrame) return false;

            if (isMelee)
            {
                // `param1.tipBullet == 1 && param1.weap && Math.random() < 6 / param1.weap.rapid`
                // With no weapon the term short-circuits false and the swing is deflected outright;
                // a zero rapid divides to Infinity (AS3) and so always takes the normal-hit arm.
                if (!hasWeapon) return true;
                if (weaponRapid <= 0f) return false;

                float roll = nextRoll != null ? nextRoll() : 0f;
                return !(roll < BulletDeflectionMeleeBypassConstant / weaponRapid);
            }

            // `param1.tipBullet == 0 && Math.random() < param1.vel / 300`
            float rangedRoll = nextRoll != null ? nextRoll() : 0f;
            return !(rangedRoll < bulletSpeedPixelsPerFrame / BulletDeflectionRangedBypassDivisor);
        }

        /// <summary>
        /// The velocity impulse <c>UnitDron.udarBullet()</c> adds to <b>itself</b> on a deflection
        /// (<c>UnitDron.as:330-336</c>):
        /// <code>
        /// _loc3_ = { x: param1.dy, y: -param1.dx };
        /// if(Math.random() &lt; 0.5) { _loc3_.x = -_loc3_.x; _loc3_.y = -_loc3_.y; }
        /// norma(_loc3_, maxSpeed * 3);
        /// dx += _loc3_.x; dy += _loc3_.y;
        /// </code>
        /// <para>Both the argument and the result are in the port's <b>y-up</b> pixel frame: rotating
        /// the bullet's (already y-up) velocity 90° counter-clockwise, <c>(-vy, vx)</c>, is the same
        /// perpendicular as AS3's <c>(dy, -dx)</c> in its y-down frame. <paramref name="sign"/> is
        /// the oracle's random ±1 flip.</para>
        /// </summary>
        public static Vector2 DeflectionImpulse(Vector2 bulletVelocityPixelsPerFrame, float maxSpeed, float sign)
        {
            float direction = sign < 0f ? -1f : 1f;
            var perpendicular = new Vector2(
                -bulletVelocityPixelsPerFrame.y * direction,
                bulletVelocityPixelsPerFrame.x * direction);

            float maxLength = maxSpeed * BulletDeflectionImpulseSpeedMultiplier;
            return ClampThrust(perpendicular, maxLength);
        }
    }
}
