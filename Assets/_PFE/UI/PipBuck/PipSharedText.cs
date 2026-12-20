using UnityEngine;
using PFE.UI.Common;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// The two things every Pip-Boy page that describes an element needs and none of them owns:
    /// the <c>AllData</c> source text and the Oracle's colour spans.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this exists.</b> Both lived as <c>private static</c> members of
    /// <c>PipPageInvView</c> until the STAT page grew an info pane. A private static cannot be shared,
    /// so the only two options were to copy them or to promote them — and a copy is exactly the bug
    /// this change set is fixing: two pages that describe the same perk, from two readers, that can
    /// drift apart one edit at a time. Promoting them means the INV page and the STAT page cannot
    /// disagree about what <c>.yel</c> is, or about which <c>AllData</c> text they parsed.</para>
    ///
    /// <para><b>The load is still once per device.</b> <see cref="AllData"/> keeps the lazy
    /// <c>Resources.Load</c> the inventory page already had, including the <c>_allDataRead</c> latch
    /// that makes an absent asset a one-time miss instead of a <c>Resources.Load</c> per row. The
    /// asset is 1.75 MiB and <c>GameManager</c> already documents the cost; a second independent load
    /// would double it.</para>
    ///
    /// <para><b>The spans are the Oracle's hex values, not new ones.</b> They come from
    /// <see cref="FlashTextStyle"/>, which derives them from the same table the Flash markup used
    /// (<c>PipPage.as</c>'s <c>.yel</c>/<c>.red</c>/<c>.mass</c> style entries), so a stat line and a
    /// bar tint cannot disagree.</para>
    /// </remarks>
    public static class PipSharedText
    {
        private const string SpanClose = "</color>";
        private const string Quote = "\"";

        /// <summary><c>.red</c> — an unmet requirement.</summary>
        public const string RedOpen = "<color=" + Quote + FlashTextStyle.PageRed + Quote + ">";

        /// <summary><c>.yel</c> — a value the Oracle wants read first.</summary>
        public const string YelOpen = "<color=" + Quote + FlashTextStyle.PageYel + Quote + ">";

        /// <summary><c>.mass</c> — the hard-mode mass rows on the right monitor.</summary>
        public const string MassOpen = "<color=" + Quote + FlashTextStyle.PageMass + Quote + ">";

        /// <summary><c>.red</c> around <paramref name="text"/>.</summary>
        public static string Red(string text) => RedOpen + text + SpanClose;

        /// <summary><c>.yel</c> around <paramref name="text"/>.</summary>
        public static string Yel(string text) => YelOpen + text + SpanClose;

        /// <summary><c>.mass</c> around <paramref name="text"/>.</summary>
        public static string Mass(string text) => MassOpen + text + SpanClose;

        /// <summary><c>.blu</c> around <paramref name="text"/>.</summary>
        public static string Blue(string text) =>
            "<color=" + Quote + FlashTextStyle.PageBlu + Quote + ">" + text + SpanClose;

        /// <summary><c>.pink</c> around <paramref name="text"/> — the Oracle's skill-up colour.</summary>
        public static string Pink(string text) =>
            "<color=" + Quote + FlashTextStyle.PagePink + Quote + ">" + text + SpanClose;

        /// <summary>
        /// <c>PipPage.setTopText</c>'s markup pass: <c>Res.txt(..., 0, true)</c> turns <c>[</c>/<c>]</c>
        /// into the yellow style, then the page replaces <c>@</c> with a line break
        /// (<c>PipPage.as:1496-1510</c>).
        /// </summary>
        public static string TopText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            return PfeTextFormatter.Format(raw, FlashStyleSheet.Page).Replace("@", "\n");
        }

        private static readonly string[] RainbowColours =
        {
            FlashTextStyle.PageRed, FlashTextStyle.PageOr, FlashTextStyle.PageYel,
            FlashTextStyle.PageGreen, FlashTextStyle.PageBlu, FlashTextStyle.PagePurp,
        };

        /// <summary>
        /// <c>Res.rainbow</c> (<c>Res.as:394-410</c>) — each character wrapped in the next of the six
        /// style-sheet colours.
        /// </summary>
        public static string Rainbow(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var sb = new System.Text.StringBuilder(text.Length * 24);
            for (int i = 0; i < text.Length; i++)
            {
                string hex = RainbowColours[i % RainbowColours.Length];
                sb.Append("<color=").Append(Quote).Append(hex).Append(Quote).Append('>')
                  .Append(text[i]).Append(SpanClose);
            }

            return sb.ToString();
        }

        private static string _allData;
        private static bool _allDataRead;

        /// <summary>
        /// <c>Resources/Loot/AllData</c> — the port's mirror of <c>AllData.as</c>'s XML literal —
        /// loaded once per device and shared by every row reader on every page. Null when absent.
        /// </summary>
        public static string AllData
        {
            get
            {
                if (!_allDataRead)
                {
                    _allDataRead = true;
                    TextAsset asset = Resources.Load<TextAsset>(PFE.Systems.Loot.LootRuntime.AllDataResourcePath);
                    _allData = asset != null ? asset.text : null;
                }
                return _allData;
            }
        }

        /// <summary>
        /// Forgets the loaded text. Tests only: the static latch means a test that seeds the asset
        /// after a previous test read it would otherwise see the old text.
        /// </summary>
        public static void ResetForTests()
        {
            _allData = null;
            _allDataRead = false;
        }
    }
}
