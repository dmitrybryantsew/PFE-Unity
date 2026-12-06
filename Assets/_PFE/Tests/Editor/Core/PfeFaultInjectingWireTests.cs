using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Net;
using PFE.Sim.Replication;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// The simulated WAN, executed for real. Behavioural: every assertion drives the shipping class and
    /// reads its answer.
    ///
    /// <para><b>Why this needs its own fixture.</b> A fault injector is the one piece of the harness
    /// whose bugs are invisible in a passing run: too much loss and the session fails for a reason
    /// nobody attributes to the injector, too little and "the client survived a WAN" is a claim about a
    /// LAN. Both read as a verdict about the game. So the queue, the clock and the drop rule are pinned
    /// here, where a failure names the injector.</para>
    /// </summary>
    [TestFixture]
    public class PfeFaultInjectingWireTests
    {
        /// <summary>Records what reached the transport, and nothing else.</summary>
        private sealed class RecordingWire : ISimReplicationWire
        {
            public readonly List<SimReplicationEnvelope> Sent = new List<SimReplicationEnvelope>();

            public void Send(SimReplicationEnvelope envelope)
            {
                Sent.Add(envelope);
            }
        }

        private static SimReplicationEnvelope Envelope(SimReplicationMessageKind kind,
            uint sequence = 1, byte[] payload = null)
        {
            return new SimReplicationEnvelope
            {
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = 0x1122334455667788UL,
                PeerId = 7,
                Kind = kind,
                Sequence = sequence,
                Payload = payload ?? new byte[] { 1, 2, 3 },
            };
        }

        // ── Off is absent ────────────────────────────────────────────────────────────

        [Test]
        public void ZeroFaults_IsAPassThroughAndIsNotInstalledAtAll()
        {
            var inner = new RecordingWire();
            Assert.IsNull(PfeFaultInjectingWire.Create(inner, new[] { "-pfe-wire-lag-ms", "0" }),
                "A run with no fault requested must not get an injector: the session keeps the real " +
                "wire, so the pass-through costs nothing on every tick of every other run.");

            var wire = new PfeFaultInjectingWire(inner, 0f, 0f, 0f);
            Assert.IsFalse(wire.IsActive, "Three zeroes is not an active fault.");

            wire.Send(Envelope(SimReplicationMessageKind.Snapshot));
            wire.Send(Envelope(SimReplicationMessageKind.JoinAccept));

            Assert.AreEqual(2, inner.Sent.Count,
                "With no latency there is nothing to hold: both envelopes must reach the transport " +
                "inside the Send call, not on a later Flush that a caller might never pump.");
            Assert.AreEqual(0, wire.QueuedCount);
            Assert.AreEqual(0, wire.DelayedCount);
            Assert.AreEqual(0, wire.DroppedCount);
        }

        // ── Latency ──────────────────────────────────────────────────────────────────

        [Test]
        public void Latency_HoldsTheEnvelopeUntilItsDeliveryTime()
        {
            var inner = new RecordingWire();
            var wire = new PfeFaultInjectingWire(inner, 50f, 0f, 0f);

            wire.Send(Envelope(SimReplicationMessageKind.Snapshot));
            Assert.AreEqual(0, inner.Sent.Count, "A 50 ms envelope must not arrive inside Send.");
            Assert.AreEqual(1, wire.QueuedCount);

            wire.Flush(0.010f);
            Assert.AreEqual(0, inner.Sent.Count,
                "10 ms is not 50 ms. A queue that delivered on the first flush would make the " +
                "latency flag a no-op that still reports itself as active.");

            wire.Flush(0.049f);
            Assert.AreEqual(0, inner.Sent.Count, "49 ms is still short of the deadline.");

            wire.Flush(0.050f);
            Assert.AreEqual(1, inner.Sent.Count,
                "At exactly the delivery time the envelope must be delivered: the comparison is " +
                "inclusive, or a fixed-latency run becomes a variable one.");
            Assert.AreEqual(0, wire.QueuedCount, "Delivered envelopes must leave the queue.");
            Assert.AreEqual(1, wire.DelayedCount);
        }

        [Test]
        public void Latency_DeliversInSendOrderAmongTheDue()
        {
            var inner = new RecordingWire();
            var wire = new PfeFaultInjectingWire(inner, 20f, 0f, 0f);

            wire.Send(Envelope(SimReplicationMessageKind.Snapshot, 1));
            wire.Send(Envelope(SimReplicationMessageKind.PlayerCommandBatch, 2));
            wire.Flush(0.020f);

            Assert.AreEqual(2, inner.Sent.Count);
            Assert.AreEqual(1u, inner.Sent[0].Sequence, "First in must be first out at equal delay.");
            Assert.AreEqual(2u, inner.Sent[1].Sequence);
        }

        [Test]
        public void Latency_CopiesThePayloadTheSenderHandedOver()
        {
            var inner = new RecordingWire();
            var wire = new PfeFaultInjectingWire(inner, 100f, 0f, 0f);

            byte[] buffer = { 9, 9, 9 };
            wire.Send(Envelope(SimReplicationMessageKind.Snapshot, 1, buffer));

            // The contract says the payload array is shared and an endpoint may reuse its buffer once
            // Send returns. A queue holding the reference would deliver whatever the buffer holds
            // later - which the far end reads as corruption, not as loss.
            buffer[0] = 0xEE;

            wire.Flush(0.100f);
            Assert.AreEqual(1, inner.Sent.Count);
            Assert.AreEqual(9, inner.Sent[0].Payload[0],
                "The queued envelope must own its bytes; otherwise a reused send buffer rewrites a " +
                "packet that has not been sent yet.");
        }

        // ── Jitter ───────────────────────────────────────────────────────────────────

        [Test]
        public void Jitter_IsSeededSoARunCanBeReplayed()
        {
            var first = new List<float>();
            var second = new List<float>();

            foreach (List<float> delays in new[] { first, second })
            {
                var inner = new RecordingWire();
                var wire = new PfeFaultInjectingWire(inner, 0f, 40f, 0f, seed: 1234);
                for (int i = 0; i < 16; i++)
                {
                    wire.Send(Envelope(SimReplicationMessageKind.Snapshot, (uint)i));
                    delays.Add(0f);
                }
                // One flush per 1 ms step: the step that releases an envelope IS its delay, so the
                // delays are recovered without exposing the queue's internals. Every envelope released
                // by the same flush shares that step, which is why the loop below stamps all of them
                // rather than only the last.
                for (int step = 1; step <= 40; step++)
                {
                    int before = inner.Sent.Count;
                    wire.Flush(step / 1000f);
                    for (int k = before; k < inner.Sent.Count; k++) delays[k] = step;
                }
                Assert.AreEqual(16, inner.Sent.Count, "Every jittered envelope must eventually arrive.");
            }

            CollectionAssert.AreEqual(first, second,
                "Two injectors built with the same seed must produce the same delays, or a flaky WAN " +
                "run cannot be reproduced and every failure becomes 'run it again'.");
            Assert.IsTrue(first.Exists(d => d > 0f), "Jitter must actually delay something.");
        }

        // ── Loss ─────────────────────────────────────────────────────────────────────

        [Test]
        public void Loss_DropsOnlyTheKindsTheProtocolRepairs()
        {
            foreach (SimReplicationMessageKind kind in Enum.GetValues(typeof(SimReplicationMessageKind)))
            {
                var inner = new RecordingWire();
                var wire = new PfeFaultInjectingWire(inner, 0f, 0f, 100f);

                wire.Send(Envelope(kind, 1, new byte[] { 4, 5, 6 }));

                bool lossy = PfeReplicationDeliveryRules.RidesUnreliable(kind);
                Assert.AreEqual(lossy ? 0 : 1, inner.Sent.Count,
                    "With 100% loss, " + kind + " must " + (lossy ? "not " : "") +
                    "reach the transport. Dropping a must-arrive kind does not simulate a slow " +
                    "network, it breaks the session and blames the wrong layer.");
                Assert.AreEqual(lossy ? 1 : 0, wire.DroppedCount);
            }
        }

        [Test]
        public void Loss_NeverTouchesTheHandshakeBaselineOrRoomTransition()
        {
            // Named individually as well as covered by the sweep above: these three are the ones whose
            // loss turns a WAN run into an unjoinable session, and a future edit that widened the
            // unreliable set would be a one-word change nobody would notice in a diff.
            foreach (SimReplicationMessageKind kind in new[]
                     {
                         SimReplicationMessageKind.JoinAccept,
                         SimReplicationMessageKind.BaselineChunk,
                         SimReplicationMessageKind.PeerRoomTransition,
                     })
            {
                Assert.IsFalse(PfeReplicationDeliveryRules.RidesUnreliable(kind),
                    kind + " must ride the reliable channel: it is one-shot and must arrive.");

                var inner = new RecordingWire();
                var wire = new PfeFaultInjectingWire(inner, 0f, 0f, 100f);
                wire.Send(Envelope(kind));
                Assert.AreEqual(1, inner.Sent.Count, kind + " was dropped by the simulated network.");
            }
        }

        [Test]
        public void Loss_IsAbsentWhenTheFlagIsZero()
        {
            var inner = new RecordingWire();
            var wire = new PfeFaultInjectingWire(inner, 0f, 0f, 0f);

            for (int i = 0; i < 500; i++) wire.Send(Envelope(SimReplicationMessageKind.Snapshot, (uint)i));

            Assert.AreEqual(0, wire.DroppedCount,
                "A zero loss percentage must not drop anything - not even the kind that is allowed " +
                "to be dropped.");
            Assert.AreEqual(500, inner.Sent.Count);
        }

        // ── Flags ────────────────────────────────────────────────────────────────────

        [Test]
        public void Flags_AreReadFromOutsideThePfeNetNamespace()
        {
            float lag, jitter, loss;

            Assert.IsFalse(PfeFaultInjectingWire.TryParse(new string[0], out lag, out jitter, out loss),
                "No flags means no fault.");

            Assert.IsTrue(PfeFaultInjectingWire.TryParse(
                new[] { "-pfe-wire-lag-ms", "80", "-pfe-wire-jitter-ms", "20", "-pfe-wire-loss-pct", "5" },
                out lag, out jitter, out loss));
            Assert.AreEqual(80f, lag);
            Assert.AreEqual(20f, jitter);
            Assert.AreEqual(5f, loss);

            // The whole -pfe-net-* prefix belongs to PfeNetCommandLine, which returns false for an
            // argument it does not recognise and thereby disables the session. The injector's flags
            // must stay out of that namespace, and this is the assertion that notices a rename.
            Assert.IsFalse(PfeFaultInjectingWire.LagArg.StartsWith("-pfe-net-", StringComparison.Ordinal));
            Assert.IsFalse(PfeFaultInjectingWire.JitterArg.StartsWith("-pfe-net-", StringComparison.Ordinal));
            Assert.IsFalse(PfeFaultInjectingWire.LossArg.StartsWith("-pfe-net-", StringComparison.Ordinal));
        }

        [Test]
        public void Flags_TreatGarbageAsAbsentRatherThanCrashing()
        {
            float lag, jitter, loss;

            Assert.IsFalse(PfeFaultInjectingWire.TryParse(
                    new[] { "-pfe-wire-lag-ms", "eighty" }, out lag, out jitter, out loss),
                "An unparsable value must read as zero: this runs during a player's boot and a typo " +
                "in a harness flag must not take the session down.");
            Assert.AreEqual(0f, lag);

            // Negative values are clamped, not subtracted: a negative delay would deliver an envelope
            // before the caller sent it, which is not a network behaviour any run is testing.
            Assert.IsTrue(PfeFaultInjectingWire.TryParse(
                new[] { "-pfe-wire-lag-ms", "-50", "-pfe-wire-loss-pct", "1" }, out lag, out jitter, out loss));
            Assert.AreEqual(0f, lag);
            Assert.AreEqual(1f, loss);
        }
    }
}
