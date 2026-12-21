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
        private const string ControllerPath = "Entities/Enemies/Archetypes/Flyer/FlyerController.cs";
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";
        private const string MotorPath = "Systems/Physics/TilePhysicsController.cs";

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

        /// <summary>
        /// The flight brake must execute <b>exactly once per tick, pre-thrust</b> — and the collision
        /// feedback must be latched by the physics drivers and consumed by the modules.
        ///
        /// <para><b>The bug this pins.</b> <c>Fly()</c> braked pre-thrust, then each driver's
        /// <c>ApplyGravity</c> braked the result post-thrust. The observable effect was
        /// <c>0.7 * (0.7 * v + thrust)</c>: a bat's dive lost ~30 % of its speed and every flyer's
        /// thrust was truncated. Behaviour cannot be constructed offline (a <c>UnitController</c> is a
        /// <c>MonoBehaviour</c>), so the wiring itself is the assertion — the brain must route the brake
        /// through the controller seam, mark the tick, and the drivers must honour the mark.</para>
        /// </summary>
        [Test]
        public void Commit5_BatAndPhoenixParityWiringIsPresent()
        {
            string brain = SourceLint.ReadStripped(BrainPath);
            string bat = SourceLint.ReadStripped(BatModulePath);
            string phoenix = SourceLint.ReadStripped("Entities/Enemies/Archetypes/Flyer/PhoenixFlyerModule.cs");
            string controller = SourceLint.ReadStripped(ControllerPath);
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string statusMath = SourceLint.ReadStripped("Sim/Status/UnitStatusMath.cs");
            string animator = SourceLint.ReadStripped("Entities/Units/UnitAnimator.cs");
            string anchor = SourceLint.ReadStripped("Entities/Units/UnitSpriteAnchor.cs");
            string sensors = SourceLint.ReadStripped("Entities/Enemies/Core/EnemySensors.cs");

            foreach (string needle in new[]
                     {
                         "OnAlarm", "BatAlarmAwareness", "BatAlarmRadiusPixels", "BatAwarenessRuns",
                         "TryBatSteerToPoint", "BatThrust", "BatDiveBleed", "AddBleedCut", "Host.Budilo",
                     })
            {
                Assert.That(bat, Does.Contain(needle), "BatFlyerModule is missing " + needle);
            }

            foreach (string needle in new[]
                     {
                         "DeadFlyerAnimState", "SyncSensorModulation", "BatVisionScale", "BatEarScale",
                         "ApplyBatHeroTierOne", "ScaleMovementSpeeds", "BeginPhoenixQuest",
                         "ResetOnSetNull", "KillPhoenix", "BatHeroRunSpeed",
                     })
            {
                Assert.That(brain, Does.Contain(needle), "FlyerBrain is missing " + needle);
            }

            foreach (string needle in new[]
                     {
                         "PhoenixHasFallen", "KillPhoenix", "BeginPhoenixQuest", "IsPhoenixInteractTargeted",
                     })
            {
                Assert.That(phoenix, Does.Contain(needle), "PhoenixFlyerModule is missing " + needle);
            }

            foreach (string needle in new[]
                     {
                         "ExterminatesImmediatelyOnDeath", "EmitPhoenixDeathBurst", "CallPetAt",
                         "PhoenixTameFacing", "PhoenixQuestShown", "BeginPhoenixQuest", "ApplyHeroTier",
                         "ApplyVisualScale", "ApplyVisualTint", "HeroTintMultiplier",
                     })
            {
                Assert.That(controller, Does.Contain(needle), "FlyerController is missing " + needle);
            }

            foreach (string needle in new[]
                     {
                         "AddBleedCut", "UnitStatusMath.CanApplyCut", "ExterminatesImmediatelyOnDeath",
                         "ApplyCorpseBodyBox", "ApplyDefinitionToBody", "ApplyVisualScale", "ApplyVisualTint",
                     })
            {
                Assert.That(unit, Does.Contain(needle), "UnitController is missing " + needle);
            }

            foreach (string needle in new[]
                     {
                         "BatDiveBleed", "BatDiveBleedApplies", "CanApplyCut",
                     })
            {
                Assert.That(statusMath, Does.Contain(needle), "UnitStatusMath is missing " + needle);
            }

            Assert.That(animator, Does.Contain("SetVisualScale"));
            Assert.That(animator, Does.Contain("_visualScale"));
            Assert.That(anchor, Does.Contain("ApplyResolved"));
            Assert.That(sensors, Does.Contain("VisionScale"));
            Assert.That(sensors, Does.Contain("EarScale"));

            string killPhoenix = SourceLint.MethodBody(controller, "public void KillPhoenix()");
            Assert.That(killPhoenix, Does.Contain("_unitStats.Damage"));
            Assert.That(killPhoenix, Does.Contain("RaiseDeath"));

            string death = SourceLint.MethodBody(controller, "protected override void OnDeath()");
            Assert.That(death, Does.Contain("EmitPhoenixDeathBurst"),
                "a phoenix death emits green_spark x25 (UnitPhoenix.as:46,57)");
            Assert.That(death, Does.Contain("SetTrigger"),
                "frag_phoenix is cleared on death (UnitPhoenix.as:49-52)");

            string command = SourceLint.MethodBody(controller, "public override bool Command(string verb, string value)");
            Assert.That(command, Does.Contain("CallPetAt"),
                "command(\"tame\") calls and repositions the pet phoenix (UnitPhoenix.as:85-92)");
            Assert.That(command, Does.Contain("KillPhoenix"),
                "command(\"tame\") removes the wild parked bird");

            string tame = SourceLint.MethodBody(controller, "void Tame()");
            Assert.That(tame, Does.Contain("PhoenixQuestShown"));
            Assert.That(tame, Does.Contain("BeginPhoenixQuest"));
            Assert.That(tame, Does.Contain("PhoenixTameFacing"));
            Assert.That(tame, Does.Contain("PetRules.TameCompletes"));
            Assert.That(tame, Does.Contain("PlayDialogue"));
            Assert.That(tame, Does.Contain("CloseQuest"));
            Assert.That(tame, Does.Contain("AddItem"));
        }

        [Test]
        public void TheBrakeRunsOncePerTick_AndTurnFeedbackIsWiredBothWays()
        {
            string brain = SourceLint.ReadStripped(BrainPath);
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string motor = SourceLint.ReadStripped(MotorPath);
            string bloat = SourceLint.ReadStripped(BloatModulePath);
            string bat = SourceLint.ReadStripped(BatModulePath);
            string host = SourceLint.ReadStripped(HostPath);
            string controller = SourceLint.ReadStripped(ControllerPath);

            // ── One brake, in the brain, through the seam ───────────────────────────────────────
            string fly = SourceLint.MethodBody(brain, "protected void Fly(float thrustX, float thrustY)");
            Assert.That(fly, Does.Contain("ApplyFlightBrakeToPixels"),
                "Fly must brake through the controller seam, so it honours t_throw and the tick's rate");
            Assert.That(fly, Does.Contain("FlightBrakeRateFrames"),
                "Fly must use the tick's actual rate frames, not a hard-coded 30 Hz frame");
            Assert.That(fly, Does.Contain("MarkFlightBrakeAppliedByBrain"),
                "Fly must mark the tick or the drivers will brake a second time");
            Assert.That(fly, Does.Not.Contain("UnitFlyPhysics.ApplyBrake"),
                "Fly must not re-derive the brake; the controller seam owns the t_throw gate and the rate");

            Assert.That(SourceLint.MethodBody(unit, "protected void ApplyGravity()"),
                Does.Contain("ConsumeFlightBrakeAppliedByBrain"),
                "the motor-less gravity arm must skip the brake the brain already applied");
            Assert.That(SourceLint.MethodBody(motor, "private void ApplyGravity()"),
                Does.Contain("ConsumeFlightBrakeAppliedByBrain"),
                "the motor's gravity arm must skip the same brake — otherwise it brakes X twice and Y once");

            // ── Jitter guard before the first `_maxSpeed` write ─────────────────────────────────
            string tuning = SourceLint.MethodBody(brain, "protected virtual void ApplyDefinitionTuning()");
            int guard = tuning.IndexOf("ShouldRejitter");
            int maxSpeedWrite = tuning.IndexOf("_maxSpeed =");
            Assert.GreaterOrEqual(guard, 0, "ApplyDefinitionTuning must consult the re-jitter guard");
            Assert.Greater(maxSpeedWrite, guard,
                "the guard must precede every _maxSpeed write, or a repeat call resets the walk speed " +
                "while leaving the jittered run speed in place");

            // ── turnX / turnY latched by both drivers, consumed by the modules ──────────────────
            Assert.That(SourceLint.MethodBody(unit, "protected UnitWallResolution ResolveHorizontalMotion(float deltaXUnits)"),
                Does.Contain("LatchTurnX"),
                "the motor-less wall resolve must report turnX (Unit.as:2069-2080)");
            Assert.That(SourceLint.MethodBody(unit, "protected void ApplyGravity()"),
                Does.Contain("ApplyFlyerContactFeedback"),
                "the motor-less flyer arm must latch floor/ceiling contact");

            string moveStep = SourceLint.MethodBody(motor, "private void MoveSingleStep(float moveX, float moveY, float carryY)");
            Assert.That(moveStep, Does.Contain("LatchTurnX"), "the motor's wall branch must report turnX");
            Assert.That(moveStep, Does.Contain("WallElasticityValue"),
                "the motor's wall branch must reflect dx by the unit's elast");
            Assert.That(moveStep, Does.Contain("LatchTurnY"),
                "the motor's floor/ceiling branches must report turnY");

            Assert.That(SourceLint.MethodBody(bloat, "public override void Tick(int tickIndex)"),
                Does.Contain("ApplyTurnFeedback"));
            Assert.That(bloat, Does.Contain("ConsumeTurnX"));
            Assert.That(bloat, Does.Contain("ConsumeTurnY"));
            Assert.That(bloat, Does.Contain("FlyerControlMath.BloatTurn"));

            Assert.That(SourceLint.MethodBody(bat, "public override void Tick(int tickIndex)"),
                Does.Contain("ApplyTurnFeedback"));
            Assert.That(bat, Does.Contain("FlyerControlMath.BatTurn"));
            Assert.That(bat, Does.Contain("Host.ClearVelocity()"), "the bat's roost zeroes the velocity");
            Assert.That(bat, Does.Contain("_awareness = 0"), "the bat's roost clears aiSpok");

            foreach (string member in new[]
                     {
                         "int ConsumeTurnX();", "int ConsumeTurnY();", "void ClearVelocity();"
                     })
            {
                Assert.That(host, Does.Contain(member),
                    "IFlyerModuleHost must expose " + member + " — the modules cannot reach the controller");
            }

            Assert.That(controller, Does.Contain("override float WallElasticity"),
                "FlyerController must answer elast — the base is always 0");
            Assert.That(controller, Does.Contain("FlyerKind.Bat ? 0.5f : 0f"),
                "UnitBat.as:47 sets elast = 0.5; a dead bat keeps Unit.as:4371's 0");
        }
    }
}
