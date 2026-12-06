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

        // TODO: Hook these into actual gameplay/new-game initialization rules.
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

        public static string GetRuleLabel(NewGameRuleFlags flag)
        {
            string label = flag switch
            {
                NewGameRuleFlags.SkipTraining => "Skip training",
                NewGameRuleFlags.FasterLevelUps => "Faster level ups",
                NewGameRuleFlags.WeLiveOnce => "We live once",
                NewGameRuleFlags.RandomSkills => "Random skills",
                NewGameRuleFlags.SlowLearner => "Slow learner",
                NewGameRuleFlags.LimitedInventory => "Limited inventory",
                _ => flag.ToString()
            };

            return $"{label} (TODO)";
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
