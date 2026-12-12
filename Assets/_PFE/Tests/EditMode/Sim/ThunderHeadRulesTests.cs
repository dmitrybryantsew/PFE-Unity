using NUnit.Framework;
using PFE.Systems.Combat;
using UnityEngine;

namespace PFE.Tests.EditMode.Sim
{
    /// <summary>
    /// Offline fixtures for <see cref="ThunderHeadRules"/> — Thunder Head's track, suction field,
    /// drone budget and turret swarm (<c>fe/unit/UnitThunderHead.as</c>,
    /// <c>fe/unit/UnitThunderTurret.as</c>).
    ///
    /// <para><b>Every expected value was computed from the AS3 expression by hand.</b> The track's clean
    /// case is <c>ugol = 90, distanc = 6000</c>, where both sine terms vanish and the position is exactly
    /// <c>(2880 + 6000, 1500)</c>; that is deliberate, so a failure points at the formula rather than at
    /// float noise.</para>
    /// </summary>
    [TestFixture]
    public class ThunderHeadRulesTests
    {
        const float Eps = 1e-4f;

        // ── the constructor's constants (UnitThunderHead.as:15-155) ─────────────────────────────

        [Test]
        public void ConstructorConstants_MatchTheOracle()
        {
            Assert.AreEqual(150, ThunderHeadRules.InitialAiTCh, ":152 aiTCh = 150");
            Assert.AreEqual(180, ThunderHeadRules.MoveTimeTicks, ":103 moveTime = 180");
            Assert.AreEqual(30, ThunderHeadRules.AimStateTicks, ":322 aiTCh = 30");
            Assert.AreEqual(100, ThunderHeadRules.AttackStateTicks, ":326 aiTCh = 100");
            Assert.AreEqual(10, ThunderHeadRules.AimRefreshModulus, ":329 aiTCh % 10 == 1");

            Assert.AreEqual(5760f, ThunderHeadRules.LimitX, Eps, ":43 limX = 5760");
            Assert.AreEqual(3000f, ThunderHeadRules.LimitY, Eps, ":45 limY = 3000");
            Assert.AreEqual(6000f, ThunderHeadRules.InitialDistance, Eps, ":107 distanc = 6000");
            Assert.AreEqual(90f, ThunderHeadRules.InitialUgol, Eps, ":105 ugol = 90");
            Assert.AreEqual(0.5f, ThunderHeadRules.OrbitStepDegrees, Eps, ":352 90 / moveTime");
            Assert.AreEqual(1.6f, ThunderHeadRules.YCompression, Eps, ":250 / 1.6");

            Assert.AreEqual(450, ThunderHeadRules.VsosMax, ":79 vsos_max = 450");
            Assert.AreEqual(120, ThunderHeadRules.VsosThreshold, ":81 vsos_porog = 120");
            Assert.AreEqual(3f, ThunderHeadRules.VsosForce, Eps, ":83 vsos_force = 3");
            Assert.AreEqual(5f, ThunderHeadRules.VsosIdleForce, Eps, ":509 norma(p, 5)");
            Assert.AreEqual(3, ThunderHeadRules.VsosParticleModulus, ":516 t_vsos % 3");

            Assert.AreEqual(5, ThunderHeadRules.InitialEmitBudget, ":67 kol_emit = 5");
            Assert.AreEqual(15, ThunderHeadRules.MaxEmit, ":69 max_emit = 15");
            Assert.AreEqual(15, ThunderHeadRules.TurretAttackTicks, ":17 attTurN = 15");
            Assert.AreEqual(100, ThunderHeadRules.TurretWaitMax, ":27 round(random * 100)");
            Assert.AreEqual(200f, ThunderHeadRules.TurretArenaMargin, Eps, ":97 X > 200");
            Assert.AreEqual(0.1f, ThunderHeadRules.TurretReloadDivStep, Eps, ":221 reloadDiv += 0.1");
        }

        // ── the turret table (putLoc:160-188) ────────────────────────────────────────────────────

        /// <summary>
        /// <b>29 rows, not the 26 the unit sheet claims.</b> The doc is wrong and the file is the
        /// authority; this assertion is what stops someone "correcting" the code to match the doc.
        /// </summary>
        [Test]
        public void TurretTable_MatchesTheOracle()
        {
            Assert.AreEqual(29, ThunderHeadRules.Turrets.Length, ":160-188 29 createTurret calls");
            Assert.AreEqual(29, ThunderHeadRules.TurretCount);

            int mega = 0;
            for (int i = 0; i < ThunderHeadRules.Turrets.Length; i++)
            {
                if (ThunderHeadRules.Turrets[i].Mega) mega++;
            }

            Assert.AreEqual(5, mega, ":163/171/173/175/181 five mega() rows");
            Assert.AreEqual(5, ThunderHeadRules.MegaTurretCount);

            // The mega rows are 3, 11, 13, 15 and 21 — pinned by index, because a reordered table with
            // the same count would still put a mega turret where an ordinary one belongs.
            Assert.IsTrue(ThunderHeadRules.Turrets[3].Mega, ":163 createTurret(2,-610,-340,0,true)");
            Assert.IsTrue(ThunderHeadRules.Turrets[11].Mega, ":171 createTurret(4,890,-173,0,true)");
            Assert.IsTrue(ThunderHeadRules.Turrets[13].Mega, ":173 createTurret(5,-585,-17,0,true)");
            Assert.IsTrue(ThunderHeadRules.Turrets[15].Mega, ":175 createTurret(6,770,-17,0,true)");
            Assert.IsTrue(ThunderHeadRules.Turrets[21].Mega, ":181 createTurret(3,-110,304,2,true)");
        }

        [Test]
        public void TurretTable_KeepsTheOracleOrder()
        {
            ThunderHeadRules.TurretBind first = ThunderHeadRules.Turrets[0];
            Assert.AreEqual(1, first.Tier, ":160 createTurret(1,-850,-340,0)");
            Assert.AreEqual(-850f, first.X, Eps);
            Assert.AreEqual(-340f, first.Y, Eps);
            Assert.AreEqual(0, first.QuarterTurns);
            Assert.IsFalse(first.Mega);

            ThunderHeadRules.TurretBind last = ThunderHeadRules.Turrets[28];
            Assert.AreEqual(6, last.Tier, ":188 createTurret(6,-370,470,2)");
            Assert.AreEqual(-370f, last.X, Eps);
            Assert.AreEqual(470f, last.Y, Eps);
            Assert.AreEqual(2, last.QuarterTurns, ":211 rotation = param4 * 90");
        }

        /// <summary><c>bindX = param2 * 3; bindY = param3 * 3</c> (<c>:208-209</c>).</summary>
        [Test]
        public void BindOffset_IsTripleTheAuthoredValue()
        {
            Vector2 offset = ThunderHeadRules.BindOffsetPixels(0);
            Assert.AreEqual(-2550f, offset.x, Eps, ":208 -850 * 3");
            Assert.AreEqual(-1020f, offset.y, Eps, ":209 -340 * 3");
        }

        [Test]
        public void TurretAt_ClampsRatherThanThrowing()
        {
            Assert.AreEqual(1, ThunderHeadRules.TurretAt(-5).Tier, "a bad index clamps to the first row");
            Assert.AreEqual(6, ThunderHeadRules.TurretAt(999).Tier, "a bad index clamps to the last row");
        }

        // ── the state ladder (:305-372) ──────────────────────────────────────────────────────────

        /// <summary><c>++aiState; if(aiState &gt; 3) aiState = 1;</c> — 0 is never returned to.</summary>
        [Test]
        public void AdvanceAiState_WrapsThreeToOne()
        {
            Assert.AreEqual(1, ThunderHeadRules.AdvanceAiState(0), ":311 ++aiState");
            Assert.AreEqual(2, ThunderHeadRules.AdvanceAiState(1));
            Assert.AreEqual(3, ThunderHeadRules.AdvanceAiState(2));
            Assert.AreEqual(1, ThunderHeadRules.AdvanceAiState(3), ":312-315 4 > 3 → 1, not 0");
        }

        [Test]
        public void StateTicks_MatchTheOracle()
        {
            Assert.AreEqual(180, ThunderHeadRules.StateTicksFor(1), ":318 aiTCh = moveTime");
            Assert.AreEqual(30, ThunderHeadRules.StateTicksFor(2), ":322 aiTCh = 30");
            Assert.AreEqual(100, ThunderHeadRules.StateTicksFor(3), ":326 aiTCh = 100");
            Assert.AreEqual(150, ThunderHeadRules.StateTicksFor(0), ":152 the constructor's value");
        }

        [Test]
        public void AdvanceUgol_HalfADegreePerTick_WrappingAt360()
        {
            Assert.AreEqual(90.5f, ThunderHeadRules.AdvanceUgol(90f), Eps, ":352 ugol += 90/180");
            Assert.AreEqual(0.3f, ThunderHeadRules.AdvanceUgol(359.8f), 1e-3f, ":353-356 wraps at 360");
            Assert.AreEqual(0f, ThunderHeadRules.AdvanceUgol(359.5f), Eps, "359.5 + 0.5 = 360 → 0");
        }

        /// <summary>
        /// <c>distanc -= aiTCh &gt; 20 ? 20 : aiTCh</c> — the taper on the last twenty ticks of the
        /// opening approach.
        /// </summary>
        [Test]
        public void ApproachStep_TapersOverTheLastTwentyTicks()
        {
            Assert.AreEqual(20f, ThunderHeadRules.ApproachStep(150), Eps, ":342 aiTCh > 20 → 20");
            Assert.AreEqual(20f, ThunderHeadRules.ApproachStep(21), Eps, ":340 the comparison is strict");
            Assert.AreEqual(20f, ThunderHeadRules.ApproachStep(20), Eps, ":346 else → aiTCh = 20");
            Assert.AreEqual(1f, ThunderHeadRules.ApproachStep(1), Eps, ":346 the last tick closes 1 px");
            Assert.AreEqual(0f, ThunderHeadRules.ApproachStep(0), Eps, ":346");
        }

        // ── the track (:241-255) ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// At <c>ugol = 90</c> both sine terms vanish, so the position is the box's centre plus the
        /// radius along +x: <c>(5760/2 + 6000, 3000/2)</c>.
        /// </summary>
        [Test]
        public void OrbitPosition_AtNinetyDegrees_IsCentrePlusRadius()
        {
            Vector2 position = ThunderHeadRules.OrbitPosition(90f, 6000f);
            Assert.AreEqual(8880f, position.x, 0.01f, ":249 limX/2 + sin(90°) * distanc");
            Assert.AreEqual(1500f, position.y, 0.01f, ":250 limY/2 + cos(90°) * distanc / 1.6");
        }

        /// <summary>
        /// At <c>ugol = 0</c> the boss is straight below the centre in AS3's y-down space, compressed by
        /// <c>/1.6</c>: <c>1500 + 6000/1.6 = 5250</c>.
        /// </summary>
        [Test]
        public void OrbitPosition_AtZeroDegrees_IsBelowCentreCompressed()
        {
            Vector2 position = ThunderHeadRules.OrbitPosition(0f, 6000f);
            Assert.AreEqual(2880f, position.x, 0.01f, ":249 sin(0) = 0");
            Assert.AreEqual(5250f, position.y, 0.01f, ":250 1500 + 6000 / 1.6");
        }

        /// <summary>
        /// The <c>sin(ugol/90)⁴ * 1000</c> pulse: at 45° the sine is 1, so the radius grows by 1000 px,
        /// and the position is that radius projected at 45°.
        /// </summary>
        /// <remarks>
        /// The wobble term is <c>sin(45/45 * PI) = sin(PI) = 0</c> here, so the angle is exactly 45° and
        /// the projection is <c>sin(45°) = cos(45°) = √2/2</c>. That is why the numbers below are
        /// <c>2880 + 7000·0.7071</c> and <c>1500 + 7000·0.7071/1.6</c> rather than the full radius.
        /// </remarks>
        [Test]
        public void OrbitPosition_PulsesTheRadiusAtQuarterPhase()
        {
            Vector2 position = ThunderHeadRules.OrbitPosition(45f, 6000f);
            Assert.AreEqual(7829.747f, position.x, 0.5f, ":248 distanc + 1⁴ * 1000, projected at 45°");
            Assert.AreEqual(4593.592f, position.y, 0.5f, ":250 the same radius / 1.6");
        }

        // ── vsos (:373-389, 499-526) ─────────────────────────────────────────────────────────────

        [Test]
        public void VsosForce_FullForceWinsOverTheHealthArms()
        {
            Assert.AreEqual(3f, ThunderHeadRules.VsosForceFor(119, 1f), Eps, ":374 t_vsos < 120");
            Assert.AreEqual(0f, ThunderHeadRules.VsosForceFor(120, 1f), Eps, ":374 the comparison is strict");
            Assert.AreEqual(1f, ThunderHeadRules.VsosForceFor(200, 0.19f), Eps, ":378 hp < maxhp/5");
            Assert.AreEqual(0.5f, ThunderHeadRules.VsosForceFor(200, 0.4f), Eps, ":382 hp < maxhp/2");
            Assert.AreEqual(0f, ThunderHeadRules.VsosForceFor(200, 0.5f), Eps, ":382 the comparison is strict");
        }

        [Test]
        public void VsosParticles_PlayEveryThirdTick()
        {
            Assert.IsTrue(ThunderHeadRules.EmitsVsosParticles(0), ":516 t_vsos % 3 == 0");
            Assert.IsTrue(ThunderHeadRules.EmitsVsosParticles(3));
            Assert.IsFalse(ThunderHeadRules.EmitsVsosParticles(4));
        }

        /// <summary>
        /// <b>It is a repulsion.</b> <c>p = boss - player</c>, clamped — so a player to the left of the
        /// boss is pushed further left.
        /// </summary>
        [Test]
        public void SuctionVector_PushesAwayFromTheBoss()
        {
            Vector2 push = ThunderHeadRules.SuctionVector(new Vector2(100f, 100f), new Vector2(90f, 100f), 3f);
            Assert.AreEqual(3f, push.x, Eps, ":505-514 boss - player, clamped to 3");
            Assert.AreEqual(0f, push.y, Eps);
        }

        [Test]
        public void SuctionVector_ScriptedArmClampsToFive()
        {
            Vector2 push = ThunderHeadRules.SuctionVector(new Vector2(100f, 100f), new Vector2(90f, 100f), 0f);
            Assert.AreEqual(5f, push.x, Eps, ":509 param1 == 0 → norma(p, 5)");
        }

        [Test]
        public void SuctionVector_OverlappingBodiesPushNothing()
        {
            Vector2 push = ThunderHeadRules.SuctionVector(new Vector2(5f, 5f), new Vector2(5f, 5f), 3f);
            Assert.AreEqual(0f, push.x, Eps);
            Assert.AreEqual(0f, push.y, Eps);
        }

        // ── the drone budget (:390-393, :458-485) ───────────────────────────────────────────────

        /// <summary>
        /// <c>(maxhp - hp) / maxhp * max_emit &gt; kol_emit</c> — a budget, not a rate: each spawn raises
        /// <c>kol_emit</c>, so the next one needs more damage.
        /// </summary>
        [Test]
        public void EmitDrone_IsABudgetNotARate()
        {
            Assert.IsFalse(ThunderHeadRules.ShouldEmitDrone(1f, 15, 5), ":390 0 > 5 is false at full HP");
            Assert.IsTrue(ThunderHeadRules.ShouldEmitDrone(0.5f, 15, 5), ":390 7.5 > 5");
            Assert.IsFalse(ThunderHeadRules.ShouldEmitDrone(0.5f, 15, 8), ":390 7.5 > 8 is false");
            Assert.IsTrue(ThunderHeadRules.ShouldEmitDrone(0.9f, 15, 1), ":390 1.5 > 1");

            // The exact boundary. 0.5 and 16 are both exact in binary, so this product is exactly 8 and
            // the comparison's strictness is the only thing that can decide it — `>=` would spawn a
            // drone on the tick the budget caught up.
            Assert.IsFalse(ThunderHeadRules.ShouldEmitDrone(0.5f, 16, 8), ":390 8 > 8 is false");
        }

        [Test]
        public void DifficultyDrivesTheBudgetAndTheCeiling()
        {
            Assert.AreEqual(5, ThunderHeadRules.EmitBudgetFor(0), ":261 normal");
            Assert.AreEqual(3, ThunderHeadRules.EmitBudgetFor(3), ":261 Hard");
            Assert.AreEqual(1, ThunderHeadRules.EmitBudgetFor(4), ":265 Very Hard");

            Assert.AreEqual(15, ThunderHeadRules.MaxEmitFor(0), ":262 normal");
            Assert.AreEqual(18, ThunderHeadRules.MaxEmitFor(3), ":263 Hard");
            Assert.AreEqual(21, ThunderHeadRules.MaxEmitFor(4), ":268 Very Hard");

            Assert.AreEqual(1f, ThunderHeadRules.DifficultyHpMultiplier(0), Eps, ":259-270");
            Assert.AreEqual(1.1f, ThunderHeadRules.DifficultyHpMultiplier(3), Eps, ":263 hp * 1.1");
            Assert.AreEqual(1.2f, ThunderHeadRules.DifficultyHpMultiplier(4), Eps, ":269 hp * 1.2");
        }

        // ── the turrets (UnitThunderTurret.as) ───────────────────────────────────────────────────

        /// <summary><c>dx *= 0.7; dy *= 0.7;</c> then a 5 px/frame deadzone (<c>:361-370</c>).</summary>
        [Test]
        public void DampVelocity_AppliesTheDeadzoneAfterDamping()
        {
            Vector2 fast = ThunderHeadRules.DampVelocity(new Vector2(10f, 10f));
            Assert.AreEqual(7f, fast.x, Eps, ":361 dx *= 0.7");
            Assert.AreEqual(7f, fast.y, Eps);

            // 6 * 0.7 = 4.2, which is under 5 — the deadzone zeroes it.
            Vector2 slow = ThunderHeadRules.DampVelocity(new Vector2(6f, 6f));
            Assert.AreEqual(0f, slow.x, Eps, ":363-370 |dx| < 5 → 0");
            Assert.AreEqual(0f, slow.y, Eps);

            Vector2 mixed = ThunderHeadRules.DampVelocity(new Vector2(100f, 3f));
            Assert.AreEqual(70f, mixed.x, Eps);
            Assert.AreEqual(0f, mixed.y, Eps, ":367 the deadzone is per component");
        }

        /// <summary>The arena gate is the ROOM's box, not the boss's own 5760×3000 motion box.</summary>
        [Test]
        public void TurretInArena_UsesTheRoomWithATwoHundredPixelMargin()
        {
            Assert.IsTrue(ThunderHeadRules.TurretInArena(new Vector2(201f, 201f), 5760f, 3000f));
            Assert.IsFalse(ThunderHeadRules.TurretInArena(new Vector2(200f, 201f), 5760f, 3000f),
                ":97 X > 200 is strict");
            Assert.IsFalse(ThunderHeadRules.TurretInArena(new Vector2(5560f, 201f), 5760f, 3000f),
                ":97 X < loc.limX - 200 is strict");
            Assert.IsFalse(ThunderHeadRules.TurretInArena(new Vector2(201f, 2800f), 5760f, 3000f),
                ":97 Y < loc.limY - 200");
        }

        /// <summary>
        /// <c>reloadMult = 1 / head.reloadDiv</c> — the reload gets <b>shorter</b> as turrets die.
        /// </summary>
        /// <remarks>
        /// <b>Shorter, not longer.</b> <c>Weapon.as:1939</c> is
        /// <c>t_reload = Math.round(reload * reloadMult)</c> and the turret sets
        /// <c>reloadMult = 1/reloadDiv</c>, so a <c>reloadDiv</c> of 1.1 turns a 120-tick reload into
        /// 109. The first version of this fixture asserted 132 and passed — it was pinning the port's
        /// own inversion, which is exactly what a fixture written from the code instead of the oracle
        /// does.
        /// </remarks>
        [Test]
        public void TurretReload_ShortensWithEveryLostTurret()
        {
            Assert.AreEqual(1f, ThunderHeadRules.TurretReloadMult(1f), Eps, ":88 reloadDiv = 1");
            Assert.AreEqual(120f, ThunderHeadRules.TurretReloadTicks(120f, 1f), Eps, ":88 reloadDiv = 1");
            Assert.AreEqual(109f, ThunderHeadRules.TurretReloadTicks(120f, 1.1f), Eps,
                ":88 one lost → round(120 / 1.1) = 109, i.e. FASTER");
            Assert.AreEqual(80f, ThunderHeadRules.TurretReloadTicks(120f, 1.5f), Eps,
                ":88 five lost → round(120 / 1.5) = 80");
            Assert.AreEqual(120f, ThunderHeadRules.TurretReloadTicks(120f, 0.5f), Eps,
                "a reloadDiv under 1 is clamped — the multiplier never exceeds 1");
            Assert.AreEqual(0f, ThunderHeadRules.TurretReloadTicks(0f, 2f), Eps,
                "a weapon with no reload time has no cooldown");
        }

        [Test]
        public void TurretWait_IsTheOpeningStagger()
        {
            Assert.AreEqual(0, ThunderHeadRules.TurretWaitTicks(0f), ":27 round(0)");
            Assert.AreEqual(50, ThunderHeadRules.TurretWaitTicks(0.5f), ":27 round(50)");
            Assert.AreEqual(100, ThunderHeadRules.TurretWaitTicks(1f), ":27 round(100)");
            Assert.AreEqual(100, ThunderHeadRules.TurretWaitTicks(0.999f), ":27 round(99.9)");
        }
    }
}
