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
            // Unit.as:3751 vs :3810 — opposite class gates, deliberately.
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isMechanical: true, isAlive: true), Is.True);
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isMechanical: false, isAlive: true), Is.False);
            Assert.That(UnitStatusMath.CanReceiveElectricalStun(isMechanical: true, isAlive: false), Is.False);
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
    }
}
