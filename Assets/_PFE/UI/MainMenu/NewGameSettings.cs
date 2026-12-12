using System;
using PFE.Character;

namespace PFE.UI.MainMenu
{
    public enum NewGameDifficulty
    {
        VeryEasy = 0,
        Easy = 1,
        Normal = 2,
        Hard = 3,
        SuperHard = 4
    }

    [Flags]
    public enum NewGameRuleFlags
    {
        None = 0,

        // AS3 `MainMenu.as:822-830` — `dialNew.checkOpt1..6` → `propusk / hardcore / fastxp /
        // rndpump / hardskills / hardinv`. The effects live in `RunRules` (the run-scoped static this
        // bitset feeds), not here: this type is the menu's capture, and a flag that grew behaviour
        // would make the settings object a gameplay owner.
        SkipTraining = 1 << 0,
        FasterLevelUps = 1 << 1,
        WeLiveOnce = 1 << 2,
        RandomSkills = 1 << 3,
        SlowLearner = 1 << 4,
        LimitedInventory = 1 << 5
    }

    /// <summary>
    /// Captures the settings chosen in the main-menu new-game flow.
    /// </summary>
    [Serializable]
    public class NewGameSettings
    {
        public string playerName = "Littlepip";
        public NewGameDifficulty difficulty = NewGameDifficulty.Normal;
        public NewGameRuleFlags ruleFlags = NewGameRuleFlags.None;
        public CharacterAppearance appearance = CharacterAppearance.CreateDefault();

        /// <summary>
        /// The roster entry this run was started with, or <see cref="CharacterRoster.CustomId"/> for the
        /// free-form path.
        ///
        /// <para><b>Why an id and not the preset itself.</b> This object is a static hand-off that
        /// crosses the scene boundary; carrying a live <see cref="CharacterPreset"/> would make the
        /// boot data the owner of a roster entry, and a later edit to the roster would then reach back
        /// into a run already in progress. An id is a lookup, and the spawn path resolves it once.</para>
        ///
        /// <para><b>Not persisted.</b> The save stores the character's name and appearance, which is
        /// what a load needs; the starting bag and level were already applied and saved with the rest of
        /// the progression. Writing the id into the save would invite a load to re-seed.</para>
        /// </summary>
        public string characterId = CharacterRoster.CustomId;

        public bool HasFlag(NewGameRuleFlags flag)
        {
            return (ruleFlags & flag) == flag;
        }

        public void SetFlag(NewGameRuleFlags flag, bool enabled)
        {
            if (enabled)
            {
                ruleFlags |= flag;
            }
            else
            {
                ruleFlags &= ~flag;
            }
        }

        public NewGameSettings Clone()
        {
            return new NewGameSettings
            {
                playerName = playerName,
                difficulty = difficulty,
                ruleFlags = ruleFlags,
                appearance = appearance?.Clone() ?? CharacterAppearance.CreateDefault(),
                characterId = characterId
            };
        }

        public static string GetDifficultyLabel(NewGameDifficulty difficulty)
        {
            return difficulty switch
            {
                NewGameDifficulty.VeryEasy => "Very easy",
                NewGameDifficulty.Easy => "Easy",
                NewGameDifficulty.Normal => "Normal",
                NewGameDifficulty.Hard => "Hard",
                NewGameDifficulty.SuperHard => "Super-hard",
                _ => difficulty.ToString()
            };
        }

        /// <summary>
        /// The <c>gui</c> key for a difficulty — <c>dif0</c>…<c>dif4</c>, the same five the Oracle
        /// writes as <c>guiText("dif" + n)</c> over its <c>kolDifs</c> loop (<c>MainMenu.as:288-293</c>).
        ///
        /// <para><b>A key, not a label.</b> This type is a model: it has no business reaching into a
        /// localisation document, and the enum's numeric order is already the document's order
        /// (<c>VeryEasy = 0</c> … <c>SuperHard = 4</c>). The UI turns the key into words and keeps the
        /// English label above as its fallback.</para>
        /// </summary>
        public static string DifficultyKey(NewGameDifficulty difficulty)
        {
            int index = (int)difficulty;
            return index >= 0 && index <= 4 ? "dif" + index : null;
        }

        public static string GetRuleLabel(NewGameRuleFlags flag)
        {
            // No trailing TODO marker any more: each of the six has a consumer — `RunRules` carries the
            // bitset, and the start land, the level curve, the auto-pump, the bag's limits and the
            // death path all read it. A label that still said TODO would be the one place the UI lied
            // about the run it is about to start.
            return flag switch
            {
                NewGameRuleFlags.SkipTraining => "Skip training",
                NewGameRuleFlags.FasterLevelUps => "Faster level ups",
                NewGameRuleFlags.WeLiveOnce => "We live once",
                NewGameRuleFlags.RandomSkills => "Random skills",
                NewGameRuleFlags.SlowLearner => "Slow learner",
                NewGameRuleFlags.LimitedInventory => "Limited inventory",
                _ => flag.ToString()
            };
        }

        /// <summary>
        /// The <c>gui</c> key for a rule flag — <c>opt1</c>…<c>opt6</c>, in the Oracle's own order
        /// (<c>MainMenu.as:296-300</c>).
        ///
        /// <para><b>The mapping is not the enum's numeric order.</b> <c>opt2</c> is "We live once" and
        /// <c>opt3</c> is "Faster level ups", while the port's flags declare them the other way round.
        /// Taking <c>"opt" + (int)flag</c> would put the wrong sentence under the wrong checkbox in
        /// every language — a mistake that reads as a translation error and is not one.</para>
        /// </summary>
        public static string RuleKey(NewGameRuleFlags flag)
        {
            return flag switch
            {
                NewGameRuleFlags.SkipTraining => "opt1",
                NewGameRuleFlags.WeLiveOnce => "opt2",
                NewGameRuleFlags.FasterLevelUps => "opt3",
                NewGameRuleFlags.RandomSkills => "opt4",
                NewGameRuleFlags.SlowLearner => "opt5",
                NewGameRuleFlags.LimitedInventory => "opt6",
                _ => null
            };
        }

        public static NewGameSettings CreateDefault()
        {
            return new NewGameSettings
            {
                playerName = "Littlepip",
                difficulty = NewGameDifficulty.Normal,
                ruleFlags = NewGameRuleFlags.None,
                appearance = CharacterAppearance.CreateDefault()
            };
        }
    }
}
