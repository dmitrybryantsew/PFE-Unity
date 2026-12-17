using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.Editor.RPG
{
    /// <summary>
    /// <see cref="CarryWeightRules"/> — AS3 <c>Pers.invMassParam()</c> (<c>Pers.as:2077-2150</c>).
    ///
    /// <para><b>Why this fixture exists at all.</b> Before it, the port had no <c>invMassParam</c>:
    /// 63 of the 84 perk assets carry a <c>maxm*</c> row and nothing read one
    /// (<c>docs/RPG_Perk_Wiring_Assessment_2026-10-05.md</c>). The decision is pure arithmetic, so it
    /// is provable offline; the six fields it writes are consumed by code that needs a
    /// <c>GameObject</c> and cannot run here, and those call sites are pinned by
    /// <c>CarryWeightWiringLintTests</c> instead.</para>
    ///
    /// <para><b>Every assertion pins the ORACLE's number, not the constant.</b> A test written as
    /// <c>Assert.AreEqual(CarryWeightRules.OneStepMaxSpeed, outcome.MaxSpeed)</c> moves with the
    /// mutant and can never fail; the literals 7 / 3.5 / 0 / 0.7 / 0.5 / 0.1 / 100 appear below on
    /// purpose, and <see cref="Constants_AreTheOraclesNumbers"/> pins them a second time so that a
    /// "fix" to a constant has to argue with a test that names it.</para>
    /// </summary>
    [TestFixture]
    public class CarryWeightRulesTests
    {
        /// <summary>The oracle's default caps (<c>Pers.as:868-870</c>: <c>maxmW 7</c>,
        /// <c>maxmM 3</c>, <c>maxm1 40</c>, <c>maxm2 1000</c>, <c>maxm3 500</c>).</summary>
        private const float MaxWeapon = 7f;
        private const float MaxAmmo = 1000f;
        private const float MaxStuff = 500f;
        private const float MaxMagic = 3f;

        private static CarryWeightRules.Input In(
            float weaponMass = 0f,
            float ammoMass = 0f,
            float stuffMass = 0f,
            float magicMass = 0f,
            bool hardInventory = true,
            bool penaltiesApply = true,
            bool alicorn = false)
        {
            return new CarryWeightRules.Input(
                hardInventory,
                penaltiesApply,
                alicorn,
                weaponMass, MaxWeapon,
                ammoMass, MaxAmmo,
                stuffMass, MaxStuff,
                magicMass, MaxMagic);
        }

        [Test]
        public void Constants_AreTheOraclesNumbers()
        {
            Assert.AreEqual(100f, CarryWeightRules.UnpenalisedMaxSpeed, 1e-6f);
            Assert.AreEqual(7f, CarryWeightRules.OneStepMaxSpeed, 1e-6f);
            Assert.AreEqual(3.5f, CarryWeightRules.TwoStepMaxSpeed, 1e-6f);
            Assert.AreEqual(0f, CarryWeightRules.OverloadedMaxSpeed, 1e-6f);
            Assert.AreEqual(0.7f, CarryWeightRules.OneStepAccelMult, 1e-6f);
            Assert.AreEqual(0.5f, CarryWeightRules.TwoStepAccelMult, 1e-6f);
            Assert.AreEqual(0.1f, CarryWeightRules.OverloadedAccelMult, 1e-6f);
            Assert.AreEqual(0.5f, CarryWeightRules.TwoStepJumpMult, 1e-6f);
            Assert.AreEqual(0f, CarryWeightRules.OverloadedJumpMult, 1e-6f);
            Assert.AreEqual(2f, CarryWeightRules.WeaponOverageStep, 1e-6f);
            Assert.AreEqual(1.2f, CarryWeightRules.BulkOverageRatio, 1e-6f);
            Assert.AreEqual(0.25f, CarryWeightRules.ManaResPenaltyPerUnit, 1e-6f);
        }

        [Test]
        public void EmptyBag_IsNoPenalty()
        {
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In());

            Assert.AreEqual(0, o.SpeedShtr);
            Assert.AreEqual(100f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(1f, o.AccelMult, 1e-6f);
            Assert.AreEqual(1f, o.JumpMult, 1e-6f);
            Assert.AreEqual(1f, o.ManaResMult, 1e-6f);
            Assert.IsFalse(o.NoStairs);
            Assert.IsFalse(o.Overloaded);
        }

        [Test]
        public void HardInventoryOff_ReturnsTheDefaultsEvenWhenCrushed()
        {
            // Pers.as:2087-2090 — the early return is above EVERY penalty, the mana arm included.
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(
                weaponMass: 500f, ammoMass: 99999f, stuffMass: 99999f, magicMass: 500f,
                hardInventory: false));

            Assert.AreEqual(0, o.SpeedShtr, "speedShtr is not even counted when the limits are off.");
            Assert.AreEqual(100f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(1f, o.AccelMult, 1e-6f);
            Assert.AreEqual(1f, o.JumpMult, 1e-6f);
            Assert.AreEqual(1f, o.ManaResMult, 1e-6f);
            Assert.IsFalse(o.NoStairs);
        }

        // ── weapons: absolute steps of 2 over maxmW (Pers.as:2090-2102) ──────────────────────────

        [Test]
        public void WeaponMass_AtTheCap_CostsNothing()
        {
            // Strict `>`: exactly maxmW is still legal. A `>=` here would make the first point of a
            // carry perk worthless.
            Assert.AreEqual(0, CarryWeightRules.Evaluate(In(weaponMass: 7f)).SpeedShtr);
        }

        [Test]
        public void WeaponMass_OneOunceOver_CostsOneStep()
        {
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(weaponMass: 7.1f));
            Assert.AreEqual(1, o.SpeedShtr);
            Assert.AreEqual(7f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(0.7f, o.AccelMult, 1e-6f);
            Assert.AreEqual(1f, o.JumpMult, 1e-6f, "one step leaves the jump alone (Pers.as:2135-2139).");
        }

        [Test]
        public void WeaponMass_ExactlyTwoOver_IsStillOneStep()
        {
            // `massW > maxmW + 2` is exclusive, so maxmW + 2 is only the FIRST threshold's overage.
            Assert.AreEqual(1, CarryWeightRules.Evaluate(In(weaponMass: 9f)).SpeedShtr);
        }

        [Test]
        public void WeaponMass_JustOverTwo_CostsTwoSteps()
        {
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(weaponMass: 9.1f));
            Assert.AreEqual(2, o.SpeedShtr);
            Assert.AreEqual(3.5f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(0.5f, o.AccelMult, 1e-6f);
            Assert.AreEqual(0.5f, o.JumpMult, 1e-6f);
        }

        [Test]
        public void WeaponMass_JustOverFour_CostsThreeSteps_AndOverloads()
        {
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(weaponMass: 11.1f));
            Assert.AreEqual(3, o.SpeedShtr);
            Assert.AreEqual(0f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(0.1f, o.AccelMult, 1e-6f);
            Assert.AreEqual(0f, o.JumpMult, 1e-6f);
            Assert.IsTrue(o.NoStairs);
            Assert.IsTrue(o.Overloaded);
        }

        // ── ammo and stuff: 100 % and 120 % of the cap (Pers.as:2104-2118) ──────────────────────

        [Test]
        public void AmmoMass_AtTheCap_CostsNothing_JustOverCostsOne()
        {
            Assert.AreEqual(0, CarryWeightRules.Evaluate(In(ammoMass: 1000f)).SpeedShtr);
            Assert.AreEqual(1, CarryWeightRules.Evaluate(In(ammoMass: 1000.1f)).SpeedShtr);
        }

        [Test]
        public void AmmoMass_AtOnePointTwo_IsStillOneStep()
        {
            // `mass[2] > maxm2 * 1.2` is exclusive too.
            Assert.AreEqual(1, CarryWeightRules.Evaluate(In(ammoMass: 1200f)).SpeedShtr);
        }

        [Test]
        public void AmmoMass_OverOnePointTwo_CostsTwoSteps()
        {
            Assert.AreEqual(2, CarryWeightRules.Evaluate(In(ammoMass: 1200.5f)).SpeedShtr);
        }

        [Test]
        public void StuffMass_UsesTheSameTwoSteps()
        {
            Assert.AreEqual(0, CarryWeightRules.Evaluate(In(stuffMass: 500f)).SpeedShtr);
            Assert.AreEqual(1, CarryWeightRules.Evaluate(In(stuffMass: 500.1f)).SpeedShtr);
            Assert.AreEqual(1, CarryWeightRules.Evaluate(In(stuffMass: 600f)).SpeedShtr);
            Assert.AreEqual(2, CarryWeightRules.Evaluate(In(stuffMass: 600.5f)).SpeedShtr);
        }

        [Test]
        public void Buckets_Accumulate()
        {
            // 3 weapon steps + 2 ammo + 2 stuff = 7. The oracle never clamps speedShtr, it only
            // collapses `>= 3` into one tier — the Pip-Boy prints the raw count (PipPageInfo.as:405).
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(
                weaponMass: 11.1f, ammoMass: 1200.5f, stuffMass: 600.5f));
            Assert.AreEqual(7, o.SpeedShtr);
            Assert.AreEqual(0f, o.MaxSpeed, 1e-6f);
        }

        // ── the location gate (Pers.as:2120) ─────────────────────────────────────────────────────

        [Test]
        public void InABase_TheCountIsStillMade_ButTheSpeedsAreNotTouched()
        {
            // AS3: `if(World.w.loc && !loc.base && !loc.train && !World.w.alicorn)` wraps the tiers
            // only. The Pip-Boy still prints "overloaded" and the travel ladder still refuses a land
            // (Game.as:431), so suppressing the COUNT as well would be a different game.
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(weaponMass: 11.1f, penaltiesApply: false));

            Assert.AreEqual(3, o.SpeedShtr);
            Assert.AreEqual(100f, o.MaxSpeed, 1e-6f);
            Assert.AreEqual(1f, o.AccelMult, 1e-6f);
            Assert.AreEqual(1f, o.JumpMult, 1e-6f);
            Assert.IsFalse(o.NoStairs);
            Assert.IsFalse(o.Overloaded, "the overMass notice belongs to the tier branch, which did not run.");
        }

        [Test]
        public void InAlicornForm_TheCountIsStillMade_ButTheSpeedsAreNotTouched()
        {
            // AS3 Pers.as:2120 — `if(World.w.loc && !loc.base && !loc.train && !World.w.alicorn)`.
            // Enabling Alicorn Armor adds 5 built-in weapons to the bag; without this exemption
            // a single overload step drops maxSpeed to 7, clamping both walkSpeed (4 * 1.8 = 7.2)
            // and runSpeed (14.4) to 7 so Shift plays the run animation with zero speed boost.
            CarryWeightRules.Outcome oneStep = CarryWeightRules.Evaluate(In(weaponMass: 8f, alicorn: true));
            Assert.AreEqual(1, oneStep.SpeedShtr);
            Assert.AreEqual(100f, oneStep.MaxSpeed, 1e-6f);
            Assert.AreEqual(1f, oneStep.AccelMult, 1e-6f);
            Assert.AreEqual(1f, oneStep.JumpMult, 1e-6f);
            Assert.IsFalse(oneStep.NoStairs);
            Assert.IsFalse(oneStep.Overloaded);

            CarryWeightRules.Outcome threeStep = CarryWeightRules.Evaluate(In(weaponMass: 11.1f, alicorn: true));
            Assert.AreEqual(3, threeStep.SpeedShtr);
            Assert.AreEqual(100f, threeStep.MaxSpeed, 1e-6f);
            Assert.AreEqual(1f, threeStep.AccelMult, 1e-6f);
            Assert.AreEqual(1f, threeStep.JumpMult, 1e-6f);
            Assert.IsFalse(threeStep.NoStairs);
            Assert.IsFalse(threeStep.Overloaded);
        }

        // ── magic mass (Pers.as:2141-2147) ───────────────────────────────────────────────────────

        [Test]
        public void MagicMass_AtTheCap_KeepsFullRegeneration()
        {
            Assert.AreEqual(1f, CarryWeightRules.Evaluate(In(magicMass: 3f)).ManaResMult, 1e-6f);
        }

        [Test]
        public void MagicMass_EachPointOverCostsAQuarter()
        {
            Assert.AreEqual(0.75f, CarryWeightRules.Evaluate(In(magicMass: 4f)).ManaResMult, 1e-6f);
            Assert.AreEqual(0.5f, CarryWeightRules.Evaluate(In(magicMass: 5f)).ManaResMult, 1e-6f);
        }

        [Test]
        public void MagicMass_FloorsAtZero()
        {
            // 3 + 10 over → 1 - 2.5 = -1.5, clamped to 0 (Pers.as:2147-2150). Without the clamp the
            // regen term would run backwards and DRAIN mana.
            Assert.AreEqual(0f, CarryWeightRules.Evaluate(In(magicMass: 13f)).ManaResMult, 1e-6f);
        }

        [Test]
        public void MagicMass_IsIgnoredForAnAlicorn()
        {
            Assert.AreEqual(1f, CarryWeightRules.Evaluate(In(magicMass: 13f, alicorn: true)).ManaResMult, 1e-6f);
        }

        [Test]
        public void MagicMass_PenaltyAppliesInsideABase()
        {
            // The mana arm sits BELOW the location gate, so unlike the speed tiers it still bites.
            CarryWeightRules.Outcome o = CarryWeightRules.Evaluate(In(magicMass: 5f, penaltiesApply: false));
            Assert.AreEqual(0.5f, o.ManaResMult, 1e-6f);
        }

        [Test]
        public void MagicMass_DoesNotCountTowardsSpeedShtr()
        {
            // massM is not one of the three buckets; only weapons, ammo and stuff are.
            Assert.AreEqual(0, CarryWeightRules.Evaluate(In(magicMass: 50f)).SpeedShtr);
        }
    }
}
