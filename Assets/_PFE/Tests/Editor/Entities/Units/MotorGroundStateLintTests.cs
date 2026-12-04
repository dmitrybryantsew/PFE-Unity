using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Pins the two halves of one invariant about who owns a unit's step — the seam whose missing half
    /// made a zombie hop instead of run in the live build.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> <c>UnitController</c> hands its whole step to
    /// a <c>TilePhysicsController</c> when one is present (<c>_hasTilePhysics</c>), and <i>only</i>
    /// <c>StepUnit</c> resolved the unit's ground state — the tile query that answers "am I standing on
    /// something" and the support span that answers "how much of me is past the edge". So for every
    /// motor-driven unit, which is every unit when <c>PfeDebugSettings.UnitMotor</c> is on, two fields
    /// froze at their initialisers: <c>_overhangLeft</c>/<c>_overhangRight</c> stayed at
    /// <c>UnitOverhangMath.NoSupportOverhang</c> = <c>1</c> — maximal overhang, "nothing is under me" —
    /// and <c>_isGrounded</c> was left to the Unity collision callbacks, whose answer is marginal at the
    /// 1 px seat.</para>
    ///
    /// <para>Every ledge threshold in <c>ZombieBrain</c> reads <c>1</c> as "I am at a lip", so a chasing
    /// zombie took its half hop on 50 % of ticks and a patrolling one hopped on 10 % and turned around on
    /// the other 90 %. Nothing threw, no test failed, and the build was green: the arithmetic fixtures
    /// (<c>SupportSpanTests</c>, <c>UnitOverhangMathTests</c>) were all correct, because the arithmetic was
    /// never the problem. <b>The wiring was, and wiring is what this fixture asserts.</b></para>
    ///
    /// <para><b>Why a source lint rather than a behavioural test.</b> The behaviour needs a
    /// <c>GameObject</c>, a room and a motor, and this project's harness cannot construct one outside the
    /// editor — <c>UnitAnimationStepTests</c>, <c>EnemyBrainTests</c> and <c>UnitMotorReHomeTests</c> have
    /// never run offline for exactly that reason. A lint is the only form of this guard that executes
    /// here; the reading and stripping it needs live in <see cref="SourceLint"/>, with the reasoning for
    /// stripping at all.</para>
    ///
    /// <para><b>The assertion is a conjunction, and both halves matter.</b> Half one is the <i>reason</i>
    /// the handover is needed: <c>UnitController</c> still stands its own step down for a motored unit.
    /// Half two is the handover itself. Deleting the handover fails half two; deleting the stand-down
    /// makes half one fail, which is the signal that the handover is now dead weight. Asserting only the
    /// call would keep passing if the stand-down were removed and the call became a second opinion on a
    /// state the unit already computes — which is how the two would drift apart again.</para>
    /// </summary>
    [TestFixture]
    public sealed class MotorGroundStateLintTests
    {
        /// <summary>The unit's own driver, and the predicate that stands it down.</summary>
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";

        /// <summary>The motor — the driver that takes over when <c>_hasTilePhysics</c> is true.</summary>
        private const string MotorPath = "Systems/Physics/TilePhysicsController.cs";

        [Test]
        public void MotorDriver_HandsTheUnitItsGroundState_AndTheUnitStandsDownForIt()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string motor = SourceLint.ReadStripped(MotorPath);

            // ── Half one: the stand-down, which is why half two is required. ──────────────────────
            string simTick = SourceLint.MethodBody(unit, "public void SimTick(int tickIndex)");

            Assert.That(simTick, Does.Contain("_hasTilePhysics"),
                "UnitController.SimTick no longer returns on _hasTilePhysics. If a motored unit is meant " +
                "to run its own step now, the handover below is a second opinion on state the unit " +
                "already computes, and the two will drift — which is the failure this fixture was " +
                "written for.");

            Assert.That(simTick, Does.Contain("return"),
                "The _hasTilePhysics test must actually stand the step down, not merely mention the flag.");

            // ── Half two: the handover the stand-down makes necessary. ───────────────────────────
            string stepMotor = SourceLint.MethodBody(motor, "private void StepMotor()");

            Assert.That(stepMotor, Does.Contain("ResolveGroundStateFromMotor("),
                "TilePhysicsController.StepMotor no longer hands the unit its ground state. A motored " +
                "unit's overhang then keeps its initialiser, NoSupportOverhang = 1, which every ledge " +
                "threshold reads as 'standing on a lip' — the zombie hops instead of running, and hops " +
                "its way along patrol routes.");

            // The handover must be fed the motor's own grounded flag, not a constant or a re-derivation:
            // the flag is the whole point of the handover (the motor is the only thing that knows the
            // DIRECTION of the step, which is what makes a jump's first tick ungrounded).
            Assert.That(stepMotor, Does.Contain("IsGrounded"),
                "The handover must pass the motor's own IsGrounded. A literal — or a re-derivation from " +
                "the tile query — reintroduces the second source of truth the handover exists to remove.");

            // ── And the receiver must be reachable from the other assembly. ───────────────────────
            Assert.That(unit, Does.Contain("public void ResolveGroundStateFromMotor("),
                "ResolveGroundStateFromMotor must stay public: TilePhysicsController is in a different " +
                "assembly, so a `protected` or `private` receiver compiles in neither direction and the " +
                "motor silently has nothing to call.");
        }

        /// <summary>
        /// The <i>impact sweeps</i> — the per-frame work that reads the step's settled velocity and
        /// applies contact damage — and the invariant that makes the pair load-bearing: the motor must
        /// run every one the shared post-move sequence runs, because a motor-driven unit never reaches
        /// <c>StepUnit</c>.
        ///
        /// <para><b>The bug this exists to make unrepeatable.</b> <c>SweepTrapImpacts</c> — the unit's
        /// side of AS3 <c>Trap.step</c>/<c>Trap.attKorp</c> (<c>Trap.as:147-197</c>), the whole of "a
        /// spike trap deals damage" — was added to <c>UnitController.StepUnit</c> only. With
        /// <c>PfeDebugSettings.UnitMotor</c> on (it is), the player and every spawned unit are
        /// motor-driven, <c>StepUnit</c> never runs for them, and the sweep was dead code: a placed
        /// <c>spikes</c> object drew its sprite and did nothing. <c>SweepPropImpacts</c> had been added
        /// to <b>both</b> drivers, so the file looked complete and the build was green — the same shape
        /// as the ground-state bug above, one seam over.</para>
        ///
        /// <para><b>Why the list is here and not derived.</b> Deriving "the sweeps" from the source would
        /// have to guess which calls are per-frame impact work; naming them is the honest form, and the
        /// assertion on the shared sequence is the positive control — it fails if a sweep is renamed or
        /// moved out of it, so the motor-side assertion can never pass against a stale name.</para>
        ///
        /// <para><b>Since the drivers share the sequence, the motor-side check is one call.</b> Both
        /// drivers now invoke <c>RunPostMoveLifecyclePasses</c>, so "the motor runs every sweep the unit
        /// runs" is structural rather than a list kept in two places — which is the point of the
        /// extraction. The list still guards the shared body, and the two call-site assertions still
        /// fail if either driver stops calling it.</para>
        /// </summary>
        [Test]
        public void MotorDriver_RunsEveryImpactSweepTheUnitStepRuns()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string motor = SourceLint.ReadStripped(MotorPath);

            string stepUnit = SourceLint.MethodBody(unit, "protected virtual void StepUnit()");
            string stepMotor = SourceLint.MethodBody(motor, "private void StepMotor()");

            // Positive control: the shared sequence is the definition of the set. If it stops calling a
            // sweep, this fixture must be updated rather than left asserting a name that no longer
            // exists anywhere.
            string shared = SourceLint.MethodBody(unit, "internal void RunPostMoveLifecyclePasses()");

            foreach (string sweep in new[] { "SweepPropImpacts", "SweepTrapImpacts" })
            {
                Assert.That(shared, Does.Contain(sweep),
                    $"UnitController.RunPostMoveLifecyclePasses no longer runs {sweep}. If the sweep " +
                    "moved, move this guard with it — otherwise the driver-side assertions below are " +
                    "checking a dead name.");
            }

            foreach (var (driver, body) in new[]
                     {
                         ("UnitController.StepUnit", stepUnit),
                         ("TilePhysicsController.StepMotor", stepMotor),
                     })
            {
                Assert.That(body, Does.Contain("RunPostMoveLifecyclePasses("),
                    $"{driver} no longer runs the shared post-move sequence. A motor-driven unit never " +
                    "reaches StepUnit (that is what _hasTilePhysics means), and PfeDebugSettings." +
                    "UnitMotor is on, so a sweep missing from the motor is dead code on the live path — " +
                    "that is exactly how a spike trap came to deal no damage while every fixture stayed " +
                    "green.");
            }
        }

        /// <summary>
        /// The per-frame <i>unit actions</i> — the bookkeeping AS3 runs once per unit frame whatever
        /// drives that frame — and the same invariant as the sweeps above: the motor must run every one
        /// the shared pre-move sequence runs.
        ///
        /// <para><b>Why this is a second list and not a longer first one.</b> The sweeps above read the
        /// step's settled velocity and deal damage; these advance the unit's own clocks. Same seam, a
        /// different claim, and folding them together would make one failure ambiguous. The list is
        /// named rather than derived for the reason the sweep list gives.</para>
        ///
        /// <para><b>The call that motivated it.</b> <c>TickStealth</c> — the target-side stealth state,
        /// AS3's <c>visibility</c>/<c>demask</c> block — was added to both drivers in one change, and
        /// this guard is what stops a future one from being added to only one. <c>SweepTrapImpacts</c>
        /// is the precedent: it was added to <c>StepUnit</c> alone and every fixture stayed green while
        /// a spike trap dealt no damage in play.</para>
        ///
        /// <para><b><c>TickControl</c> is asserted separately and deliberately.</b> It cannot join the
        /// shared sequence: AS3 puts <c>control()</c> between <c>forces()</c> and <c>run()</c>, which is
        /// between gravity and friction on the motor-less path and above the whole collision walk on
        /// the motor path. Moving it into the shared method would resequence one driver against the
        /// oracle, so it stays a per-driver call — and therefore still needs its own pair of
        /// assertions.</para>
        /// </summary>
        [Test]
        public void MotorDriver_RunsEveryPerFrameUnitTickTheUnitStepRuns()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string motor = SourceLint.ReadStripped(MotorPath);

            string stepUnit = SourceLint.MethodBody(unit, "protected virtual void StepUnit()");
            string stepMotor = SourceLint.MethodBody(motor, "private void StepMotor()");

            // Positive control: the shared sequence defines the set. If a tick moves, this fixture must
            // be updated rather than left asserting a name that exists nowhere.
            string shared = SourceLint.MethodBody(unit,
                "internal void RunPreMoveLifecyclePasses(bool isGrounded, Vector2 velocityPixelsPerFrame)");

            foreach (string tick in new[]
                     {
                         "TickContactInvulnerability", "TickEffects", "TickCorpse", "TickNoise",
                         "TickSuspicion", "TickStealth"
                     })
            {
                Assert.That(shared, Does.Contain(tick),
                    $"UnitController.RunPreMoveLifecyclePasses no longer runs {tick}. If it moved, move " +
                    "this guard with it — otherwise the driver-side assertions below are checking a " +
                    "dead name.");
            }

            foreach (var (driver, body) in new[]
                     {
                         ("UnitController.StepUnit", stepUnit),
                         ("TilePhysicsController.StepMotor", stepMotor),
                     })
            {
                Assert.That(body, Does.Contain("RunPreMoveLifecyclePasses("),
                    $"{driver} no longer runs the shared pre-move sequence. A motor-driven unit never " +
                    "reaches StepUnit (that is what _hasTilePhysics means), and PfeDebugSettings." +
                    "UnitMotor is on, so a tick missing from the motor is dead on the live path — which " +
                    "is exactly how a spike trap came to deal no damage while every fixture stayed green.");

                Assert.That(body, Does.Contain("TickControl("),
                    $"{driver} no longer runs TickControl. It is the one per-frame pass that cannot be " +
                    "shared (its position differs per driver, see the remarks), so it is the one that " +
                    "still has to be remembered in both places — and forgetting it in the motor is the " +
                    "NPC that stops thinking once UnitMotor is switched on.");
            }
        }

        /// <summary>
        /// The <i>flyer</i> exclusions — the two places a unit that is airborne must be exempted from
        /// ground physics — and the same invariant as the lists above, one level down: they live inside
        /// <c>ApplyGravity</c> and <c>ApplyFriction</c> rather than in the step body itself, so the
        /// guards above, which only read <c>StepUnit</c>/<c>StepMotor</c>, cannot see them.
        ///
        /// <para><b>The bug this exists to make unrepeatable.</b> <c>UnitController.IsFlying</c> existed
        /// and was read by exactly one consumer — the spike-trap rule — but <i>neither</i> gravity path
        /// consulted it. So a placement with <c>fly="1"</c> (AS3's <c>isFly</c>, read by
        /// <c>Unit.forces()</c> at <c>Unit.as:1934-1952</c>) was spawned, told to fly to a waypoint by
        /// its own script, and pulled straight back down on the very next frame, arriving at nothing.
        /// The whole of the surf sequence's Calamity — who is flown in and revealed by
        /// <c>surfStory</c> — depended on the branch that did not exist. Adding it to only one driver
        /// would have produced the identical symptom on whichever path the live build happens to use,
        /// which is the motor: <c>PfeDebugSettings.UnitMotor</c> is on.</para>
        ///
        /// <para><b>Why the pair is asserted as a conjunction and not one call.</b> Gravity and friction
        /// are separate effects and separately reachable — a unit can be exempted from one and not the
        /// other, and the result is a flyer that hovers but is ground-slowed, or one that falls but is
        /// never braked. Both branches must exist in both drivers. Asserting only
        /// <c>ApplyFlightBrake</c> would let the friction side regress silently.</para>
        ///
        /// <para><b>Why gravity and friction are read from different sources on each side.</b> On the
        /// unit's own path, <c>IsFlying</c> is a <c>protected virtual</c> the subclass overrides, so it
        /// is used directly. On the motor's path the unit is a different object in a different
        /// assembly, so it goes through the public forwarder <c>UnitController.IsFlyingUnit</c>. The
        /// motor-side assertion names the forwarder rather than the property because a future
        /// refactor that widened <c>IsFlying</c> to <c>public</c> would otherwise leave the motor
        /// reading a member it can no longer see — and the compiler, not this fixture, would be the
        /// first to know.</para>
        /// </summary>
        [Test]
        public void MotorDriver_ExemptsFlyersFromGravityAndFriction_JustAsTheUnitStepDoes()
        {
            string unit = SourceLint.ReadStripped(UnitControllerPath);
            string motor = SourceLint.ReadStripped(MotorPath);

            // Positive control: the shared seam must exist at all. If it is renamed or inlined, this
            // fails first and the assertions below cannot pass against a stale name.
            Assert.That(unit, Does.Contain("public Vector2 ApplyFlightBrakeToPixels("),
                "UnitController no longer defines the public ApplyFlightBrakeToPixels seam. If it " +
                "moved, move this guard with it — otherwise the motor-side assertion below is " +
                "checking a name that exists nowhere.");

            // The motor-less side must be a *caller* of that seam, not a second implementation. This
            // is the assertion that makes the seam load-bearing: if it were dropped, ApplyFlightBrake
            // could silently grow its own copy of the arithmetic and nothing here would notice.
            Assert.That(SourceLint.MethodBody(unit, "protected void ApplyFlightBrake()"),
                Does.Contain("ApplyFlightBrakeToPixels"),
                "UnitController.ApplyFlightBrake no longer routes through ApplyFlightBrakeToPixels. " +
                "It has become a second copy of the flyer's damping, which is free to disagree with " +
                "the motor's — the drift this seam was introduced to remove.");

            // ── Gravity: the flyer must brake, not fall. ──────────────────────────────────────────
            Assert.That(SourceLint.MethodBody(unit, "protected void ApplyGravity()"),
                Does.Contain("ApplyFlightBrake"),
                "UnitController.ApplyGravity no longer branches on IsFlying. A flyer is then pulled " +
                "down by gravity on every frame it is meant to be airborne, and never reaches the " +
                "waypoint its script flew it to.");

            Assert.That(SourceLint.MethodBody(motor, "private void ApplyGravity()"),
                Does.Contain("ApplyFlightBrakeToPixels"),
                "TilePhysicsController.ApplyGravity does not branch on the flyer flag, but " +
                "UnitController.ApplyGravity does. The motor is the live path — PfeDebugSettings." +
                "UnitMotor is on, and a motored unit never reaches the unit's own step — so a flyer " +
                "falls there and the fly-to-waypoint verb silently does nothing. It must call the " +
                "shared seam, not re-derive the damping from UnitFlyPhysics itself.");

            // ── Friction: the flyer must keep its velocity. ───────────────────────────────────────
            Assert.That(SourceLint.MethodBody(unit, "protected void ApplyFriction()"),
                Does.Contain("IsFlying"),
                "UnitController.ApplyFriction no longer exempts flyers. Ground friction then bleeds a " +
                "flyer's velocity toward zero, so it decelerates mid-air and stalls short of its target.");

            Assert.That(SourceLint.MethodBody(motor, "private void ApplyFriction()"),
                Does.Contain("IsFlyingUnit"),
                "TilePhysicsController.ApplyFriction does not exempt flyers, but " +
                "UnitController.ApplyFriction does. Same seam as gravity: the motor is the live path, " +
                "so a flyer stalls there while the unit-only half looks correct.");
        }
    }
}
