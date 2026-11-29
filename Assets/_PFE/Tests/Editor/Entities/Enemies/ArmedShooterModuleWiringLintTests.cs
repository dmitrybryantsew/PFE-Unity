using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Pins the <b>shape</b> of thread K's armed-shooter split — the seam between
    /// <c>ArmedShooterBrain</c> and its two collaborators (<c>IArmedShooterWeaponModule</c>,
    /// <c>IArmedShooterLocomotionModule</c>). The behavioral fixtures
    /// (<c>ArmedShooterModuleTests</c>) prove the modules still do what the oracle says; this lint
    /// proves the composition cannot silently re-fuse: a fused attack or flight body creeping back
    /// into the brain, the module dispatch disappearing, or the shared-ladder contract on the host
    /// being thinned.
    /// </summary>
    [TestFixture]
    public sealed class ArmedShooterModuleWiringLintTests
    {
        private const string BrainPath = "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterBrain.cs";
        private const string HostPath = "Entities/Enemies/Archetypes/ArmedShooter/IArmedShooterModuleHost.cs";
        private const string WeaponInterfacePath = "Entities/Enemies/Archetypes/ArmedShooter/IArmedShooterWeaponModule.cs";
        private const string LocomotionInterfacePath = "Entities/Enemies/Archetypes/ArmedShooter/IArmedShooterLocomotionModule.cs";
        private const string FactoryPath = "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterModules.cs";
        private const string WeaponModulePath = "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterWeaponModule.cs";
        private const string LocomotionModulePath = "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterLocomotionModule.cs";

        [Test]
        public void TheModuleFilesExist()
        {
            foreach (string path in new[]
            {
                BrainPath, HostPath, WeaponInterfacePath, LocomotionInterfacePath,
                FactoryPath, WeaponModulePath, LocomotionModulePath,
            })
            {
                string fullPath = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE",
                                               path.Replace('/', Path.DirectorySeparatorChar));
                Assert.IsTrue(File.Exists(fullPath), "Lint target missing: " + fullPath);
            }
        }

        [Test]
        public void TheBrainDeclaresAndDispatchesThroughTheModules()
        {
            string source = SourceLint.ReadStripped(BrainPath);

            Assert.That(source, Does.Contain(": EnemyBrain, IArmedShooterModuleHost"),
                "ArmedShooterBrain must implement the module host — the collaborators command the " +
                "unit through that contract, and nothing else");

            string tick = SourceLint.MethodBody(source, "public override void SimTick(int tickIndex)");
            Assert.That(tick, Does.Contain("_weapon.ReleaseTriggers()"),
                "the top-of-tick trigger release must go through the weapon module; a local " +
                "SetWeaponTrigger here is the re-fused uber-brain the split exists to prevent");
            Assert.That(tick, Does.Contain("_locomotion.TickFlight()"),
                "the flyer block must dispatch through the locomotion module");
            Assert.That(tick, Does.Contain("_weapon.TickAim()"),
                "the per-tick barrel tracking must dispatch through the weapon module");
            Assert.That(tick, Does.Contain("_locomotion.TickDropThrough()"));
            Assert.That(tick, Does.Contain("_locomotion.TickJump(tickIndex)"));

            string weapons = SourceLint.MethodBody(source, "protected override void TickWeapons()");
            Assert.That(weapons, Does.Contain("_weapon.TickSecondary()"),
                "the secondary countdown must run on the TickWeapons seam through the module — " +
                "anywhere else and the trigger is released before a mount can consume it");
        }

        [Test]
        public void TheFusedBodiesAreGoneFromTheBrain()
        {
            string source = SourceLint.ReadStripped(BrainPath);

            foreach (string fused in new[]
            {
                "void SetWeaponTrigger(", "void UpdateAim(", "Vector2 ResolveAimWorldPoint(",
                "void UpdateSecondaryWeapon(", "void ReleaseSecondaryTrigger(",
                "void UpdateDropThrough(", "void UpdateJump(", "void UpdateFlight(",
                "bool IsTargetAbove(", "bool IsTargetBelow(", "bool IsTargetWellBelow(",
                "void JumpScaled(", "void SetHorizontalVelocity(", "int HandleChaseObstacles(",
                "void AttackWithMeleeWeapon(", "void AttackWithRangedWeapon(",
                "void AttackWithThrownWeapon(", "void FireRangedAttack(", "void FireThrownAttack(",
            })
            {
                Assert.That(source, Does.Not.Contain(fused),
                    fused + " is back in ArmedShooterBrain — the behavior must live in its module " +
                    "or the composition is re-fusing");
            }

            // The attack contract must forward to the weapon module, not re-derive its own rule.
            string attack = SourceLint.MethodBody(source, "protected override void ExecuteAttackAction()");
            Assert.That(attack, Does.Contain("_weapon.ExecuteAttack()"),
                "the abstract attack contract must reach the weapon module; wiring it to anything " +
                "else leaves a second, divergent attack rule one refactor away");

            string range = SourceLint.MethodBody(source, "protected override bool IsTargetInAttackRange()");
            Assert.That(range, Does.Contain("_weapon.IsTargetInAttackRange()"),
                "the range test is a function of attackerType and the held weapon — the module's half");
        }

        [Test]
        public void TheHostCarriesTheSharedLadderContract()
        {
            string source = SourceLint.ReadStripped(HostPath);

            // The shared ladder the fused methods used to reach as fields — the cadence counters are
            // get/set (the brain's freeze block decrements them), the tuning is read-only, and the
            // unit effects go through the seam so a fixture can observe them.
            Assert.That(source, Does.Contain("int FamilyState { get; }"));
            Assert.That(source, Does.Contain("int StateTimer { get; set; }"));
            Assert.That(source, Does.Contain("int MoveDirection { get; set; }"));
            Assert.That(source, Does.Contain("int JumpCooldownTicks { get; set; }"));
            Assert.That(source, Does.Contain("int BurstTimer { get; set; }"));
            Assert.That(source, Does.Contain("int BurstCadence { get; }"));
            Assert.That(source, Does.Contain("int AttackerType { get; set; }"));
            Assert.That(source, Does.Contain("bool IsFlyer { get; }"));
            Assert.That(source, Does.Contain("void MoveHorizontal(float speedPixelsPerFrame)"));
            Assert.That(source, Does.Contain("void SetDropThroughPlatforms(bool shouldDrop)"));
            Assert.That(source, Does.Contain("bool HasJumpHeadroom()"));
            Assert.That(source, Does.Contain("void JumpVertical(float upwardForcePixelsPerFrame)"));
            Assert.That(source, Does.Contain("bool TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget)"));
        }

        [Test]
        public void TheFactoryIsTheOnlyConstructionSite()
        {
            string source = SourceLint.ReadStripped(FactoryPath);

            Assert.That(source, Does.Contain("new ArmedShooterWeaponModule(host)"),
                "the factory must construct the weapon module — a second construction site bypasses " +
                "the one-place dispatch the split is for");
            Assert.That(source, Does.Contain("new ArmedShooterLocomotionModule(host)"),
                "the factory must construct the locomotion module");

            string brain = SourceLint.ReadStripped(BrainPath);
            Assert.That(brain, Does.Contain("ArmedShooterModules.CreateWeapon(this)"),
                "ArmedShooterBrain must resolve the weapon module through the factory");
            Assert.That(brain, Does.Contain("ArmedShooterModules.CreateLocomotion(this)"),
                "ArmedShooterBrain must resolve the locomotion module through the factory");
        }
    }
}
