using PFE.Character;
using PFE.Core;
using PFE.Entities.Player;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Map;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The two client-side corrections that keep a locally-predicted player honest: the positional
    /// reconciliation against the host's copy, and the adaptive interpolation window every remote
    /// body eases inside.
    ///
    /// <para><b>Extracted from <see cref="PfeReplicationSession"/> verbatim.</b> Both are decisions
    /// taken per snapshot and per arrival, and both were buried in the middle of the session's
    /// broadcast handling. The state they read and the counters they move stay on the session: the
    /// panel prints them, and moving the numbers would have been a rename, not an extraction.</para>
    /// </summary>
    internal sealed class PfeLocalPlayerReconciler
    {
        private readonly PfeReplicationSession _session;

        internal PfeLocalPlayerReconciler(PfeReplicationSession session)
        {
            _session = session;
        }

        /// <summary>
        /// Client only: correct the local player against the host's copy of it, and mirror its health.
        ///
        /// <para><b>Why this exists.</b> A client drives its own player locally so input has no
        /// round-trip latency, and the host simulates the same body from the commands it receives.
        /// Those are two copies of one entity. Without a correction step they drift apart
        /// permanently, and the other player shoots at the host's copy — so "I was behind the wall on
        /// my screen" is true on one machine and false on the other. This is the correction step:
        /// <c>SimPlayerReconcileRules</c> decides how hard, this method applies it.</para>
        ///
        /// <para><b>Why the record has to come from the local room.</b> <c>SimUnitState.Px/Py</c> are
        /// positions in the space the projector read them from, and a record from another room is a
        /// different coordinate frame. Applying one would move the player to a plausible-looking but
        /// wrong place, which is worse than not correcting at all.</para>
        ///
        /// <para><b>Why health is mirrored and position is not.</b> Health has no client prediction
        /// worth keeping: the host owns every damage event, and a client that predicted its own death
        /// would either die early or survive a killing blow. Position is the opposite — the whole
        /// point of local prediction is that the local answer is the responsive one, so it is
        /// corrected with an error budget rather than replaced.</para>
        /// </summary>
        internal void Reconcile(in SimSnapshot snapshot)
        {
            if (_session._config == null || _session._config.IsHost || _session._client == null || !_session._client.IsJoined) return;
            if (snapshot.Rooms == null || snapshot.Rooms.Length == 0) return;

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null) return;

            ulong playerHash = PfeRemoteBodyRules.LocalPlayerHash(_session._localSlot);
            ulong localRoomHash = _session.CurrentRoomHash();
            if (playerHash == 0UL || localRoomHash == 0UL) return;

            SimUnitState record = default;
            bool found = false;
            for (int r = 0; r < snapshot.Rooms.Length && !found; r++)
            {
                if (snapshot.Rooms[r].RoomHash != localRoomHash) continue;
                SimUnitState[] units = snapshot.Rooms[r].Units;
                if (units == null) break;

                for (int u = 0; u < units.Length; u++)
                {
                    if (units[u].EntityHash != playerHash) continue;
                    record = units[u];
                    found = true;
                    break;
                }
            }

            if (!found) return;

            // Always mirror vitals, even for a dead record: returning before this froze a downed
            // client at IsDown=true / HP=1 forever once the host resolved the death.
            player.ApplyMirroredVitals(record);

            if (!SimPlayerReconcileRules.CanCorrect(
                    record.IsDead, record.Generation, player.UnitState.Generation))
            {
                return;
            }

            // The same space the producer reads (UnitController.SyncUnitRecordForProjection:
            // localPosition -> UnityToPixel), so a round trip through this method is an identity when
            // the two copies already agree.
            Vector2 localPixels = WorldCoordinates.UnityToPixel(player.transform.localPosition);
            float dt = _session._loop != null && _session._loop.Clock != null ? _session._loop.Clock.SimDt : 1f / 30f;
            float fraction = SimPlayerReconcileRules.FractionFor(dt);

            // Tick-aligned WAN reconciliation: when the host reports AckedCommandTick and we have
            // our recorded prediction at that tick, compare host truth against our historical
            // position rather than our RTT-advanced current position, eliminating rubberbanding.
            SimReconcileCorrection correction;
            float appliedDx = 0f;
            float appliedDy = 0f;
            bool usedHistory = false;
            float histPx, histPy;
            if (snapshot.AckedCommandTick > 0
                && _session._predictionHistory.TryGet(snapshot.AckedCommandTick, localRoomHash, out histPx, out histPy))
            {
                usedHistory = true;
                correction = SimPlayerReconcileRules.EvaluateHistorical(
                    localPixels.x, localPixels.y, histPx, histPy, record.Px, record.Py, fraction,
                    out appliedDx, out appliedDy);
            }
            else
            {
                correction = SimPlayerReconcileRules.Evaluate(
                    localPixels.x, localPixels.y, record.Px, record.Py, fraction);
            }

            _session._reconcileSamples++;
            _session._reconcileErrorPixels = correction.ErrorPixels;

            switch (correction.Action)
            {
                case SimReconcileAction.Ignore:
                    _session._reconcileIgnored++;
                    return;
                case SimReconcileAction.None:
                    return;
                case SimReconcileAction.Snap:
                    _session._reconcileSnaps++;
                    break;
                default:
                    _session._reconcileSmooth++;
                    break;
            }

            // Write through IMovementMotor (TilePhysicsController) so authoritative MotorData.Px/Py
            // moves with the transform instead of slamming the avatar back on the next 30 Hz SimTick.
            Vector3 correctedLocal = WorldCoordinates.PixelToUnity(new Vector2(correction.Px, correction.Py));
            Vector3 correctedWorld = player.transform.parent != null
                ? player.transform.parent.TransformPoint(correctedLocal)
                : correctedLocal;

            IMovementMotor motor = player.GetComponent<IMovementMotor>();
            if (motor != null)
            {
                motor.SetUnityPosition(correctedWorld);
            }
            else
            {
                player.transform.localPosition = correctedLocal;
            }

            if (usedHistory)
            {
                _session._predictionHistory.ApplyDeltaFrom(snapshot.AckedCommandTick, localRoomHash, appliedDx, appliedDy);
            }
        }

        internal void UpdateAdaptiveInterpolation()
        {
            float now = Time.unscaledTime;
            if (_session._lastSnapshotArrivalTime > 0f)
            {
                float dt = now - _session._lastSnapshotArrivalTime;
                if (dt > 0.001f && dt < 0.5f)
                {
                    if (_session._emaSnapshotInterval <= 0f)
                    {
                        _session._emaSnapshotInterval = dt;
                    }
                    else
                    {
                        float diff = Mathf.Abs(dt - _session._emaSnapshotInterval);
                        _session._emaSnapshotInterval = Mathf.Lerp(_session._emaSnapshotInterval, dt, 0.1f);
                        _session._emaSnapshotJitter = Mathf.Lerp(_session._emaSnapshotJitter, diff, 0.15f);
                    }

                    PfeRemoteInterpolationRules.Configure(
                        PfeRemoteInterpolationRules.ComputeAdaptiveWindow(
                            _session._emaSnapshotInterval, _session._emaSnapshotJitter, _session._baseInterpolationWindow));
                }
            }
            _session._lastSnapshotArrivalTime = now;
        }
    }
}
