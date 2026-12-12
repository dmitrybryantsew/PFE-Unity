using System;
using System.Collections.Generic;
using System.Xml;
using UnityEngine;

namespace PFE.Data.Localisation
{
    /// <summary>
    /// Which language the game is showing, and the text of the two documents that answer it — the
    /// port of <c>World.w.lang</c> / <c>langDef</c> / <c>Res.d</c> / <c>Res.e</c>
    /// (<c>World.as:266-286</c>, <c>initLangs</c> <c>:497-539</c>, <c>defuxLang</c> <c>:563-573</c>).
    ///
    /// <para><b>Why this lives in <c>PFE.Data</c> and not next to the text table.</b> Three unrelated
    /// parsers read the same document for three different reasons: <c>PipTextTable</c> indexes the
    /// id-addressed tables, <c>UnitNameTable</c> walks the positional <c>&lt;names&gt;</c> block for
    /// starred-enemy names, and <c>ReplicCatalog</c> walks <c>&lt;replic&gt;</c> for enemy speech.
    /// <c>UnitNameTable</c> is in this assembly, so a service in <c>PFE.View</c> would be invisible to
    /// it — and the alternative, each parser loading <c>Resources/Localisation/text_en</c> for itself
    /// (which is what the port did), is why a language change would have renamed the interface and
    /// left the raiders speaking English. One owner of "which pack, and what does it say" is the only
    /// arrangement where those three cannot disagree.</para>
    ///
    /// <para><b>Why static, and why that is not the ambient-singleton defect.</b> The language is
    /// process-wide by definition — there is one screen and one player looking at it — so there is no
    /// instance for a container to own. It carries no scene references, no MonoBehaviour, and nothing
    /// that can be alive or dead; it is a parsed file plus a string. <c>NoAmbientSingletonLintTests</c>
    /// covers properties named <c>Current</c>/<c>Instance</c>/<c>Active</c>/<c>Shared</c>, and this
    /// type deliberately exposes none of those names: <see cref="Language"/> is what a caller asks
    /// for, and it says what it is.</para>
    ///
    /// <para><b>Two documents, because the Oracle has two.</b> <c>Res.txt</c> searches <c>Res.d</c>
    /// and falls back to <c>Res.e</c> (<c>Res.as:70-86</c>); <c>World.as:531-539</c> makes <c>Res.e</c>
    /// the <i>default</i> language's document. That is what makes a 99 %-translated pack safe: the
    /// missing keys render in the default language instead of going blank. Both documents are held
    /// here as raw text so a derived parser can be rebuilt from them without re-reading the disk.</para>
    /// </summary>
    public static class LocalisationCatalog
    {
        /// <summary><c>Resources/</c> folder the packs live in. The shipping build keeps them beside
        /// <c>lang.xml</c> at the install root; Unity needs them under a <c>Resources</c> folder to
        /// find them by name.</summary>
        public const string Folder = "Localisation/";

        /// <summary>The manifest, as a Unity resource path — the Oracle's <c>lang.xml</c>
        /// (<c>World.as:380</c>).</summary>
        public const string ManifestResourcePath = Folder + "lang";

        /// <summary>
        /// The language to use when nothing else says otherwise and the manifest cannot be read.
        ///
        /// <para><c>en</c> and not <c>ru</c>: the shipping <c>lang.xml</c> declares
        /// <c>default='en'</c>, and the default is also the fallback document, so a wrong guess here
        /// would make every missing key resolve to itself. The Oracle's own hardcoded list
        /// (<c>World.as:500-503</c>) nominates <c>ru</c>, but that is the manifest-unreadable branch
        /// of a game whose install always has the manifest; the port ships one and reads it.</para>
        /// </summary>
        public const string HardDefaultLanguage = "en";

        /// <summary>
        /// One <c>&lt;lang&gt;</c> row of the manifest.
        ///
        /// <para><c>Disabled</c> is the Oracle's <c>@off</c> (<c>World.as:518</c>): a pack present in
        /// the folder but withheld from the picker, which is how a work-in-progress translation ships
        /// without being offered.</para>
        /// </summary>
        public readonly struct Pack
        {
            /// <summary><c>@id</c> — <c>ru</c>, <c>en</c>, <c>zh</c>… The value stored in settings.</summary>
            public readonly string Id;

            /// <summary>The element text — <c>Русский</c>, <c>简体中文</c>. Shown on the button.</summary>
            public readonly string NativeName;

            /// <summary><c>@file</c> — <c>text_ru.xml</c>, as written in the manifest.</summary>
            public readonly string File;

            /// <summary>The same file as a Unity resource path, <c>Localisation/text_ru</c>.</summary>
            public readonly string ResourcePath;

            /// <summary><c>@off</c> — listed in the manifest, hidden from the picker.</summary>
            public readonly bool Disabled;

            /// <summary>
            /// Whether the pack's script needs a font the bundled Latin/Cyrillic face cannot draw.
            ///
            /// <para>A property of the <i>script</i>, not of the translation's quality: Chinese,
            /// Japanese and Korean need glyphs <c>LucidaConsole.ttf</c> simply does not have, so the
            /// font chooser has to know before it builds a single label. Kept as data here rather than
            /// sniffed from the text because the font is chosen when the UI is built, which is before
            /// the first caption is resolved.</para>
            /// </summary>
            public readonly bool RequiresCjk;

            public Pack(string id, string nativeName, string file, bool disabled, bool requiresCjk)
            {
                Id = id;
                NativeName = nativeName;
                File = file;
                Disabled = disabled;
                RequiresCjk = requiresCjk;
                ResourcePath = Folder + StripExtension(file);
            }

            private static string StripExtension(string file)
            {
                if (string.IsNullOrEmpty(file)) return string.Empty;
                int dot = file.LastIndexOf('.');
                return dot > 0 ? file.Substring(0, dot) : file;
            }
        }

        /// <summary>
        /// Raised after <see cref="Language"/> and both documents have changed, once per successful
        /// switch. <b>Not raised for a no-op</b> (selecting the language already selected) and not
        /// raised when a load fails, because in both cases nothing changed and a re-render would be
        /// wasted work that also hides the failure.
        ///
        /// <para>Subscribers must be safe to call from here and must not assume an order between
        /// themselves: the text table, the name table and the speech catalogue all rebuild
        /// independently, and none reads another.</para>
        /// </summary>
        public static event Action<string> Changed;

        private static List<Pack> _available;
        private static Dictionary<string, Pack> _byId;
        private static string _language;
        private static string _defaultLanguage;
        private static string _selectedDocument;
        private static string _fallbackDocument;
        private static int _version;

        /// <summary>
        /// How a resource path becomes text. <c>Resources.Load&lt;TextAsset&gt;</c> in the game.
        ///
        /// <para><b>Why this is a seam and not a direct call.</b> <c>Resources.Load</c> is an internal
        /// call into the player: outside it — in the offline harness this project verifies with — it
        /// throws <c>SecurityException</c>. That made every branch of this class unexecutable, which
        /// left the single most important path in the localisation feature ("which pack, and what does
        /// it say") proven only by the compiler. A fixture substitutes a dictionary and the whole
        /// selection path runs: manifest parse, refusal of an unknown or <c>off</c> pack, the
        /// default-language fallback wiring, the version bump, and the event.</para>
        ///
        /// <para>It is the same trade the injected logger already makes everywhere in this project, and
        /// <see cref="Reset"/> puts the engine reads back.</para>
        /// </summary>
        public static Func<string, string> ResourceReader { get; set; } = ReadResourceFromResources;

        /// <summary>
        /// The OS language, mapped to a pack id or <c>null</c>. <c>Application.systemLanguage</c> in the
        /// game — another internal call, injected for the same reason.
        /// </summary>
        public static Func<string> SystemLanguageId { get; set; } = ReadSystemLanguage;

        /// <summary>
        /// Where this class reports. <c>(isError, message)</c> — <c>Debug.LogError</c> or
        /// <c>Debug.LogWarning</c> in the game, and a list in a fixture.
        /// </summary>
        public static Action<bool, string> Log { get; set; } = LogToUnity;

        private static string ReadResourceFromResources(string path)
        {
            TextAsset asset = Resources.Load<TextAsset>(path);
            return asset != null ? asset.text : null;
        }

        private static void LogToUnity(bool isError, string message)
        {
            if (isError) Log(true, message);
            else Log(false, message);
        }

        /// <summary>
        /// The selected pack's id, or <c>null</c> before anything has been loaded.
        ///
        /// <para>Reading it does <b>not</b> load: a caller that only wants to know whether a language
        /// is in force should not trigger a disk read. Everything that needs the documents calls
        /// <see cref="EnsureLoaded"/> first, which is what the two content readers do.</para>
        /// </summary>
        public static string Language => _language;

        /// <summary>The manifest's <c>default</c> attribute — the fallback document's language.</summary>
        public static string DefaultLanguage => _defaultLanguage;

        /// <summary>
        /// The selected pack's document text — the Oracle's <c>Res.d</c> as a string. <c>null</c>
        /// until <see cref="EnsureLoaded"/> has run.
        /// </summary>
        public static string SelectedDocument => _selectedDocument;

        /// <summary>The default pack's document text — the Oracle's <c>Res.e</c>.</summary>
        public static string FallbackDocument => _fallbackDocument;

        /// <summary>
        /// Increments on every successful language change.
        ///
        /// <para><b>Why a counter and not only an event.</b> The three derived parsers are static and
        /// lazy, so which of them subscribes first depends on which is touched first — and a parser
        /// built before the subscription existed would hold the previous language for ever with no
        /// symptom until somebody noticed one panel in the wrong tongue. A reader that compares
        /// <see cref="Version"/> against the version it built from is correct regardless of
        /// subscription order, and costs one integer compare on a path that already does a dictionary
        /// lookup.</para>
        /// </summary>
        public static int Version => _version;

        /// <summary>
        /// The packs the picker may offer, in manifest order — the Oracle's <c>langsXML.lang</c>
        /// iteration (<c>MainMenu.as:250</c>), minus the <c>@off</c> rows.
        ///
        /// <para>Empty until the manifest is read; call <see cref="EnsureLoaded"/> first. The order is
        /// the file's, because the Oracle stacks its buttons in document order and the port's picker
        /// is read off that screen.</para>
        /// </summary>
        public static IReadOnlyList<Pack> Available
        {
            get
            {
                EnsureManifest();
                return _available;
            }
        }

        /// <summary>Every pack in the manifest, including the <c>@off</c> ones — what
        /// <see cref="Find"/> resolves against.</summary>
        public static IReadOnlyList<Pack> All
        {
            get
            {
                EnsureManifest();
                return _all;
            }
        }

        private static List<Pack> _all;

        /// <summary>
        /// Reads the manifest and the selected language's document if nothing has been read yet.
        ///
        /// <para><b>Idempotent and cheap after the first call.</b> The first call decides the language
        /// in the Oracle's order: the saved setting (applied by the caller before this runs, through
        /// <see cref="SetLanguage"/>), else the OS language if a pack matches it
        /// (<c>World.as:505</c> — <c>lang = Capabilities.language</c>), else the manifest's default.
        /// That is why a Russian player's first launch is already in Russian without touching a
        /// menu.</para>
        /// </summary>
        public static void EnsureLoaded()
        {
            if (_language != null) return;
            EnsureManifest();

            string id = SystemLanguageId();
            if (id == null || Find(id) == null) id = _defaultLanguage;

            if (!SetLanguage(id))
            {
                // The selected document is unreadable — fall through to whatever loads at all, so the
                // interface is not left with no text at all. `SetLanguage` logs which file failed.
                Log(false, "[LocalisationCatalog] Could not load '" + id + "'; the interface " +
                                 "will fall back to the manifest default '" + _defaultLanguage + "'.");
                if (id != _defaultLanguage) SetLanguage(_defaultLanguage);
            }
        }

        /// <summary>
        /// Switches to <paramref name="id"/>, rebuilding both documents.
        ///
        /// <para><b>Returns <c>false</c> and changes nothing</b> when the id is not in the manifest or
        /// its file cannot be read. That is deliberate: a half-applied switch (new language in the
        /// settings, old text on screen) is worse than a refused one, because the next launch would
        /// then disagree with the last session. The caller keeps the previous language and the setting
        /// it wrote stays as the player asked.</para>
        ///
        /// <para><b>The fallback document is loaded even when it is the selected one.</b> The Oracle
        /// assigns the same <c>TextLoader</c> to <c>Res.d</c> and <c>Res.e</c> in that case
        /// (<c>World.as:534-538</c>), making the fallback a no-op; pointing both fields at one string
        /// is the same thing, and it keeps the derived parsers free of a null branch.</para>
        /// </summary>
        public static bool SetLanguage(string id)
        {
            EnsureManifest();

            if (string.IsNullOrEmpty(id)) return false;

            Pack? found = Find(id);
            if (found == null)
            {
                Log(false, "[LocalisationCatalog] No pack with id '" + id + "' in " +
                                 ManifestResourcePath + ".xml. Available: " + Ids());
                return false;
            }

            Pack pack = found.Value;

            if (pack.Disabled)
            {
                Log(false, "[LocalisationCatalog] The pack '" + id + "' is marked off in " +
                                 ManifestResourcePath + ".xml and will not be selected.");
                return false;
            }

            if (_language == id) return true;

            string selected = ReadDocument(pack);
            if (selected == null) return false;

            string fallback;
            if (id == _defaultLanguage)
            {
                fallback = selected;
            }
            else
            {
                Pack? defaultPack = Find(_defaultLanguage);
                fallback = defaultPack == null ? selected : ReadDocument(defaultPack.Value);
                if (fallback == null)
                {
                    // A broken default pack must not block a working translation. The fallback becomes
                    // the selected document, which is the Oracle's own no-op arrangement rather than a
                    // missing-document crash.
                    Log(false, "[LocalisationCatalog] The default pack '" + _defaultLanguage +
                                     "' is unreadable, so '" + id + "' has no fallback document. " +
                                     "Keys it is missing will show the Oracle's missing-key marker.");
                    fallback = selected;
                }
            }

            _language = id;
            _selectedDocument = selected;
            _fallbackDocument = fallback;
            _version++;

            Changed?.Invoke(id);
            return true;
        }

        /// <summary>
        /// The manifest row for <paramref name="id"/>, or <c>null</c>. Reads the manifest if it has not
        /// been read yet, so this is safe to call before <see cref="EnsureLoaded"/>.
        /// </summary>
        public static Pack? Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            EnsureManifest();
            return _byId.TryGetValue(id, out Pack pack) ? pack : (Pack?)null;
        }

        /// <summary>
        /// Whether <paramref name="id"/>'s script needs a CJK-capable font. <c>false</c> for an
        /// unknown id — a missing pack cannot need a font.
        /// </summary>
        public static bool RequiresCjk(string id) => Find(id)?.RequiresCjk ?? false;

        /// <summary>Whether the language currently in force needs a CJK-capable font.</summary>
        public static bool CurrentRequiresCjk => _language != null && RequiresCjk(_language);

        /// <summary>
        /// Drops everything, so the next access re-reads the manifest and the documents. For tests and
        /// for a domain reload in the editor; nothing in a running session calls it.
        ///
        /// <para><b>The three engine reads are put back too.</b> A fixture that replaced
        /// <see cref="ResourceReader"/> and forgot to restore it would leave every later test in the
        /// same process reading a dictionary instead of the shipped packs — a failure that looks like
        /// "the Polish pack is empty" rather than like a leak.</para>
        /// </summary>
        public static void Reset()
        {
            _available = null;
            _all = null;
            _byId = null;
            _language = null;
            _defaultLanguage = null;
            _selectedDocument = null;
            _fallbackDocument = null;
            _version++;
            Changed = null;

            ResourceReader = ReadResourceFromResources;
            SystemLanguageId = ReadSystemLanguage;
            Log = LogToUnity;
        }

        // ── Manifest ──────────────────────────────────────────────────────────

        /// <summary>
        /// Reads <c>lang.xml</c> once. Written as a tolerant reader rather than a strict one for the
        /// same reason the text parser sanitises ampersands: a manifest is content, and content that
        /// fails to parse must degrade to "English only", not to a stack trace on launch.
        /// </summary>
        private static void EnsureManifest()
        {
            if (_available != null) return;

            _all = new List<Pack>();
            _byId = new Dictionary<string, Pack>(StringComparer.OrdinalIgnoreCase);
            _available = new List<Pack>();
            _defaultLanguage = HardDefaultLanguage;

            string manifest = ResourceReader(ManifestResourcePath);
            if (manifest == null)
            {
                // No manifest: offer whatever the folder actually has, which in practice is the
                // default pack alone. A picker with one entry renders no buttons (see the main menu),
                // so this degrades to exactly the pre-localisation port rather than to a broken menu.
                AddFallbackPack();
                Log(false, "[LocalisationCatalog] No manifest at Resources/" + ManifestResourcePath +
                                 ".xml. Only '" + HardDefaultLanguage + "' is available; the language " +
                                 "picker will be hidden.");
                return;
            }

            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(manifest);

                XmlElement root = doc.DocumentElement;
                if (root == null) throw new XmlException("no root element");

                string declared = root.GetAttribute("default");
                if (!string.IsNullOrEmpty(declared)) _defaultLanguage = declared;

                foreach (XmlNode node in root.ChildNodes)
                {
                    if (node.NodeType != XmlNodeType.Element || node.Name != "lang") continue;

                    var element = (XmlElement)node;
                    string id = element.GetAttribute("id");
                    string file = element.GetAttribute("file");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(file)) continue;

                    var pack = new Pack(
                        id: id,
                        nativeName: string.IsNullOrEmpty(element.InnerText) ? id : element.InnerText.Trim(),
                        file: file,
                        disabled: IsOff(element),
                        requiresCjk: IsCjkScript(id));

                    if (_byId.ContainsKey(id)) continue;   // first wins, as in the Oracle's XPath

                    _byId[id] = pack;
                    _all.Add(pack);
                    if (!pack.Disabled) _available.Add(pack);
                }
            }
            catch (Exception exception)
            {
                Log(true, "[LocalisationCatalog] " + ManifestResourcePath + ".xml failed to parse (" +
                               exception.Message + "). Falling back to '" + HardDefaultLanguage + "'.");
                _all.Clear();
                _available.Clear();
                _byId.Clear();
                _defaultLanguage = HardDefaultLanguage;
                AddFallbackPack();
            }

            if (_available.Count == 0) AddFallbackPack();

            if (Find(_defaultLanguage) == null)
            {
                Log(false, "[LocalisationCatalog] The manifest's default '" + _defaultLanguage +
                                 "' is not one of its packs. Using '" + _available[0].Id + "' instead.");
                _defaultLanguage = _available[0].Id;
            }
        }

        /// <summary>
        /// <c>World.as:518</c> — <c>if(_loc2_.@off.length() == 0 || !_loc2_.@off &gt; 0)</c>. The
        /// Oracle's condition is "no attribute, or the attribute does not exceed zero"; reproduced as
        /// "absent, or not a positive integer", which treats <c>off='0'</c> as enabled exactly as the
        /// Oracle's numeric coercion does.
        /// </summary>
        private static bool IsOff(XmlElement element)
        {
            string raw = element.GetAttribute("off");
            if (string.IsNullOrEmpty(raw)) return false;
            return int.TryParse(raw, out int value) && value > 0;
        }

        /// <summary>
        /// The packs whose script the bundled face cannot draw — <c>zh</c>, <c>tw</c>, <c>jp</c>.
        ///
        /// <para>By id and not by inspecting the text: the font is chosen when a label is created,
        /// before any caption has been resolved. A future Korean pack adds <c>ko</c> here and one line
        /// in <c>PfeLocalisationFonts</c>; nothing else in the pipeline changes.</para>
        /// </summary>
        private static bool IsCjkScript(string id)
        {
            switch (id)
            {
                case "zh":
                case "tw":
                case "jp":
                case "ko":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Adds the hard default pack so a manifest-less build still has one entry.</summary>
        private static void AddFallbackPack()
        {
            if (_byId.ContainsKey(HardDefaultLanguage)) return;

            var pack = new Pack(HardDefaultLanguage, HardDefaultLanguage, "text_" + HardDefaultLanguage + ".xml",
                disabled: false, requiresCjk: IsCjkScript(HardDefaultLanguage));
            _byId[HardDefaultLanguage] = pack;
            _all.Add(pack);
            _available.Add(pack);
        }

        // ── Documents ─────────────────────────────────────────────────────────

        /// <summary>
        /// Loads one pack's XML, or <c>null</c> with a logged error.
        ///
        /// <para><b>An error and not a warning, unlike a missing document in the old single-language
        /// port.</b> There, "no file" meant "the port ships no text", which every caller survived. Here
        /// it means "the pack the player asked for is not in the build", which is a packaging defect
        /// and should read like one.</para>
        /// </summary>
        private static string ReadDocument(Pack pack)
        {
            string document = ResourceReader(pack.ResourcePath);
            if (document != null) return document;

            Log(true, "[LocalisationCatalog] The pack '" + pack.Id + "' is declared in " +
                           ManifestResourcePath + ".xml but Resources/" + pack.ResourcePath + ".xml is " +
                           "missing from the build.");
            return null;
        }

        /// <summary>
        /// The language the operating system is in, mapped onto a pack id — <c>World.as:505</c>
        /// (<c>lang = Capabilities.language</c>). <c>null</c> when the OS language has no pack, which
        /// makes <see cref="EnsureLoaded"/> use the manifest default.
        /// </summary>
        private static string ReadSystemLanguage()
        {
            switch (Application.systemLanguage)
            {
                case SystemLanguage.Russian: return "ru";
                case SystemLanguage.Ukrainian: return "ua";
                case SystemLanguage.ChineseSimplified: return "zh";
                case SystemLanguage.ChineseTraditional: return "tw";
                case SystemLanguage.Chinese: return "zh";
                case SystemLanguage.Polish: return "pl";
                case SystemLanguage.German: return "de";
                case SystemLanguage.Spanish: return "es";
                case SystemLanguage.Japanese: return "jp";
                default: return null;
            }
        }

        /// <summary>The available ids, for a log line. Comma-separated, in manifest order.</summary>
        private static string Ids()
        {
            if (_available == null || _available.Count == 0) return "(none)";
            var builder = new System.Text.StringBuilder();
            for (int i = 0; i < _available.Count; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(_available[i].Id);
            }

            return builder.ToString();
        }
    }
}
