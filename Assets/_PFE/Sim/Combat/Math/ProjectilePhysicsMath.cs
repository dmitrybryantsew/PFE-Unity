using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Map.TileQuery;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// Pure arithmetic converting AS3 projectile physics — authored in <b>pixels per 30 Hz frame</b> —
    /// into the per-second quantities Unity integrates.
    ///
    /// <para><b>Why this exists.</b> The port has two conversion idioms and mixing them up is its most
    /// common bug. A per-frame <i>velocity</i> scales by <c>fps / PPU</c> (= ×0.3); a per-frame²
    /// <i>acceleration</i> scales by <c>fps² / PPU</c> (= ×9). The same AS3 file uses both, sometimes
    /// a few lines apart, and the wrong one is never a compile error — it is a weapon that arcs
    /// wrongly. Three sites had drifted by 2×, 3.33× and 30× before anyone noticed, precisely because
    /// nothing pinned the numbers.</para>
    ///
    /// <para>Extracted from <see cref="PFE.Entities.Weapons.Projectile"/> and
    /// <see cref="PFE.Entities.Weapons.ThrownObject"/> for the same reason
    /// <c>TilePhysicsStepMath</c> was extracted from the motor: these are pure functions of their
    /// arguments, so they can be tested without a GameObject, a pool or a running engine. The entity
    /// types own the <i>state</i>; the arithmetic lives here.</para>
    ///
    /// <para>Every constant below cites the AS3 line it comes from. If a number here disagrees with
    /// <c>C:\Users\User\Documents\rustProjects\pfeToUnity\pfe\scripts</c>, AS3 wins.</para>
    /// </summary>
    public static class ProjectilePhysicsMath
    {
        // ── Conversion factors ───────────────────────────────────────────────────────────────

        /// <summary>
        /// px/frame² → units/s². Equal to <c>PixelToUnit × fps²</c> = 9.
        /// Use for anything AS3 writes as <c>ddy</c> / <c>ddx</c> / <c>brake</c>.
        /// </summary>
        public const float AccelerationScale = TileQueryConstants.PerFrameAccelerationToUnitsPerSecondSquared;

        /// <summary>
        /// px/frame → units/s. Equal to <c>PixelToUnit × fps</c> = 0.3.
        /// Use for anything AS3 writes as <c>dx</c> / <c>dy</c> / <c>vel</c> — including thresholds
        /// compared against them.
        ///
        /// <para>An alias for the canonical constant rather than a second copy of the expression.
        /// The two were identical, which is the state that precedes a drift: the unit path's gravity
        /// census found a hand-written <c>100f</c> and <c>0.01f</c> that had already diverged from
        /// the canonical pair in other files. One expression, one place.</para>
        /// </summary>
        public const float VelocityScale = TileQueryConstants.PerFrameVelocityToUnitsPerSecond;

        // ── AS3 source values (px, never hand-converted) ─────────────────────────────────────

        /// <summary>
        /// <c>weapon/Bullet.as:27</c> <c>public var liv:int = 100</c> — how many 30 Hz steps a round
        /// lives before <c>:246</c> counts it down to zero and <c>:256-262</c> removes it.
        ///
        /// <para>A <b>frame count</b>, and it is kept as one: the port stored 30 <i>seconds</i> for
        /// years, nine times the oracle's, which is why a laser fired into the void kept drawing a
        /// muzzle-to-round streak for half a minute and stacked into a bundle of beams.</para>
        /// </summary>
        public const int DefaultLifetimeFrames = 100;

        /// <summary>
        /// <see cref="DefaultLifetimeFrames"/> in the seconds the port's timers count in — 3.33 s.
        /// Divide by the clock rather than writing <c>3.33f</c>, so the source keeps the oracle's
        /// number and a change of tick rate cannot silently stretch every round's life.
        /// </summary>
        public const float DefaultLifetimeSeconds = DefaultLifetimeFrames / PFE.Core.SimClock.FramesPerSecond;

        /// <summary>
        /// <c>Weapon.as:1545</c> <c>b.ddy += -0.8 - Math.random() * 0.2</c> — flame==1 lift,
        /// px/frame². This is the <b>minimum</b> of AS3's range; see the jitter note below.
        /// </summary>
        public const float FlameLiftStrongPxPerFrame2 = 0.8f;

        /// <summary>
        /// <c>Weapon.as:1551</c> <c>b.ddy += -0.2 - Math.random() * 0.2</c> — flame==2 lift,
        /// px/frame² (minimum of the range).
        /// </summary>
        public const float FlameLiftWeakPxPerFrame2 = 0.2f;

        // Jitter note: AS3 rolls each flame bullet's lift as `-0.8 - random() * 0.2`, i.e. a
        // per-bullet random 0.8–1.0 px/frame². The port uses the deterministic minimum instead,
        // matching how it treats AS3's other spreads (Weapon.as:1499's `random() * 0.4 + 0.8`
        // speed spread is dropped too). Recorded so the omission reads as a decision, not a miss.

        /// <summary>
        /// <c>Trasser.as:45</c> <c>brake = 2</c>; <c>WThrow.as:20</c> <c>brake = 2</c>.
        /// Applied at <c>Trasser.as:78/82</c> as <c>dx -= brake</c> once per frame, so it is a
        /// px/frame² quantity, <i>not</i> a velocity.
        /// </summary>
        public const float BrakePxPerFrame2 = 2f;

        /// <summary>
        /// <c>Trasser.as:204</c> <c>else if(this.dy &gt; 2)</c> — a floor impact bounces only while
        /// the vertical speed exceeds this; below it the object settles.
        ///
        /// <para>This is compared against <c>dy</c>, which is a <b>velocity</b>, so it converts with
        /// <see cref="VelocityScale"/> (×0.3 → 0.6 units/s) and <b>not</b> with
        /// <see cref="AccelerationScale"/>. Using the acceleration idiom here would be a 30× error.</para>
        /// </summary>
        public const float SettleThresholdPxPerFrame = 2f;

        /// <summary>
        /// <c>WThrow.as:22</c> <c>skok = 0.4</c> — fraction of speed retained on a bounce.
        ///
        /// <para>Assigned onto the bullet at <c>WThrow.as:188</c>, so it <b>overrides</b>
        /// <c>PhisBullet.as:23</c>'s own <c>skok = 0.5</c> default. The port shipped 0.5, making every
        /// bounce 25% more energetic than AS3.</para>
        /// </summary>
        public const float ThrowBounceRetention = 0.4f;

        /// <summary>
        /// <c>WThrow.as:24</c> <c>tormoz = 0.6</c> — horizontal damping applied on a floor bounce
        /// (<c>Trasser.as:203</c> / <c>PhisBullet.as:333</c>).
        ///
        /// <para>Assigned at <c>WThrow.as:189</c>, overriding <c>PhisBullet.as:25</c>'s 0.7 default.
        /// The port shipped 0.7, damping 17% harder than AS3.</para>
        ///
        /// <para><b>Known gap:</b> AS3 additionally lets skills scale this via
        /// <c>&lt;sk id='tormoz' ref='mult' v1='…'/&gt;</c> (e.g. <c>AllData.as:5919</c>). The port's
        /// skill system does not apply that, so this is the unmodified base value.</para>
        /// </summary>
        public const float ThrowFloorDamping = 0.6f;

        // ── Derived values ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Vertical speed below which a floor impact settles instead of bouncing, in units/s.
        /// <c>Trasser.as:204</c>'s 2 px/frame → 0.6.
        /// </summary>
        public static float SettleThresholdVelocity => SettleThresholdPxPerFrame * VelocityScale;

        /// <summary>
        /// How far past a blast's authored radius the <b>broadphase</b> query must reach so a target AS3
        /// would catch with <c>explRadius + _loc3_.scX</c> (<c>weapon/Bullet.as:813</c>) is not filtered
        /// out before <c>DamageSystem</c> applies the exact per-target gate.
        ///
        /// <para><b>Why a margin is needed at all.</b> AS3 measures <i>centre to centre</i> and compares
        /// against <c>explRadius + scX</c> — the target's full width. Unity's
        /// <c>Physics2D.OverlapCircleAll</c> measures <i>shape overlap</i>, so it catches a target only
        /// while the circle reaches some part of its collider, roughly <c>explRadius + scX / 2</c>. A
        /// wide body whose centre lies between those two sums is damaged by the oracle and skipped by the
        /// broadphase unless the query is widened. The per-target test in
        /// <c>DamageSystem.EffectiveBlastRadius</c> remains the authority; this margin only makes the
        /// candidate set a superset of it.</para>
        ///
        /// <para><b>The value covers every shipped unit.</b> <c>UnitDefinition.width</c> is AS3's
        /// <c>sX / 100</c> in world units; the widest authored unit is <c>destr1</c> at 1.6 and the
        /// definition's range caps at 2.0. A gas pulse does <b>not</b> widen at all — AS3's
        /// <c>explGas()</c> compares against the bare radius (<c>:768</c>).</para>
        /// </summary>
        public const float BlastOverlapMarginUnits = 2f;

        /// <summary>
        /// The radius to hand <c>Physics2D.OverlapCircleAll</c> for one explosion pulse — the authored
        /// radius for a gas pulse, widened by <see cref="BlastOverlapMarginUnits"/> for a blast pulse.
        /// See <see cref="BlastOverlapMarginUnits"/> for why only the blast shape widens.
        /// </summary>
        public static float BlastBroadphaseRadius(float blastRadius, bool isBlastShape)
            => isBlastShape ? blastRadius + BlastOverlapMarginUnits : blastRadius;

        /// <summary>
        /// Sliding friction while resting, in units/s². <c>Trasser.as:78/82</c> applies
        /// <c>dx -= brake</c> once per frame, so this is a per-frame² acceleration: 2 px/frame² → 18.
        /// </summary>
        public static float SlidingFriction(float brakePxPerFrame2)
        {
            return brakePxPerFrame2 * AccelerationScale;
        }

        /// <summary>
        /// Total per-second acceleration for a bullet, as <c>(ddx, ddy)</c> in units/s².
        ///
        /// <para>Mirrors the accumulation block of AS3 <c>Weapon.shoot()</c>, which zeroes
        /// <c>ddx</c>/<c>ddy</c> at <c>Weapon.as:1524</c> and then <b>adds</b> to them in three
        /// separate blocks. All three are additions, so their order does not matter — but they must
        /// <i>accumulate</i>. A port that assigns instead of adding silently drops whichever term it
        /// overwrites; here that would mean a flame weapon losing gravity.</para>
        ///
        /// <list type="bullet">
        /// <item><c>Weapon.as:1536-1537</c> — forward thrust along the aim direction, px/frame².</item>
        /// <item><c>Weapon.as:1545/1551</c> — flame lift, px/frame², upward.</item>
        /// <item><c>Weapon.as:1558</c> — <c>b.ddy += World.ddy * grav</c>, downward.</item>
        /// </list>
        /// </summary>
        /// <param name="direction">Normalised aim direction (the port's equivalent of AS3 <c>b.rot</c>).</param>
        /// <param name="gravityScale">AS3 <c>phis.@grav</c> — a <b>multiplier</b> on <c>World.ddy</c>, not a <c>ddy</c> itself.</param>
        /// <param name="accelPxPerFrame2">AS3 <c>phis.@accel</c>, px/frame². Pass it raw; the conversion happens here.</param>
        /// <param name="flame">AS3 <c>phis.@flame</c>: 0 = none, 1 = strong up arc, 2 = weak up arc.</param>
        public static Vector2 BulletAcceleration(Vector2 direction, float gravityScale,
                                                 float accelPxPerFrame2, int flame)
        {
            // Weapon.as:1536-1537 — `b.ddx += cos(rot) * accel`, `b.ddy += sin(rot) * accel`.
            float ddx = direction.x * accelPxPerFrame2 * AccelerationScale;
            float ddy = direction.y * accelPxPerFrame2 * AccelerationScale;

            // Weapon.as:1545/1551 — lift. AS3's `+= -0.8` is upward in Y-down space, so in Unity's
            // Y-up it is positive. Deliberately `+=`, not `=`: AS3 accumulates.
            if (flame == 1)
            {
                ddy += FlameLiftStrongPxPerFrame2 * AccelerationScale;
            }
            else if (flame == 2)
            {
                ddy += FlameLiftWeakPxPerFrame2 * AccelerationScale;
            }

            // Weapon.as:1558 — `b.ddy += World.ddy * this.grav`. Downward, so negative in Y-up.
            ddy -= gravityScale * TileQueryConstants.GravityUnitsPerSecondSquared;

            return new Vector2(ddx, ddy);
        }

        // ── Flame rounds: brake radius, lifetime and deceleration (Weapon.as:1540-1560, Bullet.as:176-192) ──
        //
        // A flame round is the one bullet type with a life cycle: after flying `brakeR` pixels it
        // decelerates 10 % every 30 Hz frame (`Bullet.as:182-188`) and dies after `brakeR / 7` frames
        // (`Weapon.as:1546/1552`). Both quantities are rolled per shot, so they live here as pure
        // functions of the roll — that keeps `BulletAcceleration`'s deterministic minimum intact for
        // every caller that does not roll, while the spawn site can pass a real random draw.

        /// <summary>
        /// <c>Weapon.as:1547/1553</c> — <c>b.liv = this.b.brakeR / 7</c>: a flame round's lifetime is
        /// its brake radius in pixels divided by this. The division is exact in the oracle (a frame
        /// count), and the seconds conversion happens in <see cref="ResolveFlameLifetimeSeconds"/>.
        /// </summary>
        public const float FlameLifetimeDivisor = 7f;

        /// <summary>
        /// <c>Bullet.as:185-187</c> — <c>dx *= 0.9; dy *= 0.9; this.vel *= 0.9</c>: the fraction of
        /// speed a flamer keeps per 30 Hz frame once it is past its brake radius.
        /// </summary>
        public const float FlameBrakeRetentionPerFrame = 0.9f;

        /// <summary>
        /// <c>Weapon.as:1545/1551</c> — the <c>Math.random() * 0.2</c> span added above the lift
        /// minimum. <see cref="BulletAcceleration"/> keeps the minimum (0.8 / 0.2 px/frame²) so its
        /// fixtures stay exact; the spawn site adds this jitter on top via
        /// <see cref="ResolveFlameLiftAcceleration"/>.
        /// </summary>
        public const float FlameLiftJitterPxPerFrame2 = 0.2f;

        /// <summary><c>Weapon.as:1546</c> <c>b.brakeR = 180 + Math.random() * 40</c> — flame==1 base, px.</summary>
        public const float FlameBrakeRadiusStrongMinPx = 180f;

        /// <summary><c>Weapon.as:1546</c> — the <c>Math.random() * 40</c> span over the flame==1 base.</summary>
        public const float FlameBrakeRadiusStrongSpanPx = 40f;

        /// <summary><c>Weapon.as:1552</c> <c>b.brakeR = 100 + Math.random() * 40</c> — flame==2 base, px.</summary>
        public const float FlameBrakeRadiusWeakMinPx = 100f;

        /// <summary><c>Weapon.as:1552</c> — the <c>Math.random() * 40</c> span over the flame==2 base.</summary>
        public const float FlameBrakeRadiusWeakSpanPx = 40f;

        /// <summary>
        /// The brake radius a flame round rolls at spawn — AS3 <c>Weapon.as:1543-1554</c>:
        /// <code>
        /// if(flame == 1) b.brakeR = 180 + Math.random() * 40;
        /// else if(flame == 2) b.brakeR = 100 + Math.random() * 40;
        /// </code>
        /// Returns <c>0</c> for every other flame value, i.e. no brake at all — matching
        /// <c>Bullet.as:182</c>'s <c>Boolean(this.brakeR)</c> gate.
        /// </summary>
        /// <param name="flame">AS3 <c>phis.@flame</c>: 0 = none, 1 = strong, 2 = weak.</param>
        /// <param name="roll01">A <c>[0,1)</c> combat-stream roll — AS3's <c>Math.random()</c>.</param>
        public static float ResolveFlameBrakeRadiusPx(int flame, float roll01)
        {
            float roll = Mathf.Clamp01(roll01);
            switch (flame)
            {
                case 1: return FlameBrakeRadiusStrongMinPx + roll * FlameBrakeRadiusStrongSpanPx;
                case 2: return FlameBrakeRadiusWeakMinPx + roll * FlameBrakeRadiusWeakSpanPx;
                default: return 0f;
            }
        }

        /// <summary>
        /// <c>Weapon.as:1547/1553</c> <c>b.liv = this.b.brakeR / 7</c>, converted from the oracle's
        /// 30 Hz frame count into the seconds the port's timers count in.
        ///
        /// <para>Divide by the clock rather than baking a millisecond figure, so a change of tick rate
        /// cannot stretch a flamer's life — the same reasoning as
        /// <see cref="DefaultLifetimeSeconds"/>.</para>
        /// </summary>
        /// <param name="brakeRadiusPx">AS3 <c>b.brakeR</c>; non-positive means "not a flame round" → 0.</param>
        public static float ResolveFlameLifetimeSeconds(float brakeRadiusPx)
        {
            if (brakeRadiusPx <= 0f) return 0f;
            return (brakeRadiusPx / FlameLifetimeDivisor) / PFE.Core.SimClock.FramesPerSecond;
        }

        /// <summary>
        /// The <b>full</b> upward lift a flame round rolls at spawn, in units/s² — AS3
        /// <c>Weapon.as:1545</c> <c>b.ddy += -0.8 - Math.random() * 0.2</c> and
        /// <c>:1551</c> <c>b.ddy += -0.2 - Math.random() * 0.2</c>, flipped to Unity's Y-up.
        ///
        /// <para><b>Why the full value and not the jitter.</b> This returns the whole term
        /// (minimum + roll) so a fixture can pin the exact AS3 range 0.8–1.0 / 0.2–0.4 px/frame².
        /// <see cref="BulletAcceleration"/> already adds the deterministic minimum, so a caller that
        /// wants the rolled total adds <c>Resolve(flame, roll) - Resolve(flame, 0)</c> on top; see
        /// <c>Projectile.Initialize</c>.</para>
        /// </summary>
        /// <param name="flame">AS3 <c>phis.@flame</c>: 0 = none, 1 = strong, 2 = weak.</param>
        /// <param name="roll01">A <c>[0,1)</c> combat-stream roll — AS3's <c>Math.random()</c>.</param>
        public static float ResolveFlameLiftAcceleration(int flame, float roll01)
        {
            float roll = Mathf.Clamp01(roll01);
            if (flame == 1)
                return (FlameLiftStrongPxPerFrame2 + roll * FlameLiftJitterPxPerFrame2) * AccelerationScale;
            if (flame == 2)
                return (FlameLiftWeakPxPerFrame2 + roll * FlameLiftJitterPxPerFrame2) * AccelerationScale;
            return 0f;
        }

        /// <summary>
        /// One frame of a flamer's deceleration — AS3 <c>Bullet.as:182-188</c>:
        /// <code>
        /// if(Boolean(this.brakeR) &amp;&amp; this.dist &gt; this.brakeR)
        /// { this.vRot = true; dx *= 0.9; dy *= 0.9; this.vel *= 0.9; }
        /// </code>
        ///
        /// <para><b>Exponentiated, not multiplied flat, so the rule is rate-invariant.</b> AS3 applies
        /// ×0.9 once per 30 Hz frame. At <c>dt = 1/30</c> the factor is exactly 0.9, matching the
        /// oracle 1:1; at 60/90/120 Hz it is <c>0.9^(dt·30)</c>, so two 60 Hz ticks compound to the
        /// same 0.9 the oracle applies in one frame instead of decelerating twice as fast per second.
        /// A plain <c>velocity * 0.9f</c> here would make a flamer brake twice as hard at 60 Hz.</para>
        ///
        /// <para>The gate is strict — <c>dist &gt; brakeR</c> — so the frame that lands exactly on the
        /// radius is not braked, matching <c>Bullet.as:182</c>. A zero radius means "not a flamer" and
        /// returns the velocity untouched.</para>
        /// </summary>
        /// <param name="velocity">Current velocity, Unity units/s.</param>
        /// <param name="traveledDistPx">Arc length flown since spawn, pixels — AS3 <c>Bullet.dist</c>.</param>
        /// <param name="brakeRadiusPx">AS3 <c>Bullet.brakeR</c>; 0 disables the brake.</param>
        /// <param name="dt">Tick duration in seconds (<c>SimClock.SimDt</c>).</param>
        public static Vector2 ApplyFlameBrake(Vector2 velocity, float traveledDistPx,
                                              float brakeRadiusPx, float dt)
        {
            if (brakeRadiusPx <= 0f || traveledDistPx <= brakeRadiusPx || dt <= 0f)
                return velocity;

            float retention = Mathf.Pow(
                FlameBrakeRetentionPerFrame, dt * PFE.Core.SimClock.FramesPerSecond);
            return velocity * retention;
        }

        // ── The bullet view's stretch (the laser beam) ────────────────────────────────────────

        /// <summary>
        /// The reference length AS3 divides the stretch by — <c>Bullet.as:215</c> and <c>:221</c> both
        /// end in <c>/ 100</c>. It is the length the bullet/beam art is authored at, so the resulting
        /// scale factor makes the child span the quantity being measured. Not a unit conversion: the
        /// <c>100</c> is art, and it is the same <c>100</c> in both branches.
        /// </summary>
        public const float ViewStretchReferencePx = 100f;

        /// <summary>
        /// How far a bullet's view is stretched along its own X axis — AS3 <c>Bullet.as:213-226</c>, the
        /// block that runs every frame from <c>run()</c>.
        ///
        /// <para><b>Why this is worth a named function.</b> The branch order is the whole behaviour, and
        /// two of the three cases look alike. AS3 writes:</para>
        /// <code>
        /// if(vis.laser &amp;&amp; this.spring &gt;= 2)  vis.laser.scaleX = dist / 100;   // the beam
        /// else if(this.spring == 1 &amp;&amp; this.vel &gt; 100)  vis.scaleX = vel / 100;  // the smear
        /// else                                       vis.scaleX = 1;
        /// </code>
        /// <para>The beam branch is keyed on a <b>child's existence</b> (<c>vis.laser</c>) as well as on
        /// <c>spring</c>, so a prefab without that child silently falls through to the smear or to 1 —
        /// which is why <paramref name="hasBeamChild"/> is a parameter rather than an assumption.</para>
        ///
        /// <para><b>The beam branch measures the ORIGIN, the smear branch the VELOCITY.</b> They are not
        /// interchangeable: the beam is drawn from the muzzle to where the round is now, so it grows as
        /// the round flies and is zero-length at the instant of firing; the smear is a fixed
        /// motion-blur length that does not depend on how far the round has travelled. Passing the
        /// wrong one of the two produces a plausible-looking beam of the wrong length.</para>
        /// </summary>
        /// <param name="hasBeamChild">
        /// Whether the bullet view actually has the <c>laser</c> child (<c>vis.laser</c> in AS3). A
        /// prefab without it cannot show a beam however <paramref name="spring"/> is set.
        /// </param>
        /// <param name="spring">AS3 <c>vis.@spring</c> — imported into <c>WeaponDefinition.springMode</c>.</param>
        /// <param name="velocityPxPerFrame">The round's speed in AS3 units (px per 30 Hz frame).</param>
        /// <param name="distanceFromOriginPx">How far the round has travelled from where it was fired.</param>
        public static float BulletViewScaleX(bool hasBeamChild, int spring,
                                             float velocityPxPerFrame, float distanceFromOriginPx)
        {
            // `if(vis.laser && this.spring >= 2)` — the laser beam, stretched from the origin.
            if (hasBeamChild && spring >= 2)
            {
                return distanceFromOriginPx / ViewStretchReferencePx;
            }

            // `else if(this.spring == 1 && this.vel > 100)` — a fast round smeared along its travel.
            // Note the threshold is on the AS3-space speed, so it must be compared in px/frame.
            if (spring == 1 && velocityPxPerFrame > 100f)
            {
                return velocityPxPerFrame / ViewStretchReferencePx;
            }

            // `else` — drawn at its natural size.
            return 1f;
        }

        /// <summary>
        /// Where a beam's art must sit along its own local X so the stretched sprite spans
        /// <c>[round, muzzle]</c> instead of straddling the round.
        ///
        /// <para><b>Why the stretch alone is not enough.</b> AS3 scales <c>vis.laser</c>, a child
        /// authored with its <b>down-range end on the registration point</b>, so <c>scaleX = dist/100</c>
        /// grows it <i>backwards</i> from the round toward the muzzle — that is the whole reason the
        /// beam looks continuous at 2000 px/frame. The port's beam art is exported as a standalone,
        /// <b>centre-pivoted</b> sprite (<c>spritePivot: 0.5</c> on all ten <c>Art/Projectiles/laser*</c>
        /// textures), so the same <c>scaleX</c> makes it grow both ways: half of it hangs in front of
        /// the round and the other half fails to reach the gun. On a 2000 px/frame round that is a
        /// 10-unit gap on each side, which is what "the beam spawns far from the character" looks
        /// like.</para>
        ///
        /// <para>The correction is half the <i>scaled</i> length, in the child's own units, applied to
        /// <c>localPosition.x</c>: a sprite that is <paramref name="beamLengthUnits"/> long at scale 1
        /// becomes <c>beamLengthUnits × scaleX</c> long, and moving its centre back by half of that
        /// puts its far end exactly on the round.</para>
        /// </summary>
        /// <param name="beamLengthUnits">
        /// The beam sprite's natural length in units — <c>sprite.rect.width / sprite.pixelsPerUnit</c>.
        /// Every <c>spring='2'</c> art in the project is 100 px wide at 100 ppu, i.e. exactly the
        /// <c>1</c> that makes <see cref="ViewStretchReferencePx"/> a length rather than a magic number.
        /// </param>
        /// <param name="scaleX">The <c>scaleX</c> <see cref="BulletViewScaleX"/> just produced.</param>
        public static float BeamAnchorOffsetX(float beamLengthUnits, float scaleX)
            => -0.5f * beamLengthUnits * scaleX;

        /// <summary>
        /// How far a beam's view must slide so its near end stays on the gun while the gun walks —
        /// AS3 <c>Bullet.as:232-238</c>:
        ///
        /// <code>
        /// if(this.liv &lt; 4 &amp;&amp; Boolean(vis.laser)) {
        ///    vis.alpha = this.liv / 4;
        ///    if(this.weap) { this.weap.getBulXY();
        ///                    vis.x = X + this.weap.bulX - this.begx;
        ///                    vis.y = Y + this.weap.bulY - this.begy; }
        /// }
        /// </code>
        ///
        /// <para><b>The oracle re-reads the muzzle and slides the whole view by the displacement since
        /// the shot left.</b> <c>begx/begy</c> are frozen at construction (<c>Bullet.as:148</c>), so a
        /// beam's tail sits where the gun <i>was</i> for the entire flight — the port's behaviour and
        /// the oracle's. Only during the last four frames of <c>liv</c> does AS3 pull the beam back onto
        /// the current muzzle, which is what makes a fired-while-walking laser stay glued to the barrel
        /// instead of hanging behind the character.</para>
        ///
        /// <para><b>Why the gate is the fade counter and not "while flying".</b> Widening it to the
        /// whole flight is the obvious "improvement" and it is a different game: a laser that misses
        /// lives 100 frames and its streak would then follow the player across the room, where the
        /// oracle leaves it pointing at where the shot was taken. The condition is <c>liv &lt; 4</c>,
        /// i.e. exactly <see cref="BeamFadeFrames"/> — the same four frames <see cref="BeamFadeAlpha"/>
        /// fades over, because both lines are inside that one <c>if</c>.</para>
        /// </summary>
        /// <param name="beamFadeFramesLeft">
        /// The port's <c>liv</c> during the post-impact fade. Zero means "in flight", and the answer is
        /// then zero — see the note above.
        /// </param>
        /// <param name="hasMuzzleSource">
        /// Whether the gun's live muzzle could be read at all. AS3 guards with <c>if(this.weap)</c>;
        /// a round with no weapon behind it (a test, an explosion's throwaway bullet) keeps its tail.
        /// </param>
        /// <param name="currentMuzzle">The muzzle <i>now</i> — the port's <c>weap.bulX/bulY</c>.</param>
        /// <param name="spawnPosition">The muzzle the shot left from — the port's <c>begx/begy</c>.</param>
        public static Vector2 BeamMuzzleShift(int beamFadeFramesLeft, bool hasMuzzleSource,
                                              Vector2 currentMuzzle, Vector2 spawnPosition)
        {
            if (beamFadeFramesLeft <= 0 || !hasMuzzleSource) return Vector2.zero;
            return currentMuzzle - spawnPosition;
        }

        /// <summary>
        /// How many AS3 frames a round lives <i>after</i> it impacts — <b>4</b>.
        ///
        /// <para>Two lines in the oracle, and both matter. <c>Bullet.as:385-388</c> is the
        /// <c>babah</c> setter: <c>if(this.liv &gt; 4) this.liv = 4;</c> — a round that hits something
        /// stops counting from 100 down and starts counting from 4. <c>Bullet.as:229-231</c> then fades
        /// the beam over exactly those frames: <c>vis.alpha = this.liv / 4</c>.</para>
        ///
        /// <para><b>Why a laser needs this and a bullet does not.</b> An ordinary round's visual is a
        /// small sprite at the round's own position, so recycling it on the impact frame costs one
        /// frame of a 40 px blob. A beam's visual <i>is</i> the whole shot — it is stretched from the
        /// muzzle to the round — and the stretch only becomes non-zero on the frame after the tick
        /// that moved the round. A laser moves <b>20 units per tick</b> (2000 px/frame), which is wider
        /// than any room, so <i>inside</i> a room it always impacts on its very first tick and the
        /// port recycled the instance before a single frame of beam could be drawn. That is the
        /// owner-reported "the beams work outside a room but not in rooms": in the void there is
        /// nothing to hit, so the beam draws every frame of the flight.</para>
        /// </summary>
        public const int BeamFadeFrames = 4;

        /// <summary>
        /// The beam's alpha with <paramref name="framesRemaining"/> frames of the post-impact fade
        /// left — AS3 <c>Bullet.as:229-231</c>, <c>vis.alpha = liv / 4</c>.
        ///
        /// <para>Reads <b>4, 3, 2, 1 → 1.0, 0.75, 0.5, 0.25</b>, then the round is released at 0. So
        /// the beam lingers four 30 Hz frames — 133 ms — which is what makes a wall hit read as a
        /// zap instead of a single frame of nothing. Clamped, because the count is decremented in a
        /// loop and the last step can overshoot.</para>
        /// </summary>
        public static float BeamFadeAlpha(int framesRemaining)
            => Mathf.Clamp01(framesRemaining / (float)BeamFadeFrames);

        /// <summary>
        /// <b>Which</b> transform AS3's view-stretch writes — and whether it writes at all.
        ///
        /// <para><see cref="BulletViewScaleX"/> answers "what value"; this answers "to what, and
        /// whether". They are separate because AS3's three branches do not all write the same object,
        /// and one of them writes nothing: folding that into the value would make "leave the last smear
        /// alone" indistinguishable from "reset to natural size", which are different pictures.</para>
        /// </summary>
        public enum ViewScaleTarget
        {
            /// <summary>Write no scale this frame.</summary>
            None,

            /// <summary>The <c>laser</c> child — the stretched beam (<c>vis.laser.scaleX</c>).</summary>
            BeamChild,

            /// <summary>The whole view — the velocity smear and the natural-size reset (<c>vis.scaleX</c>).</summary>
            View,
        }

        /// <summary>
        /// Transcribes the branch ORDER of <c>Bullet.as:213-227</c>, which is what decides the target:
        /// <code>
        /// if (vis.laser &amp;&amp; spring >= 2)      vis.laser.scaleX = dist / 100;
        /// else if (spring == 1 &amp;&amp; vel > 100)   { if (!babah) vis.scaleX = vel / 100; }
        /// else                                vis.scaleX = 1;
        /// </code>
        ///
        /// <para><b>The one case that writes nothing.</b> A round that has already detonated
        /// (<c>babah</c>) inside the smear arm falls through the inner <c>if</c> and then out of the
        /// whole chain — AS3 leaves the previous smear standing rather than snapping the view back to
        /// its natural size. That is <see cref="ViewScaleTarget.None"/>, and it is deliberately
        /// <i>not</i> the <c>else</c> arm's explicit reset. The two would be the same picture only if
        /// the smear had never applied.</para>
        /// </summary>
        public static ViewScaleTarget BulletViewScaleTarget(bool hasBeamChild, int spring,
                                                           float velocityPxPerFrame, bool hasDetonated)
        {
            // `if(vis.laser && this.spring >= 2)` — the beam, stretched from the origin.
            if (hasBeamChild && spring >= 2) return ViewScaleTarget.BeamChild;

            // `else if(this.spring == 1 && this.vel > 100)` — the smear, and the only silent arm.
            if (spring == 1 && velocityPxPerFrame > 100f)
                return hasDetonated ? ViewScaleTarget.None : ViewScaleTarget.View;

            // `else` — the view is explicitly reset to its natural size.
            return ViewScaleTarget.View;
        }

        /// <summary>
        /// Where the round's <b>centre</b> has to sit so that its <i>leading edge</i> — not its origin —
        /// rests on the surface it just hit. AS3 never needs this because its bullet art is anchored on
        /// the registration point at the far end; the port's export is centre-pivoted, so parking the
        /// centre on the contact point buries half the tracer in the wall.
        ///
        /// <para><b>The measured defect.</b> <c>TrySweepTiles</c> returns <c>cast.point</c>, the tangency
        /// point <i>on the wall face</i>, and <c>Projectile.SimTick</c> assigns it to
        /// <c>_simPosition</c> — the round's centre. For <c>Art/Projectiles/b/f001</c> (404×21 canvas,
        /// 115 px of opaque tracer) that leaves ±57 px of sprite past the face on a 40 px tile, i.e. the
        /// whole tracer length sticking through the wall. Reported as "bullets go through walls" when
        /// the collision was correct all along and only the <i>image</i> was wrong.</para>
        ///
        /// <para><b>Both endpoints of the subtraction are in world pixels</b>, like every other value in
        /// this file's contact arithmetic; the caller converts once, at the seam.</para>
        /// </summary>
        /// <param name="contactPx">The contact point the sweep reported, world pixels.</param>
        /// <param name="facing">
        /// The direction of travel. Normalised here, so a caller may pass the raw velocity. A zero vector
        /// yields no parking at all — the honest answer for a round that is not moving, which is also
        /// the only case where "leading edge" has no meaning.
        /// </param>
        /// <param name="leadingExtentPx">
        /// How far the sprite reaches from its own origin toward the <i>front</i>, in world pixels —
        /// <b>unscaled</b>. See <c>Projectile.VisualLeadingExtentPx</c> for why the view's smear scale is
        /// deliberately excluded: it is a motion-blur factor that reaches 20× on a 2000 px/frame round,
        /// and parking by it would stop the round tens of tiles short of the wall.
        /// </param>
        public static Vector2 ContactParkPx(Vector2 contactPx, Vector2 facing, float leadingExtentPx)
        {
            if (facing.sqrMagnitude <= 0.0001f) return contactPx;
            if (leadingExtentPx <= 0f) return contactPx;

            return contactPx - facing.normalized * leadingExtentPx;
        }

        // ── The thrown object's spin ──────────────────────────────────────────────────────────

        /// <summary>
        /// How far a thrown object's view rotates this frame, in <b>degrees</b> — AS3
        /// <c>PhisBullet.step()</c>'s <c>vis.rotation += this.dr</c> (<c>PhisBullet.as:100</c>).
        ///
        /// <para><b>Why a named function for one addition.</b> Because <c>dr</c> is written in three
        /// different places in the oracle and the three do <i>not</i> agree, so "rotate by the current
        /// horizontal speed" is wrong twice out of three:</para>
        ///
        /// <list type="number">
        /// <item><c>WThrow.as:192</c> — at spawn, <c>dr = this.throwTip == 2 ? 0 : b.dx</c>. So a
        /// <b>sticky</b> throwable (<c>throwTip == 2</c>: the dynamite and bomb family, which latch to
        /// the first surface they touch) <b>never spins at all</b>, while every other throwable is
        /// given the <i>initial</i> horizontal velocity.</item>
        /// <item><c>PhisBullet.as:73</c> — while resting (<c>stay</c>), <c>dr = dx</c>, i.e. the
        /// <i>current</i>, brake-decayed horizontal velocity. That is what makes a grenade slow its
        /// roll and stop rather than spin forever on the floor.</item>
        /// <item>Nowhere else. In particular AS3 does <b>not</b> refresh <c>dr</c> when a bounce flips
        /// the sign of <c>dx</c>, so a grenade that rebounds off a wall keeps spinning the way it
        /// started. Recomputing from the live velocity every frame would reverse the spin at every
        /// bounce — a visible difference, and the reason branch 2 is spelled out rather than folded
        /// into a single "use the current speed".</item>
        /// </list>
        ///
        /// <para><b>Units are AS3's.</b> <c>vis.rotation</c> is in degrees and <c>dr</c> is a
        /// px/frame velocity used directly as a degree count — there is no conversion, and in
        /// particular <i>not</i> the px/frame → units/s factor. The value is only ever accumulated
        /// into a rotation, so it never needs to be a physical speed.</para>
        /// </summary>
        /// <param name="sticky">AS3 <c>throwTip == 2</c> (the port's <c>ShotPlan.Sticky</c>).</param>
        /// <param name="resting">AS3 <c>stay</c> — the object has settled on a floor.</param>
        /// <param name="dxAtSpawnPxPerFrame">AS3 <c>b.dx</c> as it was at spawn — captured, not read live.</param>
        /// <param name="dxNowPxPerFrame">AS3 <c>dx</c> right now, after gravity, bounces and the resting brake.</param>
        public static float ThrownSpinDeltaDegrees(bool sticky, bool resting,
                                                   float dxAtSpawnPxPerFrame, float dxNowPxPerFrame)
        {
            // WThrow.as:192 — `dr = this.throwTip == 2 ? 0 : b.dx`. A sticky object is never given a
            // spin, and nothing later can start one: branch 2 only runs once `stay` is true, and a
            // latched sticky object never moves far enough to settle.
            if (sticky) return 0f;

            // PhisBullet.as:73 — `this.dr = dx` while resting.
            if (resting) return dxNowPxPerFrame;

            // WThrow.as:192's other arm — the spawn value, held unchanged for the whole flight.
            return dxAtSpawnPxPerFrame;
        }

        // ── Room / sky bounds exit (Bullet.as:419-431) ────────────────────────────────────────

        /// <summary>
        /// Whether a round has left its room's bounds — AS3 <c>weapon/Bullet.as:419-431</c>, the
        /// bounds check at the top of <c>Bullet.run()</c> that calls <c>popadalo(0)</c>:
        ///
        /// <code>
        /// if(loc.sky) { if(X &lt; 0 || X &gt;= loc.limX || Y &lt; 0 || Y &gt;= loc.limY) popadalo(0); }
        /// else        { if(!outspace &amp;&amp; X &lt; 0 || X &gt;= loc.spaceX * Tile.tileX ||
        ///                                        Y &lt; 0 || Y &gt;= loc.spaceY * Tile.tileY) popadalo(0); }
        /// </code>
        ///
        /// <para><b>Bounds are half-open, flipped on Y.</b> AS3's room-local space is Y-down with the
        /// oracle testing <c>X &lt; 0 || X &gt;= limX || Y &lt; 0 || Y &gt;= limY</c>: the X edges are
        /// <c>[xMin, xMax)</c> in Unity, but the Y axis runs the other way there — AS3's top edge
        /// <c>Y = 0</c> is <i>inside</i> (<c>Y &lt; 0</c> is strict) and its bottom edge
        /// <c>Y = limY</c> is <i>outside</i> (<c>Y &gt;= limY</c>). Flipped onto Unity's Y-up rect
        /// that is the interval <c>(yMin, yMax]</c>, so the predicate is <c>y &lt;= yMin ||
        /// y &gt; yMax</c> — the same bottom-edge convention <c>ThrownObjectPhysics</c> already uses
        /// for the AS3 floor test at <c>PhisBullet.as:309-313</c>. Both AS3 arms are the same
        /// rectangle: the <c>sky</c> arm reads <c>limX/limY</c>, which
        /// <c>RoomChainGeometry.WorldBoundsPx</c> already documents as the port's stand-in, and
        /// <c>outspace</c> is never set to true anywhere in the shipped scripts.</para>
        ///
        /// <para><b>Coordinates are WORLD PIXELS</b> in both arguments, the space the room's
        /// <c>WorldBoundsPx</c> is expressed in.</para>
        /// </summary>
        public static bool OutOfRoomBoundsPx(Vector2 positionPx, Rect roomBoundsPx)
        {
            return positionPx.x < roomBoundsPx.xMin || positionPx.x >= roomBoundsPx.xMax
                || positionPx.y <= roomBoundsPx.yMin || positionPx.y > roomBoundsPx.yMax;
        }

        // ── The `distExpl` proximity fuse (Bullet.as:597-603, Weapon.as:1509-1513) ─────────────

        /// <summary>
        /// <c>Bullet.as:599</c> <c>Math.abs(this.celX - X) &lt; 50</c> — horizontal half-width, px.
        /// </summary>
        public const float DistExplHalfWidthPx = 50f;

        /// <summary>
        /// <c>Bullet.as:599</c> <c>Math.abs(this.celY - Y) &lt; 200</c> — vertical half-height, px.
        /// </summary>
        public const float DistExplHalfHeightPx = 200f;

        /// <summary>
        /// <c>Bullet.as:599</c> <c>Math.random() &lt; 0.3</c> — per-step detonation chance.
        /// </summary>
        public const float DistExplChance = 0.3f;

        /// <summary>
        /// Whether a round is inside the proximity fuse box — <c>Bullet.as:599</c>'s first two terms:
        /// <c>Math.abs(this.celX - X) &lt; 50 &amp;&amp; Math.abs(this.celY - Y) &lt; 200</c>. Strict
        /// inequalities, in <b>world pixels</b> (the space the AS3 <c>celX/celY</c> and <c>X/Y</c> are
        /// in). Symmetric on both axes, so Unity's Y-up flip needs no sign term.
        /// </summary>
        public static bool WithinDistExplBoxPx(Vector2 positionPx, Vector2 targetPx)
        {
            return Mathf.Abs(targetPx.x - positionPx.x) < DistExplHalfWidthPx
                && Mathf.Abs(targetPx.y - positionPx.y) < DistExplHalfHeightPx;
        }

        /// <summary>
        /// Everything <c>Bullet.as:597-599</c> tests <b>before</b> the roll:
        ///
        /// <code>
        /// if(this.celX &gt; -10000 &amp;&amp; this.celY &gt; -10000 &amp;&amp; this.explRadius &gt; 0)
        ///    if(Math.abs(this.celX - X) &lt; 50 &amp;&amp; Math.abs(this.celY - Y) &lt; 200 &amp;&amp; Math.random() &lt; 0.3)
        ///       this.popadalo(100);
        /// </code>
        ///
        /// <para><paramref name="hasTarget"/> is the port's stand-in for the <c>-10000</c> sentinel:
        /// AS3 declares <c>celX/celY = -100000</c> (<c>Bullet.as:47-49</c>) and copies the owner's
        /// aim target only when the weapon is <c>distExpl</c> (<c>Weapon.as:1509-1513</c>). The caller
        /// uses this gate to decide whether to draw the RNG roll at all — AS3's third <c>&amp;&amp;</c>
        /// short-circuits, so a round outside the box must not advance the deterministic stream.</para>
        /// </summary>
        public static bool DistExplFuseEligible(bool hasTarget, float explRadius,
                                                Vector2 positionPx, Vector2 targetPx)
        {
            return hasTarget
                && explRadius > 0f
                && WithinDistExplBoxPx(positionPx, targetPx);
        }

        /// <summary>
        /// The roll arm of <c>Bullet.as:599</c>: <c>Math.random() &lt; 0.3</c>. Strictly less than, so
        /// a roll of exactly <c>0.3</c> does not detonate.
        /// </summary>
        public static bool DistExplFuseRollTriggers(float roll01) => roll01 < DistExplChance;

        /// <summary>
        /// The whole proximity fuse as one predicate: the <c>Bullet.as:597-601</c> gate and its
        /// <c>:599</c> box test plus roll, without the <c>popadalo(100)</c> that resolves the blast.
        /// </summary>
        public static bool DistExplFuseTriggers(bool hasTarget, float explRadius,
                                                 Vector2 positionPx, Vector2 targetPx, float roll01)
        {
            return DistExplFuseEligible(hasTarget, explRadius, positionPx, targetPx)
                && DistExplFuseRollTriggers(roll01);
        }

        // ── Water entry / exit (weapon/Bullet.as:432-475) ──────────────────────────────────────
        //
        // Inside Bullet.run(), after the bounds check and BEFORE the tile/unit collision, AS3
        // samples `loc.getAbsTile(X, Y).water`:
        //
        //   if(tile.water > 0) {
        //      if(this.inWater == 0 && this.partEmit && (tipDamage == D_BUL || D_PHIS || D_BLADE)) {
        //         Emitter.emit("kap", loc, X, Y, {"dx": -dx/vel*10, "dy": -dy/vel*10,
        //                                          "kol": floor(random*5 + damage/5)});
        //         this.sound(11);  this.partEmit = false;
        //      }
        //      if(tipDamage == D_FIRE || tipDamage == D_LASER || tipDamage == D_PLASMA
        //                         || tipDamage == D_SPARK || tipDamage == D_ACID) {
        //         if(this.partEmit) { Emitter.emit("steam", loc, X, Y); this.partEmit = false; }
        //         this.popadalo(0);
        //      }
        //      this.inWater = 1;
        //   } else {
        //      if(this.inWater == 1 && this.partEmit && (tipDamage == D_BUL || D_PHIS || D_BLADE)) {
        //         Emitter.emit("kap", loc, X, Y, {"dx": dx/vel*10, "dy": dy/vel*10,
        //                                          "kol": floor(random*5 + damage/5)});
        //         this.sound(11);  this.partEmit = false;
        //      }
        //      this.inWater = 0;
        //   }
        //
        // Notes that are easy to miss:
        //  * inWater is a THREE-state int, declared `-1` at Bullet.as:51. A fresh round spawned
        //    already inside water is still `-1` on its first step, so `inWater == 0` is FALSE and
        //    a ballistic round emits NO entry splash there — energy rounds still extinguish (that
        //    test is not gated on inWater). The exit splash checks `inWater == 1`, so it does fire
        //    when that spawned-in-water round later leaves water.
        //  * The entry splash velocity is NEGATED (`-dx/vel*10`) and the exit splash is not.
        //  * partEmit is a per-shot one-way latch: the first splash or steam clears it and AS3
        //    never sets it back until the next shot (WClub.as:598 re-arms it at spawn).
        //  * `popadalo(0)` runs BEFORE `inWater = 1` (Bullet.as:455 vs :457), so an explosive
        //    energy round's explVis reads the PREVIOUS water state.

        /// <summary>
        /// <c>Bullet.as:442/468</c> — the constant multiplied by the normalised travel direction
        /// for the splash's particle velocity override (<c>-dx / this.vel * 10</c>).
        /// </summary>
        public const float WaterSplashSpeedPxPerFrame = 10f;

        /// <summary><c>Bullet.as:442/468</c> — the <c>Math.random() * 5</c> span of the splash's <c>kol</c>.</summary>
        public const float WaterSplashKolSpan = 5f;

        /// <summary><c>Bullet.as:442/468</c> — the <c>this.damage / 5</c> base of the splash's <c>kol</c>.</summary>
        public const float WaterSplashDamageDivisor = 5f;

        /// <summary>
        /// AS3 <c>Bullet.as:448</c> — the damage types a water tile kills outright
        /// (<c>D_FIRE</c>, <c>D_LASER</c>, <c>D_PLASMA</c>, <c>D_SPARK</c>, <c>D_ACID</c>).
        /// Steam + <c>popadalo(0)</c> applies to exactly these five and no others.
        /// </summary>
        public static bool IsExtinguishedByWater(DamageType damageType)
        {
            return damageType == DamageType.Fire
                || damageType == DamageType.Laser
                || damageType == DamageType.Plasma
                || damageType == DamageType.Spark
                || damageType == DamageType.Acid;
        }

        /// <summary>
        /// AS3 <c>Bullet.as:437</c> / <c>:463</c> — the three damage types that make the <c>kap</c>
        /// water splash (<c>D_BUL</c>, <c>D_PHIS</c>, <c>D_BLADE</c>). Everything else crosses water
        /// without a splash (and energy types die there instead).
        /// </summary>
        public static bool EmitsWaterSplash(DamageType damageType)
        {
            return damageType == DamageType.PhysicalBullet
                || damageType == DamageType.PhysicalMelee
                || damageType == DamageType.Blade;
        }

        /// <summary>Which <c>kap</c> splash edge a water sample produces.</summary>
        public enum WaterSplashEdge
        {
            /// <summary>No splash.</summary>
            None,

            /// <summary><c>Bullet.as:437-446</c> — entered water from <c>inWater == 0</c>; spray negated.</summary>
            Entry,

            /// <summary><c>Bullet.as:463-472</c> — left water from <c>inWater == 1</c>; spray along travel.</summary>
            Exit,
        }

        /// <summary>
        /// The complete outcome of one water sample — what <c>Bullet.as:433-475</c> does to the
        /// bullet and its presentation, without touching a particle emitter or a player.
        /// </summary>
        public readonly struct WaterStepResult
        {
            /// <summary>The new <c>inWater</c> latch: <c>1</c> in water, <c>0</c> dry.</summary>
            public readonly int NextInWater;

            /// <summary>Which <c>kap</c> splash edge fired, if any.</summary>
            public readonly WaterSplashEdge Splash;

            /// <summary>Emit the <c>steam</c> particle (energy/fire entering water, while latched).</summary>
            public readonly bool EmitSteam;

            /// <summary>AS3 <c>popadalo(0)</c>: detonate if explosive, otherwise stop the round.</summary>
            public readonly bool Extinguish;

            /// <summary>The sample clears <c>partEmit</c> (the one-shot splash/steam latch).</summary>
            public readonly bool ConsumePartEmit;

            public WaterStepResult(int nextInWater, WaterSplashEdge splash,
                                   bool emitSteam, bool extinguish, bool consumePartEmit)
            {
                NextInWater   = nextInWater;
                Splash        = splash;
                EmitSteam     = emitSteam;
                Extinguish    = extinguish;
                ConsumePartEmit = consumePartEmit;
            }
        }

        /// <summary>
        /// Transcribes <c>Bullet.as:433-475</c> for one sample of a tile's water flag.
        /// </summary>
        /// <param name="previousInWater">
        /// AS3 <c>this.inWater</c> before the sample: <b>-1</b> before any tile has been sampled,
        /// <b>0</b> dry, <b>1</b> wet. The <c>-1</c> state matters: the entry splash requires
        /// <c>previousInWater == 0</c>, so a round whose first sample is already in water does not
        /// splash.
        /// </param>
        /// <param name="water">AS3 <c>tile.water &gt; 0</c>.</param>
        /// <param name="partEmit">AS3 <c>this.partEmit</c> — the once-per-shot latch.</param>
        /// <param name="damageType">AS3 <c>this.tipDamage</c>.</param>
        public static WaterStepResult StepWater(int previousInWater, bool water, bool partEmit,
                                                DamageType damageType)
        {
            if (water)
            {
                // `if(this.inWater == 0 && this.partEmit && ballistic)` — only an actual dry→wet
                // edge splashes; a fresh (-1) round entering water does not.
                bool entrySplash = previousInWater == 0 && partEmit && EmitsWaterSplash(damageType);

                // `if(tipDamage == D_FIRE || D_LASER || D_PLASMA || D_SPARK || D_ACID)` — not
                // gated on previousInWater: any sample in water kills it.
                bool extinguish = IsExtinguishedByWater(damageType);

                // `if(this.partEmit) { Emitter.emit("steam", loc, X, Y); this.partEmit = false; }`
                bool steam = extinguish && partEmit;

                return new WaterStepResult(
                    nextInWater:    1,
                    splash:         entrySplash ? WaterSplashEdge.Entry : WaterSplashEdge.None,
                    emitSteam:      steam,
                    extinguish:     extinguish,
                    consumePartEmit: entrySplash || steam);
            }

            // `else { if(this.inWater == 1 && this.partEmit && ballistic) { kap; sound(11); } inWater = 0; }`
            bool exitSplash = previousInWater == 1 && partEmit && EmitsWaterSplash(damageType);

            return new WaterStepResult(
                nextInWater:    0,
                splash:         exitSplash ? WaterSplashEdge.Exit : WaterSplashEdge.None,
                emitSteam:      false,
                extinguish:     false,
                consumePartEmit: exitSplash);
        }

        /// <summary>
        /// <c>Bullet.as:442/468</c> — <c>Math.floor(Math.random() * 5 + this.damage / 5)</c>, the
        /// splash's particle count. AS3 tests <c>param4.kol</c> for truthiness, so a result of 0
        /// means the emitter's default of 1; that is the oracle's own behaviour, preserved here.
        /// </summary>
        public static int WaterSplashParticleCount(float roll01, float damage)
            => Mathf.FloorToInt(roll01 * WaterSplashKolSpan + damage / WaterSplashDamageDivisor);

        /// <summary>
        /// The splash's <c>{"dx":…, "dy":…}</c> override, in <b>AS3 particle space</b> (room-local
        /// pixels per frame, <b>Y DOWN</b> — the space <c>ParticleRules</c> integrates in).
        ///
        /// <para>AS3 writes <c>-dx / this.vel * 10</c> on entry and <c>+dx / this.vel * 10</c> on
        /// exit, i.e. ±10 × the normalised travel vector. <paramref name="unityVelocity"/> is Unity
        /// units/s with Y <b>up</b>, so its Y component is negated before it becomes the AS3
        /// direction; the X component is already in the right sense.</para>
        /// </summary>
        public static Vector2 WaterSplashVelocityOverride(WaterSplashEdge edge, Vector2 unityVelocity)
        {
            if (edge == WaterSplashEdge.None) return Vector2.zero;

            float speed = unityVelocity.magnitude;
            if (speed <= 0.0001f) return Vector2.zero;

            Vector2 direction = unityVelocity / speed;
            Vector2 as3Direction = new Vector2(direction.x, -direction.y);
            float sign = edge == WaterSplashEdge.Entry ? -1f : 1f;
            return as3Direction * (sign * WaterSplashSpeedPxPerFrame);
        }

        // ── Homing (weapon/SmartBullet.as:14-55, Weapon.as:1465-1468) ────────────────────────

        /// <summary>
        /// <c>SmartBullet.as:14</c> <c>public var manevr:Number = 3</c> — default steering
        /// magnitude (px per 30 Hz frame). <c>Weapon.as:1468</c> always passes <c>phis.@navod</c>
        /// through <c>setCel(cel, navod)</c>, so this is the no-argument fallback.
        /// </summary>
        public const float SmartBulletDefaultManeuverPxPerFrame = 3f;

        /// <summary>
        /// <c>SmartBullet.as:16</c> <c>public var maxVel:* = 150</c> — the homing round's speed
        /// ceiling in AS3 px per 30 Hz frame. Converted by <see cref="VelocityScale"/> (0.3) this is
        /// <see cref="SmartBulletMaxVelocityUnitsPerSecond"/> = 45 units/s.
        /// </summary>
        public const float SmartBulletMaxVelocityPxPerFrame = 150f;

        /// <summary>
        /// <see cref="SmartBulletMaxVelocityPxPerFrame"/> in Unity units/s: <c>150 × 0.3 = 45</c>.
        /// </summary>
        public const float SmartBulletMaxVelocityUnitsPerSecond =
            SmartBulletMaxVelocityPxPerFrame * VelocityScale;

        /// <summary>
        /// AS3 <c>Obj.norma(p, r)</c> (<c>fe/Obj.as:248-257</c>) — clamp <paramref name="vector"/> to
        /// at most <paramref name="maxLength"/> <b>only when it is longer</b>. Shorter vectors are
        /// left alone: this is a clamp, not a normalise. A zero vector stays zero (the oracle's
        /// <c>|p|² &gt; r²</c> guard), so no division by zero.
        /// </summary>
        public static Vector2 ClampLength(Vector2 vector, float maxLength)
        {
            if (maxLength <= 0f) return Vector2.zero;
            float sqr = vector.x * vector.x + vector.y * vector.y;
            if (sqr <= maxLength * maxLength) return vector;
            float scale = maxLength / Mathf.Sqrt(sqr);
            return new Vector2(vector.x * scale, vector.y * scale);
        }

        /// <summary>The result of one <see cref="SmartBulletStep"/>: the new velocity and scalar speed.</summary>
        public readonly struct SmartBulletStepResult
        {
            /// <summary>New velocity, Unity units/s, length at most <see cref="Speed"/>.</summary>
            public readonly Vector2 Velocity;

            /// <summary>
            /// AS3 <c>Bullet.vel</c> — the scalar speed SmartBullet clamps against, in Unity units/s.
            /// Kept separately from <c>|Velocity|</c> because AS3's <c>vel</c> grows independently
            /// while the steered vector may come out shorter (e.g. while turning around).
            /// </summary>
            public readonly float Speed;

            public SmartBulletStepResult(Vector2 velocity, float speed)
            {
                Velocity = velocity;
                Speed    = speed;
            }
        }

        /// <summary>
        /// One frame of <c>SmartBullet.step()</c> (<c>SmartBullet.as:32-55</c>) — the homing block
        /// that runs before <c>super.step()</c>:
        ///
        /// <code>
        /// if(!babah &amp;&amp; cel &amp;&amp; manevr &gt; 0) {
        ///    p.x = cel.X - X;  p.y = (cel.Y1 + cel.Y2) / 2 - Y;
        ///    norma(p, manevr);
        ///    p.x += dx;  p.y += dy;
        ///    if(vel &lt; maxVel) vel += accel;
        ///    norma(p, vel);
        ///    dx = p.x;  dy = p.y;
        /// }
        /// </code>
        ///
        /// <para><b>Three things that are easy to get wrong.</b> (1) <c>manevr</c> and <c>maxVel</c>
        /// are in px / px-per-frame, so the position delta is converted to pixels before the clamp —
        /// an unclamped delta would make a distant target steer by the whole distance. (2) <c>vel</c>
        /// is a separate scalar: it grows by <c>accel</c> once per 30 Hz frame until <c>maxVel</c>,
        /// and the steered vector is clamped to it, so a round turning around can slow down even as
        /// <c>vel</c> rises. (3) the acceleration follows the round's <i>velocity</i> rather than
        /// its spawn direction: there is no direction input here at all, which is why the caller
        /// must withhold the spawn-direction thrust from <c>_ddx/_ddy</c> for <c>navod &gt; 0</c>.</para>
        ///
        /// <para>The caller gate <c>navod &gt; 0</c> and target existence stand in for
        /// <c>manevr &gt; 0 &amp;&amp; cel</c>; a non-positive maneuver or dt returns the inputs
        /// unchanged, mirroring the oracle's skipped block.</para>
        /// </summary>
        public static SmartBulletStepResult SmartBulletStep(
            Vector2 position,
            Vector2 velocity,
            float speed,
            Vector2 targetCentre,
            float maneuverPxPerFrame,
            float accelPxPerFrame2,
            float dt)
        {
            // SmartBullet.as:34 — the whole homing block is skipped when manevr <= 0.
            if (maneuverPxPerFrame <= 0f || dt <= 0f)
                return new SmartBulletStepResult(velocity, speed);

            // SmartBullet.step() runs once per 30 Hz frame. `dt × FramesPerSecond` is that fraction
            // of a frame here: exactly 1 at the canonical SimDt = 1/30 (a 1-for-1 match with the
            // oracle), and 0.5 at 60 Hz so a per-frame increment does not double per second.
            float frameScale = dt * PFE.Core.SimClock.FramesPerSecond;

            // SmartBullet.as:36-38 — `p = cel - self`, then `norma(p, manevr)`. Distance and the
            // steering cap share the same numbers in AS3 (px vs px), so convert the world-unit delta
            // to px first.
            Vector2 toTargetPx = (targetCentre - position) * TileQueryConstants.UnitToPixel;
            Vector2 pPx = ClampLength(toTargetPx, maneuverPxPerFrame * frameScale);

            // SmartBullet.as:39-40 — `p.x += dx; p.y += dy;`. dx/dy are px/frame, so convert the
            // Unity units/s velocity back with `/ VelocityScale` (÷0.3).
            pPx += velocity / VelocityScale;

            // SmartBullet.as:41-44 — `if(vel < maxVel) vel += accel;`. `vel` is a scalar in px/frame
            // and `accel` adds once per 30 Hz frame (px/frame²); in units/s for a tick of `dt`,
            // accelPxPerFrame2 × AccelerationScale × dt reduces to accel × 0.3 at 30 Hz — exactly
            // AS3's per-frame increment. Capped at maxVel so a single step cannot overshoot it.
            float speedPx = speed / VelocityScale;
            float maxVelPx = SmartBulletMaxVelocityPxPerFrame;
            if (speedPx < maxVelPx)
            {
                float growthPx = accelPxPerFrame2 * AccelerationScale * dt / VelocityScale;
                speedPx = Mathf.Min(speedPx + growthPx, maxVelPx);
            }

            // SmartBullet.as:45 — `norma(p, vel)`: clamp the steered vector to the scalar speed.
            pPx = ClampLength(pPx, speedPx);

            return new SmartBulletStepResult(pPx * VelocityScale, speedPx * VelocityScale);
        }

        // ── In-wall spawn latch (Weapon.as:1479-1491, Bullet.as:476-497) ─────────────────────

        /// <summary>
        /// Whether a shot starts latched as inside its spawn wall — AS3 <c>Weapon.as:1479-1491</c>:
        /// <code>
        /// if(this.fromWall)
        /// {
        ///    try { if(loc.getAbsTile(this.bulX, this.bulY).phis) this.b.inWall = true; }
        ///    catch(err:*)
        ///    {
        ///    }
        /// }
        /// </code>
        /// <para>Only a <c>fromWall</c> weapon whose spawn cell is solid arms the latch; every other
        /// shot starts outside it. <paramref name="spawnCellSolid"/> is the port's <c>phis</c>
        /// truthiness answer, narrowed to <c>ProjectileOcclusionRule.BlocksProjectile</c> so it matches
        /// the geometry the swept tile seam actually collides with.</para>
        /// </summary>
        public static bool ShouldArmInWall(bool fromWall, bool spawnCellSolid)
            => fromWall && spawnCellSolid;

        /// <summary>
        /// One tick of the <c>inWall</c> state machine — AS3 <c>weapon/Bullet.as:478-496</c>:
        /// <code>
        /// if(tileCondition)
        /// {
        ///    if(!this.inWall)
        ///    {
        ///       this.popadalo(_loc3_.mat);
        ///       ...
        ///       this.tilehit = true;
        ///    }
        /// }
        /// else
        /// {
        ///    this.inWall = false;
        /// }
        /// </code>
        /// <para><b>Returns true when the tile hit should be reported</b> (a solid cell and the round
        /// is not already inside its spawn wall). A solid cell while <paramref name="inWall"/> is
        /// already true suppresses the hit and keeps the latch; a non-solid cell clears the latch so
        /// the round collides normally with the next wall it enters.</para>
        /// </summary>
        public static bool StepInWallTileGate(ref bool inWall, bool cellIsSolid)
        {
            if (!cellIsSolid)
            {
                inWall = false;
                return false;
            }

            return !inWall;
        }

        // ── Initial-overlap classification (Bullet.as:476 point test vs 93 px capsule) ─────────

        /// <summary>
        /// Step between forward probes when the initial-overlap branch locates the solid cell the
        /// 93 px capsule's leading tip reached while the round's centre is still in air.
        /// </summary>
        public const float InitialOverlapProbeStepPx = 2f;

        /// <summary>What an initial-overlap sweep contact means for a round whose centre is in hand.</summary>
        public enum InitialOverlapOutcome
        {
            /// <summary>Only the rear cap behind the muzzle overlaps a wall behind the shooter — fly on.</summary>
            Ignore,

            /// <summary>The centre itself is in a solid cell — resolve that wall, as AS3's point test does.</summary>
            HitCentre,

            /// <summary>The centre is in air but the leading cap reached a solid cell ahead — resolve that wall.</summary>
            HitForward,
        }

        /// <summary>
        /// Classifies a <c>TrySweep</c> initial overlap (contact point = <c>fromPx</c>, normal zero).
        ///
        /// <para><b>AS3's bullet is a point at X,Y</b> (<c>weapon/Bullet.as:476</c>), while the
        /// port's capsule is 93 px long and reaches 46.5 px behind and ahead of <c>fromPx</c>. A centre
        /// in air with nothing solid along the forward half can only be the rear cap touching a wall
        /// the shooter is standing against and firing away from — AS3 does not hit there, so the shot
        /// must not detonate at the muzzle. A centre in air with a solid cell ahead is the leading cap
        /// touching that wall early; the hit belongs to the forward wall tile, never the air cell at
        /// the centre.</para>
        /// </summary>
        public static InitialOverlapOutcome ClassifyInitialOverlap(bool centreIsSolid, bool forwardHalfHasSolid)
        {
            if (centreIsSolid) return InitialOverlapOutcome.HitCentre;
            return forwardHalfHasSolid ? InitialOverlapOutcome.HitForward : InitialOverlapOutcome.Ignore;
        }

        // ── Solid tile bounds & barrel wall clamp (Bullet.as:476) ─────────────────────────────

        /// <summary>
        /// Whether a room-local pixel point lies inside the solid part of a tile, matching AS3
        /// <c>Tile</c>'s <c>phX1/phX2/phY1/phY2</c> bounds and <c>TileData.GetBounds()</c>:
        /// <c>[tileX * 40, (tileX + 1) * 40]</c> on X and <c>[tileY * 40, tileY * 40 + 40 * heightScale]</c>
        /// on Y (Y-up room-local pixels).
        /// </summary>
        /// <param name="tileX">Room-local tile column.</param>
        /// <param name="tileY">Room-local tile row in the Y-up room grid.</param>
        /// <param name="heightScale">The tile's solid height fraction: <c>1 - clamp(heightLevel, 0, 3) * 0.25</c>.</param>
        /// <param name="localPx">Room-local pixel point.</param>
        public static bool IsPointInsideSolidTileBounds(int tileX, int tileY, float heightScale, Vector2 localPx)
        {
            const float size = TileQueryConstants.TileSize;
            float xMin = tileX * size;
            float xMax = xMin + size;
            float yMin = tileY * size;
            float yMax = yMin + size * Mathf.Clamp(heightScale, 0f, 1f);

            return localPx.x >= xMin && localPx.x <= xMax
                && localPx.y >= yMin && localPx.y <= yMax;
        }

        /// <summary>
        /// Walks the barrel segment from the owner's torso (<paramref name="barrelStartPx"/>) to the
        /// muzzle (<paramref name="muzzlePx"/>) and returns the first point where the segment crosses
        /// a solid tile. A long barrel can poke completely through a one-tile wall so its muzzle ends
        /// in air on the far side; clamping the spawn to the first wall tile makes the round hit that
        /// wall instead of flying through it.
        /// </summary>
        /// <param name="barrelStartPx">Torso origin, world pixels.</param>
        /// <param name="muzzlePx">Muzzle position, world pixels.</param>
        /// <param name="isSolidPx">Solid-tile point predicate, or <c>null</c> when no tile grid is available.</param>
        /// <param name="clampedPx">The first solid sample, or <paramref name="muzzlePx"/> when nothing was hit.</param>
        /// <param name="stepPx">Sampling step along the barrel, pixels.</param>
        /// <returns>True when the barrel segment crossed a solid tile.</returns>
        public static bool TryClampBarrelToFirstSolid(Vector2 barrelStartPx, Vector2 muzzlePx,
            System.Func<Vector2, bool> isSolidPx, out Vector2 clampedPx, float stepPx = 4f)
        {
            clampedPx = muzzlePx;
            if (isSolidPx == null) return false;

            Vector2 delta = muzzlePx - barrelStartPx;
            float dist = delta.magnitude;
            if (dist <= 1e-4f)
            {
                if (isSolidPx(muzzlePx))
                {
                    clampedPx = muzzlePx;
                    return true;
                }
                return false;
            }

            int steps = Mathf.Max(1, Mathf.CeilToInt(dist / Mathf.Max(1f, stepPx)));
            for (int i = 1; i <= steps; i++)
            {
                Vector2 samplePx = i == steps
                    ? muzzlePx
                    : Vector2.Lerp(barrelStartPx, muzzlePx, i / (float)steps);

                if (isSolidPx(samplePx))
                {
                    clampedPx = samplePx;
                    return true;
                }
            }

            return false;
        }
    }
}
