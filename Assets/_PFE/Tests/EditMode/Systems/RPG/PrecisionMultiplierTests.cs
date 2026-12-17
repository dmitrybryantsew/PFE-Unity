using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins the player's situational precision multiplier — AS3's <c>precMult</c> as rebuilt every
    /// tick in <c>UnitPlayer.control()</c> (<c>UnitPlayer.as:1181-1200</c>) and stamped on the bullet
    /// through <c>Weapon.resultPrec</c> (<c>Weapon.as:1634</c>, <c>:1531</c>).
    ///
    /// <para><b>Why this fixture exists.</b> The statId audit (2026-10-03) found <c>allPrecMult</c>,
    /// <c>runPenalty</c>, <c>jumpPenalty</c>, <c>backPenalty</c> and <c>stayBonus</c> in the
    /// "AS3 reads it, the port does not" cell: <c>allPrecMult</c> was written by the stat engine but
    /// read only by the debug overlay, and the four penalty/bonus fields did not exist in the port at
    /// all — even though <c>runPenalty</c> 0.5 and friends are live <i>declaration</i> defaults that
    /// no <c>defaultParams()</c> line resets. The whole precision channel was therefore absent from
    /// every shot.</para>
    ///
    /// <para>These cases exercise the pure composition rule, so they run in the offline harness as
    /// well as in the editor. Every branch cites the oracle line it pins.</para>
    /// </summary>
    [TestFixture]
    public class PrecisionMultiplierTests
    {
        // The AS3 declaration defaults (Pers.as:189-195, :369, :371) — the values that are live
        // before any perk applies, and which no defaultParams() line overwrites.
        private const float AllPrecMult  = 1f;
        private const float RunPenalty   = 0.5f;
        private const float JumpPenalty  = 0.3f;
        private const float BackPenalty  = 0.4f;
        private const float StayBonus    = 0.3f;

        /// <summary>A grounded, motionless player facing the same way as the weapon.</summary>
        private static float Standing(float allPrec = AllPrecMult)
            => PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                allPrec, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: false);

        // ── The seed ──────────────────────────────────────────────────────────────

        [Test]
        [Description("AllPrecMult_IsTheSeed_AndAMultiplierOfOneChangesNothing")]
        public void AllPrecMult_IsTheSeed()
        {
            // A player with allPrecMult = 1 who is grounded, still and facing forward gets exactly
            // `1 * (1 + stayBonus)` = 1.3: the seed times the one term that applies.
            Assert.AreEqual(1.3f, Standing(allPrec: 1f), 1e-5f,
                "allPrecMult seeds the product and stayBonus is the only term in play (UnitPlayer.as:1181,1195)");

            // The seed is a plain multiplier, so 2 doubles the composed value.
            Assert.AreEqual(2.6f, Standing(allPrec: 2f), 1e-5f,
                "allPrecMult scales the whole composition (Weapon.as:1634)");
        }

        // ── stayBonus: grounded and |dx| < 1 ──────────────────────────────────────

        [Test]
        [Description("StayBonus_AppliesOnlyWhenGroundedAndNearlyStationary")]
        public void StayBonus_RequiresGroundedAndAlmostStill()
        {
            // AS3 `if(stay && dx < 1 && dx > -1) precMult *= 1 + stayBonus;` — the bound is on `dx`
            // alone, so a moving drifter with |dy| large still collects the bonus. That asymmetry is
            // the oracle's, not an oversight.
            const float stillGround = 1f * (1f + StayBonus);
            Assert.AreEqual(stillGround, Standing(), 1e-5f, "grounded + still");

            // dx just inside the bound still qualifies.
            float inside = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0.99f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(stillGround, inside, 1e-5f, "|dx| < 1 is inclusive of 0.99");

            // dx exactly 1 fails the strict `< 1`, so no bonus — and 1 is not > 10, so no run penalty
            // either. The composition is exactly the seed.
            float boundary = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 1f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(AllPrecMult, boundary, 1e-5f,
                "dx == 1 is outside the strict `< 1` (UnitPlayer.as:1193)");
        }

        // ── jumpPenalty: !stay ────────────────────────────────────────────────────

        [Test]
        [Description("JumpPenalty_AppliesWheneverAirborne_RegardlessOfSpeed")]
        public void JumpPenalty_AppliesAirborne()
        {
            // Airborne at a standstill: `!stay` holds, `stay && …` does not, so exactly one term
            // fires. This is the term that makes jumping while shooting worse.
            float airborne = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: false, dx: 0f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(1f - JumpPenalty, airborne, 1e-5f,
                "airborne applies 1 - jumpPenalty and NOT the stay bonus (UnitPlayer.as:1189-1195)");

            // Moving fast while airborne: the run term DOES apply (it only tests speed), so the two
            // stack — the oracle's two independent `if`s are not an either/or.
            float fastAirborne = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: false, dx: 20f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual((1f - RunPenalty) * (1f - JumpPenalty), fastAirborne, 1e-5f,
                "running and airborne stack (UnitPlayer.as:1185,1189)");
        }

        // ── runPenalty: |dx| or |dy| > 10, and the value must be positive ─────────

        [Test]
        [Description("RunPenalty_AppliesOnEitherAxisAboveTen_AndIsGatedOnBeingPositive")]
        public void RunPenalty_AppliesAboveTenOnEitherAxis()
        {
            // Note the speed test alone decides the term even while GROUNDED: a grounded fast runner
            // loses precision, and because |dx| > 1 the stay bonus does not fire either.
            float running = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 11f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(1f - RunPenalty, running, 1e-5f,
                "dx > 10 applies the run penalty (UnitPlayer.as:1185)");

            // The vertical axis counts too (`dy > 10`), which matters while falling fast. Note that
            // dx is 0 here, so the stand-still bonus ALSO applies — the run term tests speed on
            // either axis, while the stay term tests only dx, so a fast faller standing still on the
            // x-axis collects both. That combination is the oracle's own, not an artefact.
            float falling = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: -11f, weaponFacingDiffers: false);
            Assert.AreEqual((1f - RunPenalty) * (1f + StayBonus), falling, 1e-5f,
                "dy < -10 applies the run penalty, and dx == 0 still collects stayBonus (UnitPlayer.as:1185,1195)");

            // At exactly 10 neither `< -10` nor `> 10` holds — the oracle's bounds are strict.
            float exact = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 10f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(AllPrecMult, exact, 1e-5f,
                "dx == 10 is not > 10 and not < 1, so no term applies");

            // The `runPenalty > 0` guard is real: a zero penalty skips the term rather than
            // multiplying by (1 - 0) = 1. Same product, but the term must not be entered at all,
            // because a negative penalty would then *raise* precision.
            float zeroPenalty = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, runPenalty: 0f, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 100f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(AllPrecMult, zeroPenalty, 1e-5f,
                "runPenalty == 0 disables the term (UnitPlayer.as:1185 guard)");
        }

        [Test]
        [Description("RunPenalty_NegativeValueWouldRaisePrecision_SoTheGuardMatters")]
        public void RunPenalty_FieldIndependence_TheSkillIsNotTheSource()
        {
            // A field-independence guard in the style the audit recommends: if the value were ever
            // derived from something else, changing only the penalty must still move the output by
            // exactly that factor and nothing else.
            float p25 = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, runPenalty: 0.25f, jumpPenalty: 0f, stayBonus: 0f, backPenalty: 0f,
                isGrounded: true, dx: 50f, dy: 0f, weaponFacingDiffers: false);
            Assert.AreEqual(2f * 0.75f, p25, 1e-5f,
                "with every other term zeroed the product is exactly allPrecMult*(1-runPenalty)");
        }

        // ── backPenalty ───────────────────────────────────────────────────────────

        [Test]
        [Description("BackPenalty_AppliesWhenTheWeaponFacesAwayFromTheBody")]
        public void BackPenalty_AppliesWhenWeaponFacingDiffers()
        {
            // The caller owns the `currentWeapon.storona != storona` comparison because it needs both
            // facings; here only the consequence is pinned.
            float back = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: true);
            Assert.AreEqual((1f + StayBonus) * (1f - BackPenalty), back, 1e-5f,
                "firing backwards stacks on the stand-still bonus (UnitPlayer.as:1195,1199)");
        }

        // ── the whole thing ───────────────────────────────────────────────────────

        [Test]
        [Description("AllFourTerms_ComposeAsASingleProduct_NotAsOrderedPrecedence")]
        public void AllTerms_ComposeAsAProduct()
        {
            // Running backwards while airborne is the worst case and exercises three terms at once.
            // AS3 multiplies all of them in sequence, so the expected value is the product of each
            // factor — a change to any single field must move exactly that one factor.
            float worst = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: false, dx: 20f, dy: 0f, weaponFacingDiffers: true);

            float expected = 2f * (1f - RunPenalty) * (1f - JumpPenalty) * (1f - BackPenalty);
            Assert.AreEqual(expected, worst, 1e-5f,
                "all four terms are one product (UnitPlayer.as:1181-1199)");

            // Sanity on the direction: the worst case must be strictly below the best case, and both
            // must be positive — no penalty can flip the sign of a shot's precision.
            Assert.Greater(Standing(allPrec: 2f), worst, "standing beats running backwards mid-air");
            Assert.Greater(worst, 0f, "the composition is always positive");
        }

        // ── S.A.T.S. / lurk gate: suppressSituational ─────────────────────────

        [Test]
        [Description("PrecisionState_SuppressSituational_DefaultsFalse_AndRoundTrips")]
        public void PrecisionState_SuppressSituational_DefaultsFalse_AndRoundTrips()
        {
            var legacy = new PFE.Systems.RPG.CharacterStats.PrecisionState(
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: false);
            Assert.IsFalse(legacy.SuppressSituational, "the new flag defaults false so existing callers keep the gate open");
            Assert.IsFalse(PFE.Systems.RPG.CharacterStats.PrecisionState.Standing.SuppressSituational);

            var suppressed = new PFE.Systems.RPG.CharacterStats.PrecisionState(
                isGrounded: false, dx: 20f, dy: 0f, weaponFacingDiffers: true, suppressSituational: true);
            Assert.IsTrue(suppressed.SuppressSituational);
            Assert.AreEqual(false, suppressed.IsGrounded);
            Assert.AreEqual(20f, suppressed.Dx);
            Assert.IsTrue(suppressed.WeaponFacingDiffers);
        }

        [Test]
        [Description("SuppressSituational_SkipsAllFourTerms_ButKeepsAllPrecMult")]
        public void SuppressSituational_SkipsAllFourTerms_ButKeepsAllPrecMult()
        {
            // AS3: `if(sats.que.length == 0 && !lurked) { ...four terms... }` — with the gate shut
            // only the seed `allPrecMult` survives, even at the worst possible locomotion state.
            float suppressedWorst = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: false, dx: 20f, dy: 0f, weaponFacingDiffers: true,
                suppressSituational: true);
            Assert.AreEqual(2f, suppressedWorst, 1e-5f,
                "airborne, running and back-facing are all skipped while allPrecMult still applies");

            // The stand-still bonus is also inside the gate, so the suppressed value is never 1.3.
            float suppressedStill = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: false,
                suppressSituational: true);
            Assert.AreEqual(2f, suppressedStill, 1e-5f,
                "the stay bonus is skipped too (UnitPlayer.as:1183,1195)");

            // Default (unsuppressed) still applies the terms.
            float unsuppressed = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: false, dx: 20f, dy: 0f, weaponFacingDiffers: true);
            Assert.AreEqual(2f * (1f - RunPenalty) * (1f - JumpPenalty) * (1f - BackPenalty),
                unsuppressed, 1e-5f);
        }

        [Test]
        [Description("WeaponFacingDiffers_Alone_AppliesBackPenalty")]
        public void WeaponFacingDiffers_Alone_AppliesBackPenalty()
        {
            float backOnly = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                2f, runPenalty: 0f, jumpPenalty: 0f, stayBonus: 0f, backPenalty: BackPenalty,
                isGrounded: true, dx: 2f, dy: 0f, weaponFacingDiffers: true);
            Assert.AreEqual(2f * (1f - BackPenalty), backOnly, 1e-5f,
                "weapon facing opposite the body applies 1 - backPenalty (UnitPlayer.as:1197-1199)");
        }

        // ── S.A.T.S. refresh hook / suppression on the tick the queue empties ────

        [Test]
        [Description("SatsQueue_EmptiesOnTheChargeTick_AndSuppressionFlipsWithIt")]
        public void SatsQueue_EmptiesOnTheChargeTick_AndSuppressionFlipsWithIt()
        {
            // AS3 runs `sats.act()` before evaluating `if (sats.que.length == 0 && !lurked)`
            // (UnitPlayer.as:1133-1201). The port publishes precision from the locomotion tick at
            // execution order -200, before PlayerWeaponLoadout.FixedUpdate (-100) drives the queue,
            // so the queue-emptying tick needs the loadout's post-DriveSatsQueue refresh hook to flip
            // SuppressSituational before that tick's shot fires. This fixture drives the real
            // SatsController through that exact tick transition offline.
            var pause = new PFE.Core.InterfacePauseGate();
            var sats = new PFE.Systems.Combat.Sats.SatsController(pause);

            // The queue is private and SetCel needs a live weapon controller (a MonoBehaviour the
            // offline wall cannot build); seed one single-round cell directly instead.
            FieldInfo queueField = typeof(PFE.Systems.Combat.Sats.SatsController)
                .GetField("_queue", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(queueField, "SatsController._queue moved; this fixture must follow it.");
            var queue = (List<PFE.Systems.Combat.Sats.SatsCell>)queueField.GetValue(sats);
            queue.Add(new PFE.Systems.Combat.Sats.SatsCell
            {
                Kol = 1,
                Cons = 0f,
                AimPoint = new UnityEngine.Vector2(100f, 50f),
            });

            // The early publish (order -200) on the tick the shot is armed sees the cell queued:
            // HasQueuedShots == true, so the four situational terms are skipped.
            Assert.IsTrue(sats.HasQueuedShots,
                "precondition: the queue holds the cell the pre-loadout publish observes");
            float suppressed = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: false,
                suppressSituational: sats.HasQueuedShots);
            Assert.AreEqual(AllPrecMult, suppressed, 1e-5f,
                "a non-empty queue suppresses every situational term (UnitPlayer.as:1183)");

            // The next tick's DriveSatsQueue: one round left the barrel, so PreWeaponTick charges it
            // and pops the last cell — and returns false because nothing remains to arm.
            Assert.IsFalse(sats.PreWeaponTick(shotsNow: 1, shotsBaseline: 0, out _),
                "the last cell popped, so PreWeaponTick no longer arms a shot");
            Assert.IsFalse(sats.HasQueuedShots,
                "the queue must be empty on the charging tick, not one tick later");

            // What the refresh hook publishes immediately after DriveSatsQueue: the same tick now
            // sees HasQueuedShots == false, so the standing bonus applies to the shot it fires.
            float refreshed = PFE.Systems.RPG.CharacterStats.ComposePrecisionMultiplier(
                AllPrecMult, RunPenalty, JumpPenalty, StayBonus, BackPenalty,
                isGrounded: true, dx: 0f, dy: 0f, weaponFacingDiffers: false,
                suppressSituational: sats.HasQueuedShots);
            Assert.AreEqual(AllPrecMult * (1f + StayBonus), refreshed, 1e-5f,
                "the post-queue refresh must see the emptied queue on this exact tick (UnitPlayer.as:1133-1201)");
        }

        [Test]
        [Description("PrecisionRefreshHook_RunsAfterDriveSatsQueue_AndBeforeTheWeaponAndThrowTicks")]
        public void PrecisionRefreshHook_IsWiredAfterDriveSatsQueueOnTheSameTick()
        {
            string loadout = SourceLint.ReadStripped("Systems/Weapons/PlayerWeaponLoadout.cs");
            string player = SourceLint.ReadStripped("Entities/Player/PlayerController.cs");
            string locomotion = SourceLint.ReadStripped("Entities/Player/PlayerLocomotionController.cs");

            string fixedUpdate = SourceLint.MethodBody(loadout, "private void FixedUpdate()");
            int drive = fixedUpdate.IndexOf("DriveSatsQueue();", StringComparison.Ordinal);
            int refresh = fixedUpdate.IndexOf("PrecisionRefreshHook?.Invoke();", StringComparison.Ordinal);
            int throwTick = fixedUpdate.IndexOf("TickThrowWeapon();", StringComparison.Ordinal);
            int weaponTick = fixedUpdate.IndexOf("_current.Tick(", StringComparison.Ordinal);

            Assert.That(drive, Is.GreaterThanOrEqualTo(0),
                "FixedUpdate no longer drives the S.A.T.S. queue.");
            Assert.That(refresh, Is.GreaterThan(drive),
                "The precision refresh must run AFTER DriveSatsQueue — popping the last cell there is " +
                "what flips HasQueuedShots on this tick.");
            Assert.That(throwTick, Is.GreaterThan(refresh),
                "The refresh must run before the grenade slot ticks, so a thrown weapon carries the " +
                "post-queue suppression and the updated aim point.");
            Assert.That(weaponTick, Is.GreaterThan(refresh),
                "The refresh must run before the held weapon ticks, so a shot fired on the emptying " +
                "tick carries the post-queue precision state.");

            Assert.That(player, Does.Contain("_loadout.PrecisionRefreshHook = _locomotion.RefreshPrecisionState;"),
                "PlayerController must wire the loadout's refresh hook to locomotion; without it the " +
                "stale pre-queue suppression overhangs into the tick after the queue empties.");
            Assert.That(locomotion, Does.Contain("public void RefreshPrecisionState()"),
                "PlayerLocomotionController must expose the refresh seam the loadout invokes.");
            string refreshBody = SourceLint.MethodBody(locomotion, "public void RefreshPrecisionState()");
            Assert.That(refreshBody, Does.Contain("PublishPrecisionState(_lastPrecisionState);"),
                "RefreshPrecisionState must re-run the publish so both precision providers are " +
                "re-read against the post-DriveSatsQueue state.");
        }

        [Test]
        [Description("Equip_SeedsWeaponStateXAndY_SoFirstTickFacingIsNotComparedAgainstWorldOrigin")]
        public void Equip_SeedsWeaponStatePosition()
        {
            string loadout = SourceLint.ReadStripped("Systems/Weapons/PlayerWeaponLoadout.cs");
            string equip = SourceLint.MethodBody(loadout, "public void Equip(WeaponDefinition def)");

            int create = equip.IndexOf("_factory.Create(", StringComparison.Ordinal);
            int seedX = equip.IndexOf("_current.State.X = firstHold.x;", StringComparison.Ordinal);
            int seedY = equip.IndexOf("_current.State.Y = firstHold.y;", StringComparison.Ordinal);

            Assert.That(equip, Does.Contain("Vector2 firstHold = effective.weaponType == WeaponType.Magic"),
                "The seed point must pick the horn point for magic and the hold point otherwise — " +
                "Weapon.actions() snaps a magic weapon to the horn (Weapon.as:1070-1074).");
            Assert.That(seedX, Is.GreaterThan(create),
                "_current.State.X must be seeded after the controller is created, or State.X starts " +
                "at the world origin and the first WeaponFacingDiffersProvider compares against 0f.");
            Assert.That(seedY, Is.GreaterThan(seedX),
                "_current.State.Y must be seeded from the same first-tick mount point.");
        }
    }
}
