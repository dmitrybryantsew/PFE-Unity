using System;
using System.IO;
using NUnit.Framework;

namespace PFE.Tests.Editor.Common
{
    /// <summary>
    /// The shared instrument for <b>source lints</b> — fixtures that assert a property of the shipping
    /// code by reading it, for invariants whose behavioural test cannot run in this project's offline
    /// harness.
    ///
    /// <para><b>Why a lint is sometimes the only executable guard.</b> The behaviour in question needs a
    /// <c>GameObject</c>, a room and a component graph, and outside the editor that throws
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before reaching a
    /// single assertion — <c>UnitAnimationStepTests</c>, <c>EnemyBrainTests</c> and
    /// <c>UnitMotorReHomeTests</c> have never run offline for exactly that reason. A lint executes
    /// everywhere, so it is the one form of guard that can actually fail in the harness. It follows
    /// <c>RngSimLintTests</c>, the first fixture in this project to pin "this file must keep this shape"
    /// by reading it.</para>
    ///
    /// <para><b>Extracted rather than copied, because the stripper is the subtle part.</b> A lint that
    /// matches raw source passes on a file whose call has been deleted but whose comment still names it —
    /// the strongest form of a green test that means nothing. Getting that right once, with its own
    /// positive control, is worth more than getting it right twice by hand.</para>
    /// </summary>
    internal static class SourceLint
    {
        /// <summary>
        /// Reads a source file under <c>Assets/_PFE</c> and removes comments and string literals before
        /// it is asserted on.
        ///
        /// <para><b>This is not tidiness — without it a lint is vacuous.</b> The methods these fixtures
        /// check carry comments that name, by hand, the very calls being checked for, because that is
        /// exactly what a reader needs to be told. A lint searching raw text would therefore pass on a
        /// file whose call had been deleted — the same shape as this project's <c>make_metas.py</c>
        /// failing closed against a path that had moved.</para>
        /// </summary>
        /// <param name="relativePath">Path below <c>Assets/_PFE</c>, with <c>/</c> separators.</param>
        internal static string ReadStripped(string relativePath)
        {
            string fullPath = Path.Combine(
                ProjectRoot(),
                "Assets",
                "_PFE",
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            string stripped = StripCommentsAndStrings(File.ReadAllText(fullPath));

            // Positive control on the stripper itself: if it stopped working, every assertion in every
            // lint would pass against raw source and the lint would silently become a no-op. `///` is in
            // all the target files and appears nowhere in their code.
            Assert.That(stripped, Does.Not.Contain("///"),
                "The comment stripper did not strip — every assertion in this fixture would then be " +
                "satisfiable by a comment, including a comment that names the call it checks for.");

            return stripped;
        }

        /// <summary>
        /// The repository root, found by walking up from <b>this test assembly's own file</b> until a
        /// directory containing <c>Assets/_PFE</c> turns up.
        ///
        /// <para><b>Why not <c>Application.dataPath</c>.</b> That property is a Unity ECall, and an ECall
        /// throws when the test assembly is executed outside the editor — which is exactly how this
        /// project's offline harness runs its fixtures. A lint written against it cannot be executed at
        /// all, and an unexecuted guard is the thing the lints exist to avoid.
        /// <c>Assembly.Location</c> is plain reflection, so the same code works in both environments: in
        /// the editor the assembly sits in <c>Library/ScriptAssemblies/</c>, and in the harness in
        /// <c>.workbuddy-ai/tools/agentverify/wall/bin/</c> — both within a few levels of a directory
        /// holding <c>Assets/_PFE</c>.</para>
        /// </summary>
        internal static string ProjectRoot()
        {
            string dir = Path.GetDirectoryName(typeof(SourceLint).Assembly.Location);

            for (int i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
            {
                if (Directory.Exists(Path.Combine(dir, "Assets", "_PFE")))
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }

            Assert.Fail(
                "Could not find the project root — no ancestor of the test assembly contains Assets/_PFE. " +
                "Assembly was at: " + typeof(SourceLint).Assembly.Location);
            return null;
        }

        /// <summary>
        /// The whole composition root as one stripped string: the orchestrator plus the six installers
        /// its <c>Configure</c> calls, concatenated in <b>boot order</b>.
        ///
        /// <para><b>Why a lint cannot read <c>GameLifetimeScope.cs</c> alone any more.</b> The 1,000-line
        /// <c>Configure</c> body was split into six contiguous installer files, so every registration a
        /// lint asserts on now lives somewhere else. A fixture still pointed at the orchestrator would
        /// pass on nothing at all — green, and checking an empty file.</para>
        ///
        /// <para><b>The list is explicit and guarded.</b> Boot order is the contract (a
        /// <c>WithParameter</c> lambda resolves eagerly), so the concatenation follows the calls rather
        /// than the alphabet. A seventh installer that nobody adds here fails the guard below instead of
        /// quietly escaping every lint in the project.</para>
        /// </summary>
        internal static string ReadCompositionRoot()
        {
            string[] bootOrder =
            {
                "Core/Installers/GameLifetimeScope.cs",
                "Core/Installers/MessageBrokersInstaller.cs",
                "Core/Installers/SimulationInstaller.cs",
                "Core/Installers/UiAndHudInstaller.cs",
                "Core/Installers/CampaignAndScriptingInstaller.cs",
                "Core/Installers/EngineWiringInstaller.cs",
                "Core/Installers/WorldAndPresentationInstaller.cs",
            };

            string dir = Path.Combine(ProjectRoot(), "Assets", "_PFE", "Core", "Installers");
            Assert.IsTrue(Directory.Exists(dir), "The installer directory moved: " + dir);

            foreach (string file in Directory.GetFiles(dir, "*Installer.cs", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                bool listed = false;
                foreach (string path in bootOrder)
                {
                    if (path.EndsWith("/" + name, StringComparison.Ordinal)) listed = true;
                }

                Assert.IsTrue(listed,
                    "Installer not in the boot-order list of ReadCompositionRoot: " + name +
                    ". Add it in the position its Configure call sits, or the lints stop seeing it.");
            }

            var text = new System.Text.StringBuilder();
            foreach (string path in bootOrder) text.Append(ReadStripped(path)).Append('\n');
            return text.ToString();
        }

        /// <summary>
        /// The body of a method, brace-matched from its signature — so an assertion about one method
        /// cannot be satisfied by the same call appearing in a different one.
        /// </summary>
        internal static string MethodBody(string source, string signature)
        {
            int sig = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(sig >= 0,
                $"Lint target method not found: {signature}. A rename must update the fixture that " +
                "asserts on it rather than quietly drop the method from coverage.");

            int open = source.IndexOf('{', sig);
            Assert.IsTrue(open >= 0, "No body after " + signature);

            int depth = 0;
            for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) return source.Substring(open, i - open + 1);
            }

            Assert.Fail("Unbalanced braces after " + signature);
            return null;
        }

        /// <summary>
        /// The body of a Python function, matched by INDENTATION from its <c>def</c> line.
        ///
        /// <para><b>Why not <see cref="MethodBody"/>.</b> That one brace-matches, and Python has no
        /// braces: it would run from the <c>def</c> to the next <c>{</c> anywhere later in the file -
        /// a dict literal in a different function - and then balance to some arbitrary <c>}</c>. The
        /// result is a slice that looks like a body and contains the wrong code, which is worse than
        /// no slice at all: an assertion satisfied by a neighbouring function's text passes and says
        /// nothing. Python's own structure is the indentation, so the extractor uses it.</para>
        ///
        /// <para>Blank lines are kept (they carry no meaning and dropping them would make an offset
        /// comparison against the original impossible); the block ends at the first non-blank line
        /// indented no deeper than the <c>def</c>.</para>
        /// </summary>
        internal static string PythonBody(string source, string defLine)
        {
            int at = source.IndexOf(defLine, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0,
                $"Lint target not found: {defLine}. A rename must update the lint that asserts on it " +
                "rather than quietly drop the method from coverage.");

            int lineStart = source.LastIndexOf('\n', at) + 1;
            int indent = 0;
            while (lineStart + indent < source.Length && source[lineStart + indent] == ' ') indent++;

            int lineEnd = source.IndexOf('\n', at);
            if (lineEnd < 0) return string.Empty;

            var sb = new System.Text.StringBuilder();
            int cursor = lineEnd + 1;
            while (cursor < source.Length)
            {
                int next = source.IndexOf('\n', cursor);
                if (next < 0) next = source.Length;

                string line = source.Substring(cursor, next - cursor);
                if (line.Trim().Length == 0)
                {
                    sb.Append(line).Append('\n');
                    cursor = next + 1;
                    continue;
                }

                int lineIndent = 0;
                while (lineIndent < line.Length && line[lineIndent] == ' ') lineIndent++;
                if (lineIndent <= indent) break;

                sb.Append(line).Append('\n');
                cursor = next + 1;
            }

            Assert.IsTrue(sb.Length > 0, "Empty Python body after " + defLine);
            return sb.ToString();
        }

        /// <summary>
        /// Replace every <b>comment</b> with spaces, but keep string and char literals <b>verbatim</b> —
        /// the mirror of <see cref="StripCommentsAndStrings"/>, for the lints that need to read the
        /// literals rather than merely prove they are gone.
        ///
        /// <para><b>Why both directions are needed.</b> A presence lint asks "is this call still here",
        /// and must not be satisfiable by a comment that names it — so it strips strings too. A lint that
        /// asks "which ids does this method return" has the opposite requirement: the literals <i>are</i>
        /// the data. Stripping them yields an empty set, and an empty set passes every
        /// <c>all ids are valid</c> assertion vacuously. Using the wrong one of these two is a silent
        /// nothing in both cases, so they are kept side by side where the difference is visible.</para>
        ///
        /// <para>The comment handling is identical to <see cref="StripCommentsAndStrings"/>; only the
        /// literal branches differ. Line structure is preserved in both, so an offset still maps to a
        /// line.</para>
        /// </summary>
        internal static string StripCommentsKeepStrings(string source)
        {
            var output = new System.Text.StringBuilder(source.Length);

            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];

                // Line comment.
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n')
                    {
                        output.Append(' ');
                        i++;
                    }

                    if (i < source.Length) output.Append('\n');
                    continue;
                }

                // Block comment.
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                    {
                        output.Append(source[i] == '\n' ? '\n' : ' ');
                        i++;
                    }

                    i++;
                    continue;
                }

                // Verbatim string — copied through unchanged, doubled quote included.
                if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
                {
                    int start = i;
                    i += 2;
                    while (i < source.Length)
                    {
                        if (source[i] == '"')
                        {
                            if (i + 1 < source.Length && source[i + 1] == '"') i += 2;
                            else { i++; break; }
                        }
                        else i++;
                    }

                    output.Append(source, start, i - start);
                    i--;   // the loop's own i++ steps past the closing quote
                    continue;
                }

                // Regular string or char literal — copied through unchanged, escapes included.
                if (c == '"' || c == '\'')
                {
                    int start = i;
                    char quote = c;
                    i++;
                    while (i < source.Length && source[i] != quote)
                    {
                        if (source[i] == '\\') i++;
                        i++;
                    }

                    if (i < source.Length) i++;   // consume the closing quote
                    output.Append(source, start, i - start);
                    i--;   // the loop's own i++ steps past the closing quote
                    continue;
                }

                output.Append(c);
            }

            return output.ToString();
        }

        /// <summary>
        /// Replace every comment and string/char literal with spaces, preserving line structure so a
        /// reported offset still maps to a line. Handles the four forms this project's C# uses:
        /// <c>//</c>, <c>/* */</c>, <c>"…"</c> with escapes, and verbatim <c>@"…"</c> with doubled quotes.
        /// </summary>
        internal static string StripCommentsAndStrings(string source)
        {
            var output = new System.Text.StringBuilder(source.Length);

            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];

                // Line comment.
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n')
                    {
                        output.Append(' ');
                        i++;
                    }

                    if (i < source.Length) output.Append('\n');
                    continue;
                }

                // Block comment.
                if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                    {
                        output.Append(source[i] == '\n' ? '\n' : ' ');
                        i++;
                    }

                    i++;
                    continue;
                }

                // Verbatim string — no escapes, doubled quote is a literal quote.
                if (c == '@' && i + 1 < source.Length && source[i + 1] == '"')
                {
                    i += 2;
                    while (i < source.Length)
                    {
                        if (source[i] == '"')
                        {
                            if (i + 1 < source.Length && source[i + 1] == '"') i += 2;
                            else break;
                        }
                        else i++;
                    }

                    output.Append(' ');
                    continue;
                }

                // Regular string or char literal — escapes consume the next character.
                if (c == '"' || c == '\'')
                {
                    char quote = c;
                    i++;
                    while (i < source.Length && source[i] != quote)
                    {
                        if (source[i] == '\\') i++;
                        i++;
                    }

                    output.Append(' ');
                    continue;
                }

                output.Append(c);
            }

            return output.ToString();
        }
    }
}
