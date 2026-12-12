using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.RPG
{
    /// <summary>
    /// Source lints for the carry-weight chain: <c>Pers.invMassParam()</c> is computed, stored, and
    /// then actually <b>read</b> by the movement layer and the Pip-Boy.
    ///
    /// <para><b>Why a lint and not a behavioural test.</b> Every reader in this chain needs a
    /// <c>GameObject</c>, a room and a motor — <c>PlayerLocomotionController</c> is a
    /// <c>MonoBehaviour</c> that throws <c>SecurityException: ECall methods must be packaged into a
    /// system module</c> before reaching its first assertion, so a behavioural test would be green
    /// offline by never running. That is the exact failure mode this project keeps paying for: the
    /// arithmetic is proven by <c>CarryWeightRulesTests</c>, and the WIRING — the half that has no
    /// arithmetic to test — is pinned here by reading the shipping source.</para>
    ///
    /// <para><b>Each pin is a statement, not an identifier.</b> <c>Does.Contain("maxSpeed")</c> would
    /// be satisfied by a comment (the stripper removes those), by a field declaration, or by a
    /// different object's field. The strings below are the call/assignment shapes, so deleting the
    /// line that matters is the only way to fail one — which is what makes them mutation-killable
    /// rather than decorative.</para>
    /// </summary>
    [TestFixture]
    public class CarryWeightWiringLintTests
    {
        private const string Stats = "Systems/RPG/CharacterStats.cs";
        private const string Locomotion = "Entities/Player/PlayerLocomotionController.cs";
        private const string Inventory = "Systems/Inventory/GameInventory.cs";
        private const string Player = "Entities/Player/PlayerController.cs";
        private const string PipBuck = "UI/PipBuck/PipBuckBootstrapper.cs";

        // ── the computation runs, and runs LAST ─────────────────────────────────────────────────

        [Test]
        public void RecalculateStats_CallsInvMassParam()
        {
            string body = SourceLint.ReadStripped(Stats);

            Assert.That(body, Does.Contain("InvMassParam();"),
                "RecalculateStats no longer calls InvMassParam(). AS3 calls it on the last line of " +
                "setParameters (Pers.as:2282); without the call the six carry-weight fields keep " +
                "whatever the previous recalc wrote and the maxm* perks are inert again.");
        }

        [Test]
        public void InvMassParam_RunsAfterEveryStatPass()
        {
            // The ORDER is the contract: the caps it compares against (maxm1..3 / maxmW / maxmM) are
            // themselves <sk> targets, so a perk that raises maxm2 has to have been applied before the
            // mass is judged against it. RestoreHealthFractions is the last stat pass in the method.
            string body = SourceLint.ReadStripped(Stats);
            int statPass = body.IndexOf("RestoreHealthFractions(procHp", System.StringComparison.Ordinal);
            int carryWeight = body.IndexOf("InvMassParam();", System.StringComparison.Ordinal);

            Assert.That(statPass, Is.GreaterThan(-1), "the stat-pass anchor moved; update this lint");
            Assert.That(carryWeight, Is.GreaterThan(-1), "the call is missing entirely");
            Assert.That(carryWeight, Is.GreaterThan(statPass),
                "InvMassParam() now runs BEFORE the skill/perk/held-item passes, so a perk that raises " +
                "a cap is not applied yet and the player is judged against the old ceiling.");
        }

        [Test]
        public void InvMassParam_StoresAllSixFields()
        {
            string body = SourceLint.ReadStripped(Stats);

            // One assertion per field, because a mutant that drops one of the six is exactly the bug
            // this whole task exists to close — and five of six would still look like a working port.
            Assert.That(body, Does.Contain("speedShtr = outcome.SpeedShtr;"), "speedShtr is not stored");
            Assert.That(body, Does.Contain("maxSpeed = outcome.MaxSpeed;"), "maxSpeed is not stored");
            Assert.That(body, Does.Contain("accelMult = outcome.AccelMult;"), "accelMult is not stored");
            Assert.That(body, Does.Contain("jumpMult = outcome.JumpMult;"), "jumpMult is not stored");
            Assert.That(body, Does.Contain("noStairs = outcome.NoStairs;"), "noStairs is not stored");
            Assert.That(body, Does.Contain("shtrManaRes = outcome.ManaResMult;"), "shtrManaRes is not stored");
        }

        [Test]
        public void InvMassParam_ReadsTheMassBucketsTheOracleReads()
        {
            string body = SourceLint.ReadStripped(Stats);

            // mass[2] and mass[3] only. mass[1] is the usable-item bucket, gated by maxm1 in
            // Invent.damageItems — reading it here would make a bag of stimpaks slow the player down,
            // which the oracle never does.
            Assert.That(body, Does.Contain("ammoMass: source.CategoryMass(2)"),
                "the ammo bucket (inv.mass[2]) is not read");
            Assert.That(body, Does.Contain("stuffMass: source.CategoryMass(3)"),
                "the stuff bucket (inv.mass[3]) is not read");
            Assert.That(body, Does.Not.Contain("CategoryMass(1)"),
                "mass[1] must not feed the speed penalty — maxm1 gates item destruction, not movement");
        }

        // ── the caps come from the character, not from a fabricated array ───────────────────────

        [Test]
        public void InventoryCaps_AreReadFromTheCharacter()
        {
            string body = SourceLint.ReadStripped(Inventory);

            Assert.That(body, Does.Contain("MassCaps.CategoryMax(category)"),
                "GameInventory.GetCategoryMax no longer asks the character for its maxm* ceiling");
            Assert.That(body, Does.Not.Contain("maxMass["),
                "the fabricated cap array is back — it matched no character and hid that nothing read it");
        }

        [Test]
        public void PlayerController_WiresBothDirections()
        {
            string body = SourceLint.ReadStripped(Player);

            // The character needs the bag's mass, and the bag needs the character's ceilings. Wiring
            // one without the other leaves either the mass unread (no penalty ever) or the caps at
            // zero (every bag instantly over the limit).
            Assert.That(body, Does.Contain("_characterStats.MassSource = _inventoryComponent;"),
                "the mass source is not wired, so InvMassParam sees no inventory");
            Assert.That(body, Does.Contain("Inventory.MassCaps = _characterStats;"),
                "the caps are not wired, so every category reads a ceiling of 0");
        }

        // ── the movement layer obeys all six ────────────────────────────────────────────────────

        [Test]
        public void Locomotion_AppliesTheSpeedChain()
        {
            string body = SourceLint.ReadStripped(Locomotion);

            Assert.That(body, Does.Contain("_characterStats.maxSpeed"),
                "the speed ceiling is not read — the three overload tiers do nothing");
            Assert.That(body, Does.Contain("_characterStats.runSpeedMult"),
                "runSpeedMult is not read — the potion_speed perk is inert and the run ignores the clamp");
            Assert.That(body, Does.Contain("_characterStats.accelMult"),
                "accelMult is not read — an overloaded player accelerates at the normal rate");
        }

        [Test]
        public void Locomotion_AppliesBothJumpImpulses()
        {
            string body = SourceLint.ReadStripped(Locomotion);

            Assert.That(body, Does.Contain("_characterStats.jumpdy"),
                "the jump no longer reads jumpdy — the `jump` perk and Pers.defaultParams' 12 are lost");
            Assert.That(body, Does.Contain("_characterStats.djumpdy"),
                "the double jump no longer reads djumpdy — it has its own impulse (6), not a ratio");
            Assert.That(body, Does.Contain("baseJumpForce * jumpForceMultiplier * jumpMult"),
                "jumpMult is not applied to the ground jump — the two-step tier would not halve it");
        }

        [Test]
        public void Locomotion_RemovesTheLadderAndTheDash()
        {
            string body = SourceLint.ReadStripped(Locomotion);

            Assert.That(body, Does.Contain("&& !noStairs"),
                "the ladder gate lost !noStairs — an overloaded player can still climb out of the trap");
            Assert.That(body, Does.Contain("_characterStats.speedShtr > 0"),
                "the dash gate lost the speedShtr check — any load at all must take the dash away");
        }

        // ── the Pip-Boy prints it ───────────────────────────────────────────────────────────────

        [Test]
        public void PipBuck_FeedsTheTravelPaneWarning()
        {
            string body = SourceLint.ReadStripped(PipBuck);

            // PipPageInfo.as:405-419 prints three exclusive warnings and one hint, all keyed on
            // speedShtr. The page has always rendered them; the provider was null, so the whole block
            // was unreachable. A null provider is not a crash — it is a silent zero.
            Assert.That(body, Does.Contain("SpeedShooterProvider ="),
                "the info page's speedShtr provider is unwired again, so the four warning lines " +
                "can never print even when the player is overloaded");
        }
    }
}
