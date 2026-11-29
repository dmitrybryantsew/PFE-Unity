using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Pins the <b>shape</b> of thread K's flyer-module split — the seam between
    /// <c>FlyerBrain</c> and the per-family <c>IFlyerKindModule</c>s. The behavioral fixtures
    /// (<c>FlyerKindModuleTests</c>) prove the families still do what the oracle says; this lint
    /// proves the composition cannot silently re-fuse: a family switch creeping back into the
    /// brain, the module dispatch disappearing, or the shared-ladder contract on the host being
    /// thinned.
    /// </summary>
    [TestFixture]
    public sealed class FlyerKindModuleWiringLintTests
    {
        private const string BrainPath = "Entities/Enemies/Archetypes/Flyer/FlyerBrain.cs";
        private const string ModuleInterfacePath = "Entities/Enemies/Archetypes/Flyer/IFlyerKindModule.cs";
        private const string HostPath = "Entities/Enemies/Archetypes/Flyer/IFlyerModuleHost.cs";
        private const string FactoryPath = "Entities/Enemies/Archetypes/Flyer/FlyerKindModules.cs";
        private const string BloatModulePath = "Entities/Enemies/Archetypes/Flyer/BloatFlyerModule.cs";
        private const string BatModulePath = "Entities/Enemies/Archetypes/Flyer/BatFlyerModule.cs";

        [Test]
        public void TheModuleFilesExist()
        {
            foreach (string path in new[]
            {
                BrainPath, ModuleInterfacePath, HostPath, FactoryPath, BloatModulePath,
                BatModulePath,
                "Entities/Enemies/Archetypes/Flyer/EmitterFlyerModule.cs",
                "Entities/Enemies/Archetypes/Flyer/PhoenixFlyerModule.cs",
            })
            {
                string fullPath = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE",
                                               path.Replace('/', Path.DirectorySeparatorChar));
                Assert.IsTrue(File.Exists(fullPath), "Lint target missing: " + fullPath);
            }
        }

        [Test]
        public void TheBrainDeclaresAndDispatchesThroughTheModule()
        {
            string source = SourceLint.ReadStripped(BrainPath);

            Assert.That(source, Does.Contain(": EnemyBrain, IFlyerModuleHost"),
                "FlyerBrain must implement the module host — the family modules command the unit " +
                "through that contract, and nothing else");

            string tick = SourceLint.MethodBody(source, "public override void SimTick(int tickIndex)");
            Assert.That(tick, Does.Contain("_module.Tick(tickIndex)"),
                "the family tick must dispatch through the module; a direct switch here is the " +
                "re-fused uber-brain the split exists to prevent");
            Assert.That(tick, Does.Not.Contain("BloatControl"),
                "a fused family tick crept back into the brain's SimTick");
            Assert.That(tick, Does.Not.Contain("BatControl"),
                "a fused family tick crept back into the brain's SimTick");
            Assert.That(tick, Does.Not.Contain("EmitterControl"),
                "a fused family tick crept back into the brain's SimTick");
        }

        [Test]
        public void TheFusedFamilyControlMethodsAreGoneFromTheBrain()
        {
            string source = SourceLint.ReadStripped(BrainPath);

            foreach (string fused in new[]
            {
                "void BloatControl(", "void BloatDecide(", "void BatControl(",
                "void UpdateBatAwareness(", "void BatDecide(", "void ExecuteBatAttacks(",
                "void EmitterControl(", "void PruneChildren(",
            })
            {
                Assert.That(source, Does.Not.Contain(fused),
                    fused + " is back in FlyerBrain — the family behavior must live in its module " +
                    "or the composition is re-fusing");
            }

            // The attack contract must forward to the family module, not re-derive its own rule.
            string attack = SourceLint.MethodBody(source, "protected override void ExecuteAttackAction()");
            Assert.That(attack, Does.Contain("_module?.ExecuteAttackAction()"),
                "the abstract attack contract must reach the family module; wiring it to anything " +
                "else leaves a second, divergent attack rule one refactor away");
        }

        [Test]
        public void TheHostCarriesTheSharedLadderContract()
        {
            string source = SourceLint.ReadStripped(HostPath);

            // The shared ladder the fused methods used to reach as fields — the cadence, the state
            // and the steering vector are get/set, the tuning is read-only, and the unit effects go
            // through the seam so a fixture can observe them.
            Assert.That(source, Does.Contain("int FamilyState { get; set; }"));
            Assert.That(source, Does.Contain("int DecisionTimer { get; set; }"));
            Assert.That(source, Does.Contain("float SteerX { get; set; }"));
            Assert.That(source, Does.Contain("float SteerY { get; set; }"));
            Assert.That(source, Does.Contain("float LastDecisionDistance { get; set; }"));
            Assert.That(source, Does.Contain("float SpeedCap { get; set; }"));
            Assert.That(source, Does.Contain("void Fly(float thrustX, float thrustY)"));
            Assert.That(source, Does.Contain("void ApplyStep(in FlyerStep step)"));
            Assert.That(source, Does.Contain("void TryContactAttack(UnitController target, float damageScale)"));
            Assert.That(source, Does.Contain("UnitController EmitChild()"));
        }

        [Test]
        public void TheFactoryIsTheOnlyConstructionSite()
        {
            string source = SourceLint.ReadStripped(FactoryPath);

            foreach (string moduleType in new[]
            {
                "BloatFlyerModule", "BatFlyerModule", "EmitterFlyerModule", "PhoenixFlyerModule",
            })
            {
                Assert.That(source, Does.Contain("new " + moduleType + "(host)"),
                    "the factory must construct " + moduleType + " — a second construction site " +
                    "bypasses the one-place dispatch the split is for");
            }

            string brain = SourceLint.ReadStripped(BrainPath);
            Assert.That(brain, Does.Contain("FlyerKindModules.Create(_kind, this)"),
                "FlyerBrain must resolve its module through the factory");
        }
    }
}
