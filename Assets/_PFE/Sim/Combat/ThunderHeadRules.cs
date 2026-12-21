using UnityEngine;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// Thunder Head's fight as pure arithmetic — AS3 <c>UnitThunderHead</c>
    /// (<c>fe/unit/UnitThunderHead.as</c>) and its <c>ttur</c> swarm
    /// (<c>fe/unit/UnitThunderTurret.as</c>): the constructor constants at <c>:15-155</c>,
    /// <c>putLoc():157-190</c>, <c>setUgolPos():241-255</c>, <c>control():288-395</c>,
    /// <c>vsos():499-526</c>, <c>emit():458-485</c> and <c>setLevel():257-271</c>.
    ///
    /// <para><b>Why a separate, Unity-free class.</b> Same reason as <see cref="BossDronRules"/> and
    /// <see cref="BossUltraRules"/>: the brain is a <c>MonoBehaviour</c> built by <c>AddComponent</c>,
    /// which is an <c>ECall</c> the offline host cannot reach, so every number the fight turns on lives
    /// here where an NUnit fixture can pin it.</para>
    ///
    /// <para><b>What the fight actually is, and why the old brain was wrong.</b> This is not an orbiting
    /// boss with a gravity well. <c>UnitThunderHead</c> is a <b>scripted camera piece</b>: it has no
    /// weapon of its own, its position is <i>computed</i> from an angle and a radius
    /// (<c>setUgolPos</c>), its damage comes from 29 bound turrets and from a suction field
    /// (<c>vsos</c>) that shoves the player around, and it emits a drone whenever it has lost enough
    /// health. The previous port invented an orbit around a captured <c>transform.position</c> and a
    /// "pull the player toward the boss" force — neither exists in the oracle, and the real
    /// <c>vsos</c> pushes the player <i>away</i> from the boss along the boss→player vector.</para>
    ///
    /// <para><b>Every coordinate in this file is AS3 room-local pixels</b> — x from the left wall,
    /// <b>y downward from the ceiling</b>. The one Y flip is at the brain's write to
    /// <c>transform.position</c>.</para>
    /// </summary>
    public static class ThunderHeadRules
    {
        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Constructor constants (UnitThunderHead.as:15-155)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:152</c> — <c>aiTCh = 150</c>: the opening state's length.</summary>
        public const int InitialAiTCh = 150;

        /// <summary><c>:103</c> — <c>moveTime = 180</c>, the orbit state's length.</summary>
        public const int MoveTimeTicks = 180;

        /// <summary><c>:322</c> — <c>aiTCh = 30</c> for state 2.</summary>
        public const int AimStateTicks = 30;

        /// <summary><c>:326</c> — <c>aiTCh = 100</c> for state 3.</summary>
        public const int AttackStateTicks = 100;

        /// <summary><c>:329</c> — <c>setCel(loc.gg)</c> when <c>aiTCh % 10 == 1</c>.</summary>
        public const int AimRefreshModulus = 10;

        /// <summary><c>:43-45</c> — <c>limX = 5760</c>: the width of the boss's own motion box.</summary>
        /// <remarks>
        /// <b>This is not the room.</b> <c>limX</c>/<c>limY</c> are fields on the unit, hard-coded, and
        /// <c>setUgolPos</c> centres the track on <c>limX/2</c>. The room's own <c>loc.limX</c> is used
        /// only by <c>emit()</c>'s clamp and by the turrets' arena test. Confusing the two would move the
        /// whole track.
        /// </remarks>
        public const float LimitX = 5760f;

        /// <summary><c>:45</c> — <c>limY = 3000</c>.</summary>
        public const float LimitY = 3000f;

        /// <summary><c>:107</c> — <c>distanc = 6000</c>: the opening radius, far outside the room.</summary>
        public const float InitialDistance = 6000f;

        /// <summary><c>:342</c> — the approach is <c>distanc -= 20</c> per tick.</summary>
        public const float DistanceStep = 20f;

        /// <summary><c>:340</c> — <c>if(aiTCh &gt; 20)</c>: below 20 the step is the timer itself.</summary>
        public const int DistanceStepFloorTicks = 20;

        /// <summary><c>:105</c> — <c>ugol = 90</c>.</summary>
        public const float InitialUgol = 90f;

        /// <summary><c>:352</c> — <c>ugol += 90 / moveTime</c>, i.e. half a degree per tick.</summary>
        public const float OrbitStepDegrees = 90f / MoveTimeTicks;

        /// <summary><c>:247</c> — <c>-sin(ugol/45*PI) * 12 + ugol</c>: the wobble on the orbit angle.</summary>
        public const float WobbleAmplitude = 12f;

        /// <summary>The same line's divisor.</summary>
        public const float WobbleDivisor = 45f;

        /// <summary><c>:246</c> — <c>sin(ugol / 90 * PI)</c>, the radius pulse's driver.</summary>
        public const float PulseDivisor = 90f;

        /// <summary><c>:248</c> — <c>distanc + sin⁴ * 1000</c>.</summary>
        public const float DistancePulse = 1000f;

        /// <summary><c>:250</c> — <c>Y = limY/2 + cos(...) * d / 1.6</c>: the track is squashed.</summary>
        public const float YCompression = 1.6f;

        /// <summary><c>:79</c> — <c>vsos_max = 450</c>: the suction timer's period.</summary>
        public const int VsosMax = 450;

        /// <summary><c>:81</c> — <c>vsos_porog = 120</c>: below this the field goes to full force.</summary>
        public const int VsosThreshold = 120;

        /// <summary><c>:83</c> — <c>vsos_force = 3</c>, the full-force push.</summary>
        public const float VsosForce = 3f;

        /// <summary><c>:509</c> — <c>norma(p, 5)</c> for the scripted <c>vsos</c> command.</summary>
        public const float VsosIdleForce = 5f;

        /// <summary><c>:380</c> — <c>vsos(1)</c> below a fifth of health.</summary>
        public const float VsosLowHpForce = 1f;

        /// <summary><c>:384</c> — <c>vsos(0.5)</c> below half health.</summary>
        public const float VsosHalfHpForce = 0.5f;

        /// <summary><c>:378</c> — <c>hp &lt; maxhp / 5</c>.</summary>
        public const float VsosLowHpFraction = 0.2f;

        /// <summary><c>:382</c> — <c>hp &lt; maxhp / 2</c>.</summary>
        public const float VsosHalfHpFraction = 0.5f;

        /// <summary><c>:516</c> — the suction particles fire when <c>t_vsos % 3 == 0</c>.</summary>
        public const int VsosParticleModulus = 3;

        /// <summary><c>:67</c> — <c>kol_emit = 5</c>: the drone budget's starting value.</summary>
        public const int InitialEmitBudget = 5;

        /// <summary><c>:69</c> — <c>max_emit = 15</c>.</summary>
        public const int MaxEmit = 15;

        /// <summary><c>:134</c> — <c>accel = 3</c>.</summary>
        public const float Acceleration = 3f;

        /// <summary><c>:141</c> — <c>mat = 10</c>: the flat material armour.</summary>
        public const float MaterialArmor = 10f;

        /// <summary><c>:140</c> — <c>dexter = 0</c>: the boss cannot be dodged into.</summary>
        public const int Dexterity = 0;

        /// <summary><c>:399</c> — <c>t_die &lt; 150</c>: the death-shake window.</summary>
        public const int DeathShakeTicks = 150;

        /// <summary><c>:221</c> — <c>reloadDiv += 0.1</c> for every turret lost.</summary>
        public const float TurretReloadDivStep = 0.1f;

        /// <summary><c>:17</c> — <c>attTurN = 15</c> (written into the head, which never reads it).</summary>
        public const int TurretAttackTicks = 15;

        /// <summary><c>:27</c> — <c>t_wait = round(random * 100)</c>: each turret's opening stagger.</summary>
        public const int TurretWaitMax = 100;

        /// <summary><c>:97</c> — the turrets fire only while <c>X/Y</c> are 200 px inside the room.</summary>
        public const float TurretArenaMargin = 200f;

        /// <summary><c>:361</c> — <c>dx *= 0.7; dy *= 0.7</c> in states 2 and 3.</summary>
        public const float DampPerTick = 0.7f;

        /// <summary><c>:363-370</c> — a component under 5 px/frame snaps to zero.</summary>
        public const float DampDeadzone = 5f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The 29 bound turrets (UnitThunderHead.as:160-188)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// One <c>createTurret</c> row: the weapon tier, the authored offset and the two flags.
        /// </summary>
        /// <remarks>
        /// The offset is the <b>authored</b> number, not the bound one. <c>createTurret</c> multiplies
        /// both components by 3 (<c>:208-209</c>: <c>bindX = param2 * 3</c>), so the sprite's own
        /// authored placement is in a third-scale space. Storing the authored value and scaling in
        /// <see cref="BindOffsetPixels"/> keeps the table readable against the oracle's text.
        /// </remarks>
        public readonly struct TurretBind
        {
            public TurretBind(int tier, float x, float y, int quarterTurns, bool mega)
            {
                Tier = tier;
                X = x;
                Y = y;
                QuarterTurns = quarterTurns;
                Mega = mega;
            }

            /// <summary>The <c>tr</c> — <c>int(param1)</c> in <c>UnitThunderTurret</c> (<c>:26</c>).</summary>
            public readonly int Tier;

            /// <summary>Authored x, relative to the head, AS3 pixels (x3 before use).</summary>
            public readonly float X;

            /// <summary>Authored y, relative to the head, AS3 pixels, <b>down-positive</b>.</summary>
            public readonly float Y;

            /// <summary><c>vis.osn.korp.rotation = quarterTurns * 90</c> (<c>:211</c>).</summary>
            public readonly int QuarterTurns;

            /// <summary><c>mega()</c>: <c>hp *= 10</c> and <c>invulner = true</c> (<c>:44-48</c>).</summary>
            public readonly bool Mega;
        }

        /// <summary>
        /// <c>putLoc()</c>'s 29 rows, in the oracle's order (<c>:160-188</c>).
        /// </summary>
        /// <remarks>
        /// <b>29, not the 26 the unit sheet says.</b>
        /// <c>docs/EnemyImplementationGuides/enemies/thunderhead.md</c> and the boss index both quote
        /// "26 turrets"; the file calls <c>createTurret</c> twenty-nine times. The count is pinned by
        /// <c>ThunderHeadRulesTests.TurretTable_MatchesTheOracle</c>, so the doc is the thing that is
        /// wrong, and this comment exists so nobody "corrects" the code back to 26.
        ///
        /// <para><b>The order is the contract.</b> The turrets are pushed into <c>turrets</c> in call
        /// order and each one's <c>bindX/bindY</c> is its row, so the table has to stay in the same order
        /// as the oracle's calls or every turret moves.</para>
        /// </remarks>
        public static readonly TurretBind[] Turrets =
        {
            // The left wing, three tier-1s then two tier-2s (one mega).
            new TurretBind(1, -850f, -340f, 0, false),
            new TurretBind(1, -770f, -340f, 0, false),
            new TurretBind(1, -690f, -340f, 0, false),
            new TurretBind(2, -610f, -340f, 0, true),
            new TurretBind(2, -530f, -340f, 0, false),

            // The upper spine, four tier-3s.
            new TurretBind(3, 370f, -336f, 0, false),
            new TurretBind(3, 420f, -336f, 0, false),
            new TurretBind(3, 470f, -336f, 0, false),
            new TurretBind(3, 520f, -336f, 0, false),

            // The right shoulder, three tier-4s (the outer one mega).
            new TurretBind(4, 750f, -173f, 0, false),
            new TurretBind(4, 820f, -173f, 0, false),
            new TurretBind(4, 890f, -173f, 0, true),

            // Two tier-5s flanking the core (the left one mega), then two tier-6s (the right one mega).
            new TurretBind(5, 585f, -17f, 0, false),
            new TurretBind(5, -585f, -17f, 0, true),
            new TurretBind(6, 710f, -17f, 0, false),
            new TurretBind(6, 770f, -17f, 0, true),

            // The underside, rotated a half turn: five across, then five mirrored.
            new TurretBind(1, 420f, 402f, 2, false),
            new TurretBind(1, 500f, 402f, 2, false),
            new TurretBind(2, 580f, 402f, 2, false),
            new TurretBind(2, 660f, 402f, 2, false),
            new TurretBind(2, 740f, 402f, 2, false),
            new TurretBind(3, -110f, 304f, 2, true),
            new TurretBind(3, -60f, 304f, 2, false),
            new TurretBind(4, -10f, 304f, 2, false),
            new TurretBind(4, 40f, 304f, 2, false),
            new TurretBind(5, 90f, 304f, 2, false),

            // The lower-left tail, three tier-5/6s.
            new TurretBind(5, -470f, 470f, 2, false),
            new TurretBind(6, -420f, 470f, 2, false),
            new TurretBind(6, -370f, 470f, 2, false),
        };

        /// <summary>The number of turrets <c>putLoc()</c> binds — <see cref="Turrets"/>.Length.</summary>
        public const int TurretCount = 29;

        /// <summary>How many of the 29 are <c>mega()</c> — five, at rows 3, 11, 13, 15 and 21.</summary>
        public const int MegaTurretCount = 5;

        /// <summary>
        /// The world-independent bind offset for row <paramref name="index"/> — <c>param2 * 3</c> and
        /// <c>param3 * 3</c> (<c>:208-209</c>).
        /// </summary>
        public static Vector2 BindOffsetPixels(int index)
        {
            TurretBind bind = TurretAt(index);
            return new Vector2(bind.X * 3f, bind.Y * 3f);
        }

        /// <summary>Row <paramref name="index"/>, clamped rather than throwing on a bad index.</summary>
        public static TurretBind TurretAt(int index)
        {
            if (index < 0) index = 0;
            if (index >= Turrets.Length) index = Turrets.Length - 1;
            return Turrets[index];
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The state ladder (UnitThunderHead.as:305-372)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:311-315</c> — <c>++aiState; if(aiState &gt; 3) aiState = 1;</c>.
        /// </summary>
        /// <remarks>
        /// <b>State 0 is the constructor's value and is never returned to.</b> The opening approach
        /// (<c>distanc -= 20</c>) therefore happens exactly once per spawn: after the first 150 ticks the
        /// boss is on the orbit track for the rest of the fight, and <c>distanc</c> stays where the
        /// approach left it.
        /// </remarks>
        public static int AdvanceAiState(int aiState)
        {
            int next = aiState + 1;
            if (next > 3) next = 1;
            return next;
        }

        /// <summary><c>:318-327</c> — the length of the state just entered.</summary>
        public static int StateTicksFor(int aiState)
        {
            switch (aiState)
            {
                case 1: return MoveTimeTicks;
                case 2: return AimStateTicks;
                case 3: return AttackStateTicks;
                default: return InitialAiTCh;
            }
        }

        /// <summary><c>:352-356</c> — <c>ugol += 0.5</c>, wrapping at 360.</summary>
        public static float AdvanceUgol(float ugol)
        {
            float next = ugol + OrbitStepDegrees;
            if (next >= 360f) next -= 360f;
            return next;
        }

        /// <summary>
        /// <c>:340-347</c> — how far the opening approach closes the radius this tick.
        /// </summary>
        /// <remarks>
        /// <b>The second arm is the last twenty ticks, not zero.</b> <c>distanc -= aiTCh</c> as the timer
        /// runs 20 → 1 tapers the approach to nothing instead of stopping it dead, which is what stops the
        /// boss from overshooting its own track on the final frame.
        /// </remarks>
        public static float ApproachStep(int aiTCh)
            => aiTCh > DistanceStepFloorTicks ? DistanceStep : aiTCh;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The track (UnitThunderHead.as:241-255)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>setUgolPos()</c> — the boss's position for an angle and a radius, in AS3 room-local pixels.
        /// </summary>
        /// <remarks>
        /// <para><b>Three trigonometric terms, and each one is doing something.</b>
        /// <c>sin(ugol/45)</c> drives a 12-degree wobble on the angle; <c>sin(ugol/90)⁴</c> pulses the
        /// radius by up to 1000 px, and the fourth power makes that pulse spend most of its time near zero
        /// with sharp excursions; the <c>/1.6</c> on Y squashes the ellipse into a wide oval.</para>
        ///
        /// <para><b>Y grows down.</b> <c>cos</c> positive is "below centre" in AS3, which the brain's
        /// single Y flip turns into "below centre" in Unity. Reading this as Unity space would put the
        /// boss's whole track on the ceiling.</para>
        /// </remarks>
        public static Vector2 OrbitPosition(float ugol, float distance)
        {
            float s1 = Mathf.Sin(ugol / WobbleDivisor * Mathf.PI);
            float s2 = Mathf.Sin(ugol / PulseDivisor * Mathf.PI);
            float angle = -s1 * WobbleAmplitude + ugol;

            float pulse = s2 * s2 * s2 * s2;
            float radius = distance + pulse * DistancePulse;

            float x = LimitX * 0.5f + Mathf.Sin(angle / 180f * Mathf.PI) * radius;
            float y = LimitY * 0.5f + Mathf.Cos(angle / 180f * Mathf.PI) * radius / YCompression;
            return new Vector2(x, y);
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  vsos — the suction field (UnitThunderHead.as:373-389, 499-526)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:373-385</c> — which force the field pushes with this tick, <c>0</c> for "not at all".
        /// </summary>
        /// <param name="vsosTimer">AS3 <c>t_vsos</c>, <b>already decremented</b> for this tick.</param>
        /// <param name="hpFraction">AS3 <c>hp / maxhp</c>.</param>
        /// <remarks>
        /// <b>Full force takes priority over the HP arms.</b> The oracle's chain is
        /// <c>if(t_vsos &lt; 120) … else if(hp &lt; maxhp/5) … else if(hp &lt; maxhp/2) …</c>, so for the
        /// last 120 ticks of every 450 the field is at 3 regardless of health — and it is only during
        /// those ticks that the particle stream plays (<c>param2 = true</c>).
        /// </remarks>
        public static float VsosForceFor(int vsosTimer, float hpFraction)
        {
            if (vsosTimer < VsosThreshold) return VsosForce;
            if (hpFraction < VsosLowHpFraction) return VsosLowHpForce;
            if (hpFraction < VsosHalfHpFraction) return VsosHalfHpForce;
            return 0f;
        }

        /// <summary><c>:516</c> — the particle stream plays on the full-force arm, every third tick.</summary>
        public static bool EmitsVsosParticles(int vsosTimer)
            => vsosTimer % VsosParticleModulus == 0;

        /// <summary>
        /// <c>:505-515</c> — the push vector: <b>boss minus player</b>, clamped to the force.
        /// </summary>
        /// <param name="bossAs3">The boss, AS3 room-local pixels.</param>
        /// <param name="playerAs3">The player, AS3 room-local pixels.</param>
        /// <param name="force">
        /// The clamp. <c>0</c> means the scripted <c>vsos</c> command, whose arm clamps to
        /// <see cref="VsosIdleForce"/> instead of to its (zero) argument.
        /// </param>
        /// <remarks>
        /// <b>It pushes away, not toward.</b> <c>p = boss - player</c> and then <c>gg.dx += p.x</c>, so the
        /// player is shoved along the boss→player line — a repulsion. The old port had this inverted and
        /// called it "gravitational suction"; the oracle's name for it (<c>vsos</c>, "suction") is
        /// misleading, and the vector is what decides.
        /// </remarks>
        public static Vector2 SuctionVector(Vector2 bossAs3, Vector2 playerAs3, float force)
        {
            float limit = force > 0f ? force : VsosIdleForce;
            return ClampLength(bossAs3 - playerAs3, limit);
        }

        /// <summary><c>norma(v, limit)</c> — the same helper the other boss rules use.</summary>
        public static Vector2 ClampLength(Vector2 vector, float limit)
        {
            if (limit <= 0f) return Vector2.zero;

            float lengthSquared = vector.x * vector.x + vector.y * vector.y;
            if (lengthSquared <= limit * limit || lengthSquared <= 0f)
            {
                return vector;
            }

            float length = Mathf.Sqrt(lengthSquared);
            return new Vector2(vector.x * limit / length, vector.y * limit / length);
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Drone emission (UnitThunderHead.as:390-393, 458-485)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:390</c> — <c>(maxhp - hp) / maxhp * max_emit &gt; kol_emit</c>.
        /// </summary>
        /// <param name="hpFraction">AS3 <c>hp / maxhp</c>.</param>
        /// <param name="maxEmit"><c>max_emit</c> — 15, or 18/21 on the higher difficulties.</param>
        /// <param name="emitBudget"><c>kol_emit</c> — the running budget, incremented by each spawn.</param>
        /// <remarks>
        /// <b>It is a budget, not a rate.</b> Every spawn increments <c>kol_emit</c> (<c>:484</c>), so the
        /// condition is "damage taken, in units of 1/max_emit of the bar, has outrun the number of drones
        /// already sent". At full health the left side is 0 and no drone ever appears; at 20 % health it is
        /// 12, so twelve drones have to have been sent before the next one is due.
        /// </remarks>
        public static bool ShouldEmitDrone(float hpFraction, int maxEmit, int emitBudget)
            => (1f - Mathf.Clamp01(hpFraction)) * maxEmit > emitBudget;

        /// <summary><c>:259-270</c> — <c>kol_emit</c> on spawn: 5, or 3 / 1 on Hard / Very Hard.</summary>
        public static int EmitBudgetFor(int globalDifficulty)
        {
            if (globalDifficulty == 3) return 3;
            if (globalDifficulty == 4) return 1;
            return InitialEmitBudget;
        }

        /// <summary><c>:259-270</c> — <c>max_emit</c>: 15, or 18 / 21.</summary>
        public static int MaxEmitFor(int globalDifficulty)
        {
            if (globalDifficulty == 3) return 18;
            if (globalDifficulty == 4) return 21;
            return MaxEmit;
        }

        /// <summary><c>:259-270</c> — the HP term: 1.1 on Hard, 1.2 on Very Hard.</summary>
        /// <remarks>
        /// <b>Note the asymmetry with <c>bossdron</c> and <c>bossultra</c>.</b> This override never calls
        /// <c>super.setLevel</c>, so the boss's health takes <i>only</i> this multiplier — there is no
        /// 7 %-per-level growth for Thunder Head at all.
        /// </remarks>
        public static float DifficultyHpMultiplier(int globalDifficulty)
        {
            if (globalDifficulty == 3) return 1.1f;
            if (globalDifficulty == 4) return 1.2f;
            return 1f;
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Turrets (UnitThunderTurret.as)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:361-370</c> — the per-tick damping applied in states 2 and 3, with the deadzone.
        /// </summary>
        public static Vector2 DampVelocity(Vector2 velocity)
        {
            Vector2 damped = velocity * DampPerTick;
            if (damped.x < DampDeadzone && damped.x > -DampDeadzone) damped.x = 0f;
            if (damped.y < DampDeadzone && damped.y > -DampDeadzone) damped.y = 0f;
            return damped;
        }

        /// <summary>
        /// <c>:97</c> — <c>X &gt; 200 &amp;&amp; Y &gt; 200 &amp;&amp; X &lt; loc.limX-200 &amp;&amp;
        /// Y &lt; loc.limY-200</c>.
        /// </summary>
        /// <param name="as3">The turret's position, AS3 room-local pixels.</param>
        /// <param name="roomWidthPixels">The room's <c>limX</c>.</param>
        /// <param name="roomHeightPixels">The room's <c>limY</c>.</param>
        /// <remarks>
        /// <b>This is the room, not the boss's own 5760×3000 box.</b> A turret bound to a head that has
        /// swung outside the room stops firing, which is what keeps the opening approach silent.
        /// </remarks>
        public static bool TurretInArena(Vector2 as3, float roomWidthPixels, float roomHeightPixels)
        {
            return as3.x > TurretArenaMargin && as3.y > TurretArenaMargin &&
                   as3.x < roomWidthPixels - TurretArenaMargin &&
                   as3.y < roomHeightPixels - TurretArenaMargin;
        }

        /// <summary>
        /// <c>:88</c> — <c>currentWeapon.reloadMult = 1 / head.reloadDiv</c>, the multiplier the weapon
        /// then applies to its own reload (<c>Weapon.as:1939</c>:
        /// <c>t_reload = Math.round(reload * reloadMult)</c>).
        /// </summary>
        /// <param name="reloadDiv">The head's <c>reloadDiv</c>, <c>1</c> plus 0.1 per lost turret.</param>
        /// <remarks>
        /// <b>Killing turrets makes the survivors reload FASTER, and that is the oracle.</b> The name
        /// <c>reloadDiv</c> reads like a divisor of the reload and the obvious story is "lose a turret,
        /// the rest slow down" — but the oracle divides <i>by</i> it: <c>1/1.1</c> is <b>less</b> than
        /// 1, so <c>t_reload</c> shrinks from 120 to 109. The swarm is compensating for its losses, not
        /// punishing the player for inflicting them. This was implemented the other way round first
        /// (a 10 % <i>longer</i> reload per loss) and the fixture below pinned the wrong direction, so
        /// the correction is recorded here rather than silently made.
        ///
        /// <para><b>Clamped at 1.</b> <c>reloadDiv</c> only ever grows from 1 (<c>dieTurret</c> adds
        /// 0.1), so the clamp is unreachable from the game — it exists so a fixture or a future caller
        /// cannot produce a sub-1 multiplier and a <i>slower</i> reload than the weapon's own.</para>
        /// </remarks>
        public static float TurretReloadMult(float reloadDiv)
        {
            if (reloadDiv < 1f) reloadDiv = 1f;
            return 1f / reloadDiv;
        }

        /// <summary>
        /// The resulting reload duration in ticks — <c>round(reload * 1/reloadDiv)</c>.
        /// </summary>
        /// <param name="baseReloadTicks">The weapon's own <c>reload</c> in frames.</param>
        /// <param name="reloadDiv">The head's <c>reloadDiv</c>, <c>1</c> plus 0.1 per lost turret.</param>
        public static float TurretReloadTicks(float baseReloadTicks, float reloadDiv)
        {
            if (baseReloadTicks <= 0f) return 0f;
            return Mathf.Round(baseReloadTicks * TurretReloadMult(reloadDiv));
        }

        /// <summary><c>:27</c> — the opening stagger, <c>round(random * 100)</c> ticks.</summary>
        public static int TurretWaitTicks(float roll)
        {
            int ticks = Mathf.RoundToInt(roll * TurretWaitMax);
            return ticks < 0 ? 0 : ticks;
        }

        /// <summary>
        /// <c>UnitThunderHead.as:211</c> — <c>vis.osn.korp.rotation = param4 * 90</c>, the torso's
        /// quarter turns. The port applies it to the turret's whole body visual because the imported
        /// <c>visualTTurret</c> is a single sprite rather than the oracle's <c>osn.korp</c> child.
        /// </summary>
        /// <remarks>
        /// <b>The sign is irrelevant for the shipped table, and that is a coincidence worth naming.</b>
        /// Flash's positive rotation is clockwise and Unity's positive z is counter-clockwise, so an
        /// exact port would negate; every authored row is <c>0</c> or <c>2</c>, and a half turn is the
        /// same picture either way. Keeping the oracle's own arithmetic means a future row of
        /// <c>1</c> fails visibly in one place (here) rather than silently agreeing with a fixture
        /// written from the port.
        /// </remarks>
        public static float TurretBodyRotationDegrees(int quarterTurns) => quarterTurns * 90f;

        /// <summary><c>:105</c> — <c>newPart("metal", 4)</c>: the debris a turret sheds when it dies.</summary>
        public const int TurretMetalPartsOnDeath = 4;

        /// <summary>
        /// <c>:90-100</c> — the turret's own <c>setLevel</c>: <c>hp = maxhp = hp * 1.5</c> on global
        /// difficulty 3 and <c>* 2</c> on 4.
        /// </summary>
        /// <remarks>
        /// <b>Its own override, and it does not chain to the head's.</b> <c>UnitThunderTurret.setLevel</c>
        /// never calls <c>super.setLevel</c>, so a turret takes only this multiplier — no level term, and
        /// nothing from <c>UnitThunderHead.setLevel</c>'s 1.1/1.2. The head's 200 000 hp and a mega
        /// turret's 40 000 both scale independently, which is why the two multipliers are separate
        /// functions rather than one shared table.
        /// </remarks>
        public static float TurretDifficultyHpMultiplier(int globalDifficulty)
        {
            if (globalDifficulty == 3) return 1.5f;
            if (globalDifficulty == 4) return 2f;
            return 1f;
        }
    }
}
