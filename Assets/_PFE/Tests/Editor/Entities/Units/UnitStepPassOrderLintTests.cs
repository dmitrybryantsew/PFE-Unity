using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Pins the <b>shape</b> of the unit-step's domain passes (thread J, Phase 4). The corpse
    /// dissolve runs through <see cref="PFE.Sim.Units.CorpseDissolvePass"/> and has its own lint;
    /// the acoustic/target-side trio (noise, suspicion, stealth) needs none — their arithmetic
    /// already lives entirely in the pure <c>NoiseMath</c>/<c>StealthMath</c> cores and their state
    /// already lives in the <c>UnitWorld</c> slot, so the controller methods ARE the pass drivers.
    /// What this lint guards is that they stay that way: no arithmetic creeping back into the
    /// facade, and the intra-step pass order — which is the AS3 frame contract, not a style
    /// choice — never being resequenced.
    /// </summary>
    [TestFixture]
    public sealed class UnitStepPassOrderLintTests
    {
        private const string ControllerPath = "Entities/Units/UnitController.cs";

        [Test]
        public void TheAcousticFacadesDelegateToThePureCores()
        {
            string source = SourceLint.ReadStripped(ControllerPath);

            string noise = SourceLint.MethodBody(source, "public void TickNoise(bool grounded, Vector2 velocityPixelsPerFrame)");
            Assert.That(noise, Does.Contain("NoiseMath.LandingNoise"),
                "the landing-edge rule must live in NoiseMath, not in the facade");
            Assert.That(noise, Does.Contain("NoiseMath.MovementNoise"));
            Assert.That(noise, Does.Contain("NoiseMath.TickNoise("),
                "the decay rule must live in NoiseMath");
            Assert.That(noise, Does.Contain("NoiseMath.TickNoiseRipple"));

            string suspicion = SourceLint.MethodBody(source, "public void TickSuspicion()");
            Assert.That(suspicion, Does.Contain("NoiseMath.TickObservation"));

            string stealth = SourceLint.MethodBody(source, "public void TickStealth(Vector2 velocityPixelsPerFrame)");
            Assert.That(stealth, Does.Contain("StealthMath.Tick"),
                "the whole target-side step must be the pure StealthMath core");
        }

        [Test]
        public void MakeNoise_StaysAPureNoiseMathForwarder()
        {
            string source = SourceLint.ReadStripped(ControllerPath);
            string body = SourceLint.MethodBody(source, "public void MakeNoise(int amount, bool isEvent = false)");

            Assert.That(body, Does.Contain("NoiseMath.MakeNoise"),
                "the raise-to rule is NoiseMath's; a facade-side branch would drift from the oracle");
            Assert.That(body, Does.Contain("NoiseMath.ShouldRefreshNoiseRipple"),
                "the ripple re-arm's unconditional-on-value rule is NoiseMath's too");
        }

        [Test]
        public void TheIntraStepPassOrder_IsTheAs3FrameContract()
        {
            // The order inside StepUnit is behaviour, not style: TickEffects can begin a dissolve
            // that TickCorpse must advance in the same step; TickNoise/TickStealth must read the
            // pre-move velocity; the move must come after control and before the prop/trap sweeps.
            // Resequencing any pair changes a pinned frame count or a sound cue, so the order is
            // lint-pinned exactly as StepUnit writes it.
            string source = SourceLint.ReadStripped(ControllerPath);
            string step = SourceLint.MethodBody(source, "protected virtual void StepUnit()");

            string[] order =
            {
                "TickContactInvulnerability()",
                "TickEffects()",
                "TickCorpse()",
                "TickNoise(",
                "TickSuspicion()",
                "TickStealth(",
                "ResolveGroundState()",
                "ApplyGravity()",
                "TickControl()",
                "ApplyFriction()",
                "Move()",
                "SweepPropImpacts()",
                "SweepTrapImpacts()",
            };

            int previous = -1;
            foreach (string call in order)
            {
                int at = step.IndexOf(call, System.StringComparison.Ordinal);
                Assert.GreaterOrEqual(at, 0, "StepUnit lost the '" + call + "' pass");
                Assert.Greater(at, previous,
                    "StepUnit resequenced '" + call + "' — the intra-step order is the AS3 frame " +
                    "contract (burn→dissolve same-tick, noise/stealth on pre-move velocity)");
                previous = at;
            }
        }
    }
}
