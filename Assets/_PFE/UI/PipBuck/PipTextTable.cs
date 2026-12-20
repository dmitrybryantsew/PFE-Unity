using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The Oracle's localisation document — the port of <c>fe.Res</c>'s lookup half
    /// (<c>Res.as:55-147</c>) over the XML <c>fe.TextLoader</c> loads (<c>World.as:531-539</c>).
    ///
    /// <para><b>Why this exists at all.</b> Every caption the PipBuck shows is a string-table lookup
    /// in the Oracle, not a literal: <c>PipBuck.as:172</c> writes <c>Res.pipText("main" + n)</c> for
    /// the tab bar, <c>PipPageInv.as:60</c> writes <c>Res.pipText("inv" + page2)</c> for the sub-tabs,
    /// <c>:308</c> writes <c>Res.pipText("emptyinv")</c>, and the inventory header keys are
    /// <c>ii1</c>…<c>ii6</c>. The document those keys index was <b>never in the Oracle tree</b> —
    /// which is why the port's captions were read off a screenshot and why one of them
    /// (<c>main4</c>) was recorded as "unobserved, so not invented". It is in the shipping build:
    /// <c>P:\SteamLibrary\steamapps\common\Remains\text_en.xml</c>, the file <c>lang.xml</c> names for
    /// <c>en</c>. That file now ships with the project at
    /// <c>Assets/_PFE/Data/Resources/Localisation/text_en.xml</c>.</para>
    ///
    /// <para><b>Unity-free on purpose.</b> No <c>UnityEngine</c> — the same reason
    /// <see cref="PipInventoryList"/> is: the rules below branch (two documents, a table alias, a
    /// child-index, a missing-key marker) and branching rules are exactly what a compile cannot
    /// check. A plain class can be executed from a shell against the shipped XML.</para>
    ///
    /// <para><b>The boundary: this returns what the Oracle's <c>xl[clob[razd]][0]</c> holds, and
    /// nothing more.</b> <c>Res.txt</c> does more than look a string up — it substitutes key names
    /// (<c>addKeys</c>, <c>:362-378</c>) and rewrites <c>[</c>/<c>]</c> into <c>&lt;span&gt;</c>
    /// markup (<c>:124-127</c>). Those passes belong to <c>PFE.UI.Common.PfeTextFormatter</c>, which
    /// already ports them, and duplicating them here would give the port two formatters that can
    /// drift. So a caller that wants markup formats the result; a caller that wants the caption the
    /// Oracle shows raw — which is what <c>pipText</c> returns at its default <c>razd = 0</c>, and
    /// why <c>main0</c> really does read <c>Close [TAB]</c> with the brackets intact — uses this
    /// directly.</para>
    /// </summary>
    public sealed class PipTextTable
    {
        /// <summary>
        /// One spoken line of a dialogue — a <c>&lt;r&gt;</c> row under an entry's <c>&lt;n&gt;</c>.
        ///
        /// <para><b>This is what makes a Littlepip message read as Littlepip.</b> The rows carry
        /// <c>p="lp1"…"lp4"</c> for the player character, <c>"pip"</c> for the PipBuck and <c>"mtn"</c>
        /// for a MAS terminal (<c>GUI.as:1833-1846</c>), and <c>begDial</c>'s three lines are all
        /// <c>p="lp1"</c> — the opening monologue. A port that flattened the rows to one string would
        /// still show the words, with no way to say who is speaking.</para>
        /// </summary>
        public readonly struct DialogueRow
        {
            /// <summary>The <c>p</c> attribute — the speaker's portrait id, or <c>null</c> when the row
            /// is unattributed narration.</summary>
            public readonly string Speaker;

            /// <summary>The row's text, with <c>@n</c> key substitution applied.</summary>
            public readonly string Text;

            /// <summary>AS3 <c>@mod</c>: 0 = the dialogue window, ≥1 = the information panel,
            /// 2 = the panel with an OK button (<c>GUI.as:1789-1900</c>).</summary>
            public readonly int Mod;

            /// <summary>AS3 <c>@push &gt; 0</c> — append to the current text rather than replace
            /// it.</summary>
            public readonly bool Push;

            public DialogueRow(string speaker, string text, int mod, bool push)
            {
                Speaker = speaker;
                Text = text;
                Mod = mod;
                Push = push;
            }

            /// <summary>True when this row names a speaker at all.</summary>
            public bool HasSpeaker => !string.IsNullOrEmpty(Speaker);
        }

        // ── The Oracle's alias table ──────────────────────────────────────────

        /// <summary>
        /// <c>Res.clob</c> (<c>Res.as:17-31</c>) — the one-letter table aliases every call site uses.
        /// <c>Res.pipText(id)</c> is <c>Res.txt("p", id)</c>, so "p" is <c>pip</c> and not "pip".
        ///
        /// <para>The same object also carries integer keys (<c>clob[0] = "n"</c> …), which are the
        /// <c>razd</c> child indices rather than tables. <see cref="ChildFor"/> holds those.</para>
        /// </summary>
        private static readonly Dictionary<string, string> TableAliases =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "u", "unit" },
                { "w", "weapon" },
                { "a", "armor" },
                { "o", "obj" },
                { "i", "item" },
                { "e", "eff" },
                { "f", "info" },
                { "p", "pip" },
                { "k", "key" },
                { "g", "gui" },
                { "m", "map" },
            };

        /// <summary><c>clob[0..3]</c> — the child element a <c>razd</c> selects (<c>Res.as:28-31</c>).</summary>
        private static readonly string[] Children = { "n", "info", "mess", "help" };

        /// <summary>
        /// The Oracle's table name for a one-letter alias, or <c>null</c> when the alias is not in
        /// <c>Res.clob</c>. Returning null rather than echoing the alias back is deliberate: an
        /// unknown alias must not silently become a table name that happens to exist.
        /// </summary>
        public static string TableFor(string alias)
        {
            return alias != null && TableAliases.TryGetValue(alias, out string table) ? table : null;
        }

        /// <summary>
        /// The child element a <c>razd</c> selects — <c>n</c>, <c>info</c>, <c>mess</c> or
        /// <c>help</c> (<c>Res.as:28-31</c>), or <c>null</c> when out of range. The Oracle would throw
        /// on an out-of-range <c>razd</c> and swallow it (<c>Res.as:73-75</c>); the port says "no such
        /// child" instead, which is the same answer without the exception.
        /// </summary>
        public static string ChildFor(int razd)
        {
            return razd >= 0 && razd < Children.Length ? Children[razd] : null;
        }

        /// <summary>
        /// <c>World.w.matFilter</c> — the Oracle's "show the mature variant" switch, read in
        /// <c>Res.txt</c> when an entry carries <c>m="1"</c> and its text is a
        /// <c>|</c>-separated pair.
        ///
        /// <para>Static because the Oracle's is: it is one world-level flag read from a static
        /// lookup. Defaults to <c>false</c>, which is the Oracle's own start and the branch a
        /// content-filtered build takes. It is a settable property rather than a constant so the
        /// branch is <i>ported</i> instead of dropped — the port has no settings screen to flip it
        /// yet.</para>
        /// </summary>
        public static bool MatureContentFilter { get; set; }

        // ── Instance ──────────────────────────────────────────────────────────

        /// <summary>
        /// Table name → entry id → child element name → text. The Oracle's <c>Res.d</c> /
        /// <c>Res.e</c>, flattened.
        ///
        /// <para><b>Not <c>readonly</c>, and that is the whole hot-swap design.</b> The Oracle keeps
        /// <c>Res.d</c> and <c>Res.e</c> as two mutable statics and reassigns them when the player
        /// picks a language (<c>World.as:531-539</c>, <c>defuxLang</c> <c>:563-573</c>). A port that
        /// made the parsed document immutable would have to re-inject a new table into all 42
        /// consumers — ten of them through a settable property, one of them through a DI registration
        /// resolved at container build — and any consumer it missed would keep showing the old
        /// language for ever. Swapping the <i>content</i> of one instance instead means every
        /// consumer that ever asked for the document is live by construction, which is exactly the
        /// Oracle's own guarantee. <see cref="ReplaceWith"/> is the only mutation.</para>
        /// </summary>
        private Dictionary<string, Dictionary<string, Entry>> _active;
        private Dictionary<string, Dictionary<string, Entry>> _fallback;

        /// <summary>
        /// The <c>&lt;advice&gt;</c> block's <c>&lt;a&gt;</c> rows, in document order — the Oracle's
        /// <c>d.advice[0].a[i]</c> (<c>Res.advText</c>, <c>Res.as:266-271</c>).
        ///
        /// <para><b>Held apart from the tables because it is addressed by position.</b> Every other
        /// block in the document is keyed by an <c>id</c>; this one is a list of tips the main menu
        /// rotates through, and <c>Res.advText(n)</c> indexes it. <see cref="ParseDocument"/> skips
        /// id-less entries on purpose, so without this field the advice list would be invisible — and
        /// the port's main-menu hint, which is one of these rows, could only ever be an English
        /// literal.</para>
        ///
        /// <para>Only the selected document is read, never the fallback: <c>Res.advText</c> writes
        /// <c>d.advice</c> and never consults <c>e</c>. A pack with no advice block shows nothing
        /// rather than the default language's tip, which is what the Oracle does.</para>
        /// </summary>
        private List<string> _advice;

        /// <summary>Total entries parsed, so an importer or a verify step can assert a count.</summary>
        public int Count { get; private set; }

        /// <summary>True when no document was supplied — every lookup misses.</summary>
        public bool IsEmpty => Count == 0;

        /// <summary>
        /// The pack this document was parsed from — <c>"ru"</c>, <c>"en"</c>…, or <c>null</c> for a
        /// detached table that no <c>lang.xml</c> entry named.
        ///
        /// <para>Carried because two things need to agree about it: the font chooser (a CJK pack needs
        /// a CJK face) and the settings row (which language is selected). Deriving it from the file
        /// path at each use would give the same answer in two places that could drift.</para>
        /// </summary>
        public string LanguageId { get; private set; }

        private PipTextTable(
            Dictionary<string, Dictionary<string, Entry>> active,
            Dictionary<string, Dictionary<string, Entry>> fallback,
            string languageId = null,
            List<string> advice = null)
        {
            _active = active;
            _fallback = fallback;
            LanguageId = languageId;
            _advice = advice;
            Count = CountEntries(active);
        }

        /// <summary>
        /// A table with no document. Every lookup misses and <see cref="Text"/> returns the Oracle's
        /// own missing-key marker — which is what the port should do if the XML is absent, rather
        /// than substituting English prose and calling it a translation.
        /// </summary>
        public static PipTextTable Empty { get; } = new PipTextTable(
            new Dictionary<string, Dictionary<string, Entry>>(StringComparer.Ordinal),
            new Dictionary<string, Dictionary<string, Entry>>(StringComparer.Ordinal));

        /// <summary>
        /// A detached empty document with its <b>own identity</b>, so it can be handed to
        /// <see cref="ReplaceWith"/> without emptying <see cref="Empty"/> itself.
        ///
        /// <para>This exists because <see cref="Empty"/> is a shared singleton: adopting into it would
        /// give every caller that ever wrote <c>PipTextTable.Empty</c> a live view of the current
        /// language, which is the opposite of what "empty" promises. The localisation service owns one
        /// of these and keeps it for the process lifetime; its identity is what makes the swap
        /// invisible to consumers.</para>
        /// </summary>
        public static PipTextTable NewHandle() => new PipTextTable(
            new Dictionary<string, Dictionary<string, Entry>>(StringComparer.Ordinal),
            new Dictionary<string, Dictionary<string, Entry>>(StringComparer.Ordinal));

        /// <summary>
        /// Replaces this handle's content with <paramref name="source"/>'s, keeping the handle's
        /// identity — the one mutation this type allows, and the mechanism behind a hot language
        /// swap.
        ///
        /// <para><b>Why content and not the reference.</b> Consumers hold the handle, not the
        /// provider: <c>PipBuckBootstrapper.TextTable</c>, ten settable <c>TextTable</c> properties,
        /// and a VContainer <c>WithParameter&lt;PipTextTable&gt;</c> that resolved once at build. All
        /// of them keep working across a language change with no notification and no re-injection,
        /// because the object they hold is the object that changed.</para>
        ///
        /// <para><b>A source that is empty is adopted, not ignored.</b> Falling back to no document is
        /// a real state (a pack failed to load), and leaving the old language on screen while the
        /// setting says otherwise would be a lie. The caller decides whether that is acceptable —
        /// <c>PfeTextTableProvider</c> keeps the previous pack's text only when it can prove the new
        /// file was unreadable, and says so in the log.</para>
        /// </summary>
        public void ReplaceWith(PipTextTable source)
        {
            if (source == null || ReferenceEquals(source, this)) return;

            _active = source._active;
            _fallback = source._fallback;
            _advice = source._advice;
            Count = source.Count;
            LanguageId = source.LanguageId;
        }

        /// <summary>
        /// How many advice rows the selected document has — the Oracle's <c>World.koladv</c>
        /// (<c>World.as:663</c>), which is what makes the main menu's tip rotation wrap.
        /// </summary>
        public int AdviceCount => _advice?.Count ?? 0;

        /// <summary>
        /// Advice row <paramref name="index"/> — <c>Res.advText(n)</c>. The empty string out of range,
        /// which is the Oracle's own answer (<c>Res.as:270</c>: <c>_loc3_ == null ? "" : _loc3_</c>)
        /// rather than a missing-key marker: a tip is decoration and must never print
        /// <c>*advice_7</c>.
        /// </summary>
        public string Advice(int index)
        {
            if (_advice == null || index < 0 || index >= _advice.Count) return string.Empty;
            return _advice[index];
        }

        /// <summary>One entry's child elements, by child name.</summary>
        private sealed class Entry
        {
            public readonly Dictionary<string, string> Children =
                new Dictionary<string, string>(StringComparer.Ordinal);

            /// <summary>The Oracle's <c>@m</c> — this text has a mature variant after a <c>|</c>.</summary>
            public bool HasMatureVariant;

            /// <summary>
            /// The entry element's own <c>s1</c>…<c>s5</c> attributes — the key names <c>@1</c>…<c>@5</c>
            /// stand for. Held as a 5-slot array with <c>null</c> for an absent slot, so slot <i>i</i> is
            /// always <c>Keys[i - 1]</c> and an absent attribute is distinguishable from an empty one.
            ///
            /// <para><b>Both the entry and its rows carry these, and they are not the same table.</b>
            /// <c>&lt;txt id="trWalk" s1="keyLeft" s2="keyRight"&gt;&lt;n&gt;Press @1 or @2…</c> puts them on
            /// the <i>entry</i>, because the body is a plain <c>n</c> node
            /// (<c>Res.messText</c>, <c>Res.as:243-253</c>). A dialogue row puts them on the <i>row</i>:
            /// <c>&lt;r p="term" s1="keyPip"&gt;…@1…</c> (<c>GUI.dialText</c>, <c>GUI.as:1810-1818</c>).
            /// Reading only one of the two is why a port can show "Press @1 to move" for ever.</para>
            /// </summary>
            public string[] Keys;

            /// <summary>
            /// The <c>s1</c>…<c>s5</c> a <b>child element</b> itself carries, by child name — a third
            /// carrier, distinct from <see cref="Keys"/> (the entry's own) and from
            /// <see cref="RawLine.Keys"/> (a dialogue row's own).
            ///
            /// <para><b>Why this one exists.</b> <c>Res.txt</c> runs <b>two</b> substitution passes over
            /// the same string, not one (<c>Res.as:108-119</c>): the entry's own <c>@s1</c> first, then
            /// the <c>clob[razd]</c> child's. The popup body is <c>razd 2</c>, and its placeholders live
            /// on the child — <c>&lt;item id="spell"&gt;&lt;mess s1="keyDef"&gt;…pressing the @1 key…</c>.
            /// <c>Children</c> keeps only <c>InnerText</c>, so before this field the port read the
            /// sentence and threw the attribute away, and the popup rendered "@1" literally.</para>
            ///
            /// <para><c>null</c> until the first child with a key name is seen, which is three elements
            /// in the whole 814 KB document — so this costs nothing per entry in the common case.</para>
            /// </summary>
            public Dictionary<string, string[]> ChildKeys;

            /// <summary>The Oracle's <c>@imp</c> — 0 hides the message when the caller is not
            /// important (<c>Res.messText</c>, <c>Res.as:174-178</c>).</summary>
            public int Importance;

            /// <summary>The <c>n</c> child's <c>&lt;r&gt;</c> rows, in document order. Empty when the
            /// entry's body is plain text rather than a list of spoken lines.</summary>
            public List<RawLine> Rows;

            /// <summary>
            /// The <c>&lt;n&gt;</c> child's <b>own</b> children, by element name, in document order —
            /// <c>&lt;t&gt;</c> titles above all.
            ///
            /// <para><b>Why the flattened <see cref="Children"/> entry is not enough.</b>
            /// <c>Children["n"]</c> is <c>InnerText</c>, which concatenates a note's <c>&lt;t&gt;</c>
            /// title and every <c>&lt;r&gt;</c> row into one run with no separator. A note's <i>title</i>
            /// is specifically <c>xml.n.t[0]</c> (<c>PipPageInfo.as:216</c>), and a help note's title is
            /// <c>ADVANCED CONTROLS</c> — a string that cannot be recovered from the flattened form
            /// without guessing where it ends.</para>
            /// </summary>
            public Dictionary<string, List<string>> NChildren;

            /// <summary>
            /// The <c>&lt;a&gt;</c> labels under an entry's <c>&lt;info&gt;</c> child, in document
            /// order — the main menu's "useful links" block.
            ///
            /// <para><b>Why the labels have to be kept apart from the text.</b>
            /// <c>Entry.Children["info"]</c> is the child's <c>InnerText</c>, which strips the tags and
            /// therefore concatenates six link labels into one run-on string. The Oracle assigns the
            /// element to <c>htmlText</c> and the browser renders the <c>&lt;a href&gt;</c> tags as
            /// links (<c>MainMenu.as:305</c>); the port draws plain text, so it needs the labels one by
            /// one. <c>null</c> for every entry without an anchored info block, which is all but
            /// one.</para>
            /// </summary>
            public List<string> InfoLinks;

            /// <summary>
            /// The <c>&lt;a href="..."&gt;label&lt;/a&gt;</c> entries under an entry's <c>&lt;info&gt;</c>
            /// child, in document order, preserving each link's target URL alongside its display label.
            /// </summary>
            public List<InfoLink> InfoLinkEntries;
        }

        /// <summary>
        /// One anchored hyperlink from an <c>&lt;info&gt;</c> block (<c>&lt;a href="..."&gt;Label&lt;/a&gt;</c>).
        /// </summary>
        public readonly struct InfoLink
        {
            public readonly string Label;
            public readonly string Href;

            public InfoLink(string label, string href)
            {
                Label = label ?? string.Empty;
                Href = href ?? string.Empty;
            }
        }

        /// <summary>
        /// A row exactly as the document holds it — <c>@n</c> placeholders <b>not</b> yet replaced.
        ///
        /// <para>The substitution needs <c>Res.txt("k", id)</c>, which is this same table, so it cannot
        /// run during <c>ParseDocument</c> without recursing into a half-built index. Keeping the raw
        /// form and resolving on read also means a caller that wants the key <i>ids</i> rather than their
        /// captions can still get them.</para>
        ///
        /// <para><b>Public because <c>Res.messText</c> needs the raw form too.</b>
        /// <c>TryGetDialogueRow</c> resolves the keys through <see cref="ApplyKeys"/>, which substitutes
        /// the bare key <i>name</i>; the Oracle's message body wraps that name in
        /// <c>&lt;span class='yel'&gt;</c> instead (<c>Res.as:202-213</c>), so a caller porting
        /// <c>messText</c> has to see the placeholder to place the markup. See
        /// <see cref="TryGetRawRow"/>.</para>
        /// </summary>
        public readonly struct RawLine
        {
            /// <summary>The row's <c>@p</c> — a speaker id, empty for narration.</summary>
            public readonly string Speaker;

            /// <summary>The row's text, with <c>@1</c>…<c>@5</c> still in place and <c>[br]</c>
            /// already turned into a newline by <see cref="CleanText"/>.</summary>
            public readonly string Text;

            /// <summary>The row's own <c>s1</c>…<c>s5</c> key names, or <c>null</c>.</summary>
            public readonly string[] Keys;

            /// <summary>The row's <c>@mod</c>.</summary>
            public readonly int Mod;

            /// <summary>The row's <c>@push</c>.</summary>
            public readonly bool Push;

            /// <summary>
            /// The row's <c>@m</c> — the text after a <c>|</c> is the mature variant
            /// (<c>Res.messText</c>, <c>Res.as:187-201</c>).
            ///
            /// <para>23 of the 1930 <c>&lt;r&gt;</c> rows in the shipped document carry it, so the
            /// branch is live and not decorative.</para>
            /// </summary>
            public readonly bool Mature;

            public RawLine(string speaker, string text, string[] keys, int mod, bool push, bool mature)
            {
                Speaker = speaker;
                Text = text;
                Keys = keys;
                Mod = mod;
                Push = push;
                Mature = mature;
            }
        }

        // ── Parsing ───────────────────────────────────────────────────────────

        /// <summary>
        /// Parses the Oracle's localisation document.
        ///
        /// <para><b>Why two documents.</b> <c>Res.txt</c> looks in <c>Res.d</c> first and falls back
        /// to <c>Res.e</c> (<c>Res.as:70-86</c>). <c>World.as:531-539</c> makes <c>Res.e</c> the
        /// <i>default</i> language's document and <c>Res.d</c> the selected one — and when the two are
        /// the same language it assigns the same <c>TextLoader</c> to both, so the fallback is a
        /// no-op.</para>
        ///
        /// <para><b>Which pack is the fallback, in this port.</b> <c>lang.xml</c> names the default
        /// (<c>default='en'</c> in the shipping build), so selecting English yields the Oracle's no-op
        /// and selecting anything else makes English the fallback for the handful of keys a
        /// translation is missing. That is why a pack at 99 % coverage is safe to ship: the one per
        /// cent renders in English instead of as a blank.</para>
        /// </summary>
        /// <param name="xml">The selected language's document — the Oracle's <c>Res.d</c>.</param>
        /// <param name="fallbackXml">The default language's document — the Oracle's <c>Res.e</c>.</param>
        /// <param name="languageId">The pack's <c>lang.xml</c> id, carried on the result for the font
        /// chooser and the settings row. Optional, because the offline harness and the tests parse
        /// documents that no manifest named.</param>
        public static PipTextTable Parse(string xml, string fallbackXml = null, string languageId = null)
        {
            if (string.IsNullOrWhiteSpace(xml)) return Empty;

            Dictionary<string, Dictionary<string, Entry>> active = ParseDocument(xml, out List<string> advice);
            Dictionary<string, Dictionary<string, Entry>> fallback =
                fallbackXml == null ? active : ParseDocument(fallbackXml, out _);

            return new PipTextTable(active, fallback, languageId, advice);
        }

        /// <summary>
        /// Parses a document from disk. <c>File.ReadAllText</c> and not a <c>TextAsset</c>, so this
        /// stays callable from the offline harness — the same reason <c>SourceLint.ProjectRoot</c>
        /// avoids <c>Application.dataPath</c>.
        /// </summary>
        public static PipTextTable ParseFile(string path, string fallbackPath = null, string languageId = null)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Empty;
            return Parse(File.ReadAllText(path), fallbackPath != null && File.Exists(fallbackPath)
                ? File.ReadAllText(fallbackPath)
                : null,
                languageId);
        }

        /// <summary>
        /// Escapes an ampersand that is not already part of an entity, so a shipping pack that is not
        /// well-formed XML still parses.
        ///
        /// <para><b>Measured, not defensive.</b> One of the nine packs the game ships is malformed:
        /// <c>text_pl.xml:1800</c> writes <c>H&amp;H Magnum</c> with a bare ampersand, and
        /// <c>XmlDocument</c> throws on it. Without this pass the whole Polish document becomes
        /// <see cref="Empty"/>, which does not look like a parse error on screen — it looks like
        /// Polish is not translated, because every lookup then falls through to the English
        /// fallback. The alternative (patching the copied file) would be undone the next time
        /// somebody re-copies the packs from the install.</para>
        ///
        /// <para><b>Narrow on purpose.</b> Only <c>&amp;</c> is touched. A stray <c>&lt;</c> in body
        /// text would be a different failure and no shipped pack has one, so guessing at it here would
        /// add a rule with no evidence behind it. <c>&amp;</c> is checked against the five XML entities
        /// and the two numeric forms, which is the complete set <c>XmlDocument</c> accepts.</para>
        ///
        /// <para><b>Cost.</b> A document with no <c>&amp;</c> at all — eight of the nine — returns the
        /// original string after one scan and allocates nothing.</para>
        /// </summary>
        private static string SanitiseXml(string xml)
        {
            int first = xml.IndexOf('&');
            if (first < 0) return xml;

            var builder = new System.Text.StringBuilder(xml.Length + 64);
            int cursor = 0;
            int index = first;

            while (index >= 0)
            {
                builder.Append(xml, cursor, index - cursor);
                builder.Append(IsEntityAt(xml, index) ? "&" : "&amp;");
                cursor = index + 1;
                index = xml.IndexOf('&', cursor);
            }

            builder.Append(xml, cursor, xml.Length - cursor);
            return builder.ToString();
        }

        /// <summary>
        /// Whether the <c>&amp;</c> at <paramref name="amp"/> starts an entity <c>XmlDocument</c>
        /// recognises — <c>&amp;amp;</c>, <c>&amp;lt;</c>, <c>&amp;gt;</c>, <c>&amp;quot;</c>,
        /// <c>&amp;apos;</c>, or a numeric character reference.
        ///
        /// <para>A named entity this build does not know (<c>&amp;nbsp;</c>, say) is treated as a stray
        /// ampersand and escaped, which renders it literally rather than throwing. That is the
        /// forgiving direction: the text stays readable, and no shipped pack contains one.</para>
        /// </summary>
        private static bool IsEntityAt(string xml, int amp)
        {
            int limit = Math.Min(xml.Length, amp + 12);
            int i = amp + 1;
            if (i >= limit) return false;

            if (xml[i] == '#')
            {
                i++;
                if (i < limit && (xml[i] == 'x' || xml[i] == 'X'))
                {
                    i++;
                    int hexStart = i;
                    while (i < limit && IsHexDigit(xml[i])) i++;
                    if (i == hexStart) return false;
                }
                else
                {
                    int digitStart = i;
                    while (i < limit && xml[i] >= '0' && xml[i] <= '9') i++;
                    if (i == digitStart) return false;
                }

                return i < limit && xml[i] == ';';
            }

            int nameStart = i;
            while (i < limit && (char.IsLetterOrDigit(xml[i]))) i++;
            if (i == nameStart || i >= limit || xml[i] != ';') return false;

            switch (xml.Substring(nameStart, i - nameStart))
            {
                case "amp":
                case "lt":
                case "gt":
                case "quot":
                case "apos":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsHexDigit(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        /// <summary>
        /// Walks the document. <b>The root's direct children are the entries, and an entry's element
        /// name is its table</b> — there is no grouping level:
        /// <c>&lt;all&gt;&lt;pip id="main2"&gt;&lt;n&gt;Inventory&lt;/n&gt;&lt;/pip&gt;&lt;pip id="main3"&gt;…&lt;/pip&gt;&lt;eff id="pier"&gt;…&lt;/eff&gt;&lt;/all&gt;</c>.
        /// The table is therefore the tag (<c>pip</c>, <c>eff</c>, <c>unit</c>…), which is exactly
        /// what <c>Res.clob</c> maps a one-letter alias onto, and the child elements (<c>n</c>,
        /// <c>info</c>, <c>mess</c>, <c>help</c>) are the <c>razd</c> fields.
        ///
        /// <para><b>Entries with no <c>id</c> are skipped, and that is not an oversight.</b> The one
        /// such table is <c>advice</c>, whose <c>&lt;a&gt;</c> children are addressed by <i>position</i>
        /// (<c>Res.advText</c>, <c>Res.as:266-271</c>) rather than by id. A positional accessor is a
        /// different lookup and gets its own port if it is ever needed; folding it in here would make
        /// this class's contract "id or index" and lose the ability to say which.</para>
        /// </summary>
        private static Dictionary<string, Dictionary<string, Entry>> ParseDocument(string xml, out List<string> advice)
        {
            var tables = new Dictionary<string, Dictionary<string, Entry>>(StringComparer.Ordinal);
            advice = null;

            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml(SanitiseXml(xml));

            XmlNode root = doc.DocumentElement;
            if (root == null) return tables;

            foreach (XmlNode entryNode in root.ChildNodes)
            {
                if (entryNode.NodeType != XmlNodeType.Element) continue;

                var element = (XmlElement)entryNode;

                // `<advice>` is the one block with no ids at all — `Res.advText(n)` indexes it by
                // position (Res.as:266-271). It is taken here, before the id check below rejects it,
                // because the main menu's rotating hint is one of these rows.
                if (element.Name == "advice")
                {
                    advice = ReadAdvice(element);
                    continue;
                }

                string id = element.GetAttribute("id");
                if (string.IsNullOrEmpty(id)) continue;

                // The tag IS the table name: `<pip id="main2">` is a row of the `pip` table.
                string table = element.Name;

                if (!tables.TryGetValue(table, out Dictionary<string, Entry> entries))
                {
                    entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
                    tables[table] = entries;
                }

                var entry = new Entry
                {
                    // Res.as:100 — `if(xl.@m == "1")`. Only the exact string counts, which is why
                    // this compares rather than parses.
                    HasMatureVariant = element.GetAttribute("m") == "1",
                    Keys = ReadKeys(element),
                    Importance = ReadInt(element.GetAttribute("imp")),
                };

                foreach (XmlNode child in element.ChildNodes)
                {
                    if (child.NodeType != XmlNodeType.Element) continue;
                    entry.Children[child.Name] = child.InnerText;

                    // Res.as:116-119 — `if(xl[clob[razd]][0].@s1.length()) s = addKeys(s, …)`. The key
                    // names can sit on the child rather than on the entry, so they must be kept per
                    // child; see Entry.ChildKeys for the popup that needed it.
                    if (child is XmlElement childElement)
                    {
                        string[] childKeys = ReadKeys(childElement);
                        if (childKeys != null)
                        {
                            entry.ChildKeys ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
                            entry.ChildKeys[child.Name] = childKeys;
                        }
                    }

                    // The `<r>` rows live under `<n>` and are what `GUI.dialText` walks by index
                    // (GUI.as:1770-1782). `InnerText` above flattens them into one run of prose with no
                    // separator, so keeping the rows is the only way to answer "what does line 1 say".
                    if (child.Name == "n")
                    {
                        entry.Rows = ReadRows(child);
                        entry.NChildren = ReadGrandchildren(child);
                    }

                    // The anchored link list — see Entry.InfoLinks for why InnerText cannot serve.
                    if (child.Name == "info")
                    {
                        entry.InfoLinkEntries = ReadAnchorEntries(child);
                        if (entry.InfoLinkEntries != null)
                        {
                            entry.InfoLinks = new List<string>(entry.InfoLinkEntries.Count);
                            for (int i = 0; i < entry.InfoLinkEntries.Count; i++)
                            {
                                entry.InfoLinks.Add(entry.InfoLinkEntries[i].Label);
                            }
                        }
                    }
                }

                // **FIRST wins, because that is what the Oracle's XPath does.**
                //
                // `Res.txt` runs `xl = d[clob[tip]].(@id == id); s = xl[clob[razd]][0]`
                // (Res.as:70-71) — the `[0]` is the first match in document order, so a duplicated id
                // resolves to the EARLIER row. Overwriting would resolve it to the later one, which is
                // a different string and a silent divergence rather than a crash.
                //
                // There is exactly one duplicated id in the shipped document: `<pip id="hp">` appears
                // at text_en.xml:4873 as "Health" (with an info paragraph) and again at :5019 as "HP"
                // (with none). Last-wins therefore renamed the health row on the character sheet's
                // Health sub-page and on the doctor's price list from "Health" to "HP" — two pages
                // quoting a word the Oracle does not show there. Measured, not assumed: a scan of the
                // document finds 422 `pip` rows, 421 distinct ids, one duplicate.
                if (!entries.ContainsKey(id))
                {
                    entries[id] = entry;
                }
            }

            return tables;
        }

        /// <summary>
        /// Reads the entry element's <c>s1</c>…<c>s5</c> key names into a fixed 5-slot array.
        /// <c>null</c> for an absent slot — see <see cref="Entry.Keys"/> for why the two carriers are
        /// not interchangeable.
        /// </summary>
        private static string[] ReadKeys(XmlElement element)
        {
            string[] keys = null;
            for (int i = 1; i <= 5; i++)
            {
                string value = element.GetAttribute("s" + i);
                if (string.IsNullOrEmpty(value)) continue;

                keys ??= new string[5];
                keys[i - 1] = value;
            }

            return keys;
        }

        /// <summary>
        /// Reads the <c>&lt;advice&gt;</c> block's <c>&lt;a&gt;</c> rows into a positional list —
        /// <c>Res.advText</c>'s source (<c>Res.as:266-271</c>).
        ///
        /// <para><b>Why the rows are not entries.</b> They have no <c>id</c>, so the id-keyed tables
        /// cannot hold them, and they are addressed by an index the world persists and increments
        /// (<c>World.as:659-670</c>). A tip is also the one string in the document that is pure
        /// decoration — the empty list is a legitimate state, not a parse failure.</para>
        /// </summary>
        private static List<string> ReadAdvice(XmlElement adviceElement)
        {
            List<string> lines = null;

            foreach (XmlNode child in adviceElement.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element || child.Name != "a") continue;

                lines ??= new List<string>();
                lines.Add(CleanText(child.InnerText));
            }

            return lines;
        }

        /// <summary>
        /// Reads the <c>&lt;a href="..."&gt;label&lt;/a&gt;</c> entries under an <c>&lt;info&gt;</c>
        /// child, or <c>null</c> when there are none.
        /// </summary>
        private static List<InfoLink> ReadAnchorEntries(XmlNode infoNode)
        {
            List<InfoLink> entries = null;

            foreach (XmlNode child in infoNode.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element || child.Name != "a") continue;

                var anchor = (XmlElement)child;
                entries ??= new List<InfoLink>();
                entries.Add(new InfoLink(
                    label: CleanText(anchor.InnerText),
                    href: anchor.GetAttribute("href")?.Trim()));
            }

            return entries;
        }

        /// <summary>Reads an <c>&lt;n&gt;</c> child's <c>&lt;r&gt;</c> rows, or <c>null</c> when the
        /// body is plain text.</summary>
        private static List<RawLine> ReadRows(XmlNode nNode)
        {
            List<RawLine> rows = null;

            foreach (XmlNode child in nNode.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element || child.Name != "r") continue;

                var row = (XmlElement)child;
                rows ??= new List<RawLine>();
                rows.Add(new RawLine(
                    speaker: row.GetAttribute("p"),
                    text: CleanText(row.InnerText),
                    keys: ReadKeys(row),
                    mod: ReadInt(row.GetAttribute("mod")),
                    push: ReadInt(row.GetAttribute("push")) > 0,
                    // `if(node.@m.length())` — Res.as:187. A presence test on the attribute, not on
                    // its value: `<r m='1'>` and `<r m='0'>` both take the `|` split.
                    mature: row.HasAttribute("m")));
            }

            return rows;
        }

        private static int ReadInt(string raw) =>
            int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out int value)
                ? value
                : 0;

        /// <summary>
        /// The <c>&lt;n&gt;</c> node's own children, grouped by element name and kept in document order
        /// — the <c>xml.n.t</c> / <c>xml.n.r</c> lists the Oracle indexes into
        /// (<c>PipPageInfo.as:216-223</c>). <c>null</c> when <c>&lt;n&gt;</c> has no element children.
        ///
        /// <para>Text is run through <see cref="CleanText"/>, the same pass the rows get, so a title
        /// arrives with its indentation collapsed rather than with the source file's pretty-printing
        /// baked in. Note that this is a port decision: the Oracle's <c>node.toString()</c> would keep
        /// the raw whitespace, and Flash's text field then folds it during layout. A Unity label does
        /// not fold, which is the same reason <see cref="CleanText"/> exists for rows.</para>
        /// </summary>
        private static Dictionary<string, List<string>> ReadGrandchildren(XmlNode nNode)
        {
            Dictionary<string, List<string>> children = null;

            foreach (XmlNode child in nNode.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;

                children ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
                if (!children.TryGetValue(child.Name, out List<string> texts))
                {
                    texts = new List<string>();
                    children[child.Name] = texts;
                }

                texts.Add(CleanText(child.InnerText));
            }

            return children;
        }

        /// <summary>
        /// The Oracle's <c>s.replace(/[\b\r\t]/g,"")</c> plus its <c>[br]</c> → line break
        /// (<c>Res.as:124</c>, <c>:240</c>), and the newline/indent runs the XML pretty-printer leaves
        /// inside a multi-line <c>&lt;r&gt;</c>.
        ///
        /// <para><b>Whitespace collapse is the port's addition, and it is needed.</b> A row written
        /// across several source lines (<c>begDialCP</c>'s terminal speech is) arrives with the
        /// indentation baked in; the Oracle's Flash text field folds those runs when it lays the string
        /// out, and a plain Unity label does not.</para>
        /// </summary>
        private static string CleanText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            text = text.Replace("\r", string.Empty).Replace("\t", string.Empty);
            text = text.Replace("[br]", "\n");

            var builder = new System.Text.StringBuilder(text.Length);
            bool pendingSpace = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    // Trim the run before a break, then start the next line unindented.
                    while (builder.Length > 0 && builder[builder.Length - 1] == ' ') builder.Length--;
                    builder.Append('\n');
                    pendingSpace = false;
                    continue;
                }

                if (c == ' ')
                {
                    pendingSpace = true;
                    continue;
                }

                if (pendingSpace && builder.Length > 0 && builder[builder.Length - 1] != '\n')
                {
                    builder.Append(' ');
                }

                pendingSpace = false;
                builder.Append(c);
            }

            return builder.ToString().Trim();
        }

        /// <summary>
        /// The Oracle's <c>@n</c> substitution (<c>GUI.as:1810-1818</c>, <c>Res.as:243-253</c>): for each
        /// of the five slots, replace <c>@i</c> with the name of the key that slot names.
        ///
        /// <para><b>Why the Flash span markup is not emitted.</b> The Oracle wraps the key name in
        /// <c>&lt;span class='yel'&gt;</c> / <c>'imp'</c> / <c>'r2'</c> depending on which of the three
        /// call sites it is in. Those classes are meaningless to a Unity label, and
        /// <c>PFE.UI.Common.PfeTextFormatter</c> already owns Flash-class → TMP conversion. Emitting
        /// spans here as well would give the project two formatters that can drift — the same reason
        /// this class refuses to do the <c>Res.txt</c> markup pass (see the class remarks).</para>
        /// </summary>
        /// <param name="text">The raw row or body text.</param>
        /// <param name="keys">The five key names, or <c>null</c>.</param>
        /// <param name="keyName">Resolves a key id to its caption — the Oracle's
        /// <c>Ctr.retKey</c>, which is <c>Res.txt("k", id)</c>.</param>
        public static string ApplyKeys(string text, string[] keys, Func<string, string> keyName = null)
        {
            if (string.IsNullOrEmpty(text) || keys == null) return text;

            for (int i = 1; i <= 5; i++)
            {
                string key = keys[i - 1];
                if (string.IsNullOrEmpty(key)) continue;

                string name = keyName != null ? keyName(key) : key;
                if (string.IsNullOrEmpty(name)) name = key;

                text = text.Replace("@" + i, name);
            }

            return text;
        }

        private static int CountEntries(Dictionary<string, Dictionary<string, Entry>> tables)
        {
            int total = 0;
            foreach (Dictionary<string, Entry> table in tables.Values) total += table.Count;
            return total;
        }

        // ── Lookup ────────────────────────────────────────────────────────────

        /// <summary>How many entries a table holds, by its full name. Zero when the table is absent.</summary>
        public int CountOf(string table)
        {
            if (table == null) return 0;
            return _active.TryGetValue(table, out Dictionary<string, Entry> entries) ? entries.Count : 0;
        }

        // ── Raw-table lookup — the `txt` table ────────────────────────────────

        /// <summary>
        /// The Oracle's <c>Res.d.txt.(@id == id)</c> — a lookup <b>by element name</b>, not through
        /// <c>Res.clob</c>.
        ///
        /// <para><b>Why this cannot go through <see cref="TableFor"/>.</b> <c>Res.clob</c> is the
        /// one-letter alias table, and it has no <c>txt</c> entry — because <c>txt</c> is never reached
        /// through an alias. <c>Res.txt("g", id)</c> and <c>Res.pipText(id)</c> go through the alias map;
        /// the two <b>script-facing</b> readers do not:
        /// <c>Res.messText</c> writes <c>d.txt.(@id == id)</c> (<c>Res.as:166</c>) and
        /// <c>GUI.dialText</c> writes <c>Res.d.txt.(@id == id)</c> (<c>GUI.as:1761</c>). So
        /// <c>beginMess</c>, <c>begDial</c>, <c>trWalk</c> — every message the campaign opens with — are
        /// rows of a table the alias map cannot name, and a port that only had
        /// <see cref="Text"/> could not resolve a single one of them.</para>
        /// </summary>
        /// <returns><c>true</c> when the table, the entry and the child all exist.</returns>
        public bool TryGetInTable(string table, string id, int razd, out string text)
        {
            text = null;
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(id)) return false;

            string child = ChildFor(razd);
            if (child == null) return false;

            if (!TryFind(_active, table, id, child, out Entry entry, out text))
            {
                // Res.as:168-171 / :76-86 — the default language is the fallback for a missing key.
                if (!TryFind(_fallback, table, id, child, out entry, out text)) return false;
            }

            if (entry.HasMatureVariant)
            {
                string[] parts = text.Split('|');
                if (parts.Length >= 2) text = parts[MatureContentFilter ? 1 : 0];
            }

            return true;
        }

        /// <summary>
        /// The Oracle's <c>Res.d.txt.(@id == id)</c> at a named child, or <c>null</c>. Unlike
        /// <see cref="Text"/> this does <b>not</b> synthesise a <c>*table_id</c> marker — the two
        /// script-facing readers both treat a miss as "no message" (<c>GUI.as:1766-1769</c>,
        /// <c>Res.as:172-173</c>), and a marker would be rendered as visible prose.</summary>
        public string TextInTable(string table, string id, int razd = 0) =>
            TryGetInTable(table, id, razd, out string text) ? text : null;

        /// <summary>
        /// An entry element's own attribute — <c>imp</c>, <c>m</c>, <c>s1</c>…<c>s5</c>, <c>st</c>.
        ///
        /// <para><c>Res.messText</c> gates on <c>@imp</c> (<c>Res.as:174-178</c>) and reads the entry's
        /// <c>s1</c>…<c>s5</c> for the <c>@n</c> substitution (<c>:243-253</c>); both are attributes of
        /// the element, not of a child, so neither <see cref="TryGetInTable"/> nor the child dictionary
        /// can reach them.</para>
        /// </summary>
        public string EntryAttribute(string table, string id, string attribute)
        {
            Entry entry = FindEntry(table, id);
            if (entry == null || string.IsNullOrEmpty(attribute)) return null;

            switch (attribute)
            {
                case "imp": return entry.Importance.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case "m": return entry.HasMatureVariant ? "1" : null;
            }

            if (attribute.Length == 2 && attribute[0] == 's' &&
                attribute[1] >= '1' && attribute[1] <= '5' && entry.Keys != null)
            {
                return entry.Keys[attribute[1] - '1'];
            }

            return null;
        }

        /// <summary>
        /// The <c>s1</c>…<c>s5</c> the <b>entry</b> itself carries — the first of <c>Res.txt</c>'s two
        /// substitution passes (<c>Res.as:110-112</c>).
        ///
        /// <para>The array form, because <see cref="ApplyKeys"/> takes one. <see cref="EntryAttribute"/>
        /// reaches the same values one string at a time, which is enough for a caller that wants one
        /// name and not for one that has to substitute.</para>
        /// </summary>
        public string[] KeysOfEntry(string table, string id) => FindEntry(table, id)?.Keys;

        /// <summary>
        /// The <c>s1</c>…<c>s5</c> the <b>child</b> a <paramref name="razd"/> selects itself carries —
        /// the second of <c>Res.txt</c>'s two substitution passes (<c>Res.as:116-119</c>).
        ///
        /// <para><b>Both passes matter and they are not redundant.</b> <c>Res.as:108-119</c> reads the
        /// entry's own <c>@s1</c> first and the child's second, each overwriting the same <c>@n</c>
        /// slot in the same string. A caller that reads only <see cref="EntryAttribute"/>'s
        /// <c>s1</c>…<c>s5</c> substitutes nothing for a row that hangs its placeholders on the child,
        /// which is exactly what <c>&lt;mess s1="keyDef"&gt;</c> does. See
        /// <see cref="Entry.ChildKeys"/>.</para>
        ///
        /// <returns>The 5-slot array, or <c>null</c> when the entry, the child or its attributes are
        /// absent. Slot <i>i</i> is <c>Keys[i - 1]</c>, an absent slot is <c>null</c>.</returns>
        /// </summary>
        public string[] KeysOfChild(string table, string id, int razd)
        {
            string child = ChildFor(razd);
            if (child == null) return null;

            Entry entry = FindEntry(table, id);
            if (entry?.ChildKeys == null) return null;

            return entry.ChildKeys.TryGetValue(child, out string[] keys) ? keys : null;
        }

        /// <summary>
        /// The number of spoken lines an entry has. <c>0</c> means the body is plain text rather than a
        /// list of <c>&lt;r&gt;</c> rows, which is the case <c>GUI.dialText</c> handles by rendering the
        /// <c>n</c> node directly (<c>GUI.as:1770-1784</c>).
        /// </summary>
        public int DialogueRowCount(string table, string id) => FindEntry(table, id)?.Rows?.Count ?? 0;

        /// <summary>
        /// Resolves row <paramref name="index"/> of an entry, with the <c>@n</c> key substitution already
        /// applied.
        ///
        /// <para><b>Index is the Oracle's <c>@n</c> and is zero-based, exactly as <c>GUI.dialText</c>
        /// treats it</b> — <c>begDial @n="0"</c> is "What happened? Where am I?" and <c>@n="2"</c> is
        /// "I`d better get going". A one-based reading here would shift the whole monologue.</para>
        /// </summary>
        /// <returns><c>false</c> when there is no such row — the Oracle's <c>return false</c> at
        /// <c>GUI.as:1778-1781</c>, which is what tells <c>Script.step</c> the monologue is over.</returns>
        public bool TryGetDialogueRow(string table, string id, int index, out DialogueRow row)
        {
            row = default;
            if (index < 0) return false;

            List<RawLine> rows = FindEntry(table, id)?.Rows;
            if (rows == null || index >= rows.Count) return false;

            RawLine raw = rows[index];
            row = new DialogueRow(
                speaker: raw.Speaker,
                text: ApplyKeys(raw.Text, raw.Keys, Key),
                mod: raw.Mod,
                push: raw.Push);
            return true;
        }

        /// <summary>
        /// Row <paramref name="index"/> exactly as the document holds it — the <c>@n</c> placeholders
        /// still in place, along with the speaker, the row's own key names and its <c>@m</c>.
        ///
        /// <para><b>Why a caller would want this instead of <see cref="TryGetDialogueRow"/>.</b> The
        /// resolved form substitutes the bare key <i>name</i> for <c>@n</c>; <c>Res.messText</c> wraps
        /// that name in <c>&lt;span class='yel'&gt;</c> (<c>Res.as:202-213</c>) and additionally picks a
        /// different wrapper for an <c>imp == 1</c> entry (<c>:215-233</c>). Reconstructing either from
        /// the resolved string is impossible, because the placeholder is gone by then. This is the same
        /// "raw form, resolve on read" split <see cref="ApplyKeys"/> already documents.</para>
        /// </summary>
        /// <returns><c>false</c> when there is no such row.</returns>
        public bool TryGetRawRow(string table, string id, int index, out RawLine line)
        {
            line = default;
            if (index < 0) return false;

            List<RawLine> rows = FindEntry(table, id)?.Rows;
            if (rows == null || index >= rows.Count) return false;

            line = rows[index];
            return true;
        }

        /// <summary>
        /// The whole entry as one string — the Oracle's <c>s = xml.n[0]</c> path for an entry with no
        /// <c>&lt;r&gt;</c> rows (<c>Res.as:237-240</c>), which is what <c>beginMess</c> and
        /// <c>trWalk</c> are.
        ///
        /// <para>Resolved against the <b>entry's</b> <c>s1</c>…<c>s5</c>, not a row's — the distinction
        /// <see cref="Entry.Keys"/> documents. Falls back to the rows joined by newlines when the entry
        /// has them, so a caller does not have to ask which shape it is holding.</para>
        /// </summary>
        public bool TryResolveBody(string table, string id, out string text)
        {
            text = null;
            Entry entry = FindEntry(table, id);
            if (entry == null) return false;

            if (entry.Rows is { Count: > 0 })
            {
                var builder = new System.Text.StringBuilder();
                for (int i = 0; i < entry.Rows.Count; i++)
                {
                    if (i > 0) builder.Append('\n');
                    builder.Append(ApplyKeys(entry.Rows[i].Text, entry.Rows[i].Keys, Key));
                }

                text = builder.ToString();
                return text.Length > 0;
            }

            if (!TryGetInTable(table, id, 0, out string body) || string.IsNullOrEmpty(body)) return false;

            text = ApplyKeys(CleanText(body), entry.Keys, Key);
            return text.Length > 0;
        }

        /// <summary>The entry's <c>@imp</c> — 0 when absent or unparsable.</summary>
        public int ImportanceOf(string table, string id) => FindEntry(table, id)?.Importance ?? 0;

        /// <summary>
        /// The <c>&lt;n&gt;</c> child's own children with this element name, in document order — the
        /// Oracle's <c>xml.n.t</c> / <c>xml.n.r</c> XMLList. Empty when the entry has no
        /// <c>&lt;n&gt;</c>, or the node has no child with that name.
        ///
        /// <para><b>The one caller is a note's title</b>, which is <c>xml.n.t[0]</c> with
        /// <c>xml.n.r[0]</c> as the fallback (<c>PipPageInfo.as:216-223</c>). Both are needed: the
        /// three seeded help notes author a <c>&lt;t&gt;</c>, and several terminal notes author only
        /// rows.</para>
        /// </summary>
        /// <param name="table">The table name — <c>"txt"</c> for the two script-facing readers.</param>
        /// <param name="childName">The element name under <c>&lt;n&gt;</c> — <c>"t"</c> or <c>"r"</c>.</param>
        public IReadOnlyList<string> NChildTexts(string table, string id, string childName)
        {
            Entry entry = FindEntry(table, id);
            if (entry?.NChildren == null || string.IsNullOrEmpty(childName)) return Array.Empty<string>();

            return entry.NChildren.TryGetValue(childName, out List<string> texts)
                ? (IReadOnlyList<string>)texts
                : Array.Empty<string>();
        }

        /// <summary>
        /// The <c>&lt;a&gt;</c> labels of an entry's <c>&lt;info&gt;</c> block, or an empty list —
        /// <c>Res.txt("g","inform",1)</c>'s content, one label per line.
        ///
        /// <para><b>Why not <see cref="TryGetInTable"/> at <c>razd = 1</c>.</b> That returns the
        /// child's <c>InnerText</c>, which has already lost the tag boundaries and therefore glues the
        /// six labels together. The Oracle can use the flattened form because it assigns the markup to
        /// <c>htmlText</c>; a plain-text label cannot.</para>
        /// </summary>
        public IReadOnlyList<string> InfoLinks(string table, string id)
        {
            return FindEntry(table, id)?.InfoLinks ?? (IReadOnlyList<string>)Array.Empty<string>();
        }

        /// <summary>
        /// The <c>&lt;a href="..."&gt;label&lt;/a&gt;</c> entries of an entry's <c>&lt;info&gt;</c>
        /// block, or an empty list — preserves both localized labels and target URLs for clickable
        /// main-menu links (<c>MainMenu.as:305</c>).
        /// </summary>
        public IReadOnlyList<InfoLink> InfoLinkEntries(string table, string id)
        {
            return FindEntry(table, id)?.InfoLinkEntries ?? (IReadOnlyList<InfoLink>)Array.Empty<InfoLink>();
        }

        /// <summary>
        /// Whether an entry with this id exists in the table, in either document.
        ///
        /// <para><b>A question distinct from "does it have a child".</b> <c>Res.messText</c> asks it
        /// first and returns the empty string for a miss (<c>Res.as:169-172</c>) — before it ever looks
        /// at <c>@imp</c> or at <c>n</c>. A caller that instead tested the <c>n</c> child would treat
        /// "entry present but bodyless" and "entry absent" as the same answer, and they are not: the
        /// first still has an <c>@imp</c> and an <c>&lt;info&gt;</c>.</para>
        /// </summary>
        public bool HasEntry(string table, string id)
        {
            if (FindEntry(table, id) != null) return true;

            // Res.as:165-171 — the default language is the fallback for a missing key.
            if (ReferenceEquals(_active, _fallback)) return false;
            return _fallback.TryGetValue(table ?? "", out Dictionary<string, Entry> entries)
                && entries.ContainsKey(id ?? "");
        }

        private Entry FindEntry(string table, string id)
        {
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(id)) return null;

            if (_active.TryGetValue(table, out Dictionary<string, Entry> entries) &&
                entries.TryGetValue(id, out Entry entry))
            {
                return entry;
            }

            return _fallback.TryGetValue(table, out entries) && entries.TryGetValue(id, out entry)
                ? entry
                : null;
        }

        /// <summary>
        /// The Oracle's lookup without its missing-key marker: <c>true</c> when the alias resolves, the
        /// entry exists, and it has the child <paramref name="razd"/> selects.
        /// </summary>
        /// <param name="alias">A <c>Res.clob</c> key — <c>"p"</c>, <c>"e"</c>, <c>"g"</c>…</param>
        /// <param name="id">The entry's <c>id</c> attribute.</param>
        /// <param name="razd">The child index: 0 = <c>n</c>, 1 = <c>info</c>, 2 = <c>mess</c>, 3 = <c>help</c>.</param>
        /// <param name="text">The resolved text, with the mature-variant split already applied.</param>
        public bool TryGet(string alias, string id, int razd, out string text)
        {
            text = null;
            if (string.IsNullOrEmpty(id)) return false;

            string table = TableFor(alias);
            string child = ChildFor(razd);
            if (table == null || child == null) return false;

            if (!TryFind(_active, table, id, child, out Entry entry, out text))
            {
                // Res.as:76-86 — the default language is the fallback for a missing key.
                if (!TryFind(_fallback, table, id, child, out entry, out text)) return false;
            }

            if (entry.HasMatureVariant)
            {
                // Res.as:100-107 — a `|`-separated pair, first part for the filtered build.
                string[] parts = text.Split('|');
                if (parts.Length >= 2) text = parts[MatureContentFilter ? 1 : 0];
            }

            return true;
        }

        private static bool TryFind(
            Dictionary<string, Dictionary<string, Entry>> tables,
            string table, string id, string child, out Entry entry, out string text)
        {
            entry = null;
            text = null;

            if (!tables.TryGetValue(table, out Dictionary<string, Entry> entries)) return false;
            if (!entries.TryGetValue(id, out entry)) return false;
            if (!entry.Children.TryGetValue(child, out text)) return false;

            return true;
        }

        /// <summary>
        /// The Oracle's <c>Res.txt</c> (<c>Res.as:55-137</c>) at the point where it returns a string.
        ///
        /// <para><b>The missing-key marker is reproduced, not replaced.</b> <c>Res.as:93-97</c>
        /// returns <c>"*" + clob[tip] + "_" + id</c> for a missing entry at <c>razd == 0</c>, and
        /// <c>""</c> for a missing child at any other <c>razd</c>. That is how the shipped game shows
        /// a key it cannot resolve — a visible <c>*pip_main4</c> on screen — and reproducing it means a
        /// caller can tell "no table" from "no such key" from "the key exists but has no description",
        /// which a silent <c>""</c> would erase. Callers that want prose instead should ask
        /// <see cref="TryGet"/>.</para>
        /// </summary>
        /// <param name="alias">A <c>Res.clob</c> key.</param>
        /// <param name="id">The entry id.</param>
        /// <param name="razd">The child index; see <see cref="TryGet"/>.</param>
        public string Text(string alias, string id, int razd = 0)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;   // Res.as:64-67

            if (TryGet(alias, id, razd, out string text)) return text;

            if (razd != 0) return string.Empty;

            return MarkerFor(alias, id);
        }

        /// <summary>
        /// The Oracle's missing-key marker (<c>Res.as:89-97</c>): <c>*table_id</c>, using the full
        /// table name (<c>e</c> → <c>*eff_food</c>, <c>p</c> → <c>*pip_drunk3</c>), and empty for the
        /// <c>obj</c> table or an unknown alias.
        /// </summary>
        public static string MarkerFor(string alias, string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;

            // Res.as:89-92 — the `obj` table never reports a miss, because an unnamed object is
            // legal and common; every other table says so loudly.
            if (alias == "o") return string.Empty;

            string table = TableFor(alias);
            return table == null ? string.Empty : "*" + table + "_" + id;
        }

        // ── The Oracle's named helpers (Res.as:139-147) ───────────────────────

        /// <summary><c>Res.pipText(id)</c> — the PipBuck's own table.</summary>
        public string Pip(string id) => Text("p", id);

        /// <summary><c>Res.guiText(id)</c> — the interface's general table.</summary>
        public string Gui(string id) => Text("g", id);

        /// <summary><c>Res.txt("e", id, razd)</c> — effect / skill / perk names and descriptions.</summary>
        public string Eff(string id, int razd = 0) => Text("e", id, razd);

        /// <summary><c>Res.txt("u", id)</c> — character names.</summary>
        public string Unit(string id) => Text("u", id);

        /// <summary><c>Res.txt("i", id)</c> — item names.</summary>
        public string Item(string id) => Text("i", id);

        /// <summary><c>Res.txt("w", id)</c> — weapon names.</summary>
        public string Weapon(string id) => Text("w", id);

        /// <summary><c>Res.txt("a", id)</c> — armour names.</summary>
        public string Armor(string id) => Text("a", id);

        /// <summary><c>Res.txt("f", id)</c> — interaction messages.</summary>
        public string Info(string id) => Text("f", id);

        /// <summary><c>Res.txt("m", id)</c> — location names.</summary>
        public string Map(string id) => Text("m", id);

        /// <summary><c>Res.txt("k", id)</c> — key names, the table <c>Ctr.retKey</c> resolves against.</summary>
        public string Key(string id) => Text("k", id);
    }
}
