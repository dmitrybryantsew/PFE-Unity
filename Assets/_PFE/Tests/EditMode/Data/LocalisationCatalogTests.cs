using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Localisation;
using PFE.UI.Common;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.Data
{
    /// <summary>
    /// Pins the path a language change actually takes: read the manifest, choose a pack, wire the
    /// default language in as the fallback, bump the version, raise the event — and the glue in
    /// <see cref="PfeTextTableProvider"/> that turns that into new text in a handle somebody is already
    /// holding.
    ///
    /// <para><b>Why this fixture can exist at all.</b> Every one of those steps used to run through an
    /// engine read that throws outside the player — <c>Resources.Load</c>, <c>Application.systemLanguage</c>,
    /// <c>Debug.LogWarning</c> — so the only thing that could be checked was that the file compiled.
    /// The three reads are now injected (<see cref="LocalisationCatalog.ResourceReader"/> and friends),
    /// which is the same trade the rest of this project makes for its ECalls. A pack here is a string in
    /// a dictionary, and the whole selection path executes.</para>
    ///
    /// <para><b>What is still not covered, and why.</b> <see cref="LocalisationCatalog.ResourceReader"/>'s
    /// default implementation, the real <c>lang.xml</c> and the nine real packs are not read here — that
    /// is <c>Resources.Load</c>, and it needs the editor. The manifest's own shape is covered by
    /// <c>LocalisationDocumentTests</c> reading the shipped Polish file from disk, which is the one
    /// check that can be made without the engine.</para>
    /// </summary>
    [TestFixture]
    public class LocalisationCatalogTests
    {
        private const string Manifest = @"<langs default='en'>
  <lang id='en' file='text_en.xml'>English</lang>
  <lang id='ru' file='text_ru.xml'>Russian</lang>
  <lang id='xx' file='text_xx.xml'>Test</lang>
  <lang id='hidden' file='text_hidden.xml' off='1'>Withheld</lang>
  <lang id='missing' file='text_missing.xml'>Not shipped</lang>
</langs>";

        // `a` in both, so a switch is observable; `b` only in the default, which is the fallback case.
        private const string EnglishDocument = @"<all>
  <pip id='a'><n>Alpha</n></pip>
  <pip id='b'><n>Bravo</n></pip>
</all>";

        private const string RussianDocument = @"<all>
  <pip id='a'><n>Alfa-RU</n></pip>
</all>";

        private const string TestDocument = @"<all>
  <pip id='a'><n>Alfa-XX</n></pip>
</all>";

        private Dictionary<string, string> _resources;
        private List<string> _log;
        private string _osLanguage;

        [SetUp]
        public void SetUp()
        {
            // Reset first: it also restores the three engine reads, so a previous test that swapped in
            // a dictionary cannot leak into this one.
            LocalisationCatalog.Reset();
            PfeTextTableProvider.Reset();

            _resources = new Dictionary<string, string>
            {
                { LocalisationCatalog.ManifestResourcePath, Manifest },
                { LocalisationCatalog.Folder + "text_en", EnglishDocument },
                { LocalisationCatalog.Folder + "text_ru", RussianDocument },
                { LocalisationCatalog.Folder + "text_xx", TestDocument },
                { LocalisationCatalog.Folder + "text_hidden", TestDocument },
            };

            _log = new List<string>();
            _osLanguage = null;

            // A fresh string per read, deliberately. If the reader handed back the same instance every
            // time, "the default pack's text is the fallback" would pass by reference accident and a
            // mutation that read the default pack twice would survive.
            LocalisationCatalog.ResourceReader = path =>
                _resources.TryGetValue(path, out string xml) ? new string(xml.ToCharArray()) : null;
            LocalisationCatalog.SystemLanguageId = () => _osLanguage;
            LocalisationCatalog.Log = (isError, message) => _log.Add((isError ? "E " : "W ") + message);
        }

        [TearDown]
        public void TearDown()
        {
            LocalisationCatalog.Reset();
            PfeTextTableProvider.Reset();
        }

        // ── Choosing a pack ───────────────────────────────────────────────────

        [Test]
        public void SetLanguage_LoadsTheSelectedPackAndTheDefaultAsItsFallback()
        {
            Assert.That(LocalisationCatalog.SetLanguage("ru"), Is.True);

            Assert.That(LocalisationCatalog.Language, Is.EqualTo("ru"));
            Assert.That(LocalisationCatalog.SelectedDocument, Does.Contain("Alfa-RU"));
            Assert.That(LocalisationCatalog.FallbackDocument, Does.Contain("Alpha"),
                "the fallback document must be the manifest's default language, not the selected one");
        }

        /// <summary>
        /// <c>World.as:534-538</c> — when the selected language <i>is</i> the default, the Oracle points
        /// both <c>Res.d</c> and <c>Res.e</c> at the same loader. The assertion is on the consequence:
        /// a key the default pack lacks is missing, not served from a second copy of itself.
        /// </summary>
        [Test]
        public void SetLanguage_ForTheDefaultPack_PointsBothDocumentsAtOneText()
        {
            Assert.That(LocalisationCatalog.SetLanguage("en"), Is.True);

            Assert.That(LocalisationCatalog.SelectedDocument, Is.SameAs(LocalisationCatalog.FallbackDocument),
                "the default language must not be read twice into two strings");
        }

        [Test]
        public void SetLanguage_RefusesAnIdThatIsNotInTheManifest()
        {
            LocalisationCatalog.SetLanguage("en");
            int version = LocalisationCatalog.Version;

            Assert.That(LocalisationCatalog.SetLanguage("zz"), Is.False);
            Assert.That(LocalisationCatalog.Language, Is.EqualTo("en"), "a refused switch must change nothing");
            Assert.That(LocalisationCatalog.Version, Is.EqualTo(version));
            Assert.That(_log, Has.Some.Contains("zz"), "a refused switch must say which id it refused");
        }

        [Test]
        public void SetLanguage_RefusesAPackMarkedOff()
        {
            LocalisationCatalog.SetLanguage("en");

            Assert.That(LocalisationCatalog.SetLanguage("hidden"), Is.False,
                "an off='1' pack is listed but must not be selectable");
            Assert.That(LocalisationCatalog.Language, Is.EqualTo("en"));
            Assert.That(_log, Has.Some.Contains("hidden"));
        }

        /// <summary>
        /// A pack the manifest names but the build does not contain. The refusal is the point: a
        /// half-applied switch would leave the setting saying one thing and the screen another, and the
        /// next launch would disagree with the last session.
        /// </summary>
        [Test]
        public void SetLanguage_RefusesAPackWhoseFileIsUnreadable()
        {
            LocalisationCatalog.SetLanguage("en");
            int version = LocalisationCatalog.Version;

            Assert.That(LocalisationCatalog.SetLanguage("missing"), Is.False);
            Assert.That(LocalisationCatalog.Language, Is.EqualTo("en"));
            Assert.That(LocalisationCatalog.Version, Is.EqualTo(version), "a failed load is not a version bump");
            Assert.That(_log, Has.Some.Contains("missing"));
        }

        /// <summary>
        /// A broken default pack must not block a working translation: the selected document becomes its
        /// own fallback, which is the Oracle's no-op arrangement rather than a crash. The alternative —
        /// refusing the switch — would make one bad file take the whole picker down.
        /// </summary>
        [Test]
        public void SetLanguage_WhenTheDefaultPackIsUnreadable_UsesTheSelectedAsItsOwnFallback()
        {
            _resources.Remove(LocalisationCatalog.Folder + "text_en");

            Assert.That(LocalisationCatalog.SetLanguage("ru"), Is.True);
            Assert.That(LocalisationCatalog.SelectedDocument, Is.SameAs(LocalisationCatalog.FallbackDocument));
            Assert.That(_log, Has.Some.Contains("no fallback document"));
        }

        // ── The event and the version ─────────────────────────────────────────

        [Test]
        public void SetLanguage_RaisesChangedOnceWithTheNewId()
        {
            var seen = new List<string>();
            LocalisationCatalog.Changed += seen.Add;

            LocalisationCatalog.SetLanguage("ru");
            LocalisationCatalog.SetLanguage("xx");

            Assert.That(seen, Is.EqualTo(new[] { "ru", "xx" }));
        }

        /// <summary>
        /// Selecting the language already in force is a no-op, and a re-render would be wasted work that
        /// also hides a failed load: the player would see the menu redraw and conclude the switch worked.
        /// </summary>
        [Test]
        public void SetLanguage_ForTheSameLanguageAgain_RaisesNothing()
        {
            LocalisationCatalog.SetLanguage("ru");
            int version = LocalisationCatalog.Version;

            var seen = new List<string>();
            LocalisationCatalog.Changed += seen.Add;

            Assert.That(LocalisationCatalog.SetLanguage("ru"), Is.True, "asking for what is already in force is not an error");
            Assert.That(seen, Is.Empty);
            Assert.That(LocalisationCatalog.Version, Is.EqualTo(version));
        }

        [Test]
        public void Version_MovesOnEverySuccessfulSwitch()
        {
            LocalisationCatalog.SetLanguage("en");
            int first = LocalisationCatalog.Version;

            LocalisationCatalog.SetLanguage("ru");
            int second = LocalisationCatalog.Version;

            LocalisationCatalog.SetLanguage("xx");
            int third = LocalisationCatalog.Version;

            Assert.That(second, Is.GreaterThan(first));
            Assert.That(third, Is.GreaterThan(second),
                "every switch must move the version, because the derived parsers poll it");
        }

        // ── First load ────────────────────────────────────────────────────────

        [Test]
        public void EnsureLoaded_UsesTheSystemLanguageWhenItHasAPack()
        {
            _osLanguage = "ru";

            LocalisationCatalog.EnsureLoaded();

            Assert.That(LocalisationCatalog.Language, Is.EqualTo("ru"));
            Assert.That(LocalisationCatalog.SelectedDocument, Does.Contain("Alfa-RU"));
        }

        [Test]
        public void EnsureLoaded_WithoutASystemLanguage_UsesTheManifestDefault()
        {
            _osLanguage = null;

            LocalisationCatalog.EnsureLoaded();

            Assert.That(LocalisationCatalog.Language, Is.EqualTo("en"));
            Assert.That(LocalisationCatalog.DefaultLanguage, Is.EqualTo("en"), "the manifest declares default='en'");
        }

        [Test]
        public void EnsureLoaded_WhenTheSystemLanguageHasNoPack_UsesTheManifestDefault()
        {
            _osLanguage = "fr";

            LocalisationCatalog.EnsureLoaded();

            Assert.That(LocalisationCatalog.Language, Is.EqualTo("en"));
        }

        /// <summary>
        /// The manifest is read once, not once per call — <c>EnsureLoaded</c> runs from a caption getter,
        /// so a per-call read would be a disk read per label.
        /// </summary>
        [Test]
        public void EnsureLoaded_ReadsTheManifestOnce()
        {
            int reads = 0;
            LocalisationCatalog.ResourceReader = path =>
            {
                if (path == LocalisationCatalog.ManifestResourcePath) reads++;
                return _resources.TryGetValue(path, out string xml) ? xml : null;
            };

            LocalisationCatalog.EnsureLoaded();
            LocalisationCatalog.EnsureLoaded();
            LocalisationCatalog.SetLanguage("ru");
            LocalisationCatalog.EnsureLoaded();

            Assert.That(reads, Is.EqualTo(1));
        }

        // ── The hot swap, end to end ──────────────────────────────────────────

        /// <summary>
        /// <b>The claim the whole feature rests on.</b> A consumer takes the shared table once — that is
        /// what a field, a settable property and a container registration all do — and a later language
        /// change must make <i>that same object</i> answer in the new language. If the provider swapped
        /// the object instead of its contents, every one of those consumers would keep reading the old
        /// pack and nothing would fail loudly.
        /// </summary>
        [Test]
        public void Shared_ReportsTheNewLanguageThroughTheSameObject()
        {
            LocalisationCatalog.SetLanguage("en");
            PipTextTable held = PfeTextTableProvider.Shared;

            Assert.That(held.Text("p", "a"), Is.EqualTo("Alpha"));

            Assert.That(PfeTextTableProvider.SetLanguage("ru"), Is.True);

            Assert.That(PfeTextTableProvider.Shared, Is.SameAs(held),
                "the provider handed out a different object, so every held reference is now stale");
            Assert.That(held.Text("p", "a"), Is.EqualTo("Alfa-RU"),
                "the held handle still reports the old language");
        }

        /// <summary>
        /// And the fallback travels with it: after switching to a pack that lacks <c>b</c>, the held
        /// handle must still resolve it — in the default language.
        /// </summary>
        [Test]
        public void Shared_KeepsTheDefaultLanguageAsItsFallbackAfterASwitch()
        {
            LocalisationCatalog.SetLanguage("en");
            PipTextTable held = PfeTextTableProvider.Shared;

            PfeTextTableProvider.SetLanguage("ru");

            Assert.That(held.Text("p", "a"), Is.EqualTo("Alfa-RU"));
            Assert.That(held.Text("p", "b"), Is.EqualTo("Bravo"),
                "the new pack lacks `b`, so it must resolve from the default document");
        }

        /// <summary>
        /// <b>The trap this pins: a switch must go through the provider.</b> Adoption happens in
        /// <see cref="PfeTextTableProvider"/>'s getter, not inside the handle, so a caller that changes
        /// the language by talking to the catalogue alone leaves every held reference on the previous
        /// pack until something asks the provider for the table again.
        ///
        /// <para>That is not a defect to be fixed by re-syncing on every lookup — the getter is on a
        /// caption path and the whole point of the version compare is that it is one integer. It is a
        /// rule for the caller, and the UI honours it: every screen switches through
        /// <see cref="PfeTextTableProvider.SetLanguage"/>. The test exists because the failure mode is
        /// silent — the screen simply keeps its old language — and the next person to add a picker
        /// should be able to read this instead of rediscovering it.</para>
        /// </summary>
        [Test]
        public void HeldHandle_StaysOnTheOldLanguageUntilTheProviderIsTouched()
        {
            LocalisationCatalog.SetLanguage("en");
            PipTextTable held = PfeTextTableProvider.Shared;

            LocalisationCatalog.SetLanguage("ru");

            Assert.That(held.Text("p", "a"), Is.EqualTo("Alpha"),
                "the handle adopted a switch that never reached the provider");

            Assert.That(PfeTextTableProvider.Shared, Is.SameAs(held));
            Assert.That(held.Text("p", "a"), Is.EqualTo("Alfa-RU"),
                "touching the provider did not bring the held handle up to date");
        }

        /// <summary>
        /// The self-healing half: a consumer that never heard the event is still correct, because the
        /// getter compares the catalogue's version. Simulated by switching without touching the table —
        /// the switch itself is the only trigger.
        /// </summary>
        [Test]
        public void Shared_PicksUpASwitchThatNoSubscriberHeard()
        {
            LocalisationCatalog.SetLanguage("en");
            Assert.That(PfeTextTableProvider.Shared.Text("p", "a"), Is.EqualTo("Alpha"));

            LocalisationCatalog.SetLanguage("xx");

            Assert.That(PfeTextTableProvider.Shared.Text("p", "a"), Is.EqualTo("Alfa-XX"),
                "the getter did not notice the version moved");
        }

        /// <summary>
        /// <see cref="PfeTextTableProvider.SetLanguage"/> must refuse the same ids the catalogue refuses,
        /// and must not move the text when it does — the picker uses its return value to decide whether
        /// to save the setting.
        /// </summary>
        [Test]
        public void SetLanguage_ThroughTheProvider_RefusesWhatTheCatalogueRefuses()
        {
            LocalisationCatalog.SetLanguage("en");

            Assert.That(PfeTextTableProvider.SetLanguage("zz"), Is.False);
            Assert.That(PfeTextTableProvider.Language, Is.EqualTo("en"));
            Assert.That(PfeTextTableProvider.Shared.Text("p", "a"), Is.EqualTo("Alpha"));

            Assert.That(PfeTextTableProvider.SetLanguage("ru"), Is.True);
            Assert.That(PfeTextTableProvider.Shared.Text("p", "a"), Is.EqualTo("Alfa-RU"));
        }

        // ── The picker's list ────────────────────────────────────────────────

        [Test]
        public void Available_ListsTheManifestOrderWithoutTheOffPacks()
        {
            LocalisationCatalog.EnsureLoaded();

            var ids = new List<string>();
            foreach (LocalisationCatalog.Pack pack in LocalisationCatalog.Available) ids.Add(pack.Id);

            Assert.That(ids, Is.EqualTo(new[] { "en", "ru", "xx", "missing" }),
                "the picker must follow the manifest's order and hide the off='1' row");
        }

        [Test]
        public void All_IncludesTheOffPacks()
        {
            LocalisationCatalog.EnsureLoaded();

            var ids = new List<string>();
            foreach (LocalisationCatalog.Pack pack in LocalisationCatalog.All) ids.Add(pack.Id);

            Assert.That(ids, Does.Contain("hidden"), "All is what a log or a debug screen reads");
        }
    }
}
