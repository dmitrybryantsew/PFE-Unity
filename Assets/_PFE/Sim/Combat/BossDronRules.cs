using UnityEngine;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// The Mega-Drone's fight as pure arithmetic — AS3 <c>UnitBossDron</c>
    /// (<c>fe/unit/UnitBossDron.as</c>): the constructor constants at <c>:13-66</c>,
    /// <c>control():180-269</c>, <c>attack():280-312</c>, <c>emit():164-178</c>,
    /// <c>animate():118-145</c> and <c>setLevel():76-99</c>.
    ///
    /// <para><b>Why a separate, Unity-free class.</b> The brain is a <c>MonoBehaviour</c> that
    /// <c>AddComponent</c> builds, and <c>AddComponent</c> reaches a Unity <c>ECall</c>, so a fixture
    /// cannot construct it on the offline host. Splitting the <i>rules</i> out means every number the
    /// fight turns on is pinned by an ordinary NUnit fixture and the brain is reduced to "read the unit,
    /// ask this, write the unit back" — the same split <see cref="BossUltraRules"/> and
    /// <see cref="AlicornShieldRules"/> already use.</para>
    ///
    /// <para><b>What the oracle actually is, and why the old brain was wrong.</b> There is no phase
    /// table, no orbit and no gravity well here: <c>bossdron</c> has a single binary state
    /// (<c>aiState = loc.active ? 1 : 0</c>, <c>:205-212</c>), a sinusoidal speed curve tied to its own
    /// HP fraction (<c>:249</c>), a contact body-check (<c>attKorp</c>, <c>:286-289</c>), a two-weapon
    /// cadence on <c>t_atk</c> (<c>:290-311</c>) and a drone-spawner on <c>emit_t</c>
    /// (<c>:263-267</c>). The previous port chased the player with a fabricated <c>tickIndex % 45</c>
    /// attack and dealt <see cref="PendingDamage.Direct"/> damage at a 70 px radius — none of which is in
    /// the oracle.</para>
    ///
    /// <para><b>Every coordinate in this file is AS3 room-local pixels</b> — x from the left wall,
    /// <b>y downward from the ceiling</b>. The single Y flip belongs at the edge that talks to
    /// <c>UnitController</c>, which is where <c>BossDronBrain</c> negates the vertical velocity.</para>
    /// </summary>
    public static class BossDronRules
    {
        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Constructor constants (UnitBossDron.as:13-66)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:25</c> — <c>emit_t = 120</c>: ticks before the first drone.</summary>
        public const int InitialEmitTimer = 120;

        /// <summary><c>:177</c> — <c>emit_t = 500</c>, written only when a drone actually spawns.</summary>
        public const int EmitResetTicks = 500;

        /// <summary><c>:13</c> — <c>kol_emit = 5</c>: the cap on living children.</summary>
        /// <remarks>
        /// <b><c>kolChild</c> counts the living.</b> Every spawned drone is given
        /// <c>_loc1_.mother = this</c> (<c>:172</c>), and <c>Unit.as:4384-4387</c> decrements
        /// <c>--this.mother.kolChild</c> when that child dies, so a kill frees a slot and the next
        /// <c>emit_t</c> expiry spawns a replacement. The previous comment here claimed the counter
        /// was never decremented; it is, in the base <c>Unit.die()</c> tail.
        /// </remarks>
        public const int MaxChildren = 5;

        /// <summary><c>:31</c> — <c>t_atk = 100</c>: ticks before the first shot.</summary>
        public const int InitialAttackTimer = 100;

        /// <summary><c>:63</c> — <c>(this.thWeapon as WThrow).kolAmmo = 100000</c>: the grenade
        /// launcher never runs dry.</summary>
        public const int GrenadeThrowAmmo = 100000;

        /// <summary><c>:216-223</c> — <c>isrnd(0.2)</c>: one aim refresh in five targets a live
        /// companion instead of the player (<c>if(loc.gg.pet &amp;&amp; loc.gg.pet.sost == 1 &amp;&amp;
        /// isrnd(0.2)) setCel(loc.gg.pet)</c>).</summary>
        public const float PetAimChance = 0.2f;

        /// <summary><c>:293</c> — <c>t_atk = floor(random * 60 + 40)</c>, the constant term.</summary>
        public const int AttackTimerBase = 40;

        /// <summary>The same expression's spread.</summary>
        public const int AttackTimerSpread = 60;

        /// <summary><c>:300</c> — <c>kolth = 3</c>: the grenade launcher's burst length.</summary>
        public const int GrenadeBurstShots = 3;

        /// <summary><c>:56</c> — <c>aiTCh = 80</c>. It is a free-running counter here, not a timer.</summary>
        /// <remarks>
        /// <b>It only ever increases</b> (<c>:213</c> <c>++aiTCh</c>), and that is load-bearing twice:
        /// the re-target cadence is <c>aiTCh % 10 == 1</c> (<c>:214</c>) and the speed curve's sine is
        /// <c>sin(aiTCh / 12)</c> (<c>:249</c>), a ~75-tick wobble. Resetting it anywhere — the obvious
        /// "tidy-up" — would freeze the wobble at one phase.
        /// </remarks>
        public const int InitialAiTCh = 80;

        /// <summary><c>:214</c> — the aim point is refreshed when <c>aiTCh % 10 == 1</c>.</summary>
        public const int AimRefreshModulus = 10;

        /// <summary><c>:294</c> — <c>isrnd()</c> with its default 0.5: rocket, else grenade burst.</summary>
        public const float RocketChance = 0.5f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The speed curve (:249)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:249</c> — <c>2 - hp/maxhp</c>: the boss is <i>twice</i> as fast at zero HP.</summary>
        public const float SpeedHpTerm = 2f;

        /// <summary><c>:249</c> — <c>sin(aiTCh / 12)</c>.</summary>
        public const float SpeedSinDivisor = 12f;

        /// <summary><c>:249</c> — <c>… * 0.3</c>: the wobble is ±30 % of the curve.</summary>
        public const float SpeedSinAmplitude = 0.3f;

        /// <summary><c>:225-232</c> — <c>speedBonus = 1.6</c> while the player is flying.</summary>
        public const float FlyingSpeedBonus = 1.6f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The seek (:236-261)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:248</c> — <c>norma(spd, min(accel, accel * d² / 1000))</c>.
        /// </summary>
        /// <remarks>
        /// <b>A thousand, not the sentinel's ten thousand.</b> The two bosses use the same braking shape
        /// with different radii: <c>UnitBossUltra</c> divides by <c>10000</c> (<c>:391</c>) and this one by
        /// <c>1000</c>, so the megadrone starts easing off at ~32 px from its target where the sentinel
        /// does not until 100 px. Copying the sentinel's constant here would make the drone overshoot.
        /// </remarks>
        public const float SeekDistanceScale = 1000f;

        /// <summary><c>:257</c> — <c>if(d² &lt; 1000) { dx *= 0.8; dy *= 0.8; }</c>.</summary>
        public const float ArrivalRadiusSquared = 1000f;

        /// <summary>The same line's damp factor.</summary>
        public const float ArrivalDampFactor = 0.8f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Death (UnitBossDron.as:66, 101-104, 118-145)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:66</c> — <c>timerDie = 150</c>: the death-throes window, in frames.</summary>
        public const int DeathTimerTicks = 150;

        /// <summary><c>:138</c> — <c>isrnd(0.3 - timerDie / 500)</c>, the constant term.</summary>
        public const float DeathBurstChanceBase = 0.3f;

        /// <summary>The same expression's divisor.</summary>
        public const float DeathBurstChanceDivisor = 500f;

        /// <summary><c>:140</c> — each burst scatters within ±60 px of the hull.</summary>
        public const float DeathBurstRadius = 60f;

        /// <summary><c>:103</c> — <c>expl()</c>: <c>newPart("metal", 22)</c>.</summary>
        public const int MetalPartsOnDeath = 22;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  setLevel (:76-99)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:81</c> — <c>1 + level * 0.07</c>, the grenade launcher's damage scale.</summary>
        public const float LevelWeaponDamageScale = 0.07f;

        /// <summary><c>:92</c> — <c>shitMaxHp *= 1 + level * 0.12</c>.</summary>
        /// <remarks>
        /// <b>This pool never exists in play.</b> <c>castShit()</c> is defined at <c>:271-278</c> and
        /// called from nowhere in the file, so <c>shithp</c> stays at its base <c>0</c> for the whole
        /// fight. The constants are recorded because they are part of <c>setLevel</c>'s text, not because
        /// anything should be wired to them — see <see cref="ShieldIsDeadCode"/>.
        /// </remarks>
        public const float LevelShieldScale = 0.12f;

        /// <summary><c>:21</c> — <c>shitMaxHp = 500</c>, the dead pool's capacity.</summary>
        public const float ShieldMaxHpBase = 500f;

        /// <summary><c>:58</c> — <c>shitArmor = 15</c>, the dead pool's flat reduction.</summary>
        public const float ShieldArmor = 15f;

        /// <summary>
        /// <c>true</c>: this unit's shield is unreachable in the oracle and must not be wired.
        /// </summary>
        /// <remarks>
        /// <b>A field the oracle never fills is not a feature.</b> <c>castShit()</c> exists
        /// (<c>:271-278</c>) and would grant a pool on difficulties 3/4, but nothing calls it — unlike
        /// <c>UnitBossUltra.as:319</c>, which calls its own on every reposition. A port that wired this
        /// one would give the megadrone a shield the original never had. The flag exists so the absence is
        /// a stated fact rather than a hole someone "fixes" later.
        /// </remarks>
        public const bool ShieldIsDeadCode = true;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The curve, the seek and the timers
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:249</c> — <c>maxSpeed = walkSpeed * (2 - hp/maxhp) * (1 - sin(aiTCh/12) * 0.3) *
        /// speedBonus</c>.
        /// </summary>
        /// <param name="walkSpeed">The definition's <c>moveSpeed</c> — the constructor's
        /// <c>walkSpeed = maxSpeed</c> (<c>:52</c>).</param>
        /// <param name="hpFraction">AS3 <c>hp / maxhp</c>, 0..1.</param>
        /// <param name="aiTCh">The free-running tick counter, <b>not</b> reset.</param>
        /// <param name="speedBonus"><see cref="FlyingSpeedBonus"/> or <c>1</c>.</param>
        /// <remarks>
        /// <b>The HP term is what makes the fight accelerate.</b> At full health the factor is 1 and the
        /// drone moves at its walk speed; at zero it is 2, so a nearly-dead megadrone closes at twice the
        /// pace — the oracle's way of making the last quarter of the fight the dangerous one. The sine
        /// term then modulates ±30 % around whatever that is.
        /// </remarks>
        public static float SpeedCurve(float walkSpeed, float hpFraction, int aiTCh, float speedBonus)
        {
            float hpTerm = SpeedHpTerm - Mathf.Clamp01(hpFraction);
            float sinTerm = 1f - Mathf.Sin(aiTCh / SpeedSinDivisor) * SpeedSinAmplitude;
            return walkSpeed * hpTerm * sinTerm * speedBonus;
        }

        /// <summary>
        /// <c>:248</c> — the seek vector, clamped to <c>min(accel, accel * d² / 1000)</c>.
        /// </summary>
        /// <remarks>
        /// <c>norma</c> (<c>Obj.as:248-257</c>) <b>only ever shortens</b>; it never scales a short vector
        /// up to the limit. So inside the braking radius the thrust shrinks with the square of the
        /// distance and the drone eases in instead of overshooting.
        /// </remarks>
        public static Vector2 SeekThrust(Vector2 toTarget, float acceleration)
        {
            float distanceSquared = toTarget.x * toTarget.x + toTarget.y * toTarget.y;
            float limit = Mathf.Min(acceleration, acceleration * distanceSquared / SeekDistanceScale);
            return ClampLength(toTarget, limit);
        }

        /// <summary>
        /// <c>norma(v, limit)</c> (<c>Obj.as:248-257</c>) — shorten <paramref name="vector"/> to
        /// <paramref name="limit"/> if it is longer, otherwise leave it alone.
        /// </summary>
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

        /// <summary><c>:257-261</c> — the arrival damp, <c>0.8</c> inside 1000 px².</summary>
        public static float ArrivalDamp(float distanceSquared)
            => distanceSquared < ArrivalRadiusSquared ? ArrivalDampFactor : 1f;

        /// <summary><c>:293</c> — <c>floor(random * 60 + 40)</c>, i.e. 40..99 ticks.</summary>
        public static int NextAttackTimer(float roll)
        {
            int ticks = Mathf.FloorToInt(roll * AttackTimerSpread) + AttackTimerBase;
            return ticks < AttackTimerBase ? AttackTimerBase : ticks;
        }

        /// <summary><c>:294</c> — <c>isrnd()</c>: rocket on the low half, grenade burst otherwise.</summary>
        public static bool RollsRocket(float roll) => roll < RocketChance;

        /// <summary>
        /// <c>:263-267</c> — whether this tick spawns a drone: the timer has run out <i>and</i> fewer
        /// than <see cref="MaxChildren"/> children are alive.
        /// </summary>
        /// <param name="childrenSpawned">AS3 <c>kolChild</c>, the number of <b>living</b> children
        /// (decremented by <c>--this.mother.kolChild</c>, <c>Unit.as:4384-4387</c>).</param>
        /// <remarks>
        /// <b>Both terms are needed.</b> The timer alone would spawn past the cap (the oracle's
        /// <c>emit()</c> returns early but the caller has already decided to call it); the cap alone
        /// would spawn five drones on the first tick. And note what the oracle does <i>not</i> do: it does
        /// not reset <c>emit_t</c> when the cap refuses, so the counter stays negative and the check
        /// re-fires every tick — the same observable result as this predicate, one comparison cheaper.
        /// The cap is not permanent: a dead child decrements the counter, so the next expiry spawns a
        /// replacement.
        /// </remarks>
        public static bool ShouldEmitChild(int emitTimer, int childrenSpawned)
            => emitTimer <= 0 && childrenSpawned < MaxChildren;

        /// <summary><c>:216-223</c> — <c>isrnd(0.2)</c>: the pet-aim roll, taken only when a live pet
        /// exists (<c>&amp;&amp;</c> short-circuits in the oracle).</summary>
        public static bool RollsPetAim(float roll) => roll < PetAimChance;

        /// <summary><c>:138</c> — <c>0.3 - timerDie / 500</c>, with <c>timerDie</c> counting down.</summary>
        /// <param name="remainingTicks">AS3 <c>timerDie</c>, 150 → 0.</param>
        /// <remarks>
        /// The chance ramps <i>up</i> as the countdown runs out: 0 at the first tick, 0.3 at the last, so
        /// the hull sits almost still for half a second and then comes apart.
        /// </remarks>
        public static float DeathBurstChance(int remainingTicks)
            => DeathBurstChanceBase - remainingTicks / DeathBurstChanceDivisor;

        /// <summary>
        /// <c>setLevel()</c>'s difficulty term (<c>:83-90</c>): <c>1.2</c> on Hard, <c>1.5</c> on Very
        /// Hard, <c>1</c> otherwise.
        /// </summary>
        /// <remarks>
        /// <b>The body takes the level term too.</b> <c>UnitBossDron.setLevel</c> opens with
        /// <c>super.setLevel(param1)</c> (<c>:80</c>), so the base 7 %-per-level growth applies and this
        /// multiplier lands on top of it. The port inherits the level term from
        /// <c>UnitController.ApplySpawnLevel</c> and applies this one in the controller's
        /// <c>Initialize</c>, which is the same composition <c>BossUltraController</c> documents.
        /// </remarks>
        public static float DifficultyHpMultiplier(int globalDifficulty)
        {
            if (globalDifficulty == 3) return 1.2f;
            if (globalDifficulty == 4) return 1.5f;
            return 1f;
        }

        /// <summary>
        /// <c>:81</c> + <c>:94-98</c> — <c>(1 + level * 0.07) * difficultyMultiplier</c>, the grenade
        /// launcher's damage factor.
        /// </summary>
        /// <remarks>
        /// <b>Only <c>thWeapon</c> is scaled here.</b> <c>setLevel</c> multiplies <c>dam</c> by the
        /// difficulty term alone (<c>:93</c>) and the launcher's <c>damage</c>/<c>damageExpl</c> by the
        /// product (<c>:96-97</c>); the rocket launcher <c>currentWeapon</c> is never touched. A port
        /// that scaled every mount would make the rockets grow with the room level, which the oracle does
        /// not do.
        /// </remarks>
        public static float GrenadeDamageScale(int level, float difficultyMultiplier)
        {
            if (level < 0) level = 0;
            return (1f + level * LevelWeaponDamageScale) * difficultyMultiplier;
        }
    }
}
