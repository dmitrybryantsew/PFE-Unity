using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Systems.Campaign;
using PFE.UI.MainMenu;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Pins <see cref="RunRules"/> — the run-scoped bitset behind the six new-game checkboxes
    /// (<c>MainMenu.as:822-830</c>).
    ///
    /// <para><b>Why this fixture is worth its own file.</b> Every effect of these rules is a branch
    /// somewhere else (the start land, the level curve, the bag, the death path), so a wrong bit or a
    /// missing <c>Seed</c> would surface as "that checkbox does nothing" — the exact symptom the rules
    /// had before they were implemented. The bitset and its two seed paths are the contract all six
    /// branches read.</para>
    ///
    /// <para>Deliberately offline: no <c>GameObject</c>, no <c>Debug.Log</c>, no <c>GameBootData</c>
    /// write (that one logs, and a log is an ECall). The lazy resolve from the pending new game is
    /// covered by the read-only fallback arm, which needs no write.</para>
    /// </summary>
    [TestFixture]
    public sealed class RunRulesTests
    {
        [SetUp]
        public void SetUp()
        {
            RunRules.ResetForTests();
            GameBootData.ClearPendingNewGame();
        }

        [TearDown]
        public void TearDown()
        {
            RunRules.ResetForTests();
            GameBootData.ClearPendingNewGame();
        }

        [Test]
        public void TheSixFlagsAreOneBitEachAndNoneIsZero()
        {
            Assert.That((int)NewGameRuleFlags.None, Is.EqualTo(0));

            var seen = new[]
            {
                NewGameRuleFlags.SkipTraining,
                NewGameRuleFlags.FasterLevelUps,
                NewGameRuleFlags.WeLiveOnce,
                NewGameRuleFlags.RandomSkills,
                NewGameRuleFlags.SlowLearner,
                NewGameRuleFlags.LimitedInventory,
            };

            int union = 0;
            for (int i = 0; i < seen.Length; i++)
            {
                int bit = (int)seen[i];
                Assert.That(bit, Is.Not.EqualTo(0), seen[i] + " must be a real bit");
                Assert.That(union & bit, Is.EqualTo(0),
                    seen[i] + " collides with an earlier flag — two rules would move together");
                union |= bit;
            }
        }

        [Test]
        public void HasRequiresEveryBitOfTheArgument()
        {
            RunRules.Seed((int)NewGameRuleFlags.SkipTraining);

            Assert.That(RunRules.Has(NewGameRuleFlags.SkipTraining), Is.True);
            Assert.That(RunRules.Has(NewGameRuleFlags.WeLiveOnce), Is.False);
            Assert.That(
                RunRules.Has(NewGameRuleFlags.SkipTraining | NewGameRuleFlags.WeLiveOnce), Is.False,
                "a combination is 'has' only when every bit is set — otherwise a caller could test a " +
                "pair and be told yes by half of it");
            Assert.That(RunRules.Has(NewGameRuleFlags.None), Is.True, "the empty mask is always satisfied");
        }

        [Test]
        public void EachConveniencePropertyReadsItsOwnBit()
        {
            RunRules.Seed((int)(NewGameRuleFlags.SkipTraining | NewGameRuleFlags.SlowLearner));

            Assert.That(RunRules.SkipTraining, Is.True);
            Assert.That(RunRules.SlowLearner, Is.True);
            Assert.That(RunRules.WeLiveOnce, Is.False);
            Assert.That(RunRules.FasterLevelUps, Is.False);
            Assert.That(RunRules.RandomSkills, Is.False);
            Assert.That(RunRules.LimitedInventory, Is.False);
        }

        [Test]
        public void AnUnresolvedStaticAnswersNone_NotWhateverTheLastRunLeft()
        {
            // No pending new game and nothing seeded: the boot default is "no rules", which is what a
            // pre-feature save restores to.
            Assert.That(RunRules.Value, Is.EqualTo((int)NewGameRuleFlags.None));
            Assert.That(GameBootData.PendingRuleFlags(), Is.EqualTo(0));
        }

        /// <summary>
        /// The arm the class comment promises and nothing else covers: a reader that runs before
        /// <c>GameManager.Start</c> still sees the menu's choice.
        ///
        /// <para><b>Why the field is planted by reflection.</b> <c>GameBootData.SetPendingNewGame</c>
        /// logs, and a log is an ECall, so the public path cannot run in the offline wall. The private
        /// field is set directly instead — the same trade the wiring lint makes when it reads source
        /// text rather than instantiating the owner. If the field is ever renamed this fails loudly
        /// rather than silently losing the only proof of the lazy resolve.</para>
        /// </summary>
        [Test]
        public void AnUnresolvedStaticTakesItsValueFromThePendingNewGameAndLocksIt()
        {
            const NewGameRuleFlags menuChoice =
                NewGameRuleFlags.WeLiveOnce | NewGameRuleFlags.LimitedInventory;

            PlantPendingRules(menuChoice);

            Assert.That(RunRules.Value, Is.EqualTo((int)menuChoice),
                "RunRules.Value must resolve from the pending new game, not answer a hardcoded None — " +
                "the start land, the bag's limits and the curve are read before GameManager seeds");
            Assert.That(RunRules.WeLiveOnce, Is.True);
            Assert.That(RunRules.LimitedInventory, Is.True);

            // Resolved once: a later write to the hand-off must not move a run already under way.
            PlantPendingRules(NewGameRuleFlags.None);

            Assert.That(RunRules.WeLiveOnce, Is.True,
                "the first read latches — a value that followed the pending object would let a menu " +
                "edit reach back into a run that already started");
        }

        private static void PlantPendingRules(NewGameRuleFlags flags)
        {
            FieldInfo field = typeof(GameBootData).GetField(
                "_pendingNewGame", BindingFlags.NonPublic | BindingFlags.Static);

            Assert.IsNotNull(field,
                "GameBootData._pendingNewGame is gone or renamed — update this fixture; it is the only " +
                "proof that RunRules resolves from the menu's hand-off");
            field.SetValue(null, new NewGameSettings { ruleFlags = flags });
        }

        [Test]
        public void SeedFiresChangedEvenWhenTheValueIsUnchanged()
        {
            int calls = 0;
            int last = -1;
            RunRules.Changed += bits => { calls++; last = bits; };

            RunRules.Seed((int)NewGameRuleFlags.None);
            RunRules.Seed((int)NewGameRuleFlags.None);

            Assert.That(calls, Is.EqualTo(2),
                "Seed is the boot/save path, not Change: a run at the defaults must still reach the " +
                "listeners, or a reload at None would leave the previous run's curve in place");
            Assert.That(last, Is.EqualTo((int)NewGameRuleFlags.None));
        }

        [Test]
        public void SeedFromSaveIsTheSameWrite()
        {
            int last = -1;
            RunRules.Changed += bits => last = bits;

            RunRules.SeedFromSave((int)NewGameRuleFlags.LimitedInventory);

            Assert.That(RunRules.LimitedInventory, Is.True);
            Assert.That(last, Is.EqualTo((int)NewGameRuleFlags.LimitedInventory));
        }

        [Test]
        public void ResetForTestsDropsTheSubscribers()
        {
            int calls = 0;
            RunRules.Changed += _ => calls++;

            RunRules.ResetForTests();
            RunRules.Seed((int)NewGameRuleFlags.RandomSkills);

            Assert.That(calls, Is.EqualTo(0),
                "a subscriber that survived a reset would be a destroyed object called by the next test");
        }
    }
}
