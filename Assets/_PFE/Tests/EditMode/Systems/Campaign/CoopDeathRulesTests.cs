using NUnit.Framework;
using PFE.Systems.Campaign;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Pins the co-op death model: the bleedout, the two modes, the Debt arithmetic and the 2/3 reroll.
    ///
    /// <para><b>Why every number is asserted as a literal.</b> None of this comes from the oracle — the
    /// AS3 game has no co-op death model — so there is no source text to check against and the numbers
    /// <i>are</i> the specification. A fixture that compared a constant to itself would pass through any
    /// edit; these assert the value a designer agreed to.</para>
    /// </summary>
    [TestFixture]
    public sealed class CoopDeathRulesTests
    {
        [Test]
        public void TheAgreedNumbersAreTheOnesInForce()
        {
            Assert.That(CoopDeathRules.BleedoutTicks, Is.EqualTo(300),
                "ten seconds at the sim's 30 Hz — the same convention as GameOverFlowLogic.DeathFrames");
            Assert.That(CoopDeathRules.ReviveHpFraction, Is.EqualTo(0.25f));
            Assert.That(CoopDeathRules.DebtDamageMultiplier, Is.EqualTo(3f));
            Assert.That(CoopDeathRules.DebtPerHitFraction, Is.EqualTo(0.1f));
            Assert.That(CoopDeathRules.RerollLevelNumerator, Is.EqualTo(2));
            Assert.That(CoopDeathRules.RerollLevelDenominator, Is.EqualTo(3));
        }

        [Test]
        public void OnePlayerIsNotACoopRun()
        {
            Assert.That(CoopDeathRules.IsCoop(0), Is.False);
            Assert.That(CoopDeathRules.IsCoop(1), Is.False, "single player keeps the existing death paths");
            Assert.That(CoopDeathRules.IsCoop(2), Is.True);
            Assert.That(CoopDeathRules.IsCoop(4), Is.True);
        }

        [Test]
        public void ASingleDownedPlayerBleedsOutInBothModes()
        {
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: false, debtActive: false, allPlayersDowned: false),
                Is.EqualTo(CoopDownedOutcome.BleedOut));
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: true, debtActive: false, allPlayersDowned: false),
                Is.EqualTo(CoopDownedOutcome.BleedOut));
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: false, debtActive: true, allPlayersDowned: false),
                Is.EqualTo(CoopDownedOutcome.BleedOut),
                "a Debt is a permadeath concept; without permadeath it must change nothing");
        }

        [Test]
        public void ASecondDowningWithADebtOnThemIsPermanent()
        {
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: true, debtActive: true, allPlayersDowned: false),
                Is.EqualTo(CoopDownedOutcome.Reroll),
                "this is the branch that makes permadeath mean something in co-op");
        }

        [Test]
        public void EveryoneDownAtOnceSkipsTheBleedoutAndSplitsByMode()
        {
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: false, debtActive: false, allPlayersDowned: true),
                Is.EqualTo(CoopDownedOutcome.PartyRespawn),
                "without permadeath nobody loses a character — the party returns to the checkpoint");
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: true, debtActive: false, allPlayersDowned: true),
                Is.EqualTo(CoopDownedOutcome.PartyWipe),
                "with permadeath the run ends there and then");
        }

        [Test]
        public void AFullPartyWipeOutranksTheDebtGate()
        {
            // Both arms are true at once. The party wipe has to win: a run that ends must not first
            // reroll one character and then end, which is two terminal outcomes for one tick.
            Assert.That(CoopDeathRules.ResolveDowned(permadeath: true, debtActive: true, allPlayersDowned: true),
                Is.EqualTo(CoopDownedOutcome.PartyWipe));
        }

        [Test]
        public void AMissedBleedoutRespawnsOrRerollsByMode()
        {
            Assert.That(CoopDeathRules.ResolveBleedoutExpiry(permadeath: false),
                Is.EqualTo(CoopDownedOutcome.CheckpointRespawn),
                "no permadeath: the ordinary death, back at the checkpoint, character intact");
            Assert.That(CoopDeathRules.ResolveBleedoutExpiry(permadeath: true),
                Is.EqualTo(CoopDownedOutcome.Reroll),
                "permadeath: the bleedout was the last chance and it was missed");
        }

        [Test]
        public void OnlyADownedBodyWithoutADebtCanBeRevived()
        {
            Assert.That(CoopDeathRules.CanRevive(CoopDownedPhase.Downed, hasDebt: false), Is.True);
            Assert.That(CoopDeathRules.CanRevive(CoopDownedPhase.Alive, hasDebt: false), Is.False,
                "a standing player offers no revive");
            Assert.That(CoopDeathRules.CanRevive(CoopDownedPhase.Resolving, hasDebt: false), Is.False,
                "the resolving frame is between downed and dead and must not re-enter the downed branch");
            Assert.That(CoopDeathRules.CanRevive(CoopDownedPhase.Downed, hasDebt: true), Is.False,
                "in permadeath the Debt is the gate that makes a second downing permanent");
        }

        [Test]
        public void ARevivedBodyStandsUpAtAFractionOfMaxHpWithALiveFloor()
        {
            Assert.That(CoopDeathRules.ReviveHealth(200f), Is.EqualTo(50f));
            Assert.That(CoopDeathRules.ReviveHealth(100f), Is.EqualTo(25f));
            Assert.That(CoopDeathRules.ReviveHealth(4f), Is.EqualTo(CoopDeathRules.DownedHp),
                "a fraction below the downed floor must clamp at one live hp, never zero");
            Assert.That(CoopDeathRules.ReviveHealth(0f), Is.EqualTo(CoopDeathRules.DownedHp));
            Assert.That(CoopDeathRules.ReviveHealth(-10f), Is.EqualTo(CoopDeathRules.DownedHp));
        }

        [Test]
        public void EveryDownedOutcomeIsSymmetricAcrossBothModes()
        {
            // The same table both a host player and a simulated peer body consult.
            Assert.That(CoopDeathRules.ResolveDowned(false, false, false), Is.EqualTo(CoopDownedOutcome.BleedOut));
            Assert.That(CoopDeathRules.ResolveDowned(true, false, false), Is.EqualTo(CoopDownedOutcome.BleedOut));
            Assert.That(CoopDeathRules.ResolveDowned(true, true, false), Is.EqualTo(CoopDownedOutcome.Reroll));
            Assert.That(CoopDeathRules.ResolveDowned(false, false, true), Is.EqualTo(CoopDownedOutcome.PartyRespawn));
            Assert.That(CoopDeathRules.ResolveDowned(true, false, true), Is.EqualTo(CoopDownedOutcome.PartyWipe));
        }

        [Test]
        public void DebtIsThreeTimesMaxHealth()
        {
            Assert.That(CoopDeathRules.RequiredDebtDamage(200f), Is.EqualTo(600f));
            Assert.That(CoopDeathRules.RequiredDebtDamage(0f), Is.EqualTo(0f));
            Assert.That(CoopDeathRules.RequiredDebtDamage(-5f), Is.EqualTo(0f));
        }

        [Test]
        public void ANonBossHitCreditsAtMostATenthOfTheDebt()
        {
            const float total = 600f;

            Assert.That(CoopDeathRules.DebtCredit(5f, total, fromBoss: false), Is.EqualTo(5f),
                "a small hit credits what it actually did");
            Assert.That(CoopDeathRules.DebtCredit(500f, total, fromBoss: false), Is.EqualTo(60f),
                "a huge ordinary hit is capped at 60, so ten of them are needed at minimum");
            Assert.That(CoopDeathRules.DebtCredit(60f, total, fromBoss: false), Is.EqualTo(60f),
                "exactly the cap is not over the cap");
        }

        [Test]
        public void ABossHitIsUncapped()
        {
            Assert.That(CoopDeathRules.DebtCredit(500f, 600f, fromBoss: true), Is.EqualTo(500f),
                "a boss is the fight where being fragile has to be survivable");
            Assert.That(CoopDeathRules.DebtCredit(600f, 600f, fromBoss: true), Is.EqualTo(600f));
        }

        [Test]
        public void NothingCreditsFromANonPositiveHit()
        {
            Assert.That(CoopDeathRules.DebtCredit(0f, 600f, fromBoss: true), Is.EqualTo(0f));
            Assert.That(CoopDeathRules.DebtCredit(-10f, 600f, fromBoss: false), Is.EqualTo(0f));
        }

        [Test]
        public void DebtClearsExactlyAtTheTotal()
        {
            Assert.That(CoopDeathRules.DebtCleared(599.9f, 600f), Is.False);
            Assert.That(CoopDeathRules.DebtCleared(600f, 600f), Is.True,
                "the boundary is on the total, not one step past it");
            Assert.That(CoopDeathRules.DebtCleared(0f, 0f), Is.True,
                "a character with no max hp cannot be carrying a debt");
        }

        [Test]
        public void TheDoctorChargesMaxHealthTimesLevel()
        {
            Assert.That(CoopDeathRules.DebtDoctorCost(200f, 10), Is.EqualTo(2000));
            Assert.That(CoopDeathRules.DebtDoctorCost(200f, 1), Is.EqualTo(200));
            Assert.That(CoopDeathRules.DebtDoctorCost(0f, 10), Is.EqualTo(0));
            Assert.That(CoopDeathRules.DebtDoctorCost(200f, 0), Is.EqualTo(0));
        }

        [Test]
        public void RerollKeepsTwoThirdsOfTheLevelInIntegerMath()
        {
            Assert.That(CoopDeathRules.RerollLevel(1), Is.EqualTo(1), "never below level one");
            Assert.That(CoopDeathRules.RerollLevel(2), Is.EqualTo(1));
            Assert.That(CoopDeathRules.RerollLevel(3), Is.EqualTo(2));
            Assert.That(CoopDeathRules.RerollLevel(4), Is.EqualTo(2));
            Assert.That(CoopDeathRules.RerollLevel(5), Is.EqualTo(3));
            Assert.That(CoopDeathRules.RerollLevel(6), Is.EqualTo(4));
            Assert.That(CoopDeathRules.RerollLevel(10), Is.EqualTo(6));
            Assert.That(CoopDeathRules.RerollLevel(20), Is.EqualTo(13),
                "two thirds of 20 is 13.33 — floored, not rounded");
            // These pins cannot distinguish the integer form from `(int)(level * (2f / 3f))`: the two
            // agree on every level 2…100 (measured), so the float rewrite is an EQUIVALENT mutant here
            // and no assertion can kill it. They still pin the rule a designer agreed to.
        }

        [Test]
        public void RerollCapsAreTwoThirdsOfTheValue()
        {
            Assert.That(CoopDeathRules.RerollCaps(100), Is.EqualTo(66));
            Assert.That(CoopDeathRules.RerollCaps(3), Is.EqualTo(2));
            Assert.That(CoopDeathRules.RerollCaps(2), Is.EqualTo(1));
            Assert.That(CoopDeathRules.RerollCaps(0), Is.EqualTo(0));
        }

        [Test]
        public void ARerolledCharacterIsGrantedThePointsItsNewLevelCarries()
        {
            Assert.That(CoopDeathRules.RerollSkillPoints(6, 5), Is.EqualTo(25),
                "five levels of five points — level one starts with none");
            Assert.That(CoopDeathRules.RerollSkillPoints(6, 3), Is.EqualTo(15),
                "a slow learner rebuilds on three points a level, as they always did");
            Assert.That(CoopDeathRules.RerollSkillPoints(1, 5), Is.EqualTo(0));
            Assert.That(CoopDeathRules.RerollPerkPoints(6), Is.EqualTo(5));
            Assert.That(CoopDeathRules.RerollPerkPoints(1), Is.EqualTo(0));
        }
    }
}
