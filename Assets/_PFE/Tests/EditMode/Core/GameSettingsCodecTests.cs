using System;
using System.Globalization;
using System.IO;
using NUnit.Framework;
using PFE.Core;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// Pins the settings file's format and every rule about what a legal value is.
    ///
    /// <para><b>Why this is a fixture and not a comment.</b> Four separate failure modes are invisible
    /// in a play-test: a volume that parses as <c>NaN</c> (silence, no error), a volume written by a
    /// comma-decimal locale (a file that only loads on the machine that wrote it), a tick rate the
    /// clock will snap behind the player's back, and a corrupt file that resets every other setting
    /// because one key was unreadable. Each is a rule, each is testable, and each is asserted below.</para>
    /// </summary>
    [TestFixture]
    public class GameSettingsCodecTests
    {
        // ── Defaults ──────────────────────────────────────────────────────────

        /// <summary>
        /// The defaults are the ScriptableObject's own field initialisers, so "a fresh install" and "a
        /// missing file" cannot resolve to two different volumes. The values are pinned as literals
        /// rather than compared to the constants — a test that compares a symbol to itself cannot see
        /// it change.
        /// </summary>
        [Test]
        public void Defaults_AreTheDocumentedFreshInstallValues()
        {
            GameSettingsSnapshot defaults = GameSettingsSnapshot.Defaults;

            Assert.That(defaults.SfxVolume, Is.EqualTo(0.4f));
            Assert.That(defaults.MusicVolume, Is.EqualTo(0.2f));
            Assert.That(defaults.SimulationTicksPerSecond, Is.EqualTo(30));
            Assert.That(defaults.MatureContentFilter, Is.False,
                "A fresh install must show the mature variant: AS3's World.w.matFilter defaults to false.");
        }

        /// <summary>
        /// The tick-rate default is the canonical one — one tick per AS3 <c>ENTER_FRAME</c>. Asserted
        /// against <c>SimClock</c> as well, because the settings default and the clock's default are
        /// read in two different places and a drift between them would silently change the simulation's
        /// resolution on a fresh install.
        /// </summary>
        [Test]
        public void Defaults_TickRateIsTheClockDefault()
        {
            Assert.That(GameSettingsSnapshot.Defaults.SimulationTicksPerSecond,
                Is.EqualTo(SimClock.DefaultTicksPerSecond));
        }

        // ── Round trip ────────────────────────────────────────────────────────

        /// <summary>
        /// Encode then decode is an identity for every legal snapshot — including 0 and 1, which are the
        /// two values a clamp written with a strict comparison would mangle.
        /// </summary>
        [TestCase(0f, 0f, 30, false)]
        [TestCase(1f, 1f, 30, true)]
        [TestCase(0.4f, 0.2f, 30, false)]
        [TestCase(0.07f, 0.93f, 60, true)]
        [TestCase(0.5f, 0.5f, 120, false)]
        public void EncodeThenDecode_IsAnIdentity(float sfx, float music, int ticks, bool mature)
        {
            var original = new GameSettingsSnapshot(sfx, music, ticks, mature);

            string json = GameSettingsCodec.Encode(original);

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot roundTripped), Is.True,
                "The codec refused a document it wrote itself:\n" + json);
            Assert.That(roundTripped, Is.EqualTo(original),
                "Save-then-load changed a value. json was:\n" + json);
        }

        // ── Clamping ──────────────────────────────────────────────────────────

        [TestCase(-1f, 0f)]
        [TestCase(-0.0001f, 0f)]
        [TestCase(1.5f, 1f)]
        [TestCase(1000f, 1f)]
        [TestCase(0f, 0f)]
        [TestCase(1f, 1f)]
        [TestCase(0.25f, 0.25f)]
        public void Clamp_ForcesVolumesIntoTheUnitRange(float input, float expected)
        {
            var clamped = GameSettingsCodec.Clamp(new GameSettingsSnapshot(input, input, 30, false));

            Assert.That(clamped.SfxVolume, Is.EqualTo(expected));
            Assert.That(clamped.MusicVolume, Is.EqualTo(expected));
        }

        /// <summary>
        /// NaN is not a theoretical input: <c>Mathf.Clamp01(NaN)</c> is NaN, so a clamp that only
        /// compares bounds passes it straight through to the mixer — where it silences everything and
        /// reports nothing.
        /// </summary>
        [Test]
        public void Clamp_MapsNaNAVolumeToItsDefault()
        {
            var clamped = GameSettingsCodec.Clamp(new GameSettingsSnapshot(float.NaN, float.NaN, 30, false));

            Assert.That(clamped.SfxVolume, Is.EqualTo(GameSettingsSnapshot.DefaultSfxVolume),
                "A NaN SFX volume reached the mixer. Clamp01 does not catch NaN.");
            Assert.That(clamped.MusicVolume, Is.EqualTo(GameSettingsSnapshot.DefaultMusicVolume));
        }

        [TestCase(45, 30)]
        [TestCase(0, 30)]
        [TestCase(-5, 30)]
        [TestCase(100, 90)]
        [TestCase(200, 120)]
        [TestCase(60, 60)]
        [TestCase(90, 90)]
        [TestCase(120, 120)]
        [TestCase(30, 30)]
        public void Clamp_SnapsTheTickRateToASupportedValue(int input, int expected)
        {
            var clamped = GameSettingsCodec.Clamp(new GameSettingsSnapshot(0.5f, 0.5f, input, false));

            Assert.That(clamped.SimulationTicksPerSecond, Is.EqualTo(expected));
            Assert.That(Array.IndexOf(SimClock.SupportedTicksPerSecond, clamped.SimulationTicksPerSecond),
                Is.GreaterThanOrEqualTo(0), "A clamped tick rate must be one the clock accepts.");
        }

        /// <summary>
        /// <c>Encode</c> clamps, so a file on disk can never hold a value the loader would have to
        /// repair. The alternative — trusting every caller — is how a 350 % volume ends up in a file.
        ///
        /// <para><b>Asserted on the written TEXT, not only on a round-trip.</b> <c>TryDecode</c> clamps
        /// too, so a decode comparison passes even when <c>Encode</c> writes the raw value: the two
        /// ends would agree on a number neither of them chose, and the file would carry it. A
        /// killed-mutant pass caught exactly that — removing Encode's clamp survived a round-trip-only
        /// test. The value must be absent from the document itself.</para>
        /// </summary>
        [Test]
        public void Encode_ClampsBeforeWriting()
        {
            string json = GameSettingsCodec.Encode(new GameSettingsSnapshot(3.5f, -2f, 45, false));

            Assert.That(json, Does.Not.Contain("3.5"),
                "the out-of-range volume was written verbatim; the decoder would repair it on the way " +
                "in, so the file on disk holds a value the game never chose");
            Assert.That(json, Does.Contain("\"sfxVolume\": 1"),
                "the volume was not clamped up to 1 before being written");
            Assert.That(json, Does.Contain("\"musicVolume\": 0"),
                "the volume was not clamped down to 0 before being written");
            Assert.That(json, Does.Contain("\"simulationTicksPerSecond\": 30"),
                "the tick rate was not snapped before being written");

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded, Is.EqualTo(new GameSettingsSnapshot(1f, 0f, 30, false)));
        }

        // ── Decoding: tolerance and refusal ───────────────────────────────────

        /// <summary>
        /// A newer build's file must not brick an older one: unknown keys are ignored, key order is
        /// irrelevant, and whitespace does not matter.
        /// </summary>
        [Test]
        public void Decode_IgnoresUnknownKeysAndKeyOrder()
        {
            const string json = "{\n" +
                                "  \"somethingNew\": 12,\n" +
                                "  \"matureContentFilter\": true,\n" +
                                "  \"sfxVolume\": 0.75,\n" +
                                "  \"musicVolume\": 0.5,\n" +
                                "  \"simulationTicksPerSecond\": 90\n" +
                                "}";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.SfxVolume, Is.EqualTo(0.75f));
            Assert.That(decoded.MusicVolume, Is.EqualTo(0.5f));
            Assert.That(decoded.SimulationTicksPerSecond, Is.EqualTo(90));
            Assert.That(decoded.MatureContentFilter, Is.True);
        }

        /// <summary>
        /// An older file must not reset a newer setting: a missing key keeps its default rather than
        /// being read as zero.
        /// </summary>
        [Test]
        public void Decode_LeavesAMissingKeyAtItsDefault()
        {
            const string json = "{ \"sfxVolume\": 0.1 }";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.SfxVolume, Is.EqualTo(0.1f));
            Assert.That(decoded.MusicVolume, Is.EqualTo(GameSettingsSnapshot.DefaultMusicVolume),
                "A missing key was read as zero instead of its default.");
            Assert.That(decoded.SimulationTicksPerSecond, Is.EqualTo(SimClock.DefaultTicksPerSecond));
        }

        /// <summary>
        /// The same rule with <b>sfx</b> as the missing key.
        ///
        /// <para><b>Why this is a second test and not a second assertion.</b> The one above decodes a
        /// document that sets <c>sfxVolume</c>, so it can never see sfx's default — and a
        /// killed-mutant pass showed exactly that: zeroing the sfx initialiser survived every
        /// assertion in this fixture. The failure it hides is real and silent — an older settings file
        /// mutes the game's sound, with the slider sitting at 0 and nothing in the log.</para>
        /// </summary>
        [Test]
        public void Decode_LeavesEveryMissingKeyAtItsDefault()
        {
            // Only `musicVolume` is present: sfx, the tick rate and the filter are all missing.
            const string json = "{ \"musicVolume\": 0.6 }";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.SfxVolume, Is.EqualTo(GameSettingsSnapshot.DefaultSfxVolume),
                "a missing sfxVolume was read as zero instead of 0.4, so an older file silences the game");
            Assert.That(decoded.MusicVolume, Is.EqualTo(0.6f));
            Assert.That(decoded.SimulationTicksPerSecond, Is.EqualTo(SimClock.DefaultTicksPerSecond));
            Assert.That(decoded.MatureContentFilter,
                Is.EqualTo(GameSettingsSnapshot.DefaultMatureContentFilter));
        }

        /// <summary>
        /// A present-but-unreadable value fails the whole document. Half-applying it would leave the
        /// player in a state nobody chose; refusing it falls back to the documented defaults, which the
        /// store reports once.
        /// </summary>
        [TestCase("{ \"sfxVolume\": \"loud\" }")]
        [TestCase("{ \"sfxVolume\": }")]
        [TestCase("{ \"simulationTicksPerSecond\": 30.5 }")]
        [TestCase("{ \"matureContentFilter\": maybe }")]
        public void Decode_RefusesAKeyWithAnUnparseableValue(string json)
        {
            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.False);
            Assert.That(decoded, Is.EqualTo(GameSettingsSnapshot.Defaults),
                "A failed decode must leave the caller with the defaults, not a half-filled snapshot.");
        }

        [TestCase("")]
        [TestCase("   ")]
        [TestCase("not json at all")]
        [TestCase("[1, 2, 3]")]
        [TestCase("{ \"sfxVolume\": 0.5 ")]
        public void Decode_RefusesADocumentThatIsNotAnObject(string json)
        {
            Assert.That(GameSettingsCodec.TryDecode(json, out _), Is.False);
        }

        /// <summary>
        /// A bool written as 0/1 loads rather than resetting the file. Some JSON writers encode booleans
        /// as integers, and a hand-edited file is a legitimate input for a settings document.
        /// </summary>
        [TestCase("0", false)]
        [TestCase("1", true)]
        [TestCase("TRUE", true)]
        [TestCase("False", false)]
        public void Decode_AcceptsTheBooleanSpellingsAToolMightWrite(string token, bool expected)
        {
            string json = "{ \"matureContentFilter\": " + token + " }";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.MatureContentFilter, Is.EqualTo(expected));
        }

        /// <summary>
        /// Decoding clamps too — a file written by an older build, by a mod, or by hand must not be able
        /// to install an out-of-range volume.
        /// </summary>
        [Test]
        public void Decode_ClampsAnOutOfRangeFile()
        {
            const string json = "{ \"sfxVolume\": 5.0, \"musicVolume\": -3.0, \"simulationTicksPerSecond\": 999 }";

            Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True);
            Assert.That(decoded.SfxVolume, Is.EqualTo(1f));
            Assert.That(decoded.MusicVolume, Is.EqualTo(0f));
            Assert.That(decoded.SimulationTicksPerSecond, Is.EqualTo(120));
        }

        /// <summary>
        /// The document is culture-invariant in both directions. Without this a German or Russian
        /// machine writes <c>0,4</c> and then fails to read it back — a settings file that only works
        /// where it was written.
        /// </summary>
        [Test]
        public void Codec_IsCultureInvariant()
        {
            CultureInfo original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");

                var snapshot = new GameSettingsSnapshot(0.4f, 0.25f, 60, true);
                string json = GameSettingsCodec.Encode(snapshot);

                Assert.That(json, Does.Contain("0.4"),
                    "The encoder used the current culture's decimal separator:\n" + json);
                Assert.That(GameSettingsCodec.TryDecode(json, out GameSettingsSnapshot decoded), Is.True,
                    "The decoder could not read the file it just wrote under a comma-decimal culture.");
                Assert.That(decoded, Is.EqualTo(snapshot));
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        // ── The disk store ────────────────────────────────────────────────────

        private string _tempDirectory;

        [SetUp]
        public void CreateTempDirectory()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), "pfe-settings-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void DeleteTempDirectory()
        {
            try
            {
                if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
            }
            catch
            {
                // A leftover temp directory is not a test failure.
            }
        }

        /// <summary>
        /// Save then load through a real file — the only test that proves the two halves agree on a
        /// document rather than on a string.
        /// </summary>
        [Test]
        public void Store_SaveThenLoad_RoundTripsThroughAFile()
        {
            string path = Path.Combine(_tempDirectory, JsonFileGameSettingsStore.DefaultFileName);
            var store = new JsonFileGameSettingsStore(path, _ => { });

            var written = new GameSettingsSnapshot(0.33f, 0.66f, 90, true);
            store.Save(written);

            Assert.That(File.Exists(path), Is.True, "Save did not create the file.");
            Assert.That(store.Load(), Is.EqualTo(written));
        }

        /// <summary>The directory is created on demand — a first run has no <c>persistentDataPath</c> subfolder.</summary>
        [Test]
        public void Store_SaveCreatesAMissingDirectory()
        {
            string path = Path.Combine(_tempDirectory, "nested", "deeper", "settings.json");
            var store = new JsonFileGameSettingsStore(path, _ => { });

            store.Save(GameSettingsSnapshot.Defaults);

            Assert.That(File.Exists(path), Is.True);
        }

        /// <summary>A missing file is the normal first run and must be silent.</summary>
        [Test]
        public void Store_MissingFile_ReturnsDefaultsWithoutReporting()
        {
            int warnings = 0;
            var store = new JsonFileGameSettingsStore(
                Path.Combine(_tempDirectory, "absent.json"), _ => warnings++);

            Assert.That(store.Load(), Is.EqualTo(GameSettingsSnapshot.Defaults));
            Assert.That(warnings, Is.Zero, "A first run is not a warning.");
        }

        /// <summary>
        /// A corrupt file loads as the defaults and says so once. The file is left on disk: deleting a
        /// player's file because it did not parse would destroy whatever they hand-edited.
        /// </summary>
        [Test]
        public void Store_CorruptFile_ReturnsDefaultsAndReportsOnce()
        {
            string path = Path.Combine(_tempDirectory, "settings.json");
            Directory.CreateDirectory(_tempDirectory);
            File.WriteAllText(path, "{ this is not json");

            int warnings = 0;
            var store = new JsonFileGameSettingsStore(path, _ => warnings++);

            Assert.That(store.Load(), Is.EqualTo(GameSettingsSnapshot.Defaults));
            Assert.That(warnings, Is.EqualTo(1), "A corrupt settings file must be reported exactly once.");
            Assert.That(File.Exists(path), Is.True, "The unreadable file was deleted.");
        }

        /// <summary>The in-memory store counts its writes, which is how a UI test proves it persisted.</summary>
        [Test]
        public void InMemoryStore_CountsSavesAndEchoesThemBack()
        {
            var store = new InMemoryGameSettingsStore();
            var snapshot = new GameSettingsSnapshot(0.1f, 0.2f, 60, true);

            store.Save(snapshot);
            store.Save(snapshot);

            Assert.That(store.SaveCount, Is.EqualTo(2));
            Assert.That(store.Load(), Is.EqualTo(snapshot));
        }
    }
}
