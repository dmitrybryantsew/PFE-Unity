using System;
using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Net
{
    /// <summary>
    /// The wire layer must stay <b>text-free</b>: a multiplayer session carries ids, numbers and
    /// timestamps, and each client resolves its own display strings from its own language pack.
    ///
    /// <para><b>Why this needs a guard at all.</b> A localised string that reached the wire would not
    /// fail a test or throw: it would work perfectly on two machines set to the same language and turn
    /// into mojibake — or a silently different sentence — the moment the peers disagree. Worse, it would
    /// be <i>sticky</i>: the sender's language would be baked into a replicated value that the receiver
    /// then renders, so the Russian player's client would show English item names because the host
    /// happens to run in English. Nothing about that shows up as a bug in a single-player run, which is
    /// how this port is normally exercised.</para>
    ///
    /// <para><b>What is allowed, and why the boundary sits here.</b> Resolving a <i>received id</i> into
    /// a local caption is correct and happens in <c>PfeLootAndLandReplicationHandler</c>, which asks
    /// <c>PfeTextTableProvider</c> for a name after reading <c>grant.ItemId</c> off the wire. That file
    /// is not in the wire layer. The invariant is therefore about <c>Assets/PfeNet/Core</c> — the
    /// contract, the snapshot, the loadout and their codecs — which must never be able to name a
    /// localisation type at all.</para>
    /// </summary>
    [TestFixture]
    public sealed class LocalisationStaysLocalLintTests
    {
        /// <summary>
        /// Every way the wire layer could reach a localised string. The list is the localisation API
        /// surface rather than a single type: a check on <c>PipTextTable</c> alone would miss
        /// <c>LocalisationCatalog.Language</c>, which is the one value most likely to be sent "for
        /// convenience" — and the one that would make a peer's interface language a replicated
        /// property.
        /// </summary>
        private static readonly string[] Forbidden =
        {
            "PipTextTable",
            "PfeTextTableProvider",
            "LocalisationCatalog",
            "PfeLocalisationFonts",
            "LocalisedText",
            "Application.systemLanguage",
        };

        [Test]
        public void WireLayer_NamesNoLocalisationType()
        {
            string dir = Path.Combine(SourceLint.ProjectRoot(), "Assets", "PfeNet", "Core");
            Assert.IsTrue(Directory.Exists(dir), "The wire layer moved: " + dir);

            string[] files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories);
            Assert.That(files.Length, Is.GreaterThan(4),
                "Only " + files.Length + " files found under " + dir + " — the scan is pointed at the " +
                "wrong place, and a scan of nothing passes for a clean wire layer.");

            var offenders = new System.Text.StringBuilder();

            foreach (string file in files)
            {
                string code = StripComments(File.ReadAllText(file));
                foreach (string forbidden in Forbidden)
                {
                    if (code.IndexOf(forbidden, StringComparison.Ordinal) >= 0)
                    {
                        offenders.Append(Path.GetFileName(file)).Append(" → ").Append(forbidden).Append('\n');
                    }
                }
            }

            Assert.That(offenders.Length, Is.Zero,
                "The wire layer references localisation. The protocol must carry ids and numbers only; " +
                "resolve the caption on the receiving client from the id it already has.\n" + offenders);
        }

        /// <summary>
        /// Positive control: the scanner must be able to <i>see</i> a reference, or the test above passes
        /// on a wire layer that ships the whole document.
        ///
        /// <para>This is the same reasoning as <c>SourceLint</c>'s own <c>///</c> control. A scanner that
        /// silently returned the empty string — a changed signature, a path that resolved to nothing —
        /// would turn the assertion into a no-op that stays green for ever.</para>
        /// </summary>
        [Test]
        public void TheScanner_SeesAReference()
        {
            string synthetic = "var name = PfeTextTableProvider.Shared.Gui(\"open\");";

            bool found = false;
            foreach (string forbidden in Forbidden)
            {
                if (StripComments(synthetic).IndexOf(forbidden, StringComparison.Ordinal) >= 0) found = true;
            }

            Assert.IsTrue(found, "The scanner cannot see a reference it was handed — the lint above is " +
                                 "checking nothing.");
        }

        /// <summary>
        /// Drops comment lines before scanning.
        ///
        /// <para><b>Line-based and not a full stripper, deliberately.</b> The wire files document
        /// themselves heavily, and a doc comment that explains <i>why</i> the protocol carries ids rather
        /// than names would name <c>PipTextTable</c> and fail the lint for being well documented. String
        /// literals are left in: a localised string is exactly what would appear there, so a literal is
        /// evidence, not noise.</para>
        /// </summary>
        private static string StripComments(string source)
        {
            string[] lines = source.Replace("\r\n", "\n").Split('\n');
            var kept = new System.Text.StringBuilder(source.Length);

            foreach (string line in lines)
            {
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
                if (trimmed.StartsWith("*", StringComparison.Ordinal)) continue;
                if (trimmed.StartsWith("/*", StringComparison.Ordinal)) continue;

                kept.Append(line).Append('\n');
            }

            return kept.ToString();
        }
    }
}
