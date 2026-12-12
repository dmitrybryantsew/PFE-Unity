using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Sim.State;

namespace PFE.Tests.EditMode.Entities.Enemies
{
    /// <summary>
    /// Pins <see cref="ZebraCloakMath"/> — the zebra's invisibility cloak, transcribed from
    /// <c>fe/unit/UnitZebra.as</c>.
    ///
    /// <para><b>Why this is a test file and not a play-test.</b> The mechanic is a fade, so every wrong
    /// version of it still <i>looks</i> like a cloaked zebra: a decay of 2/tick instead of 1 makes it
    /// vanish in half the time, a missing 20-tick hold makes it strobe while walking, a reveal on
    /// firing that snaps instead of ramping makes it pop. None of those throw, and none of them are
    /// visible in a single frame. The numbers below are the oracle's, and the tick counts are what the
    /// arithmetic produces from them.</para>
    ///
    /// <para><b>The phase is fixed, deliberately.</b> <c>aiTCh % 10 == 5</c> gates the increment, so the
    /// curve depends on where the state timer happens to be. Every test here drives <c>aiTCh</c> as
    /// <c>5 + tick</c>, which puts the increment on tick 0, 10, 20 … — the densest phase, and the only
    /// way to pin an exact tick count rather than a range.</para>
    /// </summary>
    public class ZebraCloakMathTests
    {
        // The two movement speeds the oracle distinguishes: `> 10` is "running" (+15 per increment),
        // anything above 2 is "moving" (+5). 12 and 5 are a running zebra and a walking one.
        const float RunSpeed = 12f;
        const float WalkSpeed = 5f;

        /// <summary>One tick with the oracle's phase and no reveal source.</summary>
        static ZebraCloakResult Tick(
            ref ZebraCloakState state,
            int tick,
            float dx = 0f,
            float dy = 0f,
            bool lineOfSight = true,
            bool fired = false,
            int weaponShine = 0,
            bool infravis = false,
            bool isDown = false,
            bool isRed = false,
            int attackerType = 2,
            bool attackHeld = false)
        {
            ZebraCloakInputs inputs = new ZebraCloakInputs(
                isRed: isRed,
                infravis: infravis,
                isDown: isDown,
                fired: fired,
                weaponShine: weaponShine,
                dx: dx,
                dy: dy,
                lineOfSight: lineOfSight,
                aiTCh: 5 + tick,
                attackerType: attackerType,
                attackHeld: attackHeld);

            ZebraCloakResult result = ZebraCloakMath.Step(state, inputs);
            state = result.State;
            return result;
        }

        [Test]
        public void ASpawnedZebraIsFullyCloaked()
        {
            // `shine` is declared 0 and `vis.alpha` chases it: the first tick takes the body to 0.
            var state = default(ZebraCloakState);
            Tick(ref state, 0);

            Assert.AreEqual(0f, state.Alpha, 1e-6f, "a fresh zebra is invisible, not 50 %");
            Assert.IsTrue(ZebraCloakMath.IsInvisible(state));
            Assert.IsFalse(ZebraCloakMath.IsBodyVisible(state));
        }

        [Test]
        public void RunningRevealsInSixtyTicks()
        {
            // +15 every 10 ticks with a 20-tick hold, against a 1/tick decay: shine reaches 100 at
            // tick 60, and `alpha` (which chases at 0.1/tick) arrives on the same tick.
            var state = default(ZebraCloakState);
            float alphaBefore = 0f;
            for (int tick = 0; tick < 60; tick++)
            {
                Tick(ref state, tick, dx: RunSpeed);
                alphaBefore = state.Alpha;
            }

            Assert.Less(alphaBefore, 1f, "tick 59 must not already be opaque");

            Tick(ref state, 60, dx: RunSpeed);
            Assert.AreEqual(1f, state.Alpha, 1e-6f);
            Assert.AreEqual(105, state.Shine, "shine at tick 60, per the oracle's curve");
        }

        [Test]
        public void WalkingRevealsInOneNinetyTicks()
        {
            // +5 per increment is barely more than the decay: 190 ticks, six and a third seconds.
            // This is the "slightly visible when moving" the wiki describes.
            //
            // Note there is NO decay at this cadence: an increment arms a 20-tick hold and the next
            // increment arrives on tick 10, so `shine2` never reaches 0 and the +5s simply accumulate.
            // 19 increments (ticks 0, 10 … 180) give exactly 95 — one increment short of opaque.
            var state = default(ZebraCloakState);
            for (int tick = 0; tick < 190; tick++)
            {
                Tick(ref state, tick, dx: WalkSpeed);
            }

            Assert.AreEqual(95, state.Shine, "19 increments of +5, none of them decayed");
            Assert.AreEqual(0.95f, state.Alpha, 1e-5f, "alpha has caught up to shine/100 by here");
            Assert.Less(state.Alpha, 1f);

            Tick(ref state, 190, dx: WalkSpeed);
            Assert.AreEqual(100, state.Shine);
            Assert.AreEqual(1f, state.Alpha, 1e-6f, "the twentieth increment is what makes it opaque");
        }

        [Test]
        public void StoppingFadesOutOverOneHundredFiftyTicks()
        {
            // From a full run (`shine` saturates at 155 — the increment is gated on `shine < 150`, so
            // the last one overshoots), the 20-tick hold runs out, then the body stays opaque until
            // shine drops under 100 and the drawn alpha follows shine/100 down. `invis`
            // (shine < 15) arrives on stop-tick 150, not 149.
            var state = default(ZebraCloakState);
            for (int tick = 0; tick < 200; tick++)
            {
                Tick(ref state, tick, dx: RunSpeed);
            }

            Assert.AreEqual(155, state.Shine, "the increment overshoots the 150 gate by 5");
            Assert.Greater(state.Alpha, 1f, "the ramp is chasing shine/100 = 1.55, unclamped");

            for (int tick = 0; tick < 149; tick++)
            {
                Tick(ref state, tick, dx: 0f);
            }

            Assert.AreEqual(16, state.Shine, "10 hold ticks, then 139 decrements from 155");
            Assert.IsFalse(ZebraCloakMath.IsInvisible(state), "stop-tick 149 is still just visible");

            // The last visible tick: shine is exactly 15, which is not < 15.
            ZebraCloakResult result = Tick(ref state, 149, dx: 0f);
            Assert.AreEqual(15, state.Shine);
            Assert.AreEqual(0.15f, state.Alpha, 1e-5f);
            Assert.IsFalse(result.IsCloaked, "`invis = shine < 15` — 15 is not cloaked");
            Assert.IsFalse(ZebraCloakMath.IsBodyVisible(state), "but the body has long left isVis");

            // …and one tick later the shine is under the threshold. NOTE `IsCloaked` is still false
            // here: `control()` samples `shine` at the TOP of the tick, so the flag trails the field
            // by exactly one tick. The oracle has the same one-tick lag, and it is the whole reason
            // `IsCloaked` is carried separately instead of being derived from the drawn alpha.
            result = Tick(ref state, 150, dx: 0f);
            Assert.AreEqual(14, state.Shine, "shine drops under 15 on stop-tick 150");
            Assert.AreEqual(0.14f, state.Alpha, 1e-5f);
            Assert.IsFalse(result.IsCloaked, "sampled before the drop — the flag trails by one tick");

            result = Tick(ref state, 151, dx: 0f);
            Assert.IsTrue(result.IsCloaked, "…so the cloak reports on stop-tick 151");

            for (int tick = 152; tick < 200; tick++)
            {
                Tick(ref state, tick, dx: 0f);
            }

            Assert.AreEqual(0f, state.Alpha, 1e-6f);
            Assert.AreEqual(0, state.Shine);
        }

        [Test]
        public void TheIncrementOnlyHappensOnThePhase()
        {
            // `aiTCh % 10 == 5`. A tick off the phase still decays.
            var state = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };

            ZebraCloakInputs offPhase = new ZebraCloakInputs(
                isRed: false, infravis: false, isDown: false, fired: false, weaponShine: 0,
                dx: RunSpeed, dy: 0f, lineOfSight: true, aiTCh: 4, attackerType: 2, attackHeld: false);

            ZebraCloakResult result = ZebraCloakMath.Step(state, offPhase);

            Assert.AreEqual(49, result.State.Shine, "no increment, just the decay");
            Assert.AreEqual(0, result.State.Shine2);
        }

        [Test]
        public void TheIncrementRequiresLineOfSight()
        {
            // `showThis()` — a zebra the player cannot see does not fade in.
            var state = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref state, 0, dx: RunSpeed, lineOfSight: false);

            Assert.AreEqual(49, state.Shine);
        }

        [Test]
        public void TheIncrementRequiresMoreThanTwoPixelsOfMovement()
        {
            // `dx > 2 || dx < -2 || dy > 2 || dy < -2` — exactly 2 is stationary. Both sides are
            // asserted: "2 does not move" alone is satisfied by any threshold above 2 (verified by
            // mutation — 2 -> 3 survived it), so the test has to say 2.5 DOES.
            var atTwo = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref atTwo, 0, dx: 2f);
            Assert.AreEqual(49, atTwo.Shine, "exactly 2 px is stationary");

            var justOver = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref justOver, 0, dx: 2.5f);
            Assert.AreEqual(55, justOver.Shine, "2.5 px is moving — the threshold is 2, not 3");

            // …and the same on the negative side, because the oracle writes four separate comparisons
            // and a mutant that keeps `dx > 2` while dropping `dx < -2` is a plausible slip.
            var leftward = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref leftward, 0, dx: -2.5f);
            Assert.AreEqual(55, leftward.Shine, "-2.5 px is moving too");
        }

        [Test]
        public void TheFastThresholdIsExactlyTenPixelsPerFrame()
        {
            // `dx > 10` picks the +15 arm; anything above 2 and at most 10 is +5. Pinned AT the
            // boundary rather than bracketed, because the two speeds the rest of this file uses (12
            // and 5) are on the same side of the line under any threshold between 5 and 12 — so
            // neither of them can see this constant move, and the difference between a walk and a run
            // is the difference between a 6-second fade and a 2-second one.
            var atTen = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref atTen, 0, dx: 10f);
            Assert.AreEqual(55, atTen.Shine, "10 is not > 10 — still a walk");

            var overTen = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref overTen, 0, dx: 10.5f);
            Assert.AreEqual(65, overTen.Shine, "10.5 is > 10 — a run");

            // The vertical axis uses the same threshold (`|dy| > 10`), which matters because a
            // jumping zebra is moving fast without moving sideways.
            var falling = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref falling, 0, dy: -11f);
            Assert.AreEqual(65, falling.Shine, "|dy| > 10 is a run, sign ignored");
        }

        [Test]
        public void TheHoldSuspendsTheDecayForTwentyTicks()
        {
            // `shine2 = 20` after every increment, and `if(shine2 > 0) shine2--; else if(shine > 0)
            // shine--;` — so the 20 ticks after an increment keep their shine.
            var state = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref state, 0, dx: RunSpeed);

            Assert.AreEqual(65, state.Shine, "50 + 15");
            Assert.AreEqual(19, state.Shine2, "armed at 20, then decremented on the same tick");

            for (int tick = 1; tick <= 19; tick++)
            {
                Tick(ref state, tick, dx: 0f);
            }

            Assert.AreEqual(65, state.Shine, "19 more hold ticks — no decay yet");
            Assert.AreEqual(0, state.Shine2);

            Tick(ref state, 20, dx: 0f);
            Assert.AreEqual(64, state.Shine, "the hold is over");
        }

        [Test]
        public void InfravisPinsTheShineAndIsCloakedIsSampledAfterIt()
        {
            // `control()`'s `if(shine < 100 && pers.infravis > 0) shine = 100;` runs BEFORE
            // `invis = shine < 15`, so the very tick infra-vision applies the zebra is not cloaked.
            //
            // Note the pin does not leave shine AT 100: `animate()` still decays on the same tick, so
            // a zebra under infra-vision sits at 99 and is re-pinned to 100 every tick. That is the
            // oracle's behaviour and it is why the assertion is 99 and not 100.
            var state = default(ZebraCloakState);
            ZebraCloakResult result = Tick(ref state, 0, infravis: true);

            Assert.AreEqual(99, state.Shine, "pinned to 100 by control(), then decayed by animate()");
            Assert.IsFalse(result.IsCloaked, "control() reveals before it samples invis");
            Assert.IsFalse(ZebraCloakMath.IsInvisible(state));

            // …and it stays there: the pin re-applies every tick, so the fade can never resume.
            for (int tick = 1; tick < 30; tick++)
            {
                Tick(ref state, tick, infravis: true);
            }

            Assert.AreEqual(99, state.Shine, "a steady state, not a one-tick blip");
        }

        [Test]
        public void BeingDownPinsTheShine()
        {
            // `sost > 1` — knocked down, dying or dead. This is what makes a corpse opaque.
            var state = default(ZebraCloakState);
            ZebraCloakResult result = Tick(ref state, 0, isDown: true);

            Assert.AreEqual(99, state.Shine, "pinned to 100, then decayed — see the infravis test");
            Assert.IsFalse(result.IsCloaked);
        }

        [Test]
        public void FiringRevealsByTheWeaponsShineButStillRamps()
        {
            // `shine = currentWeapon.shine` — a reveal RADIUS (500 by default), not an alpha — and the
            // decay then walks it back. `alpha` still chases at 0.1/tick, so the body does not pop.
            var state = default(ZebraCloakState);
            ZebraCloakResult result = Tick(ref state, 0, fired: true, weaponShine: 500);

            Assert.AreEqual(499, state.Shine, "set to the weapon's shine, then decayed this tick");
            Assert.AreEqual(0.1f, state.Alpha, 1e-5f, "one ramp step, not instantly opaque");

            // The reveal lands AFTER `invis` is sampled, so the tick you fire on still counts as
            // cloaked — a target that shoots at you becomes targetable the tick after.
            Assert.IsTrue(result.IsCloaked, "control() sampled invis before the shot's shine landed");

            // 500 / 100 is 5.0, so the ramp passes 1 and keeps going: Flash clamps when drawing, and
            // the port clamps at the renderer seam (UnitController.SetStealthAlpha), not here.
            for (int tick = 1; tick < 13; tick++)
            {
                Tick(ref state, tick);
            }

            Assert.AreEqual(1.3f, state.Alpha, 1e-5f, "13 ramp steps of 0.1 — alpha is not clamped");
            Assert.Greater(state.Alpha, 1f);

            // The silenced pistol authors `<vis shine='100'>`, so it reveals for 100 ticks instead.
            var quiet = default(ZebraCloakState);
            Tick(ref quiet, 0, fired: true, weaponShine: 100);
            Assert.AreEqual(99, quiet.Shine);
        }

        [Test]
        public void AFiringMeleeWeaponDoesNotReveal()
        {
            // `WClub.shoot()` overrides `Weapon.shoot()` without calling it, so `isShoot` is never set
            // by a sword. Only a ranged shot (or a throw) reveals — which is why `Fired` is wired to
            // `EnemyWeaponMount.RangedShotsFired` and not to `ShotsFired`.
            var state = new ZebraCloakState { Shine = 40, Shine2 = 0, Alpha = 0.4f };
            Tick(ref state, 0, fired: false, attackerType: 1);

            Assert.AreEqual(39, state.Shine, "just the decay");
        }

        [Test]
        public void AContactAttackerInAnAttackStateReveals()
        {
            // `if(attackerType == 0 && aiAttack && shine < 100) shine = 100;` — a zebra with no weapon
            // to reveal it has to be seen while it closes to contact.
            var state = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref state, 0, dx: RunSpeed, attackerType: 0, attackHeld: true);

            Assert.AreEqual(100, state.Shine);
        }

        [Test]
        public void ARangedAttackerInAnAttackStateDoesNotReveal()
        {
            // The same arm, gated on `attackerType == 0`. A gunner's reveal is the shot, not the state.
            // 65 and not 64: the increment arms the 20-tick hold on the same tick, so there is no
            // decay until the hold runs out (see TheHoldSuspendsTheDecayForTwentyTicks).
            var state = new ZebraCloakState { Shine = 50, Shine2 = 0, Alpha = 0.5f };
            Tick(ref state, 0, dx: RunSpeed, attackerType: 2, attackHeld: true);

            Assert.AreEqual(65, state.Shine, "50 + 15, no decay — the hold was just armed");
        }

        [Test]
        public void ARedZebraIsAlwaysOpaque()
        {
            // `red="1"` — the constructor pins shine at 100 and `animate()` is skipped wholesale.
            var state = default(ZebraCloakState);
            for (int tick = 0; tick < 50; tick++)
            {
                ZebraCloakResult result = Tick(ref state, tick, isRed: true, dx: 0f, infravis: false);
                Assert.IsFalse(result.IsCloaked);
                Assert.AreEqual(1f, result.State.Alpha, 1e-6f);
            }

            Assert.AreEqual(100, state.Shine);
        }

        [Test]
        public void TheInvisibilityThresholdIsFifteen()
        {
            Assert.IsTrue(ZebraCloakMath.IsInvisible(new ZebraCloakState { Shine = 14 }));
            Assert.IsFalse(ZebraCloakMath.IsInvisible(new ZebraCloakState { Shine = 15 }));
        }

        [Test]
        public void TheMirrorsAlphaThresholdAgreesWithTheShineThreshold()
        {
            // A client carries the alpha and not the shine, so `CloakAlphaThreshold` has to be the
            // alpha of a body at `InvisibleShine`. If the two ever disagree, a mirrored zebra is
            // targetable on one machine and not on the other.
            //
            // NOTE this pins the RELATIONSHIP, not the value: it is derived from the same constant on
            // both sides, so it stays green if `InvisibleShine` moves (verified by mutation — changing
            // 15 to 14 does not fail this test). `TheInvisibilityThresholdIsFifteen` is the value pin;
            // the pair is deliberate, because the failure each one catches is different.
            for (int shine = 0; shine <= ZebraCloakMath.MaxShine; shine++)
            {
                float alpha = ZebraCloakMath.AlphaFor(shine);
                bool fromShine = ZebraCloakMath.IsInvisible(new ZebraCloakState { Shine = shine });
                bool fromAlpha = alpha < ZebraCloakMath.CloakAlphaThreshold;
                Assert.AreEqual(fromShine, fromAlpha, $"shine {shine} (alpha {alpha})");
            }
        }

        [Test]
        public void TheBodyCountsAsVisibleAboveHalfAlpha()
        {
            Assert.IsTrue(ZebraCloakMath.IsBodyVisible(new ZebraCloakState { Alpha = 0.6f }));
            Assert.IsFalse(ZebraCloakMath.IsBodyVisible(new ZebraCloakState { Alpha = 0.5f }));
        }

        [Test]
        public void ShowThisSamplesFromTheVerticalDeltaOnly()
        {
            // `floor(max(|dy|, |dy|) / 9) + 1` — the oracle passes the same component twice, so a
            // horizontal sight line gets ONE sample and the wall test never runs. Reproduced on
            // purpose; see the method's remarks.
            Assert.AreEqual(1, ZebraCloakMath.ShowThisStepCount(0f));
            Assert.AreEqual(2, ZebraCloakMath.ShowThisStepCount(9f));
            Assert.AreEqual(2, ZebraCloakMath.ShowThisStepCount(-9f));
            Assert.AreEqual(3, ZebraCloakMath.ShowThisStepCount(18f));
            Assert.AreEqual(101, ZebraCloakMath.ShowThisStepCount(900f));
        }

        [Test]
        public void ShowThisSamplesAreEvenlySpacedFractions()
        {
            Assert.AreEqual(0.25f, ZebraCloakMath.ShowThisSampleFraction(1, 4), 1e-6f);
            Assert.AreEqual(0.75f, ZebraCloakMath.ShowThisSampleFraction(3, 4), 1e-6f);
            Assert.AreEqual(0f, ZebraCloakMath.ShowThisSampleFraction(0, 0), 1e-6f);
        }

        [Test]
        public void OnlyARobotIsReducedAndEverythingElseIsFullValue()
        {
            // `if(param3 && param3.owner && param3.owner.fraction == 4) param1 * 0.3` — one faction,
            // not "enemies". The mistake to guard against is reading `fraction == 4` as "hostile":
            // the zebra's OWN faction is 2 (raider) and a fellow raider hits it for full value.
            Assert.AreEqual(0.3f, ZebraCloakMath.RobotDamageScale, 1e-6f, "the oracle's literal");

            Assert.AreEqual(0.3f, ZebraCloakMath.DamageScaleAgainst(FactionType.Robot), 1e-6f);
            Assert.AreEqual(1f, ZebraCloakMath.DamageScaleAgainst(FactionType.Raider), 1e-6f,
                "a fellow raider hits for full value — 2 is not 4");
            Assert.AreEqual(1f, ZebraCloakMath.DamageScaleAgainst(FactionType.Player), 1e-6f,
                "F_PLAYER is 100 — the player is never reduced");
            Assert.AreEqual(1f, ZebraCloakMath.DamageScaleAgainst(FactionType.Monster), 1e-6f);
            Assert.AreEqual(1f, ZebraCloakMath.DamageScaleAgainst(FactionType.Zombie), 1e-6f);
            Assert.AreEqual(1f, ZebraCloakMath.DamageScaleAgainst(FactionType.Neutral), 1e-6f,
                "an ownerless context defaults to Neutral and must not be a free 70 % discount");
        }
    }

    /// <summary>
    /// Pins <see cref="SimUnitState.CloakAlpha"/>'s wire encoding — the one byte that carries a zebra's
    /// fade to a client.
    /// </summary>
    /// <remarks>
    /// <para><b>The fail-open rule is the test that matters.</b> The record is built in a dozen places,
    /// and a zeroed one must draw a unit fully opaque: an enemy that is invisible because nobody stamped
    /// a cosmetic field is unfindable, which is a far worse failure than one that is too visible. The
    /// encoder therefore never emits 0, and the decoder answers 1 for it.</para>
    /// </remarks>
    public class SimUnitCloakAlphaWireTests
    {
        [Test]
        public void AZeroedRecordReadsAsFullyOpaque()
        {
            Assert.AreEqual(0, default(SimUnitState).CloakAlpha);
            Assert.AreEqual(1f, SimUnitState.DecodeCloakAlpha(0), 1e-6f);
        }

        [Test]
        public void TheEncoderNeverEmitsZero()
        {
            Assert.AreEqual(1, SimUnitState.EncodeCloakAlpha(0f));
            Assert.AreEqual(1, SimUnitState.EncodeCloakAlpha(-5f), "clamped, still not 0");
            Assert.AreEqual(255, SimUnitState.EncodeCloakAlpha(1f));
            Assert.AreEqual(255, SimUnitState.EncodeCloakAlpha(9f), "clamped");
        }

        [Test]
        public void TheRoundTripIsWithinHalfAWireStep()
        {
            for (int i = 0; i <= 100; i++)
            {
                float alpha = i / 100f;
                float back = SimUnitState.DecodeCloakAlpha(SimUnitState.EncodeCloakAlpha(alpha));
                Assert.AreEqual(alpha, back, 1f / SimUnitState.CloakAlphaWireScale,
                    $"alpha {alpha} did not survive the wire");
            }
        }

        [Test]
        public void ACloakedBodySurvivesASnapshotRoundTrip()
        {
            var state = SimUnitState.Default;
            state.EntityHash = 0x1234;
            state.CloakAlpha = SimUnitState.EncodeCloakAlpha(0.37f);

            using var stream = new System.IO.MemoryStream();
            using (var writer = new System.IO.BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                state.WriteTo(writer);
            }

            stream.Position = 0;
            SimUnitState read;
            using (var reader = new System.IO.BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                read = SimUnitState.ReadFrom(reader);
            }

            Assert.AreEqual(state.CloakAlpha, read.CloakAlpha);
            Assert.AreEqual(0.37f, SimUnitState.DecodeCloakAlpha(read.CloakAlpha), 1f / SimUnitState.CloakAlphaWireScale);
            Assert.IsTrue(state.Equals(read), "the record's equality has to include the new byte");
        }
    }
}
