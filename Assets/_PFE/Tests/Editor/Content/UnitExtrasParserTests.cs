using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Content
{
    /// <summary>
    /// Pins <see cref="UnitExtrasParser"/> — the reader for a unit's <c>&lt;un&gt;</c> element, AS3
    /// <c>UnitZombie.as:151-165</c>.
    ///
    /// <para><b>Why these tests exist at all.</b> The parse lives in <c>PFE.Data</c> rather than inline in
    /// <c>UnitDataImporter</c> (which is in <c>PFE.Editor</c>, an assembly <c>PFE.Tests</c> does not
    /// reference) for the same reason <see cref="UnitVulnerabilityParser"/> was extracted — and the
    /// reason is sharper here. This parse has exactly one hard job: a <b>guard</b>. <c>res</c> is an
    /// overloaded attribute name whose two AS3 owners disagree about what it means, so the failure mode
    /// of getting it wrong is a <b>silent wrong write</b> on four units, not an exception.</para>
    /// </summary>
    [TestFixture]
    public class UnitExtrasParserTests
    {
        // === Real snippets from AllData.as, verbatim ===

        [Test]
        public void AZombieVariantThatDeclaresRes_Resurrects()
        {
            // AllData.as:864 — zombie7, the first of the three resurrecting variants.
            Assert.IsTrue(UnitExtrasParser.ParseCanResurrect(
                "<unit id='zombie7' xp='450' cat='3' parent='zombie'>\n" +
                "\t<un ss='7' res='1'/>\n" +
                "\t<comb hp='150' damage='30' tipdam='16'/>\n" +
                "</unit>",
                "zombie"),
                "zombie7 authors <un ss='7' res='1'/>, so AS3 UnitZombie.as:161 sets isRes.");
        }

        [Test]
        public void AZombieVariantWithAnExtrasNodeButNoRes_DoesNotResurrect()
        {
            // AllData.as:792 — zombie1 authors <un ss='1'/> and nothing else. Covers the "node present,
            // attribute absent" case, which is where a presence test that forgot to test presence would
            // go wrong.
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='zombie1' cont='zombie' xp='150' cat='3' parent='zombie'>\n" +
                "\t<un ss='1'/>\n" +
                "</unit>",
                "zombie"));
        }

        [Test]
        public void AZombieVariantWithNoExtrasNodeAtAll_DoesNotResurrect()
        {
            // AllData.as:784 — zombie0 has no <un> node, like six of the ten variants.
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='zombie0' cont='zombie' xp='100' cat='3' parent='zombie'>\n" +
                "\t<comb hp='50' damage='14'/>\n" +
                "</unit>",
                "zombie"));
        }

        [Test]
        public void ATrapWhoseResIsAResourceName_DoesNotResurrect()
        {
            // THE regression test for the collision this parser exists to avoid.
            //
            // AllData.as:1887 verbatim — trigcans. It declares `res` on the SAME node, with the same
            // syntax, as a zombie does. The difference is the unit's class: UnitTrigger.as:117-119 reads
            // `this.res = node0.un.@res` as a resource NAME, so 'noise' here means "disarmable with the
            // sneak skill", not "gets back up".
            //
            // All four traps — trigcans, trigridge, trigplate, triglaser — are fraction 2 and
            // <move fixed='1'/>, and all four author no `parent=`.
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='trigcans' fraction='2'>\n" +
                "\t<un skill='sneak' res='noise'/>\n" +
                "</unit>",
                null),
                "A trap's `res` is a resource name. Reading it as a resurrection flag is the bug this " +
                "guard prevents.");
        }

        [Test]
        public void AMissingParentIdIsNotTheZombieFamily()
        {
            // The importer leaves `parentId` at its field default (null) when the unit authors no
            // `parent=`, and Unity serialises that as "". Both must be refused — and this is the path the
            // four traps actually take, since none of them authors a parent.
            const string zombieShaped = "<unit id='x' parent='zombie'>\n\t<un res='1'/>\n</unit>";

            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(zombieShaped, null));
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(zombieShaped, ""));
        }

        [Test]
        public void TheSameResOnePayload_IsRefusedForANonZombieFamily()
        {
            // Isolates the GUARD from the VALUE. The payload is byte-identical to zombie7's; only the
            // family differs. If the second assertion ever returns true, the parser is keying off the
            // value rather than the owner, and the four traps are one data edit from being marked
            // resurrectable.
            //
            // Note the content itself says parent='zombie' while the argument says 'raider'. That is
            // deliberate: the importer reads `parent=` from the open tag and passes it, and the parser
            // must use the argument rather than re-deriving it from the body.
            const string zombiePayload = "<unit id='x' parent='zombie'>\n\t<un ss='7' res='1'/>\n</unit>";

            Assert.IsTrue(UnitExtrasParser.ParseCanResurrect(zombiePayload, "zombie"));
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(zombiePayload, "raider"));
        }

        [Test]
        public void TheValueIsIgnored_BecauseAS3TestsPresenceOnly()
        {
            // UnitZombie.as:161 is `if(node0.un.@res.length())` — a length test, so `res='2'` and
            // `res='0'` set isRes exactly as `res='1'` does. No unit authors anything but '1', so this is
            // a RULE test on invented data, not a data test.
            Assert.IsTrue(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' parent='zombie'>\n\t<un res='2'/>\n</unit>", "zombie"));
            Assert.IsTrue(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' parent='zombie'>\n\t<un res='0'/>\n</unit>", "zombie"));
        }

        [Test]
        public void TheOpenTagFormIsReadToo()
        {
            // All 52 <un> nodes in AllData.as are self-closing, but AS3 is E4X, where `<un>` and `<un/>`
            // are the same node. The `\b` anchor admits both; a `<un\s` pattern would not.
            Assert.IsTrue(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' parent='zombie'>\n\t<un res='1'></un>\n</unit>", "zombie"));
        }

        [Test]
        public void AResAttributeOnTheUnitTagIsNotMistakenForTheExtrasNode()
        {
            // The `\b` in `<un\b`: there is no word boundary between `n` and `i`, so `<unit …>` cannot
            // match. Every unit block STARTS with its own open tag, so a pattern without that anchor
            // would be scanning the open tag of all 148 units.
            //
            // No unit authors `res` on its open tag, so the payload is invented on purpose — it is the
            // only shape that can tell the two patterns apart.
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' res='1' parent='zombie'>\n\t<comb hp='50'/>\n</unit>", "zombie"));
        }

        [Test]
        public void ASuffixedAttributeNameIsNotMistakenForRes()
        {
            // The `(?:^|\s)` anchor. No unit authors `xres`, but the whole point of anchoring is that a
            // future one cannot be read as `res`.
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' parent='zombie'>\n\t<un xres='1'/>\n</unit>", "zombie"));
        }

        [Test]
        public void ContentWithoutAnExtrasNodeIsNotAnError()
        {
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(null, "zombie"));
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect("", "zombie"));
            Assert.IsFalse(UnitExtrasParser.ParseCanResurrect(
                "<unit id='x' parent='zombie'></unit>", "zombie"));
        }

        // === The real file, when it is there ===

        [Test]
        public void TheRealAllDataResurrectsExactlyTheThreeAuthoredVariants()
        {
            string path = FindAllDataAs();
            if (path == null)
            {
                Assert.Ignore(
                    "AllData.as is not next to this project (it is an untracked working copy, and the " +
                    "tracked oracle lives outside the repository). The shape tests above still ran; " +
                    "this census did not.");
                return;
            }

            string source = File.ReadAllText(path);

            // The SHIPPED slicer, not a private regex. The census has to describe the same slices the
            // importer hands the parser, or it describes a program nobody runs.
            Dictionary<string, string> nodes = UnitNodeExtractor.ExtractAllNodes(source);

            var candidates = new List<string>();   // declares `res`, whatever the family
            var accepted = new List<string>();     // what the parser answers

            foreach (KeyValuePair<string, string> node in nodes)
            {
                Match openTag = Regex.Match(node.Value, @"<unit\b[^>]*>");
                Match parent = openTag.Success
                    ? Regex.Match(openTag.Value, @"(?:^|\s)parent='([^']+)'")
                    : Match.Empty;
                string parentId = parent.Success ? parent.Groups[1].Value : null;

                Match un = Regex.Match(node.Value, @"<un\b([^>]*)>");
                if (un.Success && Regex.IsMatch(un.Groups[1].Value, @"(?:^|\s)res='"))
                    candidates.Add(node.Key);

                if (UnitExtrasParser.ParseCanResurrect(node.Value, parentId))
                    accepted.Add(node.Key);
            }

            // 7 candidates, 3 accepted — and the gap IS the guard's work. That is what makes this census
            // able to fail in BOTH directions: a pattern that stopped matching takes the candidates to 0,
            // and a guard that was deleted takes the accepted count to 7. Asserting only "3 resurrect"
            // would pass on a parser that never matches anything.
            Assert.AreEqual(7, candidates.Count,
                "Seven units declare `res` on their <un> node: zombie7/8/9 plus the four traps " +
                "trigcans/trigridge/trigplate/triglaser. Got: " + string.Join(", ", candidates));
            CollectionAssert.AreEquivalent(
                new[] { "zombie7", "zombie8", "zombie9", "trigcans", "trigridge", "trigplate", "triglaser" },
                candidates);

            CollectionAssert.AreEquivalent(new[] { "zombie7", "zombie8", "zombie9" }, accepted,
                "Only the three zombie variants resurrect. A trap here means `res` is being read as a " +
                "resurrection flag on a unit whose controller reads it as a resource name.");

            // Name the four refusals individually, so a failure says WHICH trap leaked rather than only
            // that a count moved.
            foreach (string trap in new[] { "trigcans", "trigridge", "trigplate", "triglaser" })
            {
                Assert.IsTrue(nodes.ContainsKey(trap), trap + " must exist in AllData.as.");
                Assert.IsFalse(accepted.Contains(trap),
                    trap + " declares `res` as a RESOURCE NAME (UnitTrigger.as:117-119). It must not be " +
                    "marked as resurrecting.");
            }
        }

        /// <summary>
        /// Looks for <c>AllData.as</c> beside the project. Returns <c>null</c> when it is not there —
        /// the caller then ignores rather than fails, because its absence is an environment fact.
        /// </summary>
        private static string FindAllDataAs()
        {
            foreach (string root in CandidateProjectRoots())
            {
                string[] candidates =
                {
                    Path.Combine(root, "AllData.as"),
                    Path.Combine(root, "pfe", "scripts", "fe", "AllData.as"),
                    Path.Combine(root, "..", "pfe", "scripts", "fe", "AllData.as"),
                };

                foreach (string candidate in candidates)
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
            }

            return null;
        }

        /// <summary>
        /// Project roots to look in: the working directory first, then Unity's.
        ///
        /// <para><b>Why the working directory is tried first.</b> <c>Application.dataPath</c> is a Unity
        /// <b>ECall</b>, and a host that cannot JIT an ECall fails the <i>whole method that mentions
        /// it</i>. The working directory is the project root in both venues and costs no ECall, so the
        /// census can run offline.</para>
        /// </summary>
        private static IEnumerable<string> CandidateProjectRoots()
        {
            var roots = new List<string> { Directory.GetCurrentDirectory() };

            string unityRoot = null;
            try
            {
                unityRoot = UnityProjectRoot();
            }
            catch (Exception)
            {
                // No Unity runtime (offline host): the working directory is the whole search.
            }

            if (!string.IsNullOrEmpty(unityRoot))
                roots.Add(unityRoot);

            return roots;
        }

        /// <summary>
        /// The project root according to Unity. <b>This is the only method that mentions
        /// <c>Application.dataPath</c></b>, so it is the only one an ECall-less host cannot JIT.
        /// </summary>
        private static string UnityProjectRoot()
            => Directory.GetParent(Application.dataPath).FullName;
    }

    [TestFixture]
    public class UnitBloatExtrasParserTests
    {
        [Test]
        public void ParsesAuthoredBloatUnAttributes()
        {
            UnitExtrasParser.BloatExtras bloat0 =
                UnitExtrasParser.ParseBloatExtras("<unit id='bloat0'><un attch='0.6' attr='600'/></unit>");
            Assert.AreEqual(600, bloat0.AttackRange);
            Assert.AreEqual(0.6f, bloat0.CommitChance, 1e-4f);
            Assert.AreEqual(0.1f, bloat0.ShootChance, 1e-4f);
            Assert.IsFalse(bloat0.IsEmit);
            Assert.IsFalse(bloat0.Gryz);

            UnitExtrasParser.BloatExtras bloat3 =
                UnitExtrasParser.ParseBloatExtras("<unit id='bloat3'><un bulb='1'/></unit>");
            Assert.AreEqual(400, bloat3.AttackRange);
            Assert.AreEqual(0.4f, bloat3.CommitChance, 1e-4f);
            Assert.IsTrue(bloat3.IsEmit);

            UnitExtrasParser.BloatExtras bloat6 =
                UnitExtrasParser.ParseBloatExtras("<unit id='bloat6'><un attch='1' attr='700' gryz='1'/></unit>");
            Assert.AreEqual(700, bloat6.AttackRange);
            Assert.AreEqual(1f, bloat6.CommitChance, 1e-4f);
            Assert.IsTrue(bloat6.Gryz);
        }

        [Test]
        public void ParsesShootch_ButIgnoresTheOraclesChootchTypo()
        {
            UnitExtrasParser.BloatExtras shootch =
                UnitExtrasParser.ParseBloatExtras("<unit id='bloat2'><un shootch='0.05'/></unit>");
            Assert.AreEqual(0.05f, shootch.ShootChance, 1e-4f);

            UnitExtrasParser.BloatExtras typo =
                UnitExtrasParser.ParseBloatExtras("<unit id='bloat8'><un chootch='0.05'/></unit>");
            Assert.AreEqual(0.1f, typo.ShootChance, 1e-4f,
                "AS3 UnitBloat reads @shootch; the authored chootch typo is ignored.");
        }

        [Test]
        public void OverlaysFamilyFirstThenOwnNode()
        {
            UnitExtrasParser.BloatExtras parsed = UnitExtrasParser.ParseBloatExtras(new[]
            {
                "<unit id='bloat'><un attr='500' attch='0.5'/></unit>",
                "<unit id='bloat4'><un attr='700' gryz='1'/></unit>"
            });

            Assert.AreEqual(700, parsed.AttackRange);
            Assert.AreEqual(0.5f, parsed.CommitChance, 1e-4f);
            Assert.IsTrue(parsed.Gryz);
        }

        [Test]
        public void DefaultsMatchUnitBloatFieldInitialisers()
        {
            UnitExtrasParser.BloatExtras empty =
                UnitExtrasParser.ParseBloatExtras("<unit id='raider1'><un walker='1'/></unit>");
            Assert.AreEqual(400, empty.AttackRange);
            Assert.AreEqual(0.4f, empty.CommitChance, 1e-4f);
            Assert.AreEqual(0.1f, empty.ShootChance, 1e-4f);
            Assert.IsFalse(empty.IsEmit);
            Assert.IsFalse(empty.Gryz);
        }
    }

    [TestFixture]
    public class UnitInheritanceOverlayTests
    {
        [Test]
        public void ImplicitBloatParent_ResolvesForBloat7Through9Only()
        {
            Assert.AreEqual("bloat", UnitExtrasParser.ResolveFamilyParentId("bloat7", null));
            Assert.AreEqual("bloat", UnitExtrasParser.ResolveFamilyParentId("bloat8", ""));
            Assert.AreEqual("bloat", UnitExtrasParser.ResolveFamilyParentId("bloat9", null));
            Assert.AreEqual("raider", UnitExtrasParser.ResolveFamilyParentId("raider1", "raider"));
            Assert.IsNull(UnitExtrasParser.ResolveFamilyParentId("raider1", null));
            Assert.IsNull(UnitExtrasParser.ResolveFamilyParentId("zombie7", null));
            Assert.IsTrue(UnitExtrasParser.IsBloatFamily("bloat0", "bloat"));
            Assert.IsTrue(UnitExtrasParser.IsBloatFamily("bloat7", null));
            Assert.IsFalse(UnitExtrasParser.IsBloatFamily("ebloat", null));
        }

        [Test]
        public void BuildsFamilyFirstChain_IncludingImplicitBloatParent()
        {
            var nodes = new Dictionary<string, string>
            {
                { "bloat", "<unit id='bloat'><phis sX='30' sY='30' massa='10'/></unit>" },
                { "bloat7", "<unit id='bloat7'><phis massa='10' sX='30' sY='30'/></unit>" },
                { "ant", "<unit id='ant'><phis sX='40' sY='19' massa='7'/></unit>" },
                { "ant1", "<unit id='ant1'><phis massa='7'/></unit>" }
            };
            var parents = new Dictionary<string, string> { { "ant1", "ant" } };

            List<string> bloatChain = UnitExtrasParser.BuildFamilyFirstChain(
                "bloat7", nodes["bloat7"], nodes, parents);
            Assert.AreEqual(2, bloatChain.Count);
            Assert.That(bloatChain[0], Does.Contain("id='bloat'"));
            Assert.That(bloatChain[1], Does.Contain("id='bloat7'"));

            List<string> antChain = UnitExtrasParser.BuildFamilyFirstChain(
                "ant1", nodes["ant1"], nodes, parents);
            Assert.AreEqual(2, antChain.Count);
            Assert.That(antChain[0], Does.Contain("id='ant'"));
            Assert.That(antChain[1], Does.Contain("id='ant1'"));
        }

        [Test]
        public void EmptyPhisInheritsGeometryFromTheFamily()
        {
            UnitExtrasParser.PhysicsOverlay overlay = UnitExtrasParser.ParsePhysicsOverlay(new[]
            {
                "<unit id='bloat'><phis sX='30' sY='30' massa='10'/></unit>",
                "<unit id='bloat1'><phis/></unit>"
            });

            Assert.IsTrue(overlay.Found);
            Assert.AreEqual(0.3f, overlay.Width.Value, 1e-5f);
            Assert.AreEqual(0.3f, overlay.Height.Value, 1e-5f);
            Assert.AreEqual(0.15f, overlay.SitHeight.Value, 1e-5f);
            Assert.AreEqual(10f, overlay.Mass.Value, 1e-5f);
            Assert.IsFalse(overlay.Massafix.HasValue);
        }

        [Test]
        public void ChildWithoutPhisNode_InheritsTheWholeFamilyBox()
        {
            var nodes = new Dictionary<string, string>
            {
                { "alicorn", "<unit id='alicorn'><phis sX='70' sY='100' sitY='70' massa='110'/></unit>" },
                { "alicorn1", "<unit id='alicorn1'><comb hp='350'/></unit>" }
            };
            var parents = new Dictionary<string, string> { { "alicorn1", "alicorn" } };
            List<string> chain = UnitExtrasParser.BuildFamilyFirstChain(
                "alicorn1", nodes["alicorn1"], nodes, parents);

            UnitExtrasParser.PhysicsOverlay overlay = UnitExtrasParser.ParsePhysicsOverlay(chain);
            Assert.IsTrue(overlay.Found);
            Assert.AreEqual(0.7f, overlay.Width.Value, 1e-5f);
            Assert.AreEqual(1f, overlay.Height.Value, 1e-5f);
            Assert.AreEqual(0.7f, overlay.SitHeight.Value, 1e-5f);
            Assert.AreEqual(110f, overlay.Mass.Value, 1e-5f);

            var hud = new Dictionary<string, string>
            {
                { "hellhound", "<unit id='hellhound'><phis sX='70' sY='100' sitY='70' massa='250'/></unit>" },
                { "hellhound1", "<unit id='hellhound1'><comb hp='300'/></unit>" }
            };
            Assert.AreEqual(250f, UnitExtrasParser.ParsePhysicsOverlay(
                UnitExtrasParser.BuildFamilyFirstChain("hellhound1", hud["hellhound1"], hud,
                    new Dictionary<string, string> { { "hellhound1", "hellhound" } })).Mass.Value,
                1e-5f);
        }

        [Test]
        public void OwnPhisOverridesMass_AndDerivesItsOwnSitHeight()
        {
            UnitExtrasParser.PhysicsOverlay overlay = UnitExtrasParser.ParsePhysicsOverlay(new[]
            {
                "<unit id='ant'><phis sX='40' sY='19' massa='7'/></unit>",
                "<unit id='ant2'><phis massa='10'/></unit>"
            });

            Assert.AreEqual(0.4f, overlay.Width.Value, 1e-5f);
            Assert.AreEqual(0.19f, overlay.Height.Value, 1e-5f);
            Assert.AreEqual(0.095f, overlay.SitHeight.Value, 1e-5f);
            Assert.AreEqual(10f, overlay.Mass.Value, 1e-5f);

            UnitExtrasParser.PhysicsOverlay rederived = UnitExtrasParser.ParsePhysicsOverlay(new[]
            {
                "<unit id='parent'><phis sY='100' sitY='70'/></unit>",
                "<unit id='child'><phis sY='50'/></unit>"
            });
            Assert.AreEqual(0.5f, rederived.Height.Value, 1e-5f);
            Assert.AreEqual(0.25f, rederived.SitHeight.Value, 1e-5f,
                "AS3 recomputes sitY = stayY / 2 on every <phis> node that does not author sitY.");
        }

        [Test]
        public void MassafixOnlySurvivesWhenTheLastPhisNodeAuthorsIt()
        {
            UnitExtrasParser.PhysicsOverlay cleared = UnitExtrasParser.ParsePhysicsOverlay(new[]
            {
                "<unit id='parent'><phis massa='40' massafix='250'/></unit>",
                "<unit id='child'><phis/></unit>"
            });
            Assert.AreEqual(40f, cleared.Mass.Value, 1e-5f);
            Assert.IsFalse(cleared.Massafix.HasValue);

            UnitExtrasParser.PhysicsOverlay explicitFix = UnitExtrasParser.ParsePhysicsOverlay(new[]
            {
                "<unit id='parent'><phis massa='40' massafix='250'/></unit>",
                "<unit id='child'><phis massafix='500'/></unit>"
            });
            Assert.AreEqual(40f, explicitFix.Mass.Value, 1e-5f);
            Assert.AreEqual(500f, explicitFix.Massafix.Value, 1e-5f);
        }

        [Test]
        public void MergeElementAttributes_FamilyFirstThenOwnOverlay()
        {
            string[] paramChain =
            {
                "<unit id='bloat'><param blood='2' trup='0' acttrap='1' insect='1'/></unit>",
                "<unit id='bloat5'><param hero='bloat' blood='3'/></unit>"
            };
            string param = UnitExtrasParser.MergeElementAttributes(paramChain, "param");
            Assert.That(param, Does.Contain("blood='3'"));
            Assert.That(param, Does.Contain("trup='0'"));
            Assert.That(param, Does.Contain("acttrap='1'"));
            Assert.That(param, Does.Contain("insect='1'"));
            Assert.That(param, Does.Contain("hero='bloat'"));
            Assert.That(param, Does.Not.Contain("blood='2'"));

            string[] moveChain =
            {
                "<unit id='alicorn'><move speed='3' run='10' accel='2' brake='0.4' levit_max='90' levitaccel='1.2'/></unit>",
                "<unit id='alicorn2'><move levit_max='30' levitaccel='1.5'/></unit>"
            };
            string move = UnitExtrasParser.MergeElementAttributes(moveChain, "move");
            Assert.That(move, Does.Contain("speed='3'"));
            Assert.That(move, Does.Contain("run='10'"));
            Assert.That(move, Does.Contain("accel='2'"));
            Assert.That(move, Does.Contain("brake='0.4'"));
            Assert.That(move, Does.Contain("levit_max='30'"));
            Assert.That(move, Does.Contain("levitaccel='1.5'"));
            Assert.That(move, Does.Not.Contain("levit_max='90'"));

            string[] combChain =
            {
                "<unit id='entity'><comb hp='200' damage='15' tipdam='14' vision='0.3'/></unit>",
                "<unit id='variant'><comb hp='350' damage='18'/></unit>"
            };
            string comb = UnitExtrasParser.MergeElementAttributes(combChain, "comb");
            Assert.That(comb, Does.Contain("hp='350'"));
            Assert.That(comb, Does.Contain("damage='18'"));
            Assert.That(comb, Does.Contain("tipdam='14'"));
            Assert.That(comb, Does.Contain("vision='0.3'"));
            Assert.That(comb, Does.Not.Contain("hp='200'"));
        }

        [Test]
        public void MergeElementAttributes_DistinguishesAbsentAndEmptyElements()
        {
            Assert.IsNull(UnitExtrasParser.MergeElementAttributes(
                new[] { "<unit id='x'><comb hp='1'/></unit>" }, "param"));
            Assert.IsNotNull(UnitExtrasParser.MergeElementAttributes(
                new[] { "<unit id='x'><param/></unit>" }, "param"));
        }
    }

    [TestFixture]
    public class UnitImportAssetRefreshTests
    {
        private static readonly string[] BloatIds =
        {
            "bloat", "bloat0", "bloat1", "bloat2", "bloat3", "bloat4",
            "bloat5", "bloat6", "bloat7", "bloat8", "bloat9", "bloat10"
        };

        private static string Asset(string id)
        {
            string path = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE",
                "Data", "Resources", "Units", id + ".asset");
            Assert.IsTrue(File.Exists(path), "Missing unit asset: " + path);
            return File.ReadAllText(path);
        }

        private static string Field(string asset, string field)
        {
            Match match = Regex.Match(asset,
                @"^  " + Regex.Escape(field) + @":[ \t]*([^\r\n]*?)[ \t]*\r?$",
                RegexOptions.Multiline);
            Assert.IsTrue(match.Success, "Asset has no top-level field '" + field + "'.");
            return match.Groups[1].Value;
        }

        private static int AnimationLength(string asset, string state)
        {
            Match match = Regex.Match(asset,
                @"\r?\n    " + Regex.Escape(state) + @":\r?\n      row: \d+\r?\n      length: (\d+)\r?\n");
            Assert.IsTrue(match.Success, "Asset has no animation state '" + state + "'.");
            return int.Parse(match.Groups[1].Value);
        }

        [Test]
        public void EveryBloatAsset_CarriesTheInheritedOracleData()
        {
            foreach (string id in BloatIds)
            {
                string asset = Asset(id);

                Assert.AreEqual("14", Field(asset, "damageType"), id + " tipdam is Fang (14).");
                Assert.AreEqual("0", Field(asset, "leavesCorpse"), id + " inherits trup='0'.");
                Assert.AreEqual("1", Field(asset, "isInsect"), id + " inherits insect='1'.");
                Assert.AreEqual("1", Field(asset, "activateTrap"), id + " inherits acttrap='1'.");
                Assert.AreEqual("0.8", Field(asset, "vision"), id + " inherits vision='0.8'.");
                Assert.AreEqual("90", Field(asset, "levitationMaxHeight"), id + " inherits levit_max='90'.");
                Assert.AreEqual("1", Field(asset, "fraction"), id + " is Monster (1).");
                Assert.AreEqual("bloat", Field(asset, "deathSoundId"), id + " inherits die='bloat'.");
            }
        }

        [Test]
        public void BloatBloodTypes_AndFractionParentStayExplicit()
        {
            foreach (string id in BloatIds)
            {
                string expected = id == "bloat5" || id == "bloat6" ? "3" : "2";
                Assert.AreEqual(expected, Field(Asset(id), "bloodType"), id + " blood type.");
            }

            Assert.AreEqual("", Field(Asset("bloat7"), "parentId"));
            Assert.AreEqual("", Field(Asset("bloat8"), "parentId"));
            Assert.AreEqual("", Field(Asset("bloat9"), "parentId"));
            Assert.AreEqual("", Field(Asset("bloat0"), "heroType"));
            Assert.AreEqual("", Field(Asset("bloat7"), "heroType"));
            Assert.AreEqual("", Field(Asset("bloat8"), "heroType"));
            Assert.AreEqual("", Field(Asset("bloat9"), "heroType"));
            Assert.AreEqual("", Field(Asset("bloat10"), "heroType"));
        }

        [Test]
        public void EmptyPhisBloatVariants_CarryTheFamilyBox()
        {
            foreach (string id in new[] { "bloat1", "bloat2", "bloat4", "bloat5", "bloat6" })
            {
                string asset = Asset(id);
                Assert.AreEqual("0.3", Field(asset, "width"), id + " width");
                Assert.AreEqual("0.3", Field(asset, "height"), id + " height");
                Assert.AreEqual("0.15", Field(asset, "sitHeight"), id + " sitHeight");
                Assert.AreEqual("10", Field(asset, "mass"), id + " mass");
            }
        }

        [Test]
        public void BloatUnAttributes_LandOnTheDefinition()
        {
            string bloat0 = Asset("bloat0");
            Assert.AreEqual("600", Field(bloat0, "attractRange"));
            Assert.AreEqual("0.6", Field(bloat0, "bloatCommitChance"));

            string bloat3 = Asset("bloat3");
            Assert.AreEqual("1", Field(bloat3, "hasLightBulb"));
            Assert.AreEqual("400", Field(bloat3, "attractRange"));
            Assert.AreEqual("0.4", Field(bloat3, "bloatCommitChance"));

            string bloat4 = Asset("bloat4");
            Assert.AreEqual("700", Field(bloat4, "attractRange"));
            Assert.AreEqual("0.8", Field(bloat4, "bloatCommitChance"));

            string bloat6 = Asset("bloat6");
            Assert.AreEqual("700", Field(bloat6, "attractRange"));
            Assert.AreEqual("1", Field(bloat6, "bloatCommitChance"));
            Assert.AreEqual("1", Field(bloat6, "bloatGryz"));

            string bloat7 = Asset("bloat7");
            Assert.AreEqual("700", Field(bloat7, "attractRange"));
            Assert.AreEqual("0.8", Field(bloat7, "bloatCommitChance"));

            foreach (string id in new[] { "bloat8", "bloat9" })
            {
                string asset = Asset(id);
                Assert.AreEqual("0.1", Field(asset, "bloatShootChance"),
                    id + " chootch is ignored, so shootCh stays at 0.1.");
            }
        }

        [Test]
        public void EbloatAndEant_CarryAcidContactDamage_AndEbloatKeepsItsNestLoop()
        {
            string ebloat = Asset("ebloat");
            Assert.AreEqual("10", Field(ebloat, "damageType"));
            Assert.AreEqual("1", Field(ebloat, "retDamage"));
            Assert.AreEqual(54, AnimationLength(ebloat, "stay"));

            string eant = Asset("eant");
            Assert.AreEqual("10", Field(eant, "damageType"));
        }

        [Test]
        public void Bloodwings_KeepTheirFangDamageAndBakedAnimations()
        {
            foreach (string id in new[] { "bloodwing", "bloodwing2" })
            {
                string asset = Asset(id);
                Assert.AreEqual("14", Field(asset, "damageType"));
                Assert.AreEqual("28", Field(asset, "spriteSheetColumns"));
                Assert.AreEqual(1, AnimationLength(asset, "stay"));
                Assert.AreEqual(20, AnimationLength(asset, "die"));
                Assert.AreEqual(6, AnimationLength(asset, "fly"));
            }
        }
    }
}
