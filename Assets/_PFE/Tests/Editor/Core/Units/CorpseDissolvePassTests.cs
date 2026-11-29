using System.Collections.Generic;
using NUnit.Framework;
using PFE.Sim.Units;

namespace PFE.Tests.Editor.Core.Units
{
    /// <summary>
    /// Drives <see cref="CorpseDissolvePass"/> directly — no GameObject, no controller, no sim
    /// loop. The pass is the pure core of the fused <c>UnitController.TickCorpse</c>, and these
    /// fixtures pin the oracle arithmetic that the controller-level suites
    /// (<c>CorpseLifecycleTests</c>) exercise through the live surface: the frame counter
    /// accumulates in canonical time (never two frames per half-step pair), the drawn frame is
    /// floored and never below 1, the particle gate opens only in the erosion phase and draws
    /// against mass exactly as <c>Desintegr.as:122</c> short-circuits, and the removal is bare.
    /// </summary>
    [TestFixture]
    public sealed class CorpseDissolvePassTests
    {
        private static UnitCorpseData Dissolving(float frames)
        {
            return new UnitCorpseData { State = CorpseState.Dissolving, DissolveFrames = frames };
        }

        [Test]
        public void NonDissolvingRecord_IsInert()
        {
            var effects = new FakeEffects();
            var data = UnitCorpseData.Default;

            CorpseDissolvePass.Tick(ref data, effects, stepScale: 1f, emitRoll: 0f);

            Assert.AreEqual(0, effects.Frames.Count, "a live unit has no burn to step");
            Assert.AreEqual(0, effects.Emits);
            Assert.IsFalse(effects.Exterminated);
            Assert.AreEqual(0f, data.DissolveFrames, "the record is not touched");
        }

        [Test]
        public void Advance_AccumulatesStepScale_WithoutDoubleFraming()
        {
            var effects = new FakeEffects();
            var data = Dissolving(frames: 0f);

            // A 60 Hz build taking two half-steps must not advance two frames — the counter
            // accumulates canonical time, and the frame index is the floored total.
            CorpseDissolvePass.Tick(ref data, effects, stepScale: 0.5f, emitRoll: 1f);
            Assert.AreEqual(0.5f, data.DissolveFrames);
            Assert.AreEqual(new[] { 1 }, effects.Frames, "floor(0.5) is clamped up to the seeded 1");

            CorpseDissolvePass.Tick(ref data, effects, stepScale: 0.5f, emitRoll: 1f);
            Assert.AreEqual(1.0f, data.DissolveFrames);
            Assert.AreEqual(new[] { 1, 1 }, effects.Frames, "frame 1 spans the first whole canonical frame");
        }

        [Test]
        public void FrameIndex_FloorsAndNeverDropsBelowOne()
        {
            Assert.AreEqual(1, CorpseDissolvePass.FrameIndex(0.2f));
            Assert.AreEqual(1, CorpseDissolvePass.FrameIndex(1.0f));
            Assert.AreEqual(10, CorpseDissolvePass.FrameIndex(10.9f));
            Assert.AreEqual(39, CorpseDissolvePass.FrameIndex(39.99f));
            Assert.AreEqual(40, CorpseDissolvePass.FrameIndex(40.0f));
        }

        [Test]
        public void EmitGate_ClosedDuringTheTintPhase()
        {
            var effects = new FakeEffects { Mass = 1f };
            var data = Dissolving(frames: 5.4f); // -> frame 6, still inside the 10-frame tint

            CorpseDissolvePass.Tick(ref data, effects, stepScale: 1f, emitRoll: 0f);

            Assert.AreEqual(0, effects.Emits, "no spray while the body is only tinting");
        }

        [Test]
        public void EmitGate_ErosionPhase_DrawsAgainstMassLikeTheOracle()
        {
            // frame 16: past TintFrames, inside TotalFrames — the gate is mass || roll alone.
            var heavy = new FakeEffects { Mass = 0.25f };
            var heavyData = Dissolving(frames: 15.4f);
            CorpseDissolvePass.Tick(ref heavyData, heavy, stepScale: 1f, emitRoll: 1f);
            Assert.AreEqual(1, heavy.Emits, "massa >= 0.25 emits every frame — the roll is never consumed");

            var light = new FakeEffects { Mass = 0.1f };
            var lightData = Dissolving(frames: 15.4f);
            CorpseDissolvePass.Tick(ref lightData, light, stepScale: 1f, emitRoll: 0.1f);
            Assert.AreEqual(1, light.Emits, "0.1 < 0.1 * 4 — the light body sprays this frame");

            var dry = new FakeEffects { Mass = 0.1f };
            var dryData = Dissolving(frames: 15.4f);
            CorpseDissolvePass.Tick(ref dryData, dry, stepScale: 1f, emitRoll: 0.5f);
            Assert.AreEqual(0, dry.Emits, "0.5 >= 0.4 — this frame stays dry");
        }

        [Test]
        public void Completion_RemovesTheBodyBare_AfterTheFinalFrameIsDrawn()
        {
            var effects = new FakeEffects { Mass = 1f };
            var data = Dissolving(frames: 39.4f);

            CorpseDissolvePass.Tick(ref data, effects, stepScale: 1f, emitRoll: 1f);

            Assert.AreEqual(new[] { "apply", "emit", "exterminate" }, effects.Order,
                "the final frame is still drawn (frame 40 is a legal erosion frame), then the bare removal");
            Assert.IsTrue(effects.Exterminated);
            Assert.IsFalse(effects.Burst.Value, "the dissolve path never runs expl()");
        }

        [Test]
        public void RemovedBody_TicksNothing()
        {
            var effects = new FakeEffects();
            var data = Dissolving(frames: 39.4f);
            CorpseDissolvePass.Tick(ref data, effects, stepScale: 1f, emitRoll: 1f);

            // The real ExterminateCorpse writes State = Removed; the next pass must see it.
            data.State = CorpseState.Removed;
            CorpseDissolvePass.Tick(ref data, effects, stepScale: 1f, emitRoll: 0f);

            Assert.AreEqual(1, effects.Frames.Count, "a removed body does not keep dissolving");
            Assert.AreEqual(1, effects.Emits);
            Assert.IsTrue(effects.Exterminated);
        }

        /// <summary>The recording effect surface — every call lands in a list, so the fixtures
        /// read behavior, not implementation.</summary>
        private sealed class FakeEffects : ICorpseDissolveEffects
        {
            public float Mass { get; set; } = 1f;
            public readonly List<int> Frames = new List<int>();
            public readonly List<string> Order = new List<string>();
            public int Emits { get; private set; }
            public bool Exterminated { get; private set; }
            public bool? Burst { get; private set; }

            public void ApplyDissolveFrame(int frame)
            {
                Frames.Add(frame);
                Order.Add("apply");
            }

            public void EmitDissolveParticles()
            {
                Emits++;
                Order.Add("emit");
            }

            public void ExterminateCorpse(bool bloodBurst)
            {
                Exterminated = true;
                Burst = bloodBurst;
                Order.Add("exterminate");
            }
        }
    }
}
