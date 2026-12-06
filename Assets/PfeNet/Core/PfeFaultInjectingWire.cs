using System;
using System.Collections.Generic;
using System.Globalization;
using PFE.Sim.Replication;

namespace PFE.Net
{
    /// <summary>
    /// A simulated WAN in front of the real transport: fixed latency, random jitter, and packet loss
    /// on the kinds the protocol repairs at the app layer.
    ///
    /// <para><b>Why a wrapper and not FishNet's own simulator.</b> The question this answers is "does
    /// the session survive a WAN", and the answer must not depend on a package feature that only
    /// exists in one transport. Wrapping <see cref="ISimReplicationWire"/> puts the fault on the exact
    /// seam the protocol is written against, so what is being tested is the app-layer repair (journal
    /// repetition, the redundant command window, snapshot supersession) and not a middleware's
    /// retransmit timer. It also means the whole thing is plain C#: no socket, no <c>MonoBehaviour</c>,
    /// and a unit test can drive it with an explicit clock.</para>
    ///
    /// <para><b>Off means absent.</b> With latency, jitter and loss all zero there is nothing to
    /// simulate, so <see cref="Create"/> returns <c>null</c> and the session keeps using the real wire
    /// directly. A pass-through wrapper would still cost a virtual call and a branch per packet on
    /// every tick of every run, including the ones that are not testing a WAN at all.</para>
    ///
    /// <para><b>Loss is applied only to <see cref="PfeReplicationDeliveryRules.RidesUnreliable"/>.</b>
    /// A dropped join accept, baseline chunk, ack or room transition is not a slow network, it is a
    /// broken session — and it would fail the run with a verdict that blames the wrong layer. The drop
    /// also happens BEFORE the inner wire sees the envelope, so nothing downstream (including
    /// <c>wire/clean-decode</c>, which asserts that every frame the transport received decodes) can
    /// observe a truncated or malformed packet. This injects absence, never corruption.</para>
    /// </summary>
    public sealed class PfeFaultInjectingWire : ISimReplicationWire
    {
        // Outside the -pfe-net-* namespace on purpose: PfeNetCommandLine claims that whole prefix and
        // returns false for an argument it does not recognise, which silently disables the session.
        public const string LagArg = "-pfe-wire-lag-ms";
        public const string JitterArg = "-pfe-wire-jitter-ms";
        public const string LossArg = "-pfe-wire-loss-pct";

        /// <summary>Upper bound on a single simulated delay, so a typo cannot park the stream.</summary>
        private const float MaxDelayMs = 5000f;

        private readonly struct Queued
        {
            public readonly SimReplicationEnvelope Envelope;
            public readonly float DeliverAt;

            public Queued(SimReplicationEnvelope envelope, float deliverAt)
            {
                Envelope = envelope;
                DeliverAt = deliverAt;
            }
        }

        private readonly ISimReplicationWire _inner;
        private readonly List<Queued> _queue = new List<Queued>(64);

        // Seeded, never ambient: two runs with the same flags must drop the same packets in the same
        // order, or "the client stalled at 12 s" cannot be reproduced and a flaky WAN test becomes a
        // coin toss that everybody learns to re-run.
        private readonly Random _rng;
        private float _now;

        public PfeFaultInjectingWire(ISimReplicationWire inner, float lagMs, float jitterMs,
            float lossPct, int seed = 20261206)
        {
            if (inner == null) throw new ArgumentNullException(nameof(inner));

            _inner = inner;
            LagMs = Clamp(lagMs, 0f, MaxDelayMs);
            JitterMs = Clamp(jitterMs, 0f, MaxDelayMs);
            LossPct = Clamp(lossPct, 0f, 100f);
            _rng = new Random(seed);
        }

        public float LagMs { get; }
        public float JitterMs { get; }
        public float LossPct { get; }

        /// <summary>Envelopes the simulated network lost. Counted where the decision was made.</summary>
        public int DroppedCount { get; private set; }

        /// <summary>Envelopes that went into the delay queue rather than straight through.</summary>
        public int DelayedCount { get; private set; }

        /// <summary>Envelopes still waiting for their delivery time.</summary>
        public int QueuedCount => _queue.Count;

        /// <summary>True when any of the three faults is active.</summary>
        public bool IsActive => LagMs > 0f || JitterMs > 0f || LossPct > 0f;

        /// <summary>
        /// Builds the injector from the process command line, or returns <c>null</c> when no fault is
        /// requested. The caller installs the result only if it is non-null, which is how "off" stays
        /// free rather than merely cheap.
        /// </summary>
        public static PfeFaultInjectingWire Create(ISimReplicationWire inner, string[] args)
        {
            float lag, jitter, loss;
            if (!TryParse(args, out lag, out jitter, out loss)) return null;
            return new PfeFaultInjectingWire(inner, lag, jitter, loss);
        }

        /// <summary>
        /// Reads the three flags. Returns false — meaning "no fault" — when they are absent, unparsable
        /// or all zero. A malformed value is treated as absent rather than as a crash: this runs during
        /// a player's boot, and a typo in a harness flag must not take the session down with it.
        /// </summary>
        public static bool TryParse(string[] args, out float lagMs, out float jitterMs, out float lossPct)
        {
            lagMs = Read(args, LagArg);
            jitterMs = Read(args, JitterArg);
            lossPct = Read(args, LossArg);
            return lagMs > 0f || jitterMs > 0f || lossPct > 0f;
        }

        private static float Read(string[] args, string name)
        {
            if (args == null) return 0f;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.Ordinal)) continue;
                float value;
                // Invariant: the orchestrator writes "50" and the player parses it on a machine whose
                // locale may use a comma for the decimal separator.
                if (!float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture,
                        out value))
                {
                    return 0f;
                }
                return Clamp(value, 0f, MaxDelayMs);
            }
            return 0f;
        }

        public void Send(SimReplicationEnvelope envelope)
        {
            if (LossPct > 0f
                && PfeReplicationDeliveryRules.RidesUnreliable(envelope.Kind)
                && _rng.NextDouble() * 100.0 < LossPct)
            {
                DroppedCount++;
                return;
            }

            float delay = DelaySeconds();
            if (delay <= 0f)
            {
                _inner.Send(envelope);
                return;
            }

            // Copied, because a queued envelope outlives the call that produced it: the payload array
            // is shared by contract and an endpoint is free to reuse its buffer once Send returns. A
            // queue holding the reference would deliver whatever the buffer contains later, which is
            // a decode failure at the far end and a corruption this harness cannot distinguish from a
            // protocol bug.
            _queue.Add(new Queued(Clone(envelope), _now + delay));
            DelayedCount++;
        }

        /// <summary>
        /// Delivers everything whose time has come. Called from the session's <c>Update</c>, which is
        /// also what advances the clock the queue is measured against.
        /// </summary>
        public void Flush(float now)
        {
            _now = now;
            if (_queue.Count == 0) return;

            // Compacted in place rather than copied to a scratch list: this runs every frame, and a
            // per-frame allocation here would be indistinguishable from the FPS cost the whole
            // unreliable-channel split exists to remove.
            int write = 0;
            for (int i = 0; i < _queue.Count; i++)
            {
                Queued entry = _queue[i];
                if (entry.DeliverAt > now)
                {
                    _queue[write++] = entry;
                    continue;
                }
                _inner.Send(entry.Envelope);
            }

            if (write < _queue.Count) _queue.RemoveRange(write, _queue.Count - write);
        }

        /// <summary>
        /// The delay for one envelope, in seconds. Jitter is drawn fresh per envelope and is always
        /// added, never subtracted: a negative delay would deliver before the caller sent it.
        /// </summary>
        private float DelaySeconds()
        {
            float ms = LagMs;
            if (JitterMs > 0f) ms += (float)_rng.NextDouble() * JitterMs;
            return ms / 1000f;
        }

        private static SimReplicationEnvelope Clone(SimReplicationEnvelope envelope)
        {
            if (envelope.Payload != null) envelope.Payload = (byte[])envelope.Payload.Clone();
            return envelope;
        }

        private static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(value)) return min;
            if (value < min) return min;
            return value > max ? max : value;
        }
    }
}
