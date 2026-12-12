using PFE.Data.Localisation;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.UI.Common
{
    /// <summary>
    /// The one owner of the parsed localisation document — <c>Resources/Localisation/text_*.xml</c>,
    /// the file the Oracle's <c>Res.d</c>/<c>Res.e</c> hold (<c>Res.as:55-147</c>).
    ///
    /// <para><b>Why a shared provider rather than a load at each use.</b> Two subsystems need this
    /// table and they are not related: the PipBuck resolves its captions through <c>Res.pipText</c>, and
    /// the script layer resolves <c>mess</c>/<c>dial</c> through <c>Res.messText</c> and
    /// <c>GUI.dialText</c>. Each load parses the whole 800 KB document, so two loaders would parse it
    /// twice, at two moments, and could disagree about which language is in force. Caching it here
    /// means the answer to "is the Oracle's text available" is the same for both, and the warning is
    /// emitted once.</para>
    ///
    /// <para><b>Lazy, and that is deliberate.</b> The document is needed the first time a caption is
    /// asked for, not when the container is built — a test scene that never opens the PipBuck should not
    /// pay for it.</para>
    ///
    /// <para><b>One instance, swappable content.</b> <see cref="Shared"/> returns the same object for
    /// the whole session and a language change replaces what it holds
    /// (<see cref="PipTextTable.ReplaceWith"/>). Consumers therefore never re-inject: the ten settable
    /// <c>TextTable</c> properties, the PipBuck bootstrapper's reference and the VContainer
    /// <c>WithParameter&lt;PipTextTable&gt;</c> that resolved at build all keep pointing at the object
    /// whose content changed. This mirrors the Oracle, where <c>Res.d</c> is a static that
    /// <c>defuxLang</c> reassigns under every reader's feet.</para>
    /// </summary>
    public static class PfeTextTableProvider
    {
        /// <summary>
        /// The default pack, as a Unity resource path.
        ///
        /// <para><b>Kept under its old name and value</b> because <c>PipBuckBootstrapper</c> re-exports
        /// it as a <c>const</c> and the localisation lints pin the literal. It is now only the
        /// <i>fallback</i> document's path — the selected one comes from <c>lang.xml</c> through
        /// <see cref="LocalisationCatalog"/>.</para>
        /// </summary>
        public const string TextTableResourcePath = "Localisation/text_en";

        /// <summary>
        /// The live document. Identity is stable for the process; content follows the language.
        /// Never <c>null</c>, and never <see cref="PipTextTable.Empty"/> — <c>Empty</c> is a singleton
        /// other callers may legitimately hold, and adopting into it would give them a live view of the
        /// current language.
        /// </summary>
        private static readonly PipTextTable Live = PipTextTable.NewHandle();

        /// <summary>The <see cref="LocalisationCatalog.Version"/> the live document was built from.</summary>
        private static int _appliedVersion = -1;

        /// <summary>
        /// The parsed document for the language currently selected, or an empty table when no pack
        /// could be read.
        ///
        /// <para><b>Never null</b> — every lookup then misses, which is the honest answer and keeps
        /// callers free of null checks.</para>
        ///
        /// <para><b>Self-healing on read.</b> The getter compares the catalogue's version against the
        /// one the document was built from, so a language change is picked up by the very next caption
        /// even if the change happened before any consumer existed to subscribe. The event is for
        /// <i>re-rendering</i>; this check is for <i>correctness</i>, and they are separate because a
        /// missed event must not leave the wrong language on screen indefinitely.</para>
        /// </summary>
        public static PipTextTable Shared
        {
            get
            {
                Sync();
                return Live;
            }
        }

        /// <summary>The id of the pack in force — <c>"ru"</c>, <c>"en"</c>… <c>null</c> before the
        /// first read. Delegates to <see cref="LocalisationCatalog.Language"/>, which is the store of
        /// record.</summary>
        public static string Language
        {
            get
            {
                LocalisationCatalog.EnsureLoaded();
                return LocalisationCatalog.Language;
            }
        }

        /// <summary>
        /// Switches the interface's language. A thin delegate to
        /// <see cref="LocalisationCatalog.SetLanguage"/> so UI code has one thing to call: the
        /// catalogue rebuilds the documents, this provider adopts them immediately, and
        /// <c>LocalisationCatalog.Changed</c> drives the re-render.
        /// </summary>
        /// <returns><c>false</c> when the pack is absent, disabled or unreadable — in which case
        /// nothing changed and the caller should keep showing the previous language.</returns>
        public static bool SetLanguage(string id)
        {
            if (!LocalisationCatalog.SetLanguage(id)) return false;

            // Adopt now rather than on the next caption: a caller that switches language and then
            // reads a label in the same frame must not see the old one.
            Sync();
            return true;
        }

        /// <summary>
        /// Drops the cache. For a test that swaps the document under the provider, and for a
        /// domain-reload-sensitive editor path.
        /// </summary>
        public static void Reset()
        {
            LocalisationCatalog.Reset();
            Live.ReplaceWith(PipTextTable.Empty);
            _appliedVersion = -1;
        }

        /// <summary>
        /// The Oracle's weapon name — <c>Res.txt("w", id)</c>, i.e. the
        /// <c>&lt;weapon id="r32"&gt;&lt;n&gt;.32 pistol&lt;/n&gt;</c> row — or <paramref name="weaponId"/>
        /// itself when the document has no such entry.
        ///
        /// <para><b>Why not <see cref="PipTextTable.Text"/>.</b> That method reproduces the Oracle's
        /// missing-key marker (<c>*weapon_r32</c>) on purpose, because a debug surface must be able to
        /// tell "no table" from "no such key" from "the key has no description". A pickup prompt and an
        /// inventory row are not debug surfaces: they want the id, which is at least identifiable, and
        /// never an asterisk-marked internal key. So this uses <see cref="PipTextTable.TryGet"/>, which
        /// reports the miss instead of synthesising a marker.</para>
        ///
        /// <para><b>Why it lives here rather than on the weapon.</b> The names are in the localisation
        /// document, not on <c>WeaponDefinition</c> — which is why <c>WeaponDefinition.displayName</c>
        /// defaults to empty and readers need a fallback that actually resolves. Two callers need it (the
        /// world pickup's prompt and the PipBuck's weapons page), and one shared resolver is what keeps
        /// them from disagreeing.</para>
        /// </summary>
        public static string WeaponNameOrId(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId)) return string.Empty;

            return Shared.TryGet("w", weaponId, 0, out string name) && !string.IsNullOrEmpty(name)
                ? name
                : weaponId;
        }

        /// <summary>
        /// Reads and parses the document for the language currently in force, as a <b>detached</b>
        /// table — <see cref="Shared"/> is not touched.
        ///
        /// <para>For the offline harness and for a test that wants to assert on a pack other than the
        /// one in force. The runtime path is <see cref="Sync"/>, which adopts into the live handle so
        /// that existing consumers see the change.</para>
        /// </summary>
        public static PipTextTable Load()
        {
            LocalisationCatalog.EnsureLoaded();

            string selected = LocalisationCatalog.SelectedDocument;
            if (selected == null)
            {
                Debug.LogWarning("[PfeTextTableProvider] No localisation document could be read from " +
                                 "Resources/" + LocalisationCatalog.Folder + ". PipBuck captions and " +
                                 "every campaign message fall back to the port's own English, which is " +
                                 "readable but is not the Oracle's text.");
                return PipTextTable.Empty;
            }

            return ParseOrReport(selected, LocalisationCatalog.FallbackDocument, LocalisationCatalog.Language);
        }

        /// <summary>
        /// Brings the live document up to date with the catalogue. Called from the
        /// <see cref="Shared"/> getter, so it must stay cheap on the hit path: one integer compare.
        /// </summary>
        private static void Sync()
        {
            LocalisationCatalog.EnsureLoaded();

            if (_appliedVersion == LocalisationCatalog.Version) return;

            string selected = LocalisationCatalog.SelectedDocument;
            PipTextTable parsed = selected == null
                ? PipTextTable.Empty
                : ParseOrReport(selected, LocalisationCatalog.FallbackDocument, LocalisationCatalog.Language);

            Live.ReplaceWith(parsed);
            _appliedVersion = LocalisationCatalog.Version;
        }

        /// <summary>
        /// Parses, reporting a failure as an error rather than swallowing it.
        ///
        /// <para><b>Why a parse failure is loud.</b> A malformed document that silently became
        /// <see cref="PipTextTable.Empty"/> would look exactly like a missing file, and the two have
        /// different fixes — one is a packaging problem, the other a content problem. The Polish pack
        /// shipped by the original game is in fact not well-formed (<c>H&amp;H Magnum</c>), which is why
        /// <see cref="PipTextTable.Parse"/> sanitises stray ampersands; anything that still throws is a
        /// genuinely broken file and must not be mistaken for an untranslated one.</para>
        /// </summary>
        private static PipTextTable ParseOrReport(string xml, string fallbackXml, string languageId)
        {
            try
            {
                PipTextTable table = PipTextTable.Parse(xml, fallbackXml, languageId);
                if (table.IsEmpty)
                {
                    Debug.LogError("[PfeTextTableProvider] The localisation document for '" + languageId +
                                   "' parsed to zero entries. Every caption will use its fallback. The " +
                                   "file is probably truncated or is not the Oracle's <all>-rooted document.");
                }

                return table;
            }
            catch (System.Exception exception)
            {
                Debug.LogError("[PfeTextTableProvider] The localisation document for '" + languageId +
                               "' failed to parse: " + exception.Message);
                return PipTextTable.Empty;
            }
        }
    }
}
