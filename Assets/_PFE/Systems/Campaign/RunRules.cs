using System;
using PFE.Core;
using PFE.UI.MainMenu;

namespace PFE.Systems.Campaign
{
    /// <summary>
    /// The run's optional new-game rules — the six checkboxes on the new-game panel — as a
    /// process-wide value. AS3 keeps them in three different places (<c>World.w.hardInv</c>,
    /// <c>Pers.hardcore</c>, <c>Pers.rndpump</c> plus the two constructor arguments
    /// <c>xpDelta</c>/<c>levelSkAdd</c>), and every one of them is read by code that cannot resolve a
    /// container: the room build, the vendor shelves, the carry-weight recompute, the level-up.
    /// A static with a settable value is this port's established answer for exactly that shape
    /// (<c>GlobalDifficulty</c>, <c>LootRuntime.Rng</c>, <c>EnemyActivity</c>).
    ///
    /// <para><b>Oracle mapping</b> (<c>MainMenu.as:822-830</c>): <c>checkOpt1..6</c> →
    /// <c>propusk</c> / <c>hardcore</c> / <c>fastxp</c> / <c>rndpump</c> / <c>hardskills</c> /
    /// <c>hardinv</c>. The flags are the port's <see cref="NewGameRuleFlags"/>; the effects are:</para>
    /// <list type="bullet">
    /// <item><b>Skip training</b> — start in the hub instead of the <c>begin</c> land, mark the Calamity
    /// dialogue as played, grant <c>levitation</c>, and deal <c>addBegin</c> (armour only) rather than
    /// <c>addMin</c>. <c>Game.as:279-286</c>, <c>Pers.as:692-695</c>, <c>Invent.as:102-110</c>.</item>
    /// <item><b>We live once</b> — <c>Pers.hardcore</c>: a death is terminal and saves the run.
    /// <c>Pers.as:661-663</c>, <c>UnitPlayer.die()</c>.</item>
    /// <item><b>Faster level ups</b> — <c>xpDelta = 3000</c> instead of 5000. <c>Pers.as:665-668</c>.</item>
    /// <item><b>Random skills</b> — <c>Pers.rndpump</c>: unspent points are auto-spent at random.
    /// <c>Pers.as:671-673</c>, <c>:1326-1391</c>.</item>
    /// <item><b>Slow learner</b> — <c>levelSkAdd = 3</c> instead of 5. <c>Pers.as:673-676</c>.</item>
    /// <item><b>Limited inventory</b> — <c>World.w.hardInv</c>: carry weight, vendor gating, item-use
    /// refusal away from base. <c>World.as:907-910</c>.</item>
    /// </list>
    ///
    /// <para><b>Persistence.</b> The oracle stores <c>hardInv</c> on the world save
    /// (<c>World.as:1645</c>) and <c>hardcore</c>/<c>rndpump</c>/<c>xpDelta</c>/<c>levelSkAdd</c> on the
    /// character save (<c>Pers.as:735-742</c>). The port carries one flags integer on
    /// <c>WorldSaveData.ruleFlags</c> instead of five scattered fields, because the six rules are one
    /// choice made once at the menu and never change mid-run. <b>No format bump:</b> a pre-feature save
    /// has no key, <c>JsonUtility</c> leaves it at 0, and 0 is <see cref="NewGameRuleFlags.None"/> —
    /// the correct answer for a run that predates the rules.</para>
    /// </summary>
    public static class RunRules
    {
        /// <summary>
        /// Raised after the flag set changes, with the new value. The reader is the player's
        /// <c>CharacterStats</c>, which rebuilds its run-adjusted level curve; <c>PlayerController</c>
        /// owns that subscription for the same reason it owns the difficulty one.
        /// </summary>
        public static event Action<int> Changed;

        private static int _flags = (int)NewGameRuleFlags.None;
        private static bool _resolved;

        /// <summary>
        /// The current flag set. Before anything seeds it, this resolves once from the pending new-game
        /// settings (<see cref="GameBootData.PendingRuleFlags"/>) and remembers the answer, so a reader
        /// that runs before <c>GameManager.Start</c> still sees the menu's choice rather than
        /// <see cref="NewGameRuleFlags.None"/>.
        /// </summary>
        public static int Value
        {
            get
            {
                if (!_resolved)
                {
                    _flags = GameBootData.PendingRuleFlags((int)NewGameRuleFlags.None);
                    _resolved = true;
                }

                return _flags;
            }
        }

        /// <summary>Whether every bit of <paramref name="flag"/> is set.</summary>
        public static bool Has(NewGameRuleFlags flag) => (Value & (int)flag) == (int)flag;

        /// <summary>AS3 <c>opt.propusk</c> — the tutorial land is skipped.</summary>
        public static bool SkipTraining => Has(NewGameRuleFlags.SkipTraining);

        /// <summary>AS3 <c>Pers.hardcore</c> — a death is terminal.</summary>
        public static bool WeLiveOnce => Has(NewGameRuleFlags.WeLiveOnce);

        /// <summary>AS3 <c>opt.fastxp</c> — <c>xpDelta</c> 3000 instead of 5000.</summary>
        public static bool FasterLevelUps => Has(NewGameRuleFlags.FasterLevelUps);

        /// <summary>AS3 <c>Pers.rndpump</c> — unspent points are spent automatically.</summary>
        public static bool RandomSkills => Has(NewGameRuleFlags.RandomSkills);

        /// <summary>
        /// AS3 <c>opt.hardskills</c> — three skill points per level instead of five.
        ///
        /// <para><b>This one is a birth value, not a run rule.</b> It seeds the trait on a newly
        /// created character (<c>CharacterStats.SlowLearner</c> lazy-resolves from here); from that
        /// point the value lives on the character sheet (<c>RPGSaveData.slowLearner</c>) and travels
        /// with the character — which is what the oracle does, since <c>levelSkAdd</c> is a
        /// <c>Pers</c> field. In co-op that is the difference between "the host chose a hard run" and
        /// "the host rewrote my character".</para>
        /// </summary>
        public static bool SlowLearner => Has(NewGameRuleFlags.SlowLearner);

        /// <summary>AS3 <c>World.w.hardInv</c> — inventory limits are enforced.</summary>
        public static bool LimitedInventory => Has(NewGameRuleFlags.LimitedInventory);

        /// <summary>
        /// Assign the boot value unconditionally — the menu's choice, read once by
        /// <c>GameManager.Start</c> before any land is built. Unconditional for the same reason
        /// <c>GlobalDifficulty.Seed</c> is: a run at the defaults must still apply them, and a reader
        /// must be able to tell "seeded" from "never seeded" by the event alone.
        /// </summary>
        public static void Seed(int flags)
        {
            _flags = flags;
            _resolved = true;
            Changed?.Invoke(_flags);
        }

        /// <summary>
        /// Seed from a loaded save — AS3 <c>Game.load</c>'s restore arm for the same five fields.
        /// There is no sentinel to resolve: a save without the key reads as 0, and 0 is
        /// <see cref="NewGameRuleFlags.None"/>, which is what a pre-feature run had.
        /// </summary>
        public static void SeedFromSave(int savedFlags)
        {
            Seed(savedFlags);
        }

        /// <summary>
        /// Drop the resolved value and every subscriber. Test seam — nothing in shipping code calls it.
        /// </summary>
        public static void ResetForTests()
        {
            _flags = (int)NewGameRuleFlags.None;
            _resolved = false;
            Changed = null;
        }
    }
}
