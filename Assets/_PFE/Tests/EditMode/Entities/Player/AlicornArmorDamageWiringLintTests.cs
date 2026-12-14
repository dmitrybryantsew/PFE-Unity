using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Entities.Player
{
    /// <summary>
    /// Proves the Alicorn Armor's organ-pool immunity is wired into <b>both</b> player damage entry
    /// points, not just defined as a predicate.
    ///
    /// <para><b>Why a lint and not a behavioural test.</b> <c>PlayerController.TakeDamage</c> and
    /// <c>ApplyDamage</c> need a live scene (a constructed player, a bound <c>CharacterStats</c>, the
    /// host write guard), none of which runs in the offline wall. What a lint can prove is the part
    /// that would silently regress: that every <c>ApplyOrganDamage</c> call on the hit paths sits
    /// behind <c>AlicornArmorRules.OrganDamageApplies(_isAlicornForm)</c> — the gate that mirrors
    /// <c>UnitPlayer.as:3337-3341</c>'s <c>else if(!World.w.alicorn)</c>. A gate that exists in
    /// <c>AlicornArmorRules</c> but is not called is a survivor, not a guard.</para>
    /// </summary>
    [TestFixture]
    public sealed class AlicornArmorDamageWiringLintTests
    {
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";

        private static string Player() => SourceLint.ReadStripped(PlayerControllerPath);

        [Test]
        public void TakeDamage_GatesOrganDamageOnTheAlicornRule()
        {
            string body = SourceLint.MethodBody(Player(),
                "public override void TakeDamage(float damage)");

            int gate = body.IndexOf("AlicornArmorRules.OrganDamageApplies(_isAlicornForm)",
                System.StringComparison.Ordinal);
            int call = body.IndexOf("_characterStats.ApplyOrganDamage(", System.StringComparison.Ordinal);

            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "TakeDamage must consult AlicornArmorRules.OrganDamageApplies(_isAlicornForm)");
            Assert.That(call, Is.GreaterThan(gate),
                "ApplyOrganDamage must sit inside the gate — the organ roll is what kills at 70 % HP");
        }

        [Test]
        public void ApplyDamage_GatesOrganDamageOnTheAlicornRule()
        {
            string body = SourceLint.MethodBody(Player(),
                "public override bool ApplyDamage(in DamageOutcome outcome)");

            int gate = body.IndexOf("AlicornArmorRules.OrganDamageApplies(_isAlicornForm)",
                System.StringComparison.Ordinal);
            int call = body.IndexOf("_characterStats.ApplyOrganDamage(", System.StringComparison.Ordinal);

            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "ApplyDamage must consult AlicornArmorRules.OrganDamageApplies(_isAlicornForm)");
            Assert.That(call, Is.GreaterThan(gate),
                "ApplyOrganDamage must sit inside the gate — this is the path every weapon hit takes");
        }

        [Test]
        public void ApplyDamage_ForwardsTheOutcomeDamageType()
        {
            string body = SourceLint.MethodBody(Player(),
                "public override bool ApplyDamage(in DamageOutcome outcome)");

            Assert.That(body, Does.Contain("ApplyOrganDamage(outcome.HpDamage, (int)outcome.DamageType)"),
                "UnitPlayer.as:3339 — pers.damage(_loc6_, param2): poison/venom force the torso, " +
                "necrotic is cut to a tenth and internal/bleed never reach the organ roll");
        }

        [Test]
        public void ResolveDeath_StillSkipsTheFatalOrganHitInTheArmour()
        {
            string body = SourceLint.MethodBody(Player(), "private void ResolveDeath()");

            Assert.That(body, Does.Contain("!_isAlicornForm"),
                "UnitPlayer.die() must not run the fatal organ damage while the armour is worn");
        }
    }
}
