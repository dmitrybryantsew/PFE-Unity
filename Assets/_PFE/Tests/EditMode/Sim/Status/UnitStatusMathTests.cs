using NUnit.Framework;
using PFE.Sim.Status;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Sim.Status
{
    /// <summary>
    /// Pins the arithmetic of AS3's <c>cut</c> / <c>poison</c> / <c>stun</c> block — the accumulation
    /// arms of <c>Unit.damage()</c> (<c>Unit.as:3794-3827</c>) and the tick at <c>Unit.as:3160-3206</c>.
    ///
    /// <para><b>Why this fixture is pure.</b> Every claim in that block is a claim about four numbers
    /// and a fixed order, and none of it needs a <c>GameObject</c>. A fixture that stood up a unit would
    /// throw <c>SecurityException: ECall methods must be packaged into a system module</c> in the
    /// offline harness before reaching an assertion — which is how the bleeding rules stayed unported
    /// while looking tested.</para>
    ///
    /// <para><b>The four numbers.</b> <c>cut</c> and <c>poison</c> are float accumulators; <c>stun</c>
    /// is an int frame counter; <c>t_hp</c> is the countdown they share. The assertions below are
    /// mostly about the <i>interaction</i> of those last two, because a port that gave each counter its
    /// own timer would look right in isolation and double the damage of a bleeding, poisoned unit.</para>
    /// </summary>
    [TestFixture]
    public sealed class UnitStatusMathTests
    {
        private static UnitStatusData Wounds(float cut, float poison)
            => new UnitStatusData { Cut = cut, Poison = poison };

        // ── The cadence ───────────────────────────────────────────────────────

        [Test]
        public void Tick_FirstFrameAfterAWoundDamagesImmediately()
        {
            // Unit.as:3162-3164 — the gate is `t_hp <= 0`, and `t_hp` starts at 0, so the frame a wound
            // lands is the frame it first damages. A port that waited 30 frames would make every wound
            // one second cheaper than the oracle's.
            UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = Wounds(4f, 0f) });

            Assert.That(r.BleedDamage, Is.EqualTo(2f).Within(1e-4f), "sqrt(4)");
            Assert.That(r.PoisonDamage, Is.EqualTo(0f));
            Assert.That(r.State.Cut, Is.EqualTo(3.8f).Within(1e-4f), "one flat decay step");
            Assert.That(r.State.FramesSinceDamage, Is.EqualTo(29),
                "t_hp is set to 30 and then decremented in the same frame");
        }

        [Test]
        public void Tick_FiresEveryThirtiethFrame()
        {
            // Unit.as:3164 / :3202-3205 — `t_hp = 30` at the top, `--t_hp` at the bottom. So the second
            // hit lands on tick 31, not tick 30: the reset frame consumes one of the thirty.
            UnitStatusData state = Wounds(4f, 0f);
            int hits = 0;

            for (int frame = 1; frame <= 61; frame++)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state });

                state = r.State;
                if (r.BleedDamage > 0f)
                {
                    hits++;
                    Assert.That(frame, Is.EqualTo(hits == 1 ? 1 : 1 + 30 * (hits - 1)),
                        "the cadence must be exactly 30 frames");
                }
            }

            // 4.0 decays by 0.2 per hit: 4.0, 3.8, 3.6 — three hits inside 61 frames, and the fourth is
            // not due until frame 91.
            Assert.That(hits, Is.EqualTo(3));
        }

        [Test]
        public void Tick_ACutAndAPoisonDamageOnTheSameFrame()
        {
            // The cadence is SHARED (`t_hp`), which is the whole reason it is one field: a bleeding,
            // poisoned unit takes both hits on the same frame, never on alternating ones.
            UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = Wounds(9f, 16f) });

            Assert.That(r.BleedDamage, Is.EqualTo(3f).Within(1e-4f), "sqrt(9)");
            Assert.That(r.PoisonDamage, Is.EqualTo(4f).Within(1e-4f), "sqrt(16)");
            Assert.That(r.PoisonTick, Is.True, "the poison emitter is tied to the damage, not the counter");
        }

        [Test]
        public void Tick_DecaysByTheFlatPointTwoNotByAFraction()
        {
            // Unit.as:132 / :3168 — `cut -= critHeal` with `critHeal = 0.2`. Reading the name as a
            // percentage would make a 1-point wound last forever, which is the failure this pins.
            //
            // **Six ticks, not five, and the sixth is not a bug in the port.** 1.0 − 0.2 five times
            // leaves a rounding residue (≈4.5e-8 in single precision, ≈7e-17 in AS3's doubles) that is
            // still `> 0`, so the oracle also runs a sixth tick — which deals `sqrt(residue)`, i.e. a
            // damage number indistinguishable from zero. Pinning 6 keeps the port honest about the
            // oracle's arithmetic instead of tidying it into 5.
            UnitStatusData state = Wounds(1f, 0f);
            int ticks = 0;
            int frame = 0;
            float lastDamage = 0f;

            while (state.Cut > 0f && frame < 1000)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state });
                state = r.State;
                frame++;

                if (r.BleedDamage > 0f)
                {
                    ticks++;
                    lastDamage = r.BleedDamage;
                }
            }

            Assert.That(ticks, Is.EqualTo(6), "five decay steps plus the rounding residue's own tick");
            Assert.That(frame, Is.EqualTo(151), "each tick is 30 frames apart, and the first is immediate");
            Assert.That(lastDamage, Is.LessThan(0.001f), "the sixth tick is the residue, not real damage");
            Assert.That(state.Cut, Is.EqualTo(0f));
        }

        [Test]
        public void Tick_DamagesWithThePreDecayValue()
        {
            // The oracle damages with `sqrt(cut)` and THEN subtracts, so the last tick of a 0.4 wound
            // deals sqrt(0.4) — not sqrt(0.2) and not zero.
            UnitStatusData state = Wounds(0.4f, 0f);
            state.FramesSinceDamage = 0;

            UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = state });

            Assert.That(r.BleedDamage, Is.EqualTo(0.6324555f).Within(1e-4f), "sqrt(0.4)");
            Assert.That(r.State.Cut, Is.EqualTo(0.2f).Within(1e-4f));
        }

        // ── Stun ──────────────────────────────────────────────────────────────

        [Test]
        public void Tick_StunCountsDownAndEmitsEveryTenthFrame()
        {
            // Unit.as:3183-3199 — `--stun` then `if(stun % 10 == 0)`. Starting at 25 the sparks land on
            // the 5th, 15th and 25th frames (at 20, 10 and 0), which is also why a 1-frame stun still
            // emits once.
            UnitStatusData state = new UnitStatusData { Stun = 25 };
            int emits = 0;

            for (int frame = 1; frame <= 25; frame++)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state });
                state = r.State;

                if (r.StunTick)
                {
                    emits++;
                    Assert.That(frame, Is.EqualTo(5).Or.EqualTo(15).Or.EqualTo(25),
                        "the spark cadence is every tenth remaining frame");
                }
            }

            Assert.That(emits, Is.EqualTo(3));
            Assert.That(state.Stun, Is.EqualTo(0), "25 frames of stun are exactly 25 frames");
        }

        [Test]
        public void Tick_OneFrameStunStillEmits()
        {
            // The `% 10 == 0` test runs AFTER the decrement, so 1 → 0 and 0 % 10 == 0.
            UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = new UnitStatusData { Stun = 1 } });

            Assert.That(r.StunTick, Is.True);
            Assert.That(r.State.Stun, Is.EqualTo(0));
        }

        [Test]
        public void StunFramesFor_TruncatesTowardZero()
        {
            // `this.stun = param3.weap.dopDamage` assigns a Number to an int field.
            Assert.That(UnitStatusMath.StunFramesFor(4.8f), Is.EqualTo(4));
            Assert.That(UnitStatusMath.StunFramesFor(1.25f), Is.EqualTo(1));
            Assert.That(UnitStatusMath.StunFramesFor(30f), Is.EqualTo(30));
        }

        // ── Guards ────────────────────────────────────────────────────────────

        [Test]
        public void Guards_PoisonIgnoresMechanicalWhileCutAndStunDoNot()
        {
            // Unit.as:3794 / :3800 / :3810 — the asymmetry IS the rule.
            Assert.That(UnitStatusMath.CanReceivePoison(true), Is.True);
            Assert.That(UnitStatusMath.CanReceiveCut(true, isMechanical: true), Is.False);
            Assert.That(UnitStatusMath.CanReceiveCut(true, isMechanical: false), Is.True);
            Assert.That(UnitStatusMath.CanReceiveStun(isMechanical: true, isAlive: true), Is.False);
            Assert.That(UnitStatusMath.CanReceiveStun(isMechanical: false, isAlive: false), Is.False);
            Assert.That(UnitStatusMath.CanReceiveStun(isMechanical: false, isAlive: true), Is.True);
        }

        [Test]
        public void Guards_TheSusceptibilityThresholdIsTheCallers()
        {
            // `vulner[D_X] > 0.1` is `IEffectReceiver.IsSusceptibleTo`'s answer; the math only carries
            // it through. Pinned so a rewrite cannot start comparing vulnerability here as well, which
            // would apply the threshold twice with different constants.
            Assert.That(UnitStatusMath.CanReceivePoison(false), Is.False);
            Assert.That(UnitStatusMath.CanReceiveCut(false, isMechanical: false), Is.False);
        }

        [Test]
        public void Guards_TheElectricalArmRequiresAMachineAndTheWeaponArmRefusesOne()
        {
            // Unit.as:3751 vs :3810 — opposite class gates, deliberately. The electrical arm's first
            // argument is `opt.robot`, NOT the broader `mech || opt.robot` that the weapon-stun arm
            // refuses; a mech-only unit is not Robot-family in the data.
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isRobot: true, isAlive: true), Is.True);
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isRobot: false, isAlive: true), Is.False);
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isRobot: true, isAlive: false), Is.False);
            Assert.That(UnitStatusMath.CanReceiveStun(isMechanical: true, isAlive: true), Is.False);

            Assert.That(UnitStatusMath.IsElectrical(PFE.Data.Definitions.DamageType.Spark), Is.True);
            Assert.That(UnitStatusMath.IsElectrical(PFE.Data.Definitions.DamageType.EMP), Is.True);
            Assert.That(UnitStatusMath.IsElectrical(PFE.Data.Definitions.DamageType.Laser), Is.False);
        }

        [Test]
        public void RaiseStun_LiftsButNeverShortens()
        {
            // Unit.as:3755 — `if(this.stun < robotKZ) this.stun = robotKZ;`. A spark round must not
            // cancel a 300-frame stun from elsewhere.
            Assert.That(UnitStatusMath.RaiseStun(0, 75), Is.EqualTo(75));
            Assert.That(UnitStatusMath.RaiseStun(75, 75), Is.EqualTo(75));
            Assert.That(UnitStatusMath.RaiseStun(300, 75), Is.EqualTo(300), "raise-only");
        }

        // ── Accumulation and cures ────────────────────────────────────────────

        [Test]
        public void Accumulate_AddsWithoutACap()
        {
            // `this.cut += dopDamage` — no clamp at the top, so a wound of 400 is a legal state that
            // simply ticks for 20.
            Assert.That(UnitStatusMath.Accumulate(10f, 2.5f), Is.EqualTo(12.5f));
            Assert.That(UnitStatusMath.Accumulate(0f, 400f), Is.EqualTo(400f));
        }

        [Test]
        public void BatDiveBleed_DividesUnitDamageByThree_AndRequiresALandedHitOnANonInvulnerableTarget()
        {
            // UnitBat.as:285-288 — `if(attKorp(celUnit,2) && !celUnit.invulner) celUnit.cut += dam / 3;`.
            Assert.That(UnitStatusMath.BatDiveBleed(10f), Is.EqualTo(10f / 3f).Within(1e-5f));
            Assert.That(UnitStatusMath.BatDiveBleed(9f), Is.EqualTo(3f).Within(1e-5f));

            Assert.That(UnitStatusMath.BatDiveBleedApplies(true, false), Is.True);
            Assert.That(UnitStatusMath.BatDiveBleedApplies(true, true), Is.False);
            Assert.That(UnitStatusMath.BatDiveBleedApplies(false, false), Is.False);
        }

        [Test]
        public void BatDiveCut_TicksSqrtEveryThirtyFrames_AndDecaysByPointTwoToZero()
        {
            // Unit.as:3165-3173 — the accumulated `cut` ticks `sqrt(cut)` D_BLEED every 30 frames and
            // loses a flat 0.2 per tick, clamping at zero.
            UnitStatusData state = Wounds(UnitStatusMath.BatDiveBleed(9f), 0f); // 3.0
            Assert.That(state.Cut, Is.EqualTo(3f).Within(1e-4f));

            int hits = 0;
            float lastDamage = 0f;
            for (int frame = 1; frame <= 61; frame++)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state });
                state = r.State;
                if (r.BleedDamage > 0f)
                {
                    hits++;
                    lastDamage = r.BleedDamage;
                    Assert.That(frame, Is.EqualTo(hits == 1 ? 1 : 1 + 30 * (hits - 1)));
                }
            }

            Assert.That(hits, Is.EqualTo(3), "3.0 decays to 2.8, 2.6, 2.4 over three ticks inside 61 frames");
            Assert.That(lastDamage, Is.EqualTo(System.Math.Sqrt(2.6f)).Within(1e-3f));

            UnitStatusMath.TickResult clamp = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = Wounds(0.1f, 0f) });
            Assert.That(clamp.State.Cut, Is.EqualTo(0f), "a wound below critHeal clamps at zero");
            Assert.That(clamp.BleedDamage, Is.EqualTo(System.Math.Sqrt(0.1f)).Within(1e-4f));
        }

        [Test]
        public void CanApplyCut_RespectsMechanicalBloodlessAndVulnerabilityImmunity()
        {
            Assert.That(UnitStatusMath.CanApplyCut(susceptible: true, isMechanical: false, hasBlood: true), Is.True);
            Assert.That(UnitStatusMath.CanApplyCut(susceptible: false, isMechanical: false, hasBlood: true), Is.False);
            Assert.That(UnitStatusMath.CanApplyCut(susceptible: true, isMechanical: true, hasBlood: true), Is.False);
            Assert.That(UnitStatusMath.CanApplyCut(susceptible: true, isMechanical: false, hasBlood: false), Is.False,
                "bloodType == 0 leaves vulner[D_BLEED] = 0 in AS3 (Unit.as:1417-1420)");
        }

        [Test]
        public void HealCut_FloorsAtZero()
        {
            // UnitPlayer.as:3180-3186 — `cut -= param1; if(cut < 0) cut = 0;`
            Assert.That(UnitStatusMath.HealCut(5f, 2f), Is.EqualTo(3f));
            Assert.That(UnitStatusMath.HealCut(1f, 2f), Is.EqualTo(0f));

            // A NEGATIVE amount subtracts a negative, i.e. it ADDS — and the clamp does not catch it,
            // because the result is positive. AS3 has no sign branch on the cut arm at all, unlike
            // poison's; the value simply goes up.
            Assert.That(UnitStatusMath.HealCut(1f, -5f), Is.EqualTo(6f),
                "a negative amount is a wound dose, not a cure — and nothing clamps it");
        }

        [Test]
        public void HealPoison_ClampsOnlyForAPositiveAmount()
        {
            // UnitPlayer.as:3188-3201 — the two arms differ: a positive amount subtracts and floors, a
            // non-positive one subtracts WITHOUT flooring, i.e. it adds poison.
            Assert.That(UnitStatusMath.HealPoison(5f, 2f), Is.EqualTo(3f));
            Assert.That(UnitStatusMath.HealPoison(1f, 2f), Is.EqualTo(0f));
            Assert.That(UnitStatusMath.HealPoison(1f, -3f), Is.EqualTo(4f),
                "a non-positive amount is a poison dose, not a cure");
        }

        [Test]
        public void Idle_IsTheFastPathTheControllerUses()
        {
            Assert.That(UnitStatusData.Default.IsIdle, Is.True);
            Assert.That(new UnitStatusData { Stun = 1 }.IsIdle, Is.False,
                "a stunned unit with no wounds is not idle — it still has sparks to emit");
            Assert.That(Wounds(0f, 0.1f).HasWound, Is.True);
        }

        // ── The water arm — Unit.as:3160-3187 ────────────────────────────────
        //
        // The gate's third term, `inWater && loc.wdam > 0`. It shares `t_hp` with the two wounds and
        // it is the only arm of the three that is not a stored counter: both halves are live reads
        // (this body's submersion, this room's hazard), which is why they travel in `TickInput`.

        private static UnitStatusMath.TickInput Wet(float waterDamage, float cut = 0f, float poison = 0f)
            => new UnitStatusMath.TickInput
            {
                State = Wounds(cut, poison),
                InWater = true,
                WaterDamage = waterDamage,
            };

        [Test]
        public void Water_AloneDamagesOnTheFrameItStarts()
        {
            // `t_hp` starts at 0, so the very first submerged frame takes the whole `wdam`. A port that
            // treated the hazard as "damage per frame" would deal 30 a frame; a port that gave water
            // its own one-second delay would make lava survivable for a second longer than the oracle.
            UnitStatusMath.TickResult r = UnitStatusMath.Tick(Wet(30f));

            Assert.That(r.WaterDamage, Is.EqualTo(30f), "the whole wdam, undivided");
            Assert.That(r.State.FramesSinceDamage, Is.EqualTo(29),
                "t_hp is set to 30 and decremented in the same frame");
            Assert.That(r.BleedDamage, Is.EqualTo(0f));
            Assert.That(r.PoisonDamage, Is.EqualTo(0f));
            Assert.That(r.State.Cut, Is.EqualTo(0f), "water neither wounds nor heals");
            Assert.That(r.State.Poison, Is.EqualTo(0f));
        }

        [Test]
        public void Water_FiresOnTheSameThirtiethFrameCadenceAsTheWounds()
        {
            // 30 damage a second, not 30 damage a tick: over 61 frames there are exactly three hits,
            // on frames 1, 31 and 61.
            UnitStatusData state = UnitStatusData.Default;
            int hits = 0;

            for (int frame = 1; frame <= 61; frame++)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state, InWater = true, WaterDamage = 30f });
                state = r.State;

                if (r.WaterDamage > 0f)
                {
                    hits++;
                    Assert.That(frame, Is.EqualTo(1 + 30 * (hits - 1)),
                        "the hazard cadence is the wound cadence — 30 frames, first hit immediate");
                }
            }

            Assert.That(hits, Is.EqualTo(3));
        }

        [Test]
        public void Water_NeedsBothHalvesOfThePredicate()
        {
            // The two halves are separate inputs and each one alone must silence the arm. Dry floor in
            // a room that authors wdam: no damage. Submerged in a room that authors none: no damage.
            UnitStatusMath.TickResult dry = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = UnitStatusData.Default, InWater = false, WaterDamage = 30f });
            Assert.That(dry.WaterDamage, Is.EqualTo(0f), "a dry unit takes no hazard");
            Assert.That(dry.State.FramesSinceDamage, Is.EqualTo(0),
                "and the gate was never entered, so t_hp did not start");

            UnitStatusMath.TickResult plain = UnitStatusMath.Tick(Wet(0f));
            Assert.That(plain.WaterDamage, Is.EqualTo(0f), "plain water in a harmless room deals nothing");

            // The arm re-tests its own predicate rather than trusting the gate (`:3184`). A bleeding
            // unit on dry ground opens the gate through `HasWound`, so an arm that reused the gate's
            // answer would apply the room's hazard to somebody standing on the floor beside the lava.
            UnitStatusMath.TickResult bleeding = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = Wounds(4f, 0f), InWater = false, WaterDamage = 30f });
            Assert.That(bleeding.BleedDamage, Is.EqualTo(2f).Within(1e-4f), "the wound still ticks");
            Assert.That(bleeding.WaterDamage, Is.EqualTo(0f),
                "a bleeding unit on dry ground takes no hazard — the arm re-tests, it does not reuse the gate");

            Assert.That(UnitStatusMath.WaterApplies(true, 0f), Is.False, "wdam 0 is the boundary, and it is not damaging");
            Assert.That(UnitStatusMath.WaterApplies(true, 0.001f), Is.True, "anything above it is");
            Assert.That(UnitStatusMath.WaterApplies(false, 30f), Is.False);
            Assert.That(UnitStatusMath.WaterApplies(true, 30f), Is.True);
        }

        [Test]
        public void Water_AndAWoundShareTheOneCountdown()
        {
            // The point of one `t_hp`: a bleeding unit standing in lava takes both hits on the same
            // frame. Giving the hazard its own timer would double the damage of exactly the units a
            // challenge room is trying to kill.
            UnitStatusMath.TickResult r = UnitStatusMath.Tick(Wet(30f, cut: 9f));

            Assert.That(r.BleedDamage, Is.EqualTo(3f).Within(1e-4f), "sqrt(9)");
            Assert.That(r.WaterDamage, Is.EqualTo(30f));
            Assert.That(r.State.Cut, Is.EqualTo(8.8f).Within(1e-4f), "the wound decays by its own flat step");
        }

        [Test]
        public void Water_KeepsFiringAfterTheWoundHasHealed()
        {
            // The gate is an `||`, so a wound that decays to zero must not switch the hazard off. This
            // is the defect a port that keyed the whole block on `HasWound` would have: the player
            // bleeds out in the lava, stops bleeding, and the lava politely stops hurting.
            UnitStatusData state = Wounds(0.2f, 0f);

            UnitStatusMath.TickResult first = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = state, InWater = true, WaterDamage = 30f });
            state = first.State;
            Assert.That(state.Cut, Is.EqualTo(0f), "the wound is gone after one tick");
            Assert.That(first.WaterDamage, Is.EqualTo(30f));

            for (int frame = 2; frame <= 31; frame++)
            {
                UnitStatusMath.TickResult r = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state, InWater = true, WaterDamage = 30f });
                state = r.State;

                if (frame < 31)
                {
                    Assert.That(r.WaterDamage, Is.EqualTo(0f), $"frame {frame} is inside the cadence");
                }
                else
                {
                    Assert.That(r.WaterDamage, Is.EqualTo(30f), "and the hazard fires again with no wound present");
                }
            }
        }

        [Test]
        public void Water_LeavingTheWaterSilencesItOnTheNextFrame()
        {
            // Both halves are live reads, so stepping out of the lava stops the damage immediately —
            // not on the next cadence tick, which is what a stored `wasInWater` flag would do.
            UnitStatusMath.TickResult wet = UnitStatusMath.Tick(Wet(30f));
            UnitStatusData state = wet.State;
            Assert.That(wet.WaterDamage, Is.EqualTo(30f));

            UnitStatusMath.TickResult outOfIt = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = state, InWater = false, WaterDamage = 30f });

            Assert.That(outOfIt.WaterDamage, Is.EqualTo(0f), "out of the water, no hazard");
            Assert.That(outOfIt.State.FramesSinceDamage, Is.EqualTo(28),
                "the countdown keeps running while dry — the oracle decrements t_hp outside the gate");
        }

        [Test]
        public void Water_ReEnteringRestartsTheCountdownOnlyWhenItIsDue()
        {
            // Stepping out and back in must not refund a hit. `t_hp` is the room's and the body's
            // shared clock, not the submersion's, so the second entry waits for the remainder.
            UnitStatusData state = UnitStatusMath.Tick(Wet(30f)).State;   // t_hp = 29
            state = UnitStatusMath.Tick(new UnitStatusMath.TickInput { State = state }).State;   // dry → 28

            UnitStatusMath.TickResult back = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = state, InWater = true, WaterDamage = 30f });

            Assert.That(back.WaterDamage, Is.EqualTo(0f), "a re-entry is not a free hit");
            Assert.That(back.State.FramesSinceDamage, Is.EqualTo(27));
        }

        [Test]
        public void Water_AWoundLandingMidCadenceInheritsTheHazardsClock()
        {
            // The shared countdown is observable in the other direction too: a unit that has been in
            // water for ten frames is ten frames into a cycle, so a wound applied now does not tick
            // until that cycle finishes. This is the oracle's behaviour and it is why `t_hp` is one
            // field — a per-counter timer would tick the new wound immediately.
            UnitStatusData state = UnitStatusData.Default;
            for (int frame = 1; frame <= 10; frame++)
            {
                state = UnitStatusMath.Tick(
                    new UnitStatusMath.TickInput { State = state, InWater = true, WaterDamage = 30f }).State;
            }

            Assert.That(state.FramesSinceDamage, Is.EqualTo(20), "ten frames into the cycle");

            UnitStatusMath.TickResult landed = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput { State = new UnitStatusData { Cut = 4f, FramesSinceDamage = 20 } });

            Assert.That(landed.BleedDamage, Is.EqualTo(0f), "the new wound waits out the hazard's remainder");
            Assert.That(landed.State.FramesSinceDamage, Is.EqualTo(19));
        }

        [Test]
        public void CoolDown_RunsOutsideTheGateAndClampsAtZero()
        {
            // `if(this.t_hp > 0) --this.t_hp;` at :3206-3209 sits at the same level as the gate, not
            // inside it. The port's early-out must therefore still decrement, or a wound applied after
            // a healed one waits out a stale remainder.
            Assert.That(UnitStatusMath.CoolDown(29), Is.EqualTo(28));
            Assert.That(UnitStatusMath.CoolDown(1), Is.EqualTo(0));
            Assert.That(UnitStatusMath.CoolDown(0), Is.EqualTo(0), "clamped, so 0 is the `ready` answer");
        }

        [Test]
        public void WaterDamageType_IsTheOraclesOwnNumbering()
        {
            // `loc.wtipdam` is an int in the D_* sequence (Unit.as:28-70), so the conversion is a cast
            // — but the values are pinned because the room default (7, D_VENOM) looks like a typo and
            // every damaging room in the game authors 19 (D_PINK).
            //
            // `RoomEnvironment` is deliberately NOT referenced here: this fixture is linked by source
            // into an assembly-free harness so a mid-flight `PFE.View` cannot read as "the rule is
            // broken". The room field's own default is tied to the value 7 by
            // `UnitStatusWiringLintTests.Water_TheRoomDefaultTypeIsTheVenomSlot`.
            Assert.That(UnitStatusMath.WaterDamageType(19), Is.EqualTo(PFE.Data.Definitions.DamageType.Pink));
            Assert.That(UnitStatusMath.WaterDamageType(10), Is.EqualTo(PFE.Data.Definitions.DamageType.Acid));
            Assert.That(UnitStatusMath.WaterDamageType(7), Is.EqualTo(PFE.Data.Definitions.DamageType.Venom),
                "the room default is 7, i.e. D_VENOM");
            Assert.That(UnitStatusMath.WaterDamageType(0), Is.EqualTo(PFE.Data.Definitions.DamageType.PhysicalBullet));
        }

    }
}
