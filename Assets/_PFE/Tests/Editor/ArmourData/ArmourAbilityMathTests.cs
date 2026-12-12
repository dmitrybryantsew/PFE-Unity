using NUnit.Framework;
using PFE.Entities.Units;
using PFE.Sim.Combat;

namespace PFE.Tests.Editor.ArmourData
{
    /// <summary>
    /// Pins <see cref="ArmourAbilityMath"/> — the pool/flag machine behind AS3's <c>keyArmor</c>
    /// (<c>unit/UnitPlayer.as:3873-3896</c>, <c>:1423-1445</c>).
    ///
    /// <para><b>Why this needs its own fixture.</b> Exactly one armour row in the shipped data has an
    /// ability (<c>astealth</c> → <c>stealth_armor</c>, 1000/100/1/1), so the code path runs for one
    /// item and every boundary in it is a silent one: the activation test is a <b>strict</b> <c>&lt;</c>,
    /// and the drain is checked <i>before</i> it is subtracted, so the effect outlives the pool by one
    /// tick. Both are the kind of off-by-one that produces "the cloak lasts one tick too long" — a
    /// symptom nobody reports and no other test would notice.</para>
    ///
    /// <para>Everything here is a pure function of numbers, so the fixture runs offline.</para>
    /// </summary>
    public class ArmourAbilityMathTests
    {
        /// <summary>astealth's own row, at level 0.</summary>
        private static ArmourState Astealth() => ArmourState.FromItem(
            integrity: 8000f,
            maxIntegrity: 8000f,
            physicalRating: 12f,
            energyRating: 12f,
            reliability: 1f,
            ability: "stealth_armor",
            manaCapacity: 1000f,
            activateCost: 100f,
            upkeepCost: 1f,
            restoreRate: 1f);

        private static ArmourState Plate() => ArmourState.FromItem(
            integrity: 100f, maxIntegrity: 100f, physicalRating: 4f, energyRating: 8f, reliability: 0.9f);

        // ── HasAbility: the gate that decides whether any of this runs ───────────────────────────

        [Test]
        public void AnArmourWithNoAbilityIdHasNoAbility()
        {
            Assert.IsFalse(Plate().HasAbility, "34 of the 35 rows are here.");
        }

        [Test]
        public void AnAbilityIdWithNoPoolHasNoAbility()
        {
            // Armor.as's own gate is `maxmana > 0` (UnitPlayer.as:1424). A row that names an effect but
            // no pool would otherwise toggle an effect it could never pay for.
            ArmourState state = ArmourState.FromItem(
                integrity: 100f, maxIntegrity: 100f, physicalRating: 1f, energyRating: 1f,
                reliability: 1f, ability: "stealth_armor", manaCapacity: 0f);

            Assert.IsFalse(state.HasAbility);
        }

        [Test]
        public void TheShippedAbilityRowIsUsable()
        {
            Assert.IsTrue(Astealth().HasAbility);
        }

        // ── CanActivate: the strict comparison ───────────────────────────────────────────────────

        [Test]
        public void ActivationRequiresStrictlyMoreManaThanItCosts()
        {
            // `if(this.currentArmor.dmana_act < this.currentArmor.mana)` — UnitPlayer.as:3881.
            ArmourState armour = Astealth();

            Assert.IsTrue(ArmourAbilityMath.CanActivate(armour, 101f));
            Assert.IsFalse(ArmourAbilityMath.CanActivate(armour, 100f),
                "At EXACTLY the cost the oracle refuses. `<=` is the natural tidy-up and it is wrong.");
            Assert.IsFalse(ArmourAbilityMath.CanActivate(armour, 99f));
        }

        [Test]
        public void AnEmptyPoolCannotActivate()
        {
            // The state a freshly equipped suit starts in (UnitPlayer.as:3812 zeroes `mana`), so the
            // first press after equipping is always a no-op — it has to charge first.
            Assert.IsFalse(ArmourAbilityMath.CanActivate(Astealth(), 0f));
        }

        // ── Toggle ───────────────────────────────────────────────────────────────────────────────

        [Test]
        public void TogglingOnSpendsTheActivationCost()
        {
            ArmourAbilityState next = ArmourAbilityMath.Toggle(
                Astealth(), new ArmourAbilityState { Mana = 500f, Active = false }, out bool? applied);

            Assert.AreEqual(true, applied);
            Assert.IsTrue(next.Active);
            Assert.AreEqual(400f, next.Mana, 1e-4f);
        }

        [Test]
        public void TogglingOnWithTooLittleManaChangesNothing()
        {
            var before = new ArmourAbilityState { Mana = 100f, Active = false };
            ArmourAbilityState after = ArmourAbilityMath.Toggle(Astealth(), before, out bool? applied);

            Assert.IsNull(applied, "The oracle's `if` simply does nothing — a no-op, not a failed attempt.");
            Assert.AreEqual(100f, after.Mana, 1e-4f);
            Assert.IsFalse(after.Active);
        }

        [Test]
        public void TogglingOffIsFreeAndImmediate()
        {
            ArmourAbilityState next = ArmourAbilityMath.Toggle(
                Astealth(), new ArmourAbilityState { Mana = 400f, Active = true }, out bool? applied);

            Assert.AreEqual(false, applied);
            Assert.IsFalse(next.Active);
            Assert.AreEqual(400f, next.Mana, 1e-4f, "Switching OFF costs nothing (UnitPlayer.as:3893-3896).");
        }

        [Test]
        public void TogglingWithNoAbilityReportsNoChange()
        {
            ArmourAbilityState next = ArmourAbilityMath.Toggle(
                Plate(), new ArmourAbilityState { Mana = 500f, Active = false }, out bool? applied);

            Assert.IsNull(applied);
            Assert.AreEqual(500f, next.Mana, 1e-4f);
        }

        // ── Tick: drain, the one-tick tail, and restore ──────────────────────────────────────────

        [Test]
        public void ActiveDrainsUpkeep()
        {
            ArmourAbilityState next = ArmourAbilityMath.Tick(
                Astealth(), new ArmourAbilityState { Mana = 400f, Active = true }, out bool ended);

            Assert.IsFalse(ended);
            Assert.IsTrue(next.Active);
            Assert.AreEqual(399f, next.Mana, 1e-4f);
        }

        [Test]
        public void ActiveNeverRestores()
        {
            // The two arms are an `if / else if` in the oracle, so an active pool is drained and never
            // restored even when it is below capacity — a `+restore - upkeep` net would be the same
            // number here (1 and 1) and different the moment the two rates diverge.
            ArmourAbilityState next = ArmourAbilityMath.Tick(
                Astealth(), new ArmourAbilityState { Mana = 500f, Active = true }, out _);

            Assert.AreEqual(499f, next.Mana, 1e-4f);
        }

        [Test]
        public void TheEffectOutlivesThePoolByExactlyOneTick()
        {
            // AS3 tests `mana > 0` BEFORE subtracting, so a pool at exactly `dmana_use` drains to zero
            // and the effect only drops on the NEXT tick. This is the whole reason `ended` is a separate
            // output instead of being folded into "mana reached 0".
            ArmourAbilityState atOne = ArmourAbilityMath.Tick(
                Astealth(), new ArmourAbilityState { Mana = 1f, Active = true }, out bool endedNow);

            Assert.IsFalse(endedNow, "The tick that empties the pool does not end the effect.");
            Assert.IsTrue(atOne.Active);
            Assert.AreEqual(0f, atOne.Mana, 1e-4f);

            ArmourAbilityState atZero = ArmourAbilityMath.Tick(Astealth(), atOne, out bool endedNext);

            Assert.IsTrue(endedNext, "The tick AFTER the pool empties is the one that drops it.");
            Assert.IsFalse(atZero.Active);
        }

        [Test]
        public void IdleRestoresTowardCapacityAndStops()
        {
            ArmourAbilityState next = ArmourAbilityMath.Tick(
                Astealth(), new ArmourAbilityState { Mana = 998f, Active = false }, out bool ended);

            Assert.IsFalse(ended);
            Assert.AreEqual(999f, next.Mana, 1e-4f);

            ArmourAbilityState full = ArmourAbilityMath.Tick(Astealth(), next, out _);
            Assert.AreEqual(1000f, full.Mana, 1e-4f);

            ArmourAbilityState over = ArmourAbilityMath.Tick(Astealth(), full, out _);
            Assert.AreEqual(1000f, over.Mana, 1e-4f, "Restore stops AT the capacity, never past it.");
        }

        [Test]
        public void TickOnAnArmourWithNoAbilityIsInert()
        {
            var before = new ArmourAbilityState { Mana = 0f, Active = true };
            ArmourAbilityState after = ArmourAbilityMath.Tick(Plate(), before, out bool ended);

            Assert.IsFalse(ended);
            Assert.IsTrue(after.Active, "Nothing to spend and nothing to end — the caller's flag is not ours to clear.");
        }

        // ── ArmourState's own stealth fields ────────────────────────────────────────────────────

        [Test]
        public void TheProjectionCarriesSneakAndTheAwarenessFlag()
        {
            // These travel with the projection because `Pers.armorParameters` — the consumer — has no
            // handle on the item. Dropping either makes the whole armour stealth channel inert with no
            // error: `visiMult` stays 1 and the awareness meter never appears.
            ArmourState state = ArmourState.FromItem(
                integrity: 100f, maxIntegrity: 100f, physicalRating: 1f, energyRating: 1f,
                reliability: 1f, sneak: 0.3f, showObsInd: true);

            Assert.AreEqual(0.3f, state.sneak, 1e-4f);
            Assert.IsTrue(state.showObsInd);
        }

        [Test]
        public void ANegativeSneakIsClampedToNeutralNotInverted()
        {
            // `visiMult *= 1 - sneak` with a negative sneak would MULTIPLY visibility UP, i.e. make the
            // plate a beacon. Nothing authors one; the clamp means a typo cannot invert the mechanic.
            ArmourState state = ArmourState.FromItem(
                integrity: 100f, maxIntegrity: 100f, physicalRating: 1f, energyRating: 1f,
                reliability: 1f, sneak: -0.5f);

            Assert.AreEqual(0f, state.sneak, 1e-4f);
        }

        [Test]
        public void AUnitPoolCarriesNoStealthAtAll()
        {
            // An NPC has no plate to hide behind, and AS3's `armorParameters` is a `Pers` method — the
            // player's. A pool projection that carried sneak would make every raider concealable.
            ArmourState pool = ArmourState.FromUnitPool(
                integrity: 60f, maxIntegrity: 60f, physicalRating: 3f, energyRating: 3f, reliability: 0.75f);

            Assert.AreEqual(0f, pool.sneak, 1e-4f);
            Assert.IsFalse(pool.showObsInd);
            Assert.IsFalse(pool.HasAbility);
        }
    }
}
