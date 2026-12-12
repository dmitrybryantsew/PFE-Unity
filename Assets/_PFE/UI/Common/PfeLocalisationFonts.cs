using PFE.Data.Localisation;
using UnityEngine;

namespace PFE.UI.Common
{
    /// <summary>
    /// The interface typeface, chosen for the script the current language needs.
    ///
    /// <para><b>Why this cannot be one bundled font.</b> The port ships <c>LucidaConsole.ttf</c>, which
    /// is the Oracle's own face and is what the whole interface is measured against. It covers Latin
    /// and Cyrillic — so Russian, Ukrainian, Polish, German and Spanish all render exactly as the
    /// original does — and it has <b>no CJK glyphs at all</b>. Selecting 简体中文 with that font
    /// produces a screen of empty boxes, which looks like a broken translation rather than a missing
    /// typeface, and no amount of text-table work fixes it. The font is therefore chosen per script,
    /// not per build.</para>
    ///
    /// <para><b>Why an OS-font chain and not a bundled CJK face.</b> A Noto Sans CJK or Source Han
    /// face is 15–20 MB per weight and would have to be licensed and imported; the shipping game
    /// itself relies on the system's fonts for CJK, which is why <c>text_zh.xml</c> exists without a
    /// font beside it. <c>Font.CreateDynamicFontFromOSFont(string[], size)</c> takes a fallback chain
    /// and resolves per glyph, so one chain covers every script the game ships: the first three names
    /// are the monospace faces the interface is designed around, and the rest are the CJK faces present
    /// on Windows, macOS and Linux respectively. A shipping build that wants determinism bundles a CJK
    /// face and puts it at the head of the chain — nothing else in the pipeline changes.</para>
    ///
    /// <para><b>Why the cache is keyed by chain and size.</b> A dynamic font's atlas is built per font
    /// object, so two labels at different sizes sharing one object would blur one of them — and a
    /// Chinese label cannot share the object a Russian one uses, because they were built from different
    /// faces. Sizes are few (the interface uses 14–24) and the objects are cheap, but they must not be
    /// created per label — <c>CreateDynamicFontFromOSFont</c> enumerates installed fonts.</para>
    /// </summary>
    public static class PfeLocalisationFonts
    {
        /// <summary>
        /// The fallback chain, in priority order.
        ///
        /// <para><b>Order matters and is not alphabetical.</b> <c>Lucida Console</c> is the Oracle's
        /// face and must win wherever it has the glyph, so the interface keeps its measurements in
        /// Latin and Cyrillic. <c>Consolas</c> and <c>DejaVu Sans Mono</c> are the same-width
        /// substitutes for a machine without it (the second is Linux's). The CJK faces come last so
        /// they only ever supply glyphs the first three cannot draw: <c>Microsoft YaHei</c> (Simplified
        /// Chinese, Windows), <c>MS Gothic</c> (Japanese, Windows), <c>MingLiU</c> (Traditional Chinese,
        /// Windows), <c>PingFang SC</c> and <c>Hiragino Sans</c> (macOS), <c>Noto Sans CJK SC</c>
        /// (Linux).</para>
        /// </summary>
        public static readonly string[] InterfaceFontNames =
        {
            "Lucida Console",
            "Consolas",
            "DejaVu Sans Mono",
            "Courier New",
            "Microsoft YaHei",
            "MS Gothic",
            "MingLiU",
            "SimSun",
            "PingFang SC",
            "Hiragino Sans",
            "Noto Sans CJK SC",
        };

        /// <summary>
        /// The faces for a language that the bundled font already covers. <c>Lucida Console</c> first,
        /// because that is the Oracle's own face and the interface is measured against it.
        /// </summary>
        private static readonly string[] LatinFontNames =
        {
            "Lucida Console",
            "Consolas",
            "DejaVu Sans Mono",
            "Courier New",
        };

        /// <summary>
        /// The faces for a CJK language, <b>ordered so the language's own face comes first</b>.
        ///
        /// <para><b>Why the order cannot be shared with <see cref="LatinFontNames"/>.</b> A Chinese
        /// label drawn through a chain that begins with a Latin face is only correct if Unity falls back
        /// per <i>glyph</i> through <c>Font.fontNames</c>. That is what the array overload of
        /// <c>CreateDynamicFontFromOSFont</c> is for and what the shipping game relies on, but it is not
        /// worth betting the whole Chinese, Traditional and Japanese localisations on: if the first
        /// available face is used instead, the player gets a screen of empty boxes. Putting the CJK face
        /// at the head makes the result the same under either behaviour, and costs nothing — these faces
        /// carry Latin and Cyrillic too, so mixed text still renders.</para>
        ///
        /// <para>Traditional Chinese is not Simplified with different glyph shapes — <c>MingLiU</c>
        /// renders 說 where <c>YaHei</c> renders 说 — and Japanese is not either. So the list is chosen
        /// per language rather than "CJK".</para>
        /// </summary>
        private static string[] CjkFontNames(string languageId)
        {
            switch (languageId)
            {
                case "jp":
                    return new[]
                    {
                        "MS Gothic", "Yu Gothic", "Meiryo", "MS Mincho",
                        "Microsoft YaHei", "MingLiU", "SimSun",
                        "Hiragino Sans", "PingFang SC", "Noto Sans CJK JP",
                    };
                case "tw":
                    return new[]
                    {
                        "MingLiU", "PMingLiU", "Microsoft JhengHei",
                        "SimSun", "Microsoft YaHei", "MS Gothic",
                        "PingFang TC", "Noto Sans CJK TC",
                    };
                default:
                    return new[]
                    {
                        "Microsoft YaHei", "SimSun", "NSimSun",
                        "MS Gothic", "MingLiU",
                        "PingFang SC", "Hiragino Sans", "Noto Sans CJK SC",
                    };
            }
        }

        /// <summary>
        /// Fonts by <c>"&lt;chain&gt;/&lt;size&gt;"</c>, because a CJK language and a Latin one need
        /// different objects at the same size.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<string, Font> Cache =
            new System.Collections.Generic.Dictionary<string, Font>();

        /// <summary>
        /// The interface font at <paramref name="size"/>, for the language in force, or Unity's built-in
        /// Arial when no listed face exists on this machine.
        ///
        /// <para><b>Arial is the last resort and it is not a silent one.</b> It cannot draw CJK either,
        /// so a machine with none of the CJK faces will show boxes for Chinese — but it will at least
        /// show Latin and Cyrillic, and the alternative (returning <c>null</c>) renders no text at all,
        /// which for a device whose entire content is text is the worse failure.</para>
        /// </summary>
        public static Font CreateInterfaceFont(int size)
        {
            bool cjk = CurrentNeedsCjk;
            string key = (cjk ? "cjk:" + (LocalisationCatalog.Language ?? "?") : "latin") + "/" + size;

            if (Cache.TryGetValue(key, out Font cached) && cached != null) return cached;

            string[] chain = cjk ? CjkFontNames(LocalisationCatalog.Language) : LatinFontNames;

            Font font = null;
            try
            {
                font = Font.CreateDynamicFontFromOSFont(chain, size);
            }
            catch (System.Exception exception)
            {
                Debug.LogWarning("[PfeLocalisationFonts] Could not build the interface font chain (" +
                                 exception.Message + "). Falling back to Arial.");
            }

            if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");

            Cache[key] = font;
            return font;
        }

        /// <summary>
        /// Whether the language in force needs glyphs the bundled face does not have — the test a
        /// caller uses to decide between the composition's authentic font and
        /// <see cref="CreateInterfaceFont"/>.
        /// </summary>
        public static bool CurrentNeedsCjk => LocalisationCatalog.CurrentRequiresCjk;

        /// <summary>
        /// Whether <paramref name="font"/> can draw the language in force.
        ///
        /// <para><b>Only the CJK case is answerable.</b> Unity's <c>Font.HasCharacter</c> exists for
        /// dynamic fonts but not for the imported <c>LucidaConsole.ttf</c> asset, so a general
        /// "can this font draw this text" test is not available. The one question that matters is
        /// "does this language need CJK", and the bundled face demonstrably does not, so that is what
        /// this answers.</para>
        /// </summary>
        public static bool IsUsableForCurrentLanguage(Font font)
        {
            if (font == null) return false;
            return !CurrentNeedsCjk;
        }

        /// <summary>
        /// Whether <paramref name="font"/> is one of the objects this class built.
        ///
        /// <para><b>This is the difference between "a face we chose" and "a face the screen owns".</b> A
        /// label carrying a chain font must be re-pointed when the language changes, because that font
        /// object was built for the old script — Chinese glyph shapes for Russian text is wrong even
        /// though it renders. A label carrying the composition's own asset must be left alone unless
        /// CJK forces a swap, or the PipBuck would silently lose the Oracle's face the first time a
        /// player looked at the Russian pack after trying Chinese.</para>
        /// </summary>
        public static bool IsChainFont(Font font)
        {
            if (font == null) return false;

            foreach (Font built in Cache.Values)
            {
                if (ReferenceEquals(built, font)) return true;
            }

            return false;
        }

        /// <summary>
        /// Gives one label a font that can draw the current language.
        ///
        /// <para><b>Three cases, and only three.</b> The language needs CJK — the chain for that script,
        /// unconditionally. The language does not, and the caller named the face the screen owns —
        /// that face. The language does not, and the label carries a chain font — the chain for the new
        /// script, so switching Chinese back to Russian restores the interface's own typeface instead
        /// of leaving every caption in YaHei. A label carrying any other face is not this class's to
        /// touch.</para>
        ///
        /// <para><b>Idempotent by reference comparison.</b> The chain font is cached, so the second call
        /// for the same label compares two references and returns. That is what makes it safe to call
        /// from a label's own <c>Refresh</c>, which runs on every language change and can be called by
        /// hand.</para>
        /// </summary>
        public static void RepairFont(UnityEngine.UI.Text text, Font authentic = null)
        {
            if (text == null) return;

            Font correct;
            if (CurrentNeedsCjk) correct = CreateInterfaceFont(text.fontSize);
            else if (authentic != null) correct = authentic;
            else if (IsChainFont(text.font)) correct = CreateInterfaceFont(text.fontSize);
            else return;

            if (ReferenceEquals(text.font, correct)) return;

            text.font = correct;
        }

        /// <summary>
        /// Repairs every label under <paramref name="root"/> — the subtree pass a screen runs once per
        /// language change, for the labels that are not <c>LocalisedText</c> bindings (list rows, item
        /// names, anything rebuilt on demand rather than bound).
        ///
        /// <para><b>Cheap when it does not apply.</b> For Latin and Cyrillic
        /// <see cref="CurrentNeedsCjk"/> is false and <paramref name="authentic"/> is normally already
        /// the font in place, so the pass compares references and writes nothing.</para>
        /// </summary>
        public static void RepairFonts(GameObject root, Font authentic = null)
        {
            if (root == null) return;

            UnityEngine.UI.Text[] labels = root.GetComponentsInChildren<UnityEngine.UI.Text>(true);
            for (int i = 0; i < labels.Length; i++) RepairFont(labels[i], authentic);
        }

        /// <summary>
        /// Drops the cache. For a test, and for an editor domain reload that destroyed the font
        /// objects the cache still names.
        /// </summary>
        public static void Reset() => Cache.Clear();
    }
}
