using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Guards the one namespace collision in this project that <b>no offline build can see</b>:
    /// <c>EntityId</c>.
    ///
    /// <para><b>The failure this exists for.</b> <c>PfeUnitMirror.cs</c> needs exactly one type from
    /// <c>PFE.Core.Ids</c> — <c>EntityId.PlayerSlotOf</c>, the rule that says "this hash is a player
    /// id". Importing the namespace to reach it made the file stop compiling:
    /// <c>error CS0104: 'EntityId' is an ambiguous reference between 'PFE.Core.Ids.EntityId' and
    /// 'UnityEngine.EntityId'</c>. Unity ships its own <c>EntityId</c>, so any file that imports both
    /// <c>UnityEngine</c> and <c>PFE.Core.Ids</c> and then names the type bare is ambiguous — and the
    /// compiler is right, the name genuinely has two meanings.</para>
    ///
    /// <para><b>Why nothing else guards it.</b> <c>PfeUnitMirror.cs</c> belongs to
    /// <b>Assembly-CSharp</b>. The verify wall neither compiles that file nor references that
    /// assembly, and <c>PFE.View</c>/<c>PFE.Sim</c> do not contain it — so the only builds that ever
    /// report CS0104 are the Unity compile and <c>dotnet build Assembly-CSharp.csproj</c>, neither of
    /// which is part of a normal offline pass. The wall stayed green through the whole defect. A
    /// source lint is the one form of guard that runs in the harness, which is why this is a lint and
    /// not a test.</para>
    ///
    /// <para><b>Why the fix is an alias, not a reordering.</b> The 19 files that already need this
    /// type use <c>using EntityId = PFE.Core.Ids.EntityId;</c>. An alias directive beats both
    /// namespace imports, so the ambiguity becomes impossible rather than merely unlikely, and it
    /// says which type is meant at the top of the file instead of leaving it to scope rules. This
    /// fixture freezes that shape: the cheap "fix" of deleting the alias and re-adding the namespace
    /// import is exactly the change that broke the build.</para>
    /// </summary>
    [TestFixture]
    public sealed class EntityIdAmbiguityLintTests
    {
        private const string MirrorPath = "Assets/PfeNet/PfeUnitMirror.cs";

        private static readonly Regex UnityImport = new Regex(
            @"^\s*using\s+UnityEngine\s*;", RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex NamespaceImport = new Regex(
            @"^\s*using\s+PFE\.Core\.Ids\s*;", RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex AliasImport = new Regex(
            @"^\s*using\s+EntityId\s*=\s*PFE\.Core\.Ids\.EntityId\s*;",
            RegexOptions.Compiled | RegexOptions.Multiline);

        // A file that declares the namespace itself resolves the name to its own member, which
        // outranks every using-directive — so EntityId.cs can never be ambiguous, whatever it imports.
        private static readonly Regex DeclaresTheNamespace = new Regex(
            @"^\s*namespace\s+PFE\.Core\.Ids\s*[;{]", RegexOptions.Compiled | RegexOptions.Multiline);

        // `EntityId` as a NAME rather than a member access. The lookbehind rejects `unit.EntityId` and
        // `HasEntityId`; `EntityId.ToString()` is rejected by the same lookbehind, and `new EntityId(…)`
        // is a genuine type use that must still be caught.
        private static readonly Regex BareEntityId = new Regex(
            @"(?<![\w.])EntityId\b", RegexOptions.Compiled);

        // A using DIRECTIVE (namespace or alias), which names the type without using it. A using
        // STATEMENT (`using (var …)`) starts with a parenthesis and is deliberately not matched.
        private static readonly Regex UsingDirectiveLine = new Regex(
            @"^\s*using\s+[A-Za-z_]", RegexOptions.Compiled);

        /// <summary>
        /// The scan reports which files it inspected (repo-relative), not merely how many. The
        /// pre-filter below is a performance measure, and a pre-filter that stops matching turns this
        /// lint into a no-op without failing — so the positive control asserts on that set.
        /// </summary>
        [Test]
        public void NoFileNamesEntityIdWhileImportingBothNamespaces()
        {
            List<string> violations = ScanProductionTree(out List<string> inspected);

            Assert.IsEmpty(violations,
                "These files import UnityEngine AND PFE.Core.Ids and then name `EntityId` bare, which " +
                "is CS0104 — UnityEngine ships its own EntityId. Use `using EntityId = " +
                "PFE.Core.Ids.EntityId;` (the shape the other 19 files already use) instead of the " +
                "namespace import:\n" + string.Join("\n", violations));

            // Absent control, part 1: a scan that read nothing also reports no violations.
            Assert.That(inspected, Does.Contain(MirrorPath),
                "The scan never looked at " + MirrorPath + " — the one file this rule exists for is " +
                "out of scope, so a green result here would mean nothing.");

            // Part 2: the pre-filter is what shrinks ~2,400 files to the few dozen that mention both
            // tokens. The floor is a FLOOR, not a target: 39 files matched when this was written, and
            // a broken pre-filter collapses it to the handful this fixture's own literals produce.
            Assert.That(inspected.Count, Is.GreaterThan(20),
                "The pre-filter matched only " + inspected.Count + " files — it has stopped matching " +
                "the shape it is meant to select.");
        }

        [Test]
        public void TheScanSeesTheMirrorAndItsAlias()
        {
            // Positive control on the real file: the rule must find THIS file, and must find it
            // ALIASED. Without this, deleting the alias and the namespace import together would leave
            // the lint green over a file that no longer compiles for a different reason.
            string source = File.ReadAllText(FullPath(MirrorPath));
            string stripped = SourceLint.StripCommentsAndStrings(source);

            Assert.That(AliasImport.IsMatch(stripped), Is.True,
                MirrorPath + " must import the type by alias — the alias is what makes the bare " +
                "`EntityId.PlayerSlotOf` call unambiguous against UnityEngine's own EntityId.");
            Assert.That(NamespaceImport.IsMatch(stripped), Is.False,
                MirrorPath + " must NOT import the PFE.Core.Ids namespace: that is the exact import " +
                "that produced CS0104.");
            Assert.That(CountBareUses(stripped), Is.GreaterThan(0),
                MirrorPath + " must still use the type, or this control passes over a file the rule " +
                "can no longer be exercised against.");
        }

        [Test]
        public void MutationControl_TheShippedHeaderIsFlagged()
        {
            // The regression control: rebuild the header that actually failed the build, from the
            // current file, and require the rule to flag it. A synthetic literal proves the regex
            // matches; this proves the rule would have caught the shipped defect.
            string source = File.ReadAllText(FullPath(MirrorPath));
            string stripped = SourceLint.StripCommentsAndStrings(source);

            Match alias = AliasImport.Match(stripped);
            Assert.That(alias.Success, Is.True, "Precondition: the mirror is aliased.");

            string broken = stripped.Remove(alias.Index, alias.Length)
                .Insert(alias.Index, "using PFE.Core.Ids;");

            List<string> violations = Violations(MirrorPath, broken);
            Assert.That(violations.Count, Is.EqualTo(1),
                "The rule did not flag the header that produced CS0104:\n" +
                string.Join("\n", violations));
            Assert.That(violations[0], Does.Contain("EntityId.PlayerSlotOf"),
                "The violation must point at the line that needs the type, not merely at the import.");
        }

        [Test]
        public void MutationControl_APropertyAccessIsNotATypeUse()
        {
            // `unit.EntityId.Hash` is a member access and can never be ambiguous. A rule that counted
            // it would flag every consumer of UnitController and be turned off within a day.
            const string source =
                "using UnityEngine;\nusing PFE.Core.Ids;\n" +
                "class C { void M(Unit u) { ulong h = u.EntityId.Hash; } }";

            Assert.IsEmpty(Violations("(literal)", source),
                "A member access was counted as a type use.");
        }

        [Test]
        public void MutationControl_ACommentOrStringNamingTheTypeIsNotAUse()
        {
            // The stripper's own control: both files in this project that discuss the collision do so
            // in prose, and a raw-text scan would flag the explanation of the bug as the bug.
            const string source =
                "using UnityEngine;\nusing PFE.Core.Ids;\n" +
                "// EntityId.CreateForPlayer(0) is ambiguous here.\n" +
                "class C { string S() { return \"EntityId.CreateForPlayer\"; } }";

            Assert.IsEmpty(Violations("(literal)", source),
                "A comment or string literal satisfied the type-use scan — the stripper is broken and " +
                "this whole fixture is vacuous.");
        }

        [Test]
        public void MutationControl_AFileDeclaringTheNamespaceIsNeverAmbiguous()
        {
            // EntityId.cs itself may import anything it likes: its own namespace declaration supplies
            // the name, and that outranks every using-directive.
            const string source =
                "using UnityEngine;\nusing PFE.Core.Ids;\n" +
                "namespace PFE.Core.Ids { struct EntityId { } }";

            Assert.IsEmpty(Violations("(literal)", source),
                "A file that DECLARES the namespace was flagged; its own member always wins.");
        }

        // ── Scanning ─────────────────────────────────────────────────────────────────────

        private static string FullPath(string repoRelative)
        {
            return Path.Combine(SourceLint.ProjectRoot(),
                repoRelative.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>
        /// Walks every production <c>.cs</c> under <c>Assets</c> (Tests excluded — they compile in
        /// their own assembly, which the offline pass does build) and returns one line per file that
        /// would fail to compile with CS0104.
        /// </summary>
        private static List<string> ScanProductionTree(out List<string> inspected)
        {
            string root = Path.Combine(SourceLint.ProjectRoot(), "Assets");
            Assert.IsTrue(Directory.Exists(root), "Source tree missing: " + root);

            var violations = new List<string>();
            inspected = new List<string>(64);

            foreach (string file in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(SourceLint.ProjectRoot(), file).Replace('\\', '/');
                if (relative.Contains("/Tests/"))
                {
                    continue;
                }

                string raw = File.ReadAllText(file);

                // Pre-filter on raw text: both tokens are required by the rule itself, so nothing can
                // be missed by it — and it keeps the stripper off ~2,400 files.
                if (!raw.Contains("UnityEngine") || !raw.Contains("EntityId"))
                {
                    continue;
                }

                inspected.Add(relative);
                violations.AddRange(Violations(relative, raw));
            }

            return violations;
        }

        /// <summary>
        /// The rule, on one file's source. Split out so every mutation control exercises the same
        /// code the tree scan runs, rather than a re-implementation of it.
        /// </summary>
        private static List<string> Violations(string path, string source)
        {
            var violations = new List<string>();
            string stripped = SourceLint.StripCommentsAndStrings(source);

            if (!UnityImport.IsMatch(stripped)) return violations;
            if (!NamespaceImport.IsMatch(stripped)) return violations;
            if (AliasImport.IsMatch(stripped)) return violations;
            if (DeclaresTheNamespace.IsMatch(stripped)) return violations;

            string[] lines = stripped.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (UsingDirectiveLine.IsMatch(lines[i])) continue;
                if (!BareEntityId.IsMatch(lines[i])) continue;

                violations.Add(path + ":" + (i + 1) + ": " + lines[i].Trim() +
                               "  — ambiguous with UnityEngine.EntityId");
            }

            return violations;
        }

        private static int CountBareUses(string stripped)
        {
            int count = 0;
            foreach (string line in stripped.Split('\n'))
            {
                if (!UsingDirectiveLine.IsMatch(line) && BareEntityId.IsMatch(line)) count++;
            }

            return count;
        }
    }
}
