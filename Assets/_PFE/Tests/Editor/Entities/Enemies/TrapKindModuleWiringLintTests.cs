using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Pins the <b>shape</b> of thread K's trap-module split — the seam between
    /// <c>TrapBrain</c> and the per-family <c>ITrapKindModule</c>s. The behavioral fixtures
    /// (<c>TrapKindModuleTests</c>, the existing turret/damager suites) prove the families still do
    /// what the oracle says; this lint proves the composition cannot silently re-fuse: a family
    /// switch creeping back into the brain, the module dispatch disappearing, or the shared-state
    /// contract on the host being thinned.
    /// </summary>
    [TestFixture]
    public sealed class TrapKindModuleWiringLintTests
    {
        private const string BrainPath = "Entities/Enemies/Archetypes/Trap/TrapBrain.cs";
        private const string ModuleInterfacePath = "Entities/Enemies/Archetypes/Trap/ITrapKindModule.cs";
        private const string HostPath = "Entities/Enemies/Archetypes/Trap/ITrapModuleHost.cs";
        private const string FactoryPath = "Entities/Enemies/Archetypes/Trap/TrapKindModules.cs";
        private const string DamagerModulePath = "Entities/Enemies/Archetypes/Trap/DamagerTrapModule.cs";
        private const string TurretModulePath = "Entities/Enemies/Archetypes/Trap/TurretTrapModule.cs";

        [Test]
        public void TheModuleFilesExist()
        {
            foreach (string path in new[]
            {
                BrainPath, ModuleInterfacePath, HostPath, FactoryPath, DamagerModulePath,
                TurretModulePath,
                "Entities/Enemies/Archetypes/Trap/BearTrapModule.cs",
                "Entities/Enemies/Archetypes/Trap/TriggerTrapModule.cs",
                "Entities/Enemies/Archetypes/Trap/TransmitterTrapModule.cs",
                "Entities/Enemies/Archetypes/Trap/MagicWallModule.cs",
                "Entities/Enemies/Archetypes/Trap/DestructibleTrapModule.cs",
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

            Assert.That(source, Does.Contain(": EnemyBrain, ITrapModuleHost"),
                "TrapBrain must implement the module host — the family modules command the unit " +
                "through that contract, and nothing else");

            string tick = SourceLint.MethodBody(source, "public override void SimTick(int tickIndex)");
            Assert.That(tick, Does.Contain("_module.Tick(tickIndex)"),
                "the family tick must dispatch through the module; a direct switch here is the " +
                "re-fused uber-brain the split exists to prevent");
            Assert.That(tick, Does.Not.Contain("TickTurret"),
                "a fused family tick crept back into the brain's SimTick");
        }

        [Test]
        public void TheFusedFamilyTicksAreGoneFromTheBrain()
        {
            string source = SourceLint.ReadStripped(BrainPath);

            foreach (string fused in new[]
            {
                "void TickTurret(", "void TickDamager(", "void TickBearTrap(",
                "void TickTrigger(", "void TickTransmitter(", "void TickMagicWall(",
            })
            {
                Assert.That(source, Does.Not.Contain(fused),
                    fused + " is back in TrapBrain — the family behavior must live in its module " +
                    "or the composition is re-fusing");
            }

            string activate = SourceLint.MethodBody(source, "public bool ActivateDamager()");
            Assert.That(activate, Does.Contain("_module.TryActivate()"),
                "the `dam` verb must reach the damager module's activation; wiring it to anything " +
                "else leaves the detonator a dead end");
        }

        [Test]
        public void TheHostCarriesTheSharedStateContract()
        {
            string source = SourceLint.ReadStripped(HostPath);

            // The shared scalars the fused methods used to reach as fields — the latch, the wall's
            // accumulator and the fire cooldown are get/set, damage and range are read-only, and
            // damage reporting goes through the seam so a fixture can observe it.
            Assert.That(source, Does.Contain("bool Armed { get; set; }"));
            Assert.That(source, Does.Contain("float WallDecay { get; set; }"));
            Assert.That(source, Does.Contain("int FireCooldown { get; set; }"));
            Assert.That(source, Does.Contain("float Range { get; }"));
            Assert.That(source, Does.Contain("float Damage { get; }"));
            Assert.That(source, Does.Contain("void ReportDamage(PendingDamage pending)"));
            Assert.That(source, Does.Contain("void DetonateSatchelCharge()"));
        }

        [Test]
        public void TheFactoryIsTheOnlyConstructionSite()
        {
            string source = SourceLint.ReadStripped(FactoryPath);

            foreach (string moduleType in new[]
            {
                "TurretTrapModule", "BearTrapModule", "TriggerTrapModule", "DamagerTrapModule",
                "MagicWallModule", "TransmitterTrapModule", "DestructibleTrapModule",
            })
            {
                Assert.That(source, Does.Contain("new " + moduleType + "(host)"),
                    "the factory must construct " + moduleType + " — a second construction site " +
                    "bypasses the one-place dispatch the split is for");
            }

            string brain = SourceLint.ReadStripped(BrainPath);
            Assert.That(brain, Does.Contain("TrapKindModules.Create(_kind, this)"),
                "TrapBrain must resolve its module through the factory");
        }
    }
}
