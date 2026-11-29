using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core.Units
{
    /// <summary>
    /// Pins the <b>shape</b> of the corpse-dissolve pass split (thread J, Phase 4) — the seam
    /// between <c>UnitController.TickCorpse</c> and <see cref="PFE.Sim.Units.CorpseDissolvePass"/>.
    /// The behavioral fixtures (<c>CorpseDissolvePassTests</c>, the existing
    /// <c>CorpseLifecycleTests</c>) prove the dissolve still does what the oracle says; this lint
    /// proves the composition cannot silently re-fuse: dissolve arithmetic creeping back into the
    /// controller, the dispatch disappearing, or the pass growing a Unity dependency that would
    /// block the dense-slot sweep (and any later Burst job).
    /// </summary>
    [TestFixture]
    public sealed class CorpseDissolvePassWiringLintTests
    {
        private const string ControllerPath = "Entities/Units/UnitController.cs";
        private const string PassPath = "Sim/Units/CorpseDissolvePass.cs";
        private const string InterfacePath = "Sim/Units/ICorpseDissolveEffects.cs";

        [Test]
        public void ThePassFilesExist()
        {
            foreach (string path in new[] { PassPath, InterfacePath })
            {
                string fullPath = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE",
                                               path.Replace('/', Path.DirectorySeparatorChar));
                Assert.IsTrue(File.Exists(fullPath), "Lint target missing: " + fullPath);
            }
        }

        [Test]
        public void TheControllerDeclaresTheEffectsSurface()
        {
            string source = SourceLint.ReadStripped(ControllerPath);

            Assert.That(source, Does.Contain("ICorpseDissolveEffects"),
                "UnitController must implement the dissolve effect surface — the pass commands the " +
                "unit through that contract, and nothing else");
        }

        [Test]
        public void TheControllerDispatchesThroughThePass()
        {
            string source = SourceLint.ReadStripped(ControllerPath);
            string tick = SourceLint.MethodBody(source, "public void TickCorpse()");

            Assert.That(tick, Does.Contain("CorpseDissolvePass.Tick"),
                "the dissolve must run through the pass; inline arithmetic here is the re-fused " +
                "method the split exists to prevent");
            Assert.That(tick, Does.Not.Contain("DissolveFrames +="),
                "the frame counter must advance inside the pass, or the two storage paths can drift");
            Assert.That(tick, Does.Contain("UnityEngine.Random.value"),
                "the emit draw stays on the controller — the pass takes it as an argument and never " +
                "touches a random source");
        }

        [Test]
        public void TheEffectsAreForwardedExplicitly()
        {
            string source = SourceLint.ReadStripped(ControllerPath);

            Assert.That(source, Does.Contain("void ICorpseDissolveEffects.ApplyDissolveFrame(int frame) =>"));
            Assert.That(source, Does.Contain("void ICorpseDissolveEffects.EmitDissolveParticles() =>"));
            Assert.That(source, Does.Contain("void ICorpseDissolveEffects.ExterminateCorpse(bool bloodBurst) =>"));
        }

        [Test]
        public void ThePassStaysUnityFree()
        {
            // The load-bearing pin: the pass is the piece a UnitStepSystem sweep (or a Burst job)
            // will call directly, so it must not import UnityEngine or reference a MonoBehaviour.
            string source = SourceLint.ReadStripped(PassPath);

            Assert.That(source, Does.Not.Contain("using UnityEngine"),
                "a UnityEngine import in the pass blocks the dense-slot sweep and Burst — effects " +
                "belong behind ICorpseDissolveEffects");
            Assert.That(source, Does.Not.Contain("MonoBehaviour"));
        }
    }
}
