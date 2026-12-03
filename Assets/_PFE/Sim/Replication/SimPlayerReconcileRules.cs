using System;

namespace PFE.Sim.Replication
{
    /// <summary>What a client should do with its own player's position after the host's copy of it
    /// arrived in a snapshot.</summary>
    public enum SimReconcileAction
    {
        /// <summary>Nothing to do: the two copies already agree, or the wire record is unusable.</summary>
        None = 0,

        /// <summary>Move a fraction of the way toward host truth. Ordinary drift.</summary>
        Smooth = 1,

        /// <summary>Write host truth outright. The copies disagree by more than a room's worth of
        /// movement — a room transition, a respawn, a teleport.</summary>
        Snap = 2,

        /// <summary>Refuse the record: a non-finite coordinate would poison the transform silently.</summary>
        Ignore = 3,
    }

    /// <summary>The decision and the position it implies, in room-local pixels.</summary>
    public readonly struct SimReconcileCorrection
    {
        public SimReconcileCorrection(SimReconcileAction action, float px, float py, float errorPixels)
        {
            Action = action;
            Px = px;
            Py = py;
            ErrorPixels = errorPixels;
        }

        public SimReconcileAction Action { get; }

        /// <summary>Position to write, in the same space as the inputs. For
        /// <see cref="SimReconcileAction.None"/> and <see cref="SimReconcileAction.Ignore"/> this
        /// echoes the local position, so a caller may write it unconditionally.</summary>
        public float Px { get; }
        public float Py { get; }

        /// <summary>Distance between the two copies, in pixels.</summary>
        public float ErrorPixels { get; }
    }

    /// <summary>
    /// The client's half of host-authoritative movement, as pure arithmetic.
    ///
    /// <para><b>What problem this solves, stated honestly.</b> A client drives its own player
    /// locally so input has no round-trip latency, and the host simulates the same body from the
    /// commands the client sends. Those are two copies of one entity, and without a correction step
    /// they diverge permanently: the other player shoots at the host's copy, so "I was behind the
    /// wall on my screen" is true on one machine and false on the other. This class is the
    /// correction step. It is <b>not</b> rollback re-simulation: it does not rewind and replay
    /// inputs, it moves the local body toward host truth with an error budget.</para>
    ///
    /// <para><b>Why exponential smoothing and not a hard snap every snapshot.</b> Snapping writes a
    /// visible teleport on every packet whose timing differs by one tick — at 15–30 snapshots per
    /// second that is a stutter, not a correction. Smoothing removes a fixed fraction of the error
    /// per tick, which converges in a few ticks and is imperceptible while the error is small. The
    /// fraction is derived from a time constant rather than a per-tick constant so the behaviour
    /// does not change when the snapshot cadence does — the same trap <c>SimLoop</c> documents for
    /// the tick-rate measurement.</para>
    ///
    /// <para><b>Why a dead zone.</b> Below half a pixel the two copies are the same position as far
    /// as the renderer is concerned. Correcting inside it would keep the motor permanently busy
    /// with sub-pixel writes and would make <c>Transform.hasChanged</c> true every frame — a real
    /// cost on a scene with hundreds of transforms.</para>
    ///
    /// <para><b>Why a snap threshold.</b> A room transition moves the body by hundreds of pixels
    /// between two snapshots. Smoothing across that smears the player through walls; the honest
    /// answer is to accept the host's position outright. The threshold is deliberately far above
    /// any speed a body can reach in one snapshot (a 400 px/s sprint covers ~27 px at 15 Hz), so it
    /// only ever fires on a discontinuity.</para>
    /// </summary>
    public static class SimPlayerReconcileRules
    {
        /// <summary>Errors at or below this many pixels are ignored. Half a pixel is the smallest
        /// displacement a sprite can show.</summary>
        public const float DeadZonePixels = 0.5f;

        /// <summary>Errors above this many pixels are a discontinuity, not drift. 96 px is roughly
        /// two tiles — comfortably beyond one snapshot of ordinary movement at any supported speed,
        /// and far below the smallest room dimension.</summary>
        public const float SnapDistancePixels = 96f;

        /// <summary>Time constant of the smoothing. 0.1 s converges in about three ticks at 30 Hz
        /// while staying under the perceptual threshold for a moving avatar.</summary>
        public const float SmoothingTauSeconds = 0.1f;

        /// <summary>
        /// Fraction of the current error to remove this tick, for a tick of
        /// <paramref name="deltaSeconds"/>. Standard first-order lag: <c>1 - e^(-dt/tau)</c>.
        ///
        /// <para>Clamped to <c>[0,1]</c>. A zero or negative <paramref name="deltaSeconds"/> (a
        /// paused frame, a fixture) yields 0 rather than a negative fraction, and a huge one yields
        /// 1 — a snap — rather than overshooting past host truth.</para>
        /// </summary>
        public static float FractionFor(float deltaSeconds, float tauSeconds = SmoothingTauSeconds)
        {
            if (tauSeconds <= 0f) return 1f;
            if (deltaSeconds <= 0f) return 0f;
            float fraction = 1f - (float)Math.Exp(-deltaSeconds / tauSeconds);
            if (fraction < 0f) return 0f;
            if (fraction > 1f) return 1f;
            return fraction;
        }

        /// <summary>
        /// Decide what to do with one authoritative sample. All coordinates are room-local pixels —
        /// the space <c>SimUnitState.Px/Py</c> and <c>UnitInstance.position</c> both use — so the
        /// caller converts once, at the boundary, and this method never sees a Unity type.
        /// </summary>
        /// <param name="localPx">This machine's predicted position.</param>
        /// <param name="localPy">This machine's predicted position.</param>
        /// <param name="hostPx">The host's position for the same body, from the snapshot.</param>
        /// <param name="hostPy">The host's position for the same body, from the snapshot.</param>
        /// <param name="fraction">Per-tick correction fraction, from <see cref="FractionFor"/>.</param>
        public static SimReconcileCorrection Evaluate(
            float localPx, float localPy, float hostPx, float hostPy, float fraction)
        {
            // A NaN or an infinity in either copy is not a small error — it is a value that would
            // make transform.localPosition NaN and delete the avatar with no exception. Refuse.
            if (!IsFinite(localPx) || !IsFinite(localPy) || !IsFinite(hostPx) || !IsFinite(hostPy))
            {
                return new SimReconcileCorrection(SimReconcileAction.Ignore, localPx, localPy, 0f);
            }

            float dx = hostPx - localPx;
            float dy = hostPy - localPy;
            float errorSq = dx * dx + dy * dy;

            if (errorSq > SnapDistancePixels * SnapDistancePixels)
            {
                return new SimReconcileCorrection(
                    SimReconcileAction.Snap, hostPx, hostPy, (float)Math.Sqrt(errorSq));
            }

            if (errorSq <= DeadZonePixels * DeadZonePixels)
            {
                return new SimReconcileCorrection(SimReconcileAction.None, localPx, localPy, 0f);
            }

            if (fraction <= 0f)
            {
                return new SimReconcileCorrection(
                    SimReconcileAction.None, localPx, localPy, (float)Math.Sqrt(errorSq));
            }

            if (fraction > 1f) fraction = 1f;
            return new SimReconcileCorrection(
                SimReconcileAction.Smooth,
                localPx + dx * fraction,
                localPy + dy * fraction,
                (float)Math.Sqrt(errorSq));
        }

        /// <summary>
        /// Whether a replicated record may correct the local body at all. A body that is dead on
        /// the host must not be dragged to its last living position, and a record from a previous
        /// spawn of the same id (a different generation) is a different entity that happens to have
        /// the same hash.
        /// </summary>
        public static bool CanCorrect(bool hostRecordIsDead, int recordGeneration, int localGeneration)
        {
            if (hostRecordIsDead) return false;
            return recordGeneration == localGeneration;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        /// <summary>
        /// Evaluate reconciliation by comparing host truth for <paramref name="historicalPx"/>/<paramref name="historicalPy"/>
        /// (the client's recorded predicted position at the host's <c>AckedCommandTick</c>), then applying
        /// the resulting correction delta onto the client's <b>current</b> predicted position
        /// (<paramref name="currentPx"/>/<paramref name="currentPy"/>).
        ///
        /// <para>This eliminates RTT rubberbanding: when the client is moving smoothly at 100 ms ping,
        /// the historical position matches the host's position at that same tick (error ≈ 0), so no
        /// backward drag is applied. When a real divergence occurs (missed jump, knockback, wall clip),
        /// only the true divergence delta is blended or snapped onto the current position.</para>
        /// </summary>
        public static SimReconcileCorrection EvaluateHistorical(
            float currentPx, float currentPy,
            float historicalPx, float historicalPy,
            float hostPx, float hostPy,
            float fraction,
            out float appliedDeltaX, out float appliedDeltaY)
        {
            appliedDeltaX = 0f;
            appliedDeltaY = 0f;

            if (!IsFinite(currentPx) || !IsFinite(currentPy)
                || !IsFinite(historicalPx) || !IsFinite(historicalPy)
                || !IsFinite(hostPx) || !IsFinite(hostPy))
            {
                return new SimReconcileCorrection(SimReconcileAction.Ignore, currentPx, currentPy, 0f);
            }

            float errX = hostPx - historicalPx;
            float errY = hostPy - historicalPy;
            float errSq = errX * errX + errY * errY;

            if (errSq > SnapDistancePixels * SnapDistancePixels)
            {
                appliedDeltaX = errX;
                appliedDeltaY = errY;
                return new SimReconcileCorrection(
                    SimReconcileAction.Snap,
                    currentPx + errX,
                    currentPy + errY,
                    (float)Math.Sqrt(errSq));
            }

            if (errSq <= DeadZonePixels * DeadZonePixels)
            {
                return new SimReconcileCorrection(SimReconcileAction.None, currentPx, currentPy, 0f);
            }

            if (fraction <= 0f)
            {
                return new SimReconcileCorrection(
                    SimReconcileAction.None, currentPx, currentPy, (float)Math.Sqrt(errSq));
            }

            if (fraction > 1f) fraction = 1f;
            appliedDeltaX = errX * fraction;
            appliedDeltaY = errY * fraction;
            return new SimReconcileCorrection(
                SimReconcileAction.Smooth,
                currentPx + appliedDeltaX,
                currentPy + appliedDeltaY,
                (float)Math.Sqrt(errSq));
        }
    }

    /// <summary>
    /// Bounded ring buffer of recent client-predicted positions keyed by command tick and room hash.
    /// Pure C# (no UnityEngine) so tick-aligned WAN reconciliation is directly testable offline.
    /// </summary>
    public sealed class SimPredictionHistory
    {
        public const int DefaultCapacity = 64;

        private struct Sample
        {
            public long TickIndex;
            public ulong RoomHash;
            public float Px;
            public float Py;
            public bool Valid;
        }

        private readonly Sample[] _samples;
        private int _writeIndex;

        public SimPredictionHistory(int capacity = DefaultCapacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _samples = new Sample[capacity];
        }

        public int Capacity => _samples.Length;

        public void Record(long tickIndex, ulong roomHash, float px, float py)
        {
            if (tickIndex <= 0 || roomHash == 0UL) return;
            _samples[_writeIndex] = new Sample
            {
                TickIndex = tickIndex,
                RoomHash = roomHash,
                Px = px,
                Py = py,
                Valid = true,
            };
            _writeIndex = (_writeIndex + 1) % _samples.Length;
        }

        public bool TryGet(long tickIndex, ulong roomHash, out float px, out float py)
        {
            px = 0f;
            py = 0f;
            if (tickIndex <= 0 || roomHash == 0UL) return false;

            for (int i = 0; i < _samples.Length; i++)
            {
                if (_samples[i].Valid
                    && _samples[i].TickIndex == tickIndex
                    && _samples[i].RoomHash == roomHash)
                {
                    px = _samples[i].Px;
                    py = _samples[i].Py;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Shift all recorded entries at or after <paramref name="fromTick"/> in
        /// <paramref name="roomHash"/> by <paramref name="dx"/>/<paramref name="dy"/> after a
        /// correction has been applied, so subsequent snapshots for later ticks do not re-apply
        /// the same error.
        /// </summary>
        public void ApplyDeltaFrom(long fromTick, ulong roomHash, float dx, float dy)
        {
            if (roomHash == 0UL || (dx == 0f && dy == 0f)) return;
            for (int i = 0; i < _samples.Length; i++)
            {
                if (_samples[i].Valid
                    && _samples[i].RoomHash == roomHash
                    && _samples[i].TickIndex >= fromTick)
                {
                    _samples[i].Px += dx;
                    _samples[i].Py += dy;
                }
            }
        }

        public void Clear()
        {
            Array.Clear(_samples, 0, _samples.Length);
            _writeIndex = 0;
        }
    }
}
