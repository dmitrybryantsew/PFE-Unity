using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;
using PFE.UI.MainMenu;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Proves the six new-game checkboxes are wired — each flag has a consumer in the shipping code, and
    /// the bitset has both seed paths plus a save field.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> The effects are spread across a land build
    /// (<c>CampaignManager.Initialize</c>), a <c>MonoBehaviour</c> spawn (<c>MapBridge</c>), a
    /// <c>ScriptableObject</c> clone (<c>CharacterStats.ApplyRunRules</c>) and the save writer — every one
    /// of them needs a scene, a container or an ECall, so none can run in the offline wall. What a lint
    /// can prove is the thing that actually regressed before: that the branch exists and reads the rule,
    /// rather than the panel collecting a bit nobody consumes.</para>
    ///
    /// <para><b>Why the file list is explicit.</b> A glob would keep passing after a file moved and the
    /// consumer went with it. Each entry names the file and the exact call it must contain, so a
    /// relocation fails here instead of silently dropping a rule.</para>
    /// </summary>
    [TestFixture]
    public sealed class NewGameRuleWiringLintTests
    {
        private const string RunRulesPath = "Systems/Campaign/RunRules.cs";
        private const string GameManagerPath = "Core/GameManager.cs";
        private const string SaveManagerPath = "Systems/Map/Serialization/SaveManager.cs";
        private const string WorldSaveDataPath = "Systems/Map/Serialization/WorldSaveData.cs";
        private const string CampaignManagerPath = "Systems/Campaign/CampaignManager.cs";
        private const string PlayerInventoryPath = "Systems/Inventory/PlayerInventory.cs";
        private const string MapBridgePath = "Systems/Map/MapBridge.cs";
        private const string CharacterStatsPath = "Systems/RPG/CharacterStats.cs";
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";
        private const string NewGameSettingsPath = "UI/MainMenu/NewGameSettings.cs";
        private const string MainMenuPath = "UI/MainMenu/MainMenuSceneBootstrapper.cs";

        /// <summary>
        /// The plumbing: one bitset, seeded at boot, restored on load, written to the save.
        /// </summary>
        [Test]
        public void TheBitsetIsSeededAtBootRestoredOnLoadAndWrittenToTheSave()
        {
            string gameManager = SourceLint.ReadStripped(GameManagerPath);
            Assert.That(gameManager, Does.Contain("RunRules.Seed("),
                "GameManager must seed the run rules before the first land builds — the start land, the " +
                "bag's limits and the level curve all read them");
            Assert.That(gameManager, Does.Contain("GameBootData.PendingRuleFlags("),
                "the boot seed must come from the menu's hand-off, not from a literal");

            string saveManager = SourceLint.ReadStripped(SaveManagerPath);
            Assert.That(saveManager, Does.Contain("RunRules.SeedFromSave("),
                "a load must restore the rules, or a hardcore run comes back mortal and a limited bag " +
                "comes back unlimited");
            Assert.That(saveManager, Does.Contain("saveData.ruleFlags"),
                "the restore must read the field the writer stamps");

            string worldSaveData = SourceLint.ReadStripped(WorldSaveDataPath);
            Assert.That(worldSaveData, Does.Contain("public int ruleFlags"),
                "the save DTO needs the field, or the restore has nothing to read");
            Assert.That(worldSaveData, Does.Contain("ruleFlags = PFE.Systems.Campaign.RunRules.Value"),
                "every writer must stamp the live bitset — a save that dropped it would silently " +
                "downgrade the run on the next load");
        }

        /// <summary>
        /// Each flag reaches a consumer. This is the assertion that would have failed before the rules
        /// were implemented: all six bits existed, and five of them were read by nobody.
        /// </summary>
        [Test]
        public void EveryFlagHasAConsumerOutsideTheMenu()
        {
            AssertConsumer(NewGameRuleFlags.SkipTraining, CampaignManagerPath,
                "RunRules.SkipTraining", "the start land and the Calamity trigger");
            AssertConsumer(NewGameRuleFlags.SkipTraining, PlayerInventoryPath,
                "RunRules.SkipTraining", "addMin vs addBegin");
            AssertConsumer(NewGameRuleFlags.SkipTraining, MapBridgePath,
                "RunRules.SkipTraining", "the levitation perk the tutorial would have granted");

            AssertConsumer(NewGameRuleFlags.WeLiveOnce, MapBridgePath,
                "RunRules.WeLiveOnce", "the authoritative hardcore flag");
            AssertConsumer(NewGameRuleFlags.WeLiveOnce, PlayerControllerPath,
                "RunRules.WeLiveOnce", "the save-restore path for permadeath");

            AssertConsumer(NewGameRuleFlags.FasterLevelUps, CharacterStatsPath,
                "RunRules.FasterLevelUps", "the run-adjusted level curve");
            AssertConsumer(NewGameRuleFlags.SlowLearner, CharacterStatsPath,
                "RunRules.SlowLearner", "the birth value for a new character's learning rate");
            AssertConsumer(NewGameRuleFlags.RandomSkills, CharacterStatsPath,
                "RunRules.RandomSkills", "the auto-pump gate");
            AssertConsumer(NewGameRuleFlags.LimitedInventory, PlayerControllerPath,
                "RunRules.LimitedInventory", "the bag's limits");
        }

        /// <summary>
        /// The bitset itself: every convenience property exists and reads a distinct bit. A property
        /// that answered the wrong flag would make two checkboxes move together, which no consumer-side
        /// assertion can see.
        /// </summary>
        [Test]
        public void TheBitsetDefinesOnePropertyPerFlag()
        {
            string runRules = SourceLint.ReadStripped(RunRulesPath);

            Assert.That(runRules, Does.Contain("public static bool SkipTraining"));
            Assert.That(runRules, Does.Contain("public static bool WeLiveOnce"));
            Assert.That(runRules, Does.Contain("public static bool FasterLevelUps"));
            Assert.That(runRules, Does.Contain("public static bool RandomSkills"));
            Assert.That(runRules, Does.Contain("public static bool SlowLearner"));
            Assert.That(runRules, Does.Contain("public static bool LimitedInventory"));

            Assert.That(runRules, Does.Contain("NewGameRuleFlags.SkipTraining)"),
                "SkipTraining must test its own bit");
            Assert.That(runRules, Does.Contain("NewGameRuleFlags.WeLiveOnce)"),
                "WeLiveOnce must test its own bit");
            Assert.That(runRules, Does.Contain("NewGameRuleFlags.FasterLevelUps)"),
                "FasterLevelUps must test its own bit");
            Assert.That(runRules, Does.Contain("NewGameRuleFlags.RandomSkills)"),
                "RandomSkills must test its own bit");
            Assert.That(runRules, Does.Contain("NewGameRuleFlags.SlowLearner)"),
                "SlowLearner must test its own bit");
            Assert.That(runRules, Does.Contain("NewGameRuleFlags.LimitedInventory)"),
                "LimitedInventory must test its own bit");
        }

        /// <summary>
        /// Slow learner is a <b>character</b> trait, not a run rule: the run bitset may only seed it,
        /// the sheet must carry it, and the curve must read the sheet.
        ///
        /// <para>This is the assertion that keeps a co-op host from rewriting a client's character.
        /// The three halves are separable and all three matter: a run that still fed
        /// <c>RunRules.SlowLearner</c> straight into the curve would look correct in single player and
        /// would silently retune every peer the moment the host ticked the box.</para>
        /// </summary>
        [Test]
        public void SlowLearnerTravelsWithTheCharacterNotTheRun()
        {
            string stats = SourceLint.ReadStripped(CharacterStatsPath);

            Assert.That(stats, Does.Contain("public bool SlowLearner"),
                "CharacterStats must expose the trait so a save restore and a peer loadout can set it");
            Assert.That(stats, Does.Contain("levelCurve.SkillPointsPerLevel, SlowLearner"),
                "ApplyRunRules must resolve the curve from the character's own flag");
            Assert.That(stats, Does.Not.Contain("SkillPointsPerLevel, PFE.Systems.Campaign.RunRules.SlowLearner"),
                "the curve still reads the run bitset directly — a co-op host would retune every peer");
            Assert.That(stats, Does.Contain("SlowLearner = data.slowLearner"),
                "a load must restore the trait from the sheet before the curve is rebuilt");

            string dto = SourceLint.ReadStripped("Systems/RPG/RPGSaveData.cs");
            Assert.That(dto, Does.Contain("public bool slowLearner"),
                "the character save needs the field, or the trait is lost on every reload");
            Assert.That(dto, Does.Contain("slowLearner = stats.SlowLearner"),
                "the capture must write it, not just declare it");
        }

        /// <summary>
        /// The two halves of the curve rule: the copy is what every reader sees, and the level-up reads
        /// <c>Curve</c> rather than the asset.
        /// </summary>
        [Test]
        public void TheLevelCurveOverrideIsWhatTheGameplayReads()
        {
            string stats = SourceLint.ReadStripped(CharacterStatsPath);

            Assert.That(stats, Does.Contain("_runtimeCurve != null ? _runtimeCurve : levelCurve"),
                "Curve must prefer the run-adjusted copy, or the HUD bar and the Pip-Buck keep the " +
                "asset's numbers while the level-up uses the rule's");
            Assert.That(stats, Does.Contain("Curve.GetXpForLevel(level)"),
                "AddXP must compare against the adjusted curve");
            Assert.That(stats, Does.Contain("Curve.SkillPointsPerLevel"),
                "UpLevel must grant the adjusted number of points");
            Assert.That(stats, Does.Contain("AutoPump();"),
                "UpLevel must run the auto-pump — that is the only place the rule spends level-up points");
        }

        /// <summary>
        /// The labels must stop saying the rules are unimplemented. A UI that still prints "(TODO)" after
        /// the flags work is the one place the panel lies about the run it is about to start.
        /// </summary>
        [Test]
        public void TheLabelsNoLongerSayTodo()
        {
            string settings = Raw(NewGameSettingsPath);
            Assert.That(settings, Does.Not.Contain("(TODO)"),
                "GetRuleLabel still appends '(TODO)' — the six rules are implemented");

            string menu = Raw(MainMenuPath);
            Assert.That(menu, Does.Not.Contain("not implemented yet"),
                "the new-game summary still tells the player the effects are missing");
        }

        private static void AssertConsumer(NewGameRuleFlags flag, string path, string needle, string what)
        {
            string source = SourceLint.ReadStripped(path);
            Assert.That(source, Does.Contain(needle),
                flag + " has no consumer in " + path + " — " + what + " is not wired. " +
                "A checkbox whose bit nobody reads is the exact defect this lint exists to catch.");
        }

        /// <summary>
        /// Raw text, for the one assertion that is about a string literal: <see cref="SourceLint.ReadStripped"/>
        /// blanks literals on purpose, so a "(TODO)" check through it would pass against any source.
        /// </summary>
        private static string Raw(string relativePath)
        {
            string full = Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                "_PFE",
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(full),
                "Lint target missing: " + full + ". If the file moved, this fixture must be updated.");
            return File.ReadAllText(full);
        }
    }
}
