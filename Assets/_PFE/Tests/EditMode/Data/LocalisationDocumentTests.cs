using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.Data
{
    /// <summary>
    /// Pins the localisation document's behaviour across a language change: the two-document fallback,
    /// the content swap that makes a hot swap possible, and the two blocks the id-keyed tables cannot
    /// hold.
    ///
    /// <para><b>Why these assertions and not "the game shows Russian".</b> The behaviour that matters is
    /// invisible in a screenshot: a key missing from a translation must render the <i>default</i>
    /// language rather than a blank; a swap must change what an <i>already-held</i> handle returns; and
    /// a malformed pack must parse rather than collapse to empty. Each is a branch, and each is
    /// executable here without a scene — <c>PipTextTable</c> is deliberately Unity-free, which is the
    /// only reason this fixture can exist at all.</para>
    /// </summary>
    [TestFixture]
    public class LocalisationDocumentTests
    {
        // A minimal pair. The active document is missing `b` and the whole `weapon` table; the default
        // document has both. That is the shape of a 99 %-translated pack, which is what the fallback is
        // for.
        private const string DefaultDocument = @"<all>
  <pip id=""a""><n>Alpha</n></pip>
  <pip id=""b""><n>Bravo</n></pip>
  <weapon id=""r32""><n>.32 pistol</n></weapon>
</all>";

        private const string TranslatedDocument = @"<all>
  <pip id=""a""><n>Alfa</n></pip>
</all>";

        // ── The two documents ─────────────────────────────────────────────────

        [Test]
        public void Parse_UsesTheSelectedLanguageForKeyItHas()
        {
            PipTextTable table = PipTextTable.Parse(TranslatedDocument, DefaultDocument, "xx");

            Assert.That(table.TryGet("p", "a", 0, out string text), Is.True);
            Assert.That(text, Is.EqualTo("Alfa"), "the selected document must win where it has the key");
        }

        /// <summary>
        /// <c>Res.as:76-86</c> — a key the translation lacks resolves from <c>Res.e</c>.
        ///
        /// <para><b>This is what makes a partial pack shippable.</b> Without it, every key a translator
        /// had not reached yet would render as the Oracle's <c>*pip_b</c> marker on screen, and a pack at
        /// 99 % would look broken rather than unfinished.</para>
        /// </summary>
        [Test]
        public void Parse_FallsBackToTheDefaultDocumentForAMissingKey()
        {
            PipTextTable table = PipTextTable.Parse(TranslatedDocument, DefaultDocument, "xx");

            Assert.That(table.TryGet("p", "b", 0, out string text), Is.True,
                "a key absent from the translation must still resolve");
            Assert.That(text, Is.EqualTo("Bravo"), "and it must resolve to the default language's text");
        }

        [Test]
        public void Parse_FallsBackForAWholeTableTheTranslationLacks()
        {
            PipTextTable table = PipTextTable.Parse(TranslatedDocument, DefaultDocument, "xx");

            Assert.That(table.TryGet("w", "r32", 0, out string text), Is.True);
            Assert.That(text, Is.EqualTo(".32 pistol"));
        }

        /// <summary>
        /// With no fallback document the two dictionaries are the same object — the Oracle's own
        /// arrangement when the selected language <i>is</i> the default (<c>World.as:534-538</c>). The
        /// assertion is on the observable consequence: a missing key is missing, not silently served from
        /// a second copy.
        /// </summary>
        [Test]
        public void Parse_WithoutAFallbackDocument_DoesNotInventText()
        {
            PipTextTable table = PipTextTable.Parse(TranslatedDocument, null, "xx");

            Assert.That(table.TryGet("p", "b", 0, out _), Is.False);
            Assert.That(table.Text("p", "b"), Is.EqualTo("*pip_b"), "the Oracle's marker, not a blank");
        }

        [Test]
        public void Parse_CarriesTheLanguageId()
        {
            Assert.That(PipTextTable.Parse(TranslatedDocument, DefaultDocument, "pl").LanguageId,
                Is.EqualTo("pl"));
            Assert.That(PipTextTable.Parse(TranslatedDocument).LanguageId, Is.Null,
                "a detached table parsed by a fixture names no pack");
        }

        // ── The hot swap ──────────────────────────────────────────────────────

        /// <summary>
        /// The mechanism the whole hot swap rests on: <b>content changes, identity does not</b>.
        ///
        /// <para>A consumer holds the handle — the PipBuck bootstrapper's field, ten settable
        /// <c>TextTable</c> properties, a DI registration resolved at container build. If a swap changed
        /// the object instead of its contents, every one of them would keep reading the old language, and
        /// nothing would fail loudly.</para>
        /// </summary>
        [Test]
        public void ReplaceWith_SwapsContentAndKeepsIdentity()
        {
            PipTextTable live = PipTextTable.NewHandle();
            live.ReplaceWith(PipTextTable.Parse(DefaultDocument, null, "en"));

            Assert.That(live.TryGet("p", "a", 0, out string before), Is.True);
            Assert.That(before, Is.EqualTo("Alpha"));

            live.ReplaceWith(PipTextTable.Parse(TranslatedDocument, DefaultDocument, "xx"));

            Assert.That(live.TryGet("p", "a", 0, out string after), Is.True);
            Assert.That(after, Is.EqualTo("Alfa"), "the held handle must report the new language");
            Assert.That(live.LanguageId, Is.EqualTo("xx"));
            Assert.That(live.Count, Is.EqualTo(1), "the count must follow the new document, not accumulate");
        }

        /// <summary>
        /// Adopting must not write through to the source — otherwise the default pack's table, which is
        /// reused as the fallback for every switch, would be overwritten by the first adoption and every
        /// later language would fall back to the previous translation.
        /// </summary>
        [Test]
        public void ReplaceWith_DoesNotMutateTheSource()
        {
            PipTextTable source = PipTextTable.Parse(TranslatedDocument, DefaultDocument, "xx");
            PipTextTable live = PipTextTable.NewHandle();

            live.ReplaceWith(source);
            live.ReplaceWith(PipTextTable.Parse(DefaultDocument, null, "en"));

            Assert.That(source.TryGet("p", "a", 0, out string text), Is.True);
            Assert.That(text, Is.EqualTo("Alfa"), "the source document changed under the caller");
        }

        /// <summary>
        /// <see cref="PipTextTable.Empty"/> is a shared singleton other callers hold. Adopting into it
        /// would give every one of them a live view of the current language, which is the opposite of
        /// what "empty" promises — so the handle the provider mutates must be a separate object.
        /// </summary>
        [Test]
        public void EmptySingleton_IsNotTheHandle()
        {
            PipTextTable live = PipTextTable.NewHandle();
            Assert.That(ReferenceEquals(live, PipTextTable.Empty), Is.False);

            live.ReplaceWith(PipTextTable.Parse(DefaultDocument, null, "en"));

            Assert.That(PipTextTable.Empty.IsEmpty, Is.True, "adopting into a handle emptied the singleton");
            Assert.That(PipTextTable.Empty.TryGet("p", "a", 0, out _), Is.False);
        }

        // ── The two blocks the id-keyed tables cannot hold ────────────────────

        /// <summary>
        /// <c>&lt;advice&gt;</c> has no ids and is addressed by position (<c>Res.advText</c>), so it is
        /// invisible to the id-keyed tables. The main menu's rotating hint is one of these rows; without
        /// this the hint could only ever be an English literal.
        /// </summary>
        [Test]
        public void Parse_ReadsThePositionalAdviceBlock()
        {
            const string xml = @"<all>
  <advice>
    <a>First tip</a>
    <a>Second tip</a>
  </advice>
  <pip id=""a""><n>Alpha</n></pip>
</all>";

            PipTextTable table = PipTextTable.Parse(xml);

            Assert.That(table.AdviceCount, Is.EqualTo(2));
            Assert.That(table.Advice(0), Is.EqualTo("First tip"));
            Assert.That(table.Advice(1), Is.EqualTo("Second tip"));
            Assert.That(table.Advice(2), Is.Empty, "out of range is empty, never a *advice_2 marker");
            Assert.That(table.Advice(-1), Is.Empty);
        }

        /// <summary>
        /// The main menu's link list lives as <c>&lt;a&gt;</c> children of an <c>&lt;info&gt;</c> block.
        /// <c>InnerText</c> strips the tags and glues the labels together, so they are read separately —
        /// and in document order, because that is the order the menu shows.
        /// </summary>
        [Test]
        public void Parse_ReadsAnchoredInfoLinksInDocumentOrder()
        {
            const string xml = @"<all>
  <gui id=""inform""><n>Links</n><info>
    <a href='http://a'>Game website</a>
    <a href='http://b'>The latest version</a>
  </info></gui>
</all>";

            PipTextTable table = PipTextTable.Parse(xml);
            var links = table.InfoLinks("gui", "inform");

            Assert.That(links.Count, Is.EqualTo(2));
            Assert.That(links[0], Is.EqualTo("Game website"));
            Assert.That(links[1], Is.EqualTo("The latest version"));

            var entries = table.InfoLinkEntries("gui", "inform");
            Assert.That(entries.Count, Is.EqualTo(2));
            Assert.That(entries[0].Label, Is.EqualTo("Game website"));
            Assert.That(entries[0].Href, Is.EqualTo("http://a"));
            Assert.That(entries[1].Label, Is.EqualTo("The latest version"));
            Assert.That(entries[1].Href, Is.EqualTo("http://b"));

            Assert.That(table.InfoLinks("gui", "nope").Count, Is.Zero, "a missing entry is an empty list");
            Assert.That(table.InfoLinks("gui", "a").Count, Is.Zero, "an entry without anchors is empty too");
            Assert.That(table.InfoLinkEntries("gui", "nope").Count, Is.Zero, "a missing entry has no link entries");
        }

        // ── The malformed pack ────────────────────────────────────────────────

        /// <summary>
        /// A bare <c>&amp;</c> must be escaped rather than thrown on.
        ///
        /// <para><b>Measured against the real file, because that is where it bites.</b> The Polish pack
        /// the original game ships writes <c>H&amp;H Magnum</c> unescaped at
        /// <c>text_pl.xml:1800</c>. Without the sanitiser <c>XmlDocument</c> throws, the provider catches
        /// it and returns an empty table — which does not look like a parse error on screen, it looks
        /// like Polish is not translated.</para>
        /// </summary>
        [Test]
        public void Parse_EscapesABareAmpersand()
        {
            const string xml = @"<all><item id=""p375""><n>Nabój</n><info>H&H Magnum</info></item></all>";

            PipTextTable table = PipTextTable.Parse(xml);

            Assert.That(table.IsEmpty, Is.False, "a bare ampersand collapsed the whole document");
            Assert.That(table.TryGet("i", "p375", 1, out string info), Is.True);
            Assert.That(info, Is.EqualTo("H&H Magnum"), "the ampersand must survive, not be dropped");
        }

        /// <summary>
        /// The real shipped Polish pack parses, and its text survives intact.
        ///
        /// <para>This is the assertion that would have caught the defect in the first place: the file is
        /// read from the project, not from a synthetic string, so a future re-copy of the packs from the
        /// install cannot quietly reintroduce it.</para>
        /// </summary>
        [Test]
        public void ShippedPolishPack_ParsesAndKeepsItsAmpersand()
        {
            string path = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources",
                "Localisation", "text_pl.xml");
            Assert.That(File.Exists(path), Is.True, "the Polish pack is missing: " + path);

            PipTextTable table = PipTextTable.Parse(File.ReadAllText(path), null, "pl");

            Assert.That(table.IsEmpty, Is.False,
                "text_pl.xml parsed to zero entries — the bare ampersand at :1800 is unhandled again");
            Assert.That(table.TryGet("i", "p375", 1, out string info), Is.True,
                "the row that carries the bare ampersand must be readable");
            Assert.That(info, Does.Contain("H&H"));
            Assert.That(table.TryGet("p", "main2", 0, out _), Is.True,
                "and the rest of the document must be intact, not just the row that parsed");
        }
    }
}
