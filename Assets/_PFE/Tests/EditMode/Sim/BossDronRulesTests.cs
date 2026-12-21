using NUnit.Framework;
using PFE.Systems.Combat;
using UnityEngine;

namespace PFE.Tests.EditMode.Sim
{
    /// <summary>
    /// Offline fixtures for <see cref="BossDronRules"/> — the Mega-Drone's fight
    /// (<c>fe/unit/UnitBossDron.as</c>).
    ///
    /// <para><b>Every expected value here was computed from the AS3 expression by hand, not read off the
    /// C#.</b> The oracle's own line number appears in each assertion's message so a failure names the
    /// line of <c>UnitBossDron.as</c> that disagrees rather than merely the method. That is what makes
    /// these tests rather than snapshots.</para>
    ///
    /// <para><b>What cannot be covered here.</b> The brain is a <c>MonoBehaviour</c> and
    /// <c>AddComponent</c> is an <c>ECall</c> the offline host cannot reach, so what remains unasserted is
    /// the <i>wiring</i> — which timer is decremented when, and in which state. That is covered by reading
    /// <c>BossDronBrain</c> against the oracle side by side.</para>
    /// </summary>
    [TestFixture]
    public class BossDronRulesTests
    {
        const float Eps = 1e-4f;

        // ── the constructor's constants (UnitBossDron.as:13-66) ──────────────────────────────────

        [Test]
        public void ConstructorConstants_MatchTheOracle()
        {
            Assert.AreEqual(120, BossDronRules.InitialEmitTimer, ":25 emit_t = 120");
            Assert.AreEqual(500, BossDronRules.EmitResetTicks, ":177 emit_t = 500");
            Assert.AreEqual(5, BossDronRules.MaxChildren, ":13 kol_emit = 5");
            Assert.AreEqual(100, BossDronRules.InitialAttackTimer, ":31 t_atk = 100");
            Assert.AreEqual(40, BossDronRules.AttackTimerBase, ":293 random * 60 + 40");
            Assert.AreEqual(60, BossDronRules.AttackTimerSpread, ":293 random * 60 + 40");
            Assert.AreEqual(3, BossDronRules.GrenadeBurstShots, ":300 kolth = 3");
            Assert.AreEqual(80, BossDronRules.InitialAiTCh, ":56 aiTCh = 80");
            Assert.AreEqual(10, BossDronRules.AimRefreshModulus, ":214 aiTCh % 10 == 1");
            Assert.AreEqual(0.5f, BossDronRules.RocketChance, Eps, ":294 isrnd()");
            Assert.AreEqual(150, BossDronRules.DeathTimerTicks, ":66 timerDie = 150");
            Assert.AreEqual(22, BossDronRules.MetalPartsOnDeath, ":103 newPart(metal, 22)");
            Assert.AreEqual(100000, BossDronRules.GrenadeThrowAmmo, ":63 kolAmmo = 100000");
            Assert.AreEqual(0.2f, BossDronRules.PetAimChance, Eps, ":219 isrnd(0.2)");
        }

        /// <summary>
        /// <c>isrnd(0.2)</c> — the pet-aim roll is the low 20 % of the draw, taken only when a live
        /// pet exists (<c>:216-223</c>).
        /// </summary>
        [Test]
        public void PetAimRoll_IsTheLowFifth()
        {
            Assert.IsTrue(BossDronRules.RollsPetAim(0f), ":219 isrnd(0.2) true");
            Assert.IsTrue(BossDronRules.RollsPetAim(0.199f), ":219 below 0.2");
            Assert.IsFalse(BossDronRules.RollsPetAim(0.2f), ":219 the comparison is strict");
            Assert.IsFalse(BossDronRules.RollsPetAim(0.99f), ":219 above 0.2");
        }

        /// <summary>
        /// <c>castShit()</c> exists at <c>:271-278</c> and is called from nowhere, so the pool is
        /// unreachable and the port must not wire it.
        /// </summary>
        [Test]
        public void Shield_IsDeadCodeInTheOracle()
        {
            Assert.IsTrue(BossDronRules.ShieldIsDeadCode,
                ":271-278 defines castShit and never calls it, so shithp stays 0");
            Assert.AreEqual(500f, BossDronRules.ShieldMaxHpBase, Eps, ":21 shitMaxHp = 500");
            Assert.AreEqual(15f, BossDronRules.ShieldArmor, Eps, ":58 shitArmor = 15");
        }

        // ── the speed curve (:249) ───────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>walkSpeed * (2 - hp/maxhp) * (1 - sin(aiTCh/12) * 0.3) * speedBonus</c>.
        /// </summary>
        /// <remarks>
        /// <c>aiTCh = 0</c> is chosen for the clean case because <c>sin(0) = 0</c> removes the wobble
        /// term entirely, so the HP and speed-bonus factors can be read on their own.
        /// </remarks>
        [Test]
        public void SpeedCurve_AtFullHealth_IsTheWalkSpeed()
        {
            Assert.AreEqual(3.7f, BossDronRules.SpeedCurve(3.7f, 1f, 0, 1f), Eps,
                ":249 (2 - 1) * (1 - 0) * 1 = 1");
        }

        /// <summary>
        /// <c>2 - hp/maxhp</c> reaches <b>2</b> at zero health: a dying megadrone closes at twice its walk
        /// speed. This is the single most important number in the fight.
        /// </summary>
        [Test]
        public void SpeedCurve_AtZeroHealth_Doubles()
        {
            Assert.AreEqual(7.4f, BossDronRules.SpeedCurve(3.7f, 0f, 0, 1f), Eps,
                ":249 (2 - 0) * 1 = 2");
        }

        [Test]
        public void SpeedCurve_HalfHealth_IsOneAndAHalf()
        {
            Assert.AreEqual(5.55f, BossDronRules.SpeedCurve(3.7f, 0.5f, 0, 1f), Eps,
                ":249 (2 - 0.5) = 1.5");
        }

        /// <summary>
        /// The wobble is <c>1 - sin(aiTCh/12) * 0.3</c>: at the sine's trough the curve is 30 % under
        /// its base, at the crest 30 % over.
        /// </summary>
        [Test]
        public void SpeedCurve_Wobble_IsThirtyPercentAroundTheBase()
        {
            Assert.AreEqual(12f, BossDronRules.SpeedSinDivisor, Eps, ":249 sin(aiTCh / 12)");
            Assert.AreEqual(0.3f, BossDronRules.SpeedSinAmplitude, Eps, ":249 * 0.3");

            // sin(0) = 0 — the base, with no wobble at all.
            Assert.AreEqual(10f, BossDronRules.SpeedCurve(10f, 1f, 0, 1f), Eps, ":249 1 - 0");

            // aiTCh = 19 is the nearest integer to 12 * PI/2, where the sine is +1: 10 * 0.7.
            Assert.AreEqual(7f, BossDronRules.SpeedCurve(10f, 1f, 19, 1f), 0.01f,
                ":249 1 - 0.3 * sin(19/12) ≈ 0.7");
        }

        [Test]
        public void SpeedCurve_FlyingPlayer_IsSixtyPercentFaster()
        {
            Assert.AreEqual(5.92f, BossDronRules.SpeedCurve(3.7f, 1f, 0, BossDronRules.FlyingSpeedBonus),
                Eps, ":227 speedBonus = 1.6");
            Assert.AreEqual(1.6f, BossDronRules.FlyingSpeedBonus, Eps, ":227");
        }

        // ── the seek (:248, :257-261) ────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>norma(spd, min(accel, accel * d² / 1000))</c> — full acceleration outside the braking
        /// radius, a squared taper inside it.
        /// </summary>
        [Test]
        public void SeekThrust_OutsideTheBrakingRadius_IsFullAcceleration()
        {
            // d² = 4000 → accel * 4000/1000 = 4 * accel, so min() picks accel = 2.5.
            Vector2 thrust = BossDronRules.SeekThrust(new Vector2(0f, 63.245f), 2.5f);
            Assert.AreEqual(2.5f, thrust.magnitude, 1e-3f, ":248 min(accel, accel*d²/1000) = accel");
        }

        [Test]
        public void SeekThrust_InsideTheBrakingRadius_ScalesWithTheSquare()
        {
            // d² = 400 → limit = 2.5 * 0.4 = 1.0; the vector's own length is 20, so it is shortened.
            Vector2 thrust = BossDronRules.SeekThrust(new Vector2(20f, 0f), 2.5f);
            Assert.AreEqual(1f, thrust.x, 1e-3f, ":248 2.5 * 400/1000 = 1");
            Assert.AreEqual(1f, thrust.magnitude, 1e-3f);
        }

        /// <summary>
        /// <c>norma</c> only ever shortens — a vector already under the limit is returned untouched.
        /// </summary>
        /// <remarks>
        /// Asserted on <see cref="BossDronRules.ClampLength"/> rather than on
        /// <see cref="BossDronRules.SeekThrust"/>, because the seek derives its own limit from the
        /// vector's length: inside the braking radius the limit is always smaller than the vector, so no
        /// input to <c>SeekThrust</c> can reach the "leave it alone" arm. A test that tried would be
        /// asserting a branch it never enters.
        /// </remarks>
        [Test]
        public void ClampLength_NeverScalesAShortVectorUp()
        {
            Vector2 untouched = BossDronRules.ClampLength(new Vector2(3f, 4f), 10f);
            Assert.AreEqual(3f, untouched.x, Eps, "Obj.as:248-257 norma only shortens");
            Assert.AreEqual(4f, untouched.y, Eps);

            Vector2 shortened = BossDronRules.ClampLength(new Vector2(3f, 4f), 2.5f);
            Assert.AreEqual(1.5f, shortened.x, Eps, "5 → 2.5 halves both components");
            Assert.AreEqual(2f, shortened.y, Eps);
            Assert.AreEqual(2.5f, shortened.magnitude, Eps);
        }

        /// <summary>The arrival damp is <c>0.8</c> strictly inside 1000 px².</summary>
        [Test]
        public void ArrivalDamp_AppliesBelowOneThousandPixelsSquared()
        {
            Assert.AreEqual(0.8f, BossDronRules.ArrivalDamp(999f), Eps, ":257 d² < 1000");
            Assert.AreEqual(1f, BossDronRules.ArrivalDamp(1000f), Eps, ":257 the comparison is strict");
            Assert.AreEqual(1f, BossDronRules.ArrivalDamp(4000f), Eps);
            Assert.AreEqual(1000f, BossDronRules.ArrivalRadiusSquared, Eps, ":257");
            Assert.AreEqual(0.8f, BossDronRules.ArrivalDampFactor, Eps, ":259 dx *= 0.8");
        }

        // ── the attack cadence (:290-311) ────────────────────────────────────────────────────────

        [Test]
        public void AttackTimer_IsFortyToNinetyNineTicks()
        {
            Assert.AreEqual(40, BossDronRules.NextAttackTimer(0f), ":293 floor(0*60 + 40)");
            Assert.AreEqual(99, BossDronRules.NextAttackTimer(0.99f), ":293 floor(0.99*60 + 40) = 99");
            Assert.AreEqual(70, BossDronRules.NextAttackTimer(0.5f), ":293 floor(30 + 40)");
        }

        /// <summary>
        /// <c>isrnd()</c> is <c>random &lt; 0.5</c>, so exactly half of the beats are rockets.
        /// </summary>
        [Test]
        public void RocketRoll_IsTheLowHalf()
        {
            Assert.IsTrue(BossDronRules.RollsRocket(0f), ":294 isrnd() true");
            Assert.IsTrue(BossDronRules.RollsRocket(0.4999f), ":294 isrnd() true");
            Assert.IsFalse(BossDronRules.RollsRocket(0.5f), ":294 isrnd() false");
            Assert.IsFalse(BossDronRules.RollsRocket(1f), ":294 isrnd() false");
        }

        // ── the drone spawner (:263-267) ─────────────────────────────────────────────────────────

        /// <summary>
        /// Both terms are needed: the timer alone spawns past the cap, the cap alone spawns five on the
        /// first tick.
        /// </summary>
        [Test]
        public void EmitChild_NeedsBothTheExpiredTimerAndRoomUnderTheCap()
        {
            Assert.IsTrue(BossDronRules.ShouldEmitChild(0, 0), ":264 emit_t <= 0 and 0 < 5");
            Assert.IsTrue(BossDronRules.ShouldEmitChild(-30, 4), ":264 the timer stays negative at the cap");
            Assert.IsFalse(BossDronRules.ShouldEmitChild(1, 0), ":264 the timer has not expired");
            Assert.IsFalse(BossDronRules.ShouldEmitChild(0, 5), ":166 kolChild >= kol_emit returns early");
            Assert.IsFalse(BossDronRules.ShouldEmitChild(0, 6), ":166 more than five living children still refuses");
        }

        /// <summary>
        /// <c>--this.mother.kolChild</c> (<c>Unit.as:4384-4387</c>) — a dead child frees a slot, so
        /// the same expired timer that was refused at five succeeds again at four.
        /// </summary>
        [Test]
        public void LivingChildCap_FreesASlotAfterADeath()
        {
            Assert.IsFalse(BossDronRules.ShouldEmitChild(0, BossDronRules.MaxChildren),
                "five living children: emit() returns early");
            Assert.IsTrue(BossDronRules.ShouldEmitChild(0, BossDronRules.MaxChildren - 1),
                "one child died: kolChild = 4 < 5, the next expiry spawns a replacement");
        }

        // ── death (:136-144) ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>0.3 - timerDie/500</c> with <c>timerDie</c> counting down: nothing at the first tick,
        /// 0.3 at the last.
        /// </summary>
        [Test]
        public void DeathBurstChance_RampsUpAsTheCountdownRunsOut()
        {
            Assert.AreEqual(0f, BossDronRules.DeathBurstChance(150), Eps, ":138 0.3 - 150/500 = 0");
            Assert.AreEqual(0.15f, BossDronRules.DeathBurstChance(75), Eps, ":138 0.3 - 75/500");
            Assert.AreEqual(0.3f, BossDronRules.DeathBurstChance(0), Eps, ":138 0.3 - 0");
            Assert.AreEqual(60f, BossDronRules.DeathBurstRadius, Eps, ":140 ±60 px");
        }

        // ── setLevel (:76-99) ────────────────────────────────────────────────────────────────────

        [Test]
        public void DifficultyHpMultiplier_MatchesTheOracle()
        {
            Assert.AreEqual(1f, BossDronRules.DifficultyHpMultiplier(0), Eps, ":83-90");
            Assert.AreEqual(1f, BossDronRules.DifficultyHpMultiplier(2), Eps, ":83-90");
            Assert.AreEqual(1.2f, BossDronRules.DifficultyHpMultiplier(3), Eps, ":85 _loc3_ = 1.2");
            Assert.AreEqual(1.5f, BossDronRules.DifficultyHpMultiplier(4), Eps, ":89 _loc3_ = 1.5");
        }

        /// <summary>
        /// <c>(1 + level*0.07) * difficulty</c> — the grenade launcher's factor. Level 10 on Very Hard is
        /// <c>1.7 * 1.5 = 2.55</c>.
        /// </summary>
        [Test]
        public void GrenadeDamageScale_ComposesTheLevelAndDifficultyTerms()
        {
            Assert.AreEqual(1f, BossDronRules.GrenadeDamageScale(0, 1f), Eps, ":81 level 0, normal");
            Assert.AreEqual(1.7f, BossDronRules.GrenadeDamageScale(10, 1f), Eps, ":81 1 + 10*0.07");
            Assert.AreEqual(2.55f, BossDronRules.GrenadeDamageScale(10, 1.5f), Eps, ":81 and :89");
            Assert.AreEqual(1f, BossDronRules.GrenadeDamageScale(-3, 1f), Eps, "a negative level is clamped");
            Assert.AreEqual(0.07f, BossDronRules.LevelWeaponDamageScale, Eps, ":81");
        }
    }
}
