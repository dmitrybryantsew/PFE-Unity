using System;
using NUnit.Framework;
using PFE.Core;
using PFE.UI.MainMenu;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// Pins the two settings the interface language added: the pack id and the tip cursor, plus the
    /// <b>key mapping</b> that puts a translated sentence under the right control.
    ///
    /// <para><b>Why the mapping needs a fixture.</b> <c>opt2</c> is "We live once" and <c>opt3</c> is
    /// "Faster level ups" in the Oracle, while this port's flags declare them the other way round. A
    /// mapping written as <c>"opt" + (int)flag</c> compiles, runs, and silently attaches the wrong
    /// sentence to the wrong checkbox in all nine languages — a defect that reads as a bad translation
    /// and would be reported as one.</para>
    /// </summary>
    [TestFixture]
    public class GameSettingsLanguageTests
    {
        // ── The settings file ─────────────────────────────────────────────────

        [Test]
        public void EncodeThenDecode_RoundTripsTheLanguage()
        {
            var original = new GameSettingsSnapshot(0.4f, 0.2f, 60, false, "ru", 3);

            string json = GameSettingsCodec.Encode(original);
            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True,
                "the encoded document must decode: " + json);

            Assert.That(decoded.Language, Is.EqualTo("ru"));
            Assert.That(decoded, Is.EqualTo(original), "Encode-then-Decode must be an identity");
        }

        /// <summary>
        /// "No choice yet" survives the file. It is a real state and not a synonym for English: the
        /// Oracle takes the OS language first (<c>World.as:505</c>), so a Russian player's first launch
        /// is already in Russian. A file that stored <c>"en"</c> here would override that.
        /// </summary>
        [Test]
        public void EncodeThenDecode_RoundTripsNoChoiceAsNull()
        {
            var original = new GameSettingsSnapshot(0.4f, 0.2f, 60, false, null, 0);

            string json = GameSettingsCodec.Encode(original);
            Assert.That(json, Does.Contain("\"language\": \"\""), "no choice is written as an empty string");

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.Language, Is.Null, "an empty id means no choice, not an empty pack id");
        }

        [Test]
        public void EncodeThenDecode_RoundTripsTheAdviceIndex()
        {
            var original = new GameSettingsSnapshot(0.4f, 0.2f, 60, false, "jp", 17);

            Assert.That(GameSettingsCodec.TryDecode(GameSettingsCodec.Encode(original),
                out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.AdviceIndex, Is.EqualTo(17));
        }

        /// <summary>
        /// A file written before the language existed must load, keep its other settings, and resolve to
        /// "no choice" — not to a default that would silently force English.
        /// </summary>
        [Test]
        public void Decode_WithoutTheLanguageKey_KeepsNoChoice()
        {
            const string older = "{\n  \"sfxVolume\": 0.5,\n  \"musicVolume\": 0.25,\n" +
                                 "  \"simulationTicksPerSecond\": 60,\n  \"matureContentFilter\": true\n}";

            Assert.That(GameSettingsCodec.TryDecode(older, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.Language, Is.Null);
            Assert.That(decoded.AdviceIndex, Is.Zero);
            Assert.That(decoded.SfxVolume, Is.EqualTo(0.5f), "the older file's own values must survive");
            Assert.That(decoded.MatureContentFilter, Is.True);
        }

        [Test]
        public void Decode_TrimsWhitespaceInTheLanguageId()
        {
            const string json = "{\"language\": \"  ru  \", \"adviceIndex\": 0}";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.Language, Is.EqualTo("ru"),
                "a hand-edited id with spaces must still name its pack");
        }

        /// <summary>
        /// A blank id is "no choice", not a pack whose id is a space. The distinction matters because
        /// the resolved id is used as a lookup key: <c>"   "</c> would miss every pack, and the menu
        /// would show the picker with nothing selected rather than the OS language.
        /// </summary>
        [Test]
        public void ClampLanguage_ABlankIdIsNoChoice()
        {
            Assert.That(GameSettingsCodec.ClampLanguage("   "), Is.Null);
            Assert.That(GameSettingsCodec.ClampLanguage(""), Is.Null);
            Assert.That(GameSettingsCodec.ClampLanguage(null), Is.Null);
            Assert.That(GameSettingsCodec.ClampLanguage(" ru "), Is.EqualTo("ru"));
        }

        /// <summary>
        /// A non-numeric tip cursor is a corrupt file, and this codec's contract is that a corrupt file
        /// loads the defaults rather than a half-applied mixture.
        /// </summary>
        [Test]
        public void Decode_NonNumericAdviceIndex_Fails()
        {
            const string json = "{\"adviceIndex\": \"many\"}";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.False);
            Assert.That(decoded, Is.EqualTo(GameSettingsSnapshot.Defaults));
        }

        // ── The key mapping ───────────────────────────────────────────────────

        /// <summary>
        /// The five difficulty keys follow the enum's numeric order — <c>dif0</c>…<c>dif4</c>, the same
        /// order the Oracle loops over (<c>MainMenu.as:288-293</c>).
        /// </summary>
        [Test]
        public void DifficultyKey_FollowsTheEnumOrder()
        {
            Assert.That(NewGameSettings.DifficultyKey(NewGameDifficulty.VeryEasy), Is.EqualTo("dif0"));
            Assert.That(NewGameSettings.DifficultyKey(NewGameDifficulty.Easy), Is.EqualTo("dif1"));
            Assert.That(NewGameSettings.DifficultyKey(NewGameDifficulty.Normal), Is.EqualTo("dif2"));
            Assert.That(NewGameSettings.DifficultyKey(NewGameDifficulty.Hard), Is.EqualTo("dif3"));
            Assert.That(NewGameSettings.DifficultyKey(NewGameDifficulty.SuperHard), Is.EqualTo("dif4"));
        }

        /// <summary>
        /// The rule keys do <b>not</b> follow the enum's order, and this is the assertion that says so.
        ///
        /// <para>Both halves are pinned: the two flags whose numeric position and key disagree, and the
        /// four that happen to line up. A test that only checked the four would pass against the
        /// <c>"opt" + (int)flag</c> bug it exists to catch.</para>
        /// </summary>
        [Test]
        public void RuleKey_IsNotTheEnumOrder()
        {
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.SkipTraining), Is.EqualTo("opt1"));
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.WeLiveOnce), Is.EqualTo("opt2"),
                "We live once is opt2; its enum bit is 1 << 2, so an index-derived key would say opt4");
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.FasterLevelUps), Is.EqualTo("opt3"),
                "Faster level ups is opt3; its enum bit is 1 << 1, so an index-derived key would say opt2");
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.RandomSkills), Is.EqualTo("opt4"));
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.SlowLearner), Is.EqualTo("opt5"));
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.LimitedInventory), Is.EqualTo("opt6"));
        }

        [Test]
        public void RuleKey_ForNoFlags_IsNull()
        {
            Assert.That(NewGameSettings.RuleKey(NewGameRuleFlags.None), Is.Null,
                "a null key means 'show the English fallback', not 'look up opt0'");
        }
    }
}
