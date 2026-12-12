using System;
using System.Collections.Generic;
using System.Globalization;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Managing.Object;
using FishNet.Transporting;
using PFE.Character;
using PFE.Character.Animation;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Scripting;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Streaming;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Replication;
using PFE.UI.HUD;
using UnityEngine;
using VContainer;
// Unity 6000 declares its own UnityEngine.EntityId; the Sim one is the identity on the wire.
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Net
{
    /// <summary>
    /// The owner play-test panel: the rows published to the debug overlay's Net tab, and the optional
    /// floating box.
    ///
    /// <para><b>Extracted from <see cref="PfeReplicationSession"/> verbatim.</b> Nothing here decides
    /// anything — it reads counters the session already keeps and formats them. It is the one part of
    /// the session that exists purely to be looked at, which is why it was the first block to leave:
    /// 386 lines of string concatenation were making every review of the session's actual lifecycle
    /// code start in the middle of a debug panel.</para>
    ///
    /// <para><b>Why it reads the session's fields instead of a snapshot.</b> A snapshot type would
    /// have been a redesign, not an extraction, and the panel's whole value is that it prints the
    /// live counter rather than a copy of it. The fields are <c>internal</c> for exactly this reason
    /// and for no other caller.</para>
    /// </summary>
    internal sealed class PfeNetDebugOverlayRenderer
    {
        private readonly PfeReplicationSession _session;

        private readonly List<string> _lines = new List<string>(40);

        private float _nextRebuild;

        /// <summary>The height of the floating box, in pixels, for the rows currently published.
        /// Computed with the rows, not with the drawing: it is derived from the live body count, so
        /// computing it at rebuild cadence means the box can never be sized for rows it is not
        /// showing.</summary>
        private float _height;

        /// <summary>How often the panel's text is rebuilt. Reading a counter at 4 Hz is generous;
        /// at 60 Hz it was the only thing the panel did.</summary>
        private const float RebuildSeconds = 0.25f;

        internal PfeNetDebugOverlayRenderer(PfeReplicationSession session)
        {
            _session = session;
        }


        // ── Owner play-test panel ────────────────────────────────────────────────────────

        /// <summary>
        /// Publish the panel's rows, and draw the floating box only if the debug overlay's Net tab
        /// has asked for it.
        ///
        /// <para><b>Why the rows are rebuilt on a timer rather than per pass.</b> IMGUI runs
        /// <c>OnGUI</c> at least twice per frame — once for Layout, once for Repaint — and the panel
        /// is ~40 rows of concatenated counters. Rebuilding that text on every pass allocated a few
        /// thousand strings a second for a panel nobody reads at 60 Hz, so the text is rebuilt at
        /// <see cref="RebuildSeconds"/> and handed to the tab from the cache in between. The
        /// strings are the only cached state: every value is re-read on each rebuild, so a counter
        /// that moves still shows up within a quarter second.</para>
        /// </summary>
        internal void OnGUI()
        {
            if (_session._config == null || _session._config.Role == PfeNetRole.Off) return;

            // Rows are pumped here AND from Update, because OnGUI does not run under
            // -nographics. A headless player that only pumped here would publish nothing, and
            // every netcheck phase would time out against a perfectly healthy session.
            PumpOverlayRows();

            // The box is opt-in from the Net tab. Without it, nothing is drawn here at all — the
            // tab is the surface, and a permanent box in the corner of a play-test is noise that
            // also hides whatever is under it.
            if (!PFE.Core.Scripting.NetReplicationDebugPanel.DrawOverlay) return;

            GUI.Box(new Rect(8f, 8f, 460f, _height), GUIContent.none);
            GUILayout.BeginArea(new Rect(18f, 14f, 440f, _height - 14f));
            for (int i = 0; i < _lines.Count; i++) GUILayout.Label(_lines[i]);
            GUILayout.EndArea();
        }

        /// <summary>
        /// Rebuild the rows published to the Net tab, if the rebuild interval has elapsed.
        ///
        /// <para><b>Called from both <c>Update</c> and <c>OnGUI</c>, and that is the fix for a
        /// real fault.</b> The rebuild used to live inside <c>OnGUI</c>, which Unity does not
        /// call under <c>-batchmode -nographics</c> - so a headless player published zero rows,
        /// and every harness phase that waits on a readback timed out against a session that was
        /// working. <c>Update</c> runs in both modes; the rebuild timer makes the second caller
        /// free rather than double work.</para>
        /// </summary>
        internal void PumpOverlayRows()
        {
            if (_session._config == null || _session._config.Role == PfeNetRole.Off) return;

            float now = Time.unscaledTime;
            if (now < _nextRebuild) return;

            _nextRebuild = now + RebuildSeconds;
            _lines.Clear();

            // Summary rows + three world-contract rows + three projection rows + two transition
            // rows + one projectile row + one row per live body. A fixed box would clip the last
            // body exactly when there are several peers. The simulated-WAN row only exists when a
            // fault was requested, so it gets its own 18 px rather than making every run's panel a
            // line taller than its content.
            _height = 286f + 54f + 54f + 60f + 36f + 18f + 36f + 18f + 54f
                + (_session._wireFault != null ? 18f : 0f)
                + _session._bodies.Count * 18f;
            _lines.Add("<b>PFE replication</b>  ·  protocol v" +
                SimReplicationProtocolRules.CurrentProtocolVersion);
            _lines.Add(_session._config.IsHost
                ? "HOST  port " + _session._config.Port + "  ·  start=" + _session._started
                : "CLIENT " + _session._config.Address + ":" + _session._config.Port + "  ·  start=" + _session._started);
            _lines.Add("initialized=" + _session._initialized + "  transport=" + _session._transportStarted +
                "  ticks=" + _session._tickCount + "  deadScope=" + _session._staleScopeFrames);
            _lines.Add("source=" + _session._launchSource + "  menuPending=" +
                (PfeNetLaunchData.HasPending ? "yes" : "no"));
            // Which of the four room lookups is live on THIS machine. "room=none source=none" is
            // the single line that would have made both failed play-tests diagnosable in one glance.
            _lines.Add("room=" + _session._lastRoomId + "  source=" + _session._lastRoomSource);
            // The F-12 readbacks: a wire that is green while projUnits=0 or localProj=0 is exactly
            // the boot-room / identity failure that three play-tests could not localise from the
            // transport counters alone.
            _lines.Add("localPlayer=" + _session._localSlot + "  stamps=" + _session._identityStamps +
                "  rebinds=" + _session._roomRebinds + "  bootAct=" + _session._bootRoomActivations);
            _lines.Add("projUnits=" + (_session._projector != null ? _session._projector.ProjectedUnitCount : 0) +
                "  projPlayers=" + (_session._projector != null ? _session._projector.ProjectedPlayerUnitCount : 0) +
                "  localProj=" + _session._projectedLocalPlayers + "  roomSkip=" + _session._skippedForeignRooms +
                "  projRemoved=" + (_session._projector != null ? _session._projector.RemovedUnitCount : 0));
            // Zero in every projection counter is not a diagnosis. These six readbacks separate
            // "producer never ticked", "producer cached a null streaming manager", "no active room",
            // "no unit carried an id" and "units could not be attributed to a room".
            _lines.Add("projTick=" + (_session._projector != null ? _session._projector.ProjectionCount : 0) +
                // The consumer gate, in two numbers. The projector does NO work until a consumer
                // attaches (a single-player session reads nothing it builds), so a host session
                // showing `attach=no` — or `projTick` frozen while `idle` climbs — is the wiring
                // defect that would otherwise read as "nothing replicates" with no explanation.
                "  attach=" + (_session._projector != null && _session._projector.ConsumerAttached ? "yes" : "no") +
                "  idle=" + (_session._projector != null ? _session._projector.IdleProjectionCount : 0) +
                "  rooms=" + (_session._projector != null ? _session._projector.ActiveRoomCount : 0) +
                "  stream=" + (_session._projector != null && _session._projector.HasStreaming ? "yes" : "no") +
                "  live=" + (_session._projector != null ? _session._projector.LiveUnitViewCount : 0) +
                "  sync=" + (_session._projector != null ? _session._projector.SyncedUnitCount : 0) +
                "  noId=" + (_session._projector != null ? _session._projector.SkippedUnitCount : 0) +
                // `worldSlots` is the count of SIM RECORDS, not of units: a motored unit holds a
                // controller slot AND a motor slot, so the number runs at roughly twice the unit
                // count and `worldSlots > id` is the ordinary state — NOT a stamping fault. Read
                // as one, it cost a whole review round: `slots=16 id=8` was called "half the units
                // unstamped" while `live=7 sync=7 noId=0` on the same line said every live unit had
                // been stamped. The sound stamping test is `noId` beside `sync`, because
                // `live = sync + noId` — a unit the sync pass could not stamp is counted there and
                // nowhere else. `worldSlots` is kept only as context for the other question, "is
                // the shared world holding my units at all".
                "  worldSlots=" + (_session._projector != null ? _session._projector.WorldSlotCount : 0) +
                "  id=" + (_session._projector != null ? _session._projector.IdentifiedUnitCount : 0) +
                "  unattr=" + (_session._projector != null ? _session._projector.UnattributedUnitCount : 0) +
                // A count cannot answer "is the missing unit the peer body?" — and that question
                // decides whether the host ever sends a peer its own record back. Named only when
                // non-zero so a healthy projection adds nothing to the line.
                (_session._projector != null && _session._projector.UnattributedUnitCount > 0
                    ? "(0x" + _session._projector.UnattributedUnitHash.ToString("X16") +
                      " slot=" + _session._projector.UnattributedUnitSlot +
                      " room=" + _session._projector.UnattributedUnitRoomKey + ")"
                    : "") +
                "  fault=" + _session.CurrentProjectionFault());

            // The identity-allocation readbacks. `live=7 id=2` says five units are anonymous; these
            // four numbers say WHY: `collisions` is an id already held by another record (the
            // deterministic room-spawn ids collide on a re-populated room, and the second occupant
            // is refused), `derived` is an id minted at runtime because the placement carried none,
            // `tracked` is how many records hold an id at all. None of them were on the panel, so a
            // session where five units silently never got an identity looked like a projector bug.
            _lines.Add("ids tracked=" + RuntimeEntityIdContext.TrackedIdCount +
                "  registered=" + RuntimeEntityIdContext.RegisteredCount +
                "  derived=" + RuntimeEntityIdContext.DerivedIdCount +
                "  collisions=" + RuntimeEntityIdContext.CollisionCount +
                "  recycled=" + RuntimeEntityIdContext.RecycledIdCount);
            // The projectile readbacks, one row: play-test #7's missing client rounds. captured names
            // what left the host; skippedNoId names rounds the registry walk dropped as anonymous (a
            // hash-0 record is malformed on arrival, so one is a round no client can ever draw);
            // skippedNoRoom names rounds no active room claimed. Without these, "host says shots=3,
            // client sees nothing" is undiagnosable from the panel.
            _lines.Add("projCaptured=" + (_session._projector != null ? _session._projector.ProjectedProjectileCount : 0) +
                "  projSkippedNoId=" + (_session._projector != null ? _session._projector.SkippedNoIdProjectileCount : 0) +
                "  projSkippedNoRoom=" + (_session._projector != null ? _session._projector.UnattributedProjectileCount : 0));

            if (_session._wire != null)
                _lines.Add("wire sent=" + _session._wire.SentCount + "  undelivered=" + _session._wire.UndeliveredCount +
                    "  last=" + (_session._wire.LastUndeliveredKind ?? "-") +
                    // Cumulative payload bytes and the arrival-jitter EMA, on the row a human already
                    // reads when the wire looks wrong. The harness differences the byte totals over
                    // the steady window, so "bandwidth" is measured rather than estimated, and
                    // `jitterMs` is the same EMA the adaptive interpolation window is computed from -
                    // a spike there is the peer's samples arriving unevenly, which no counter showed.
                    "  bytesOut=" + PfeWireTelemetry.SentBytes +
                    "  bytesIn=" + PfeWireTelemetry.ReceivedBytes +
                    "  jitterMs=" + (_session._emaSnapshotJitter * 1000f).ToString("F2", CultureInfo.InvariantCulture));

            // Present only when a fault was requested. `sent` above counts what reached the transport,
            // so with a simulated WAN the two rows are read together: `sent` is what the network
            // accepted and `dropped` is what it never carried. `queued` is the one number that says
            // the flush is actually pumping — a queue that only grows is a session that looks idle
            // and a fault that never happened.
            if (_session._wireFault != null)
            {
                _lines.Add("wireFault lag=" + _session._wireFault.LagMs.ToString("0", CultureInfo.InvariantCulture) +
                    " jitter=" + _session._wireFault.JitterMs.ToString("0", CultureInfo.InvariantCulture) +
                    " loss=" + _session._wireFault.LossPct.ToString("0.#", CultureInfo.InvariantCulture) +
                    " dropped=" + _session._wireFault.DroppedCount +
                    " queued=" + _session._wireFault.QueuedCount);
            }

            if (_session._config.IsHost && _session._host != null)
            {
                _lines.Add("peers=" + _session._host.JoinedPeerCount + "  bound=" + _session._boundPeers +
                    "  snapshots=" + _session._host.SentSnapshotCount +
                    "  chunks=" + _session._host.SentBaselineChunkCount);
                _lines.Add("acks=" + _session._host.AppliedAckCount + "  journal=" + _session._host.JournalCount +
                    "  refused=" + _session._host.RejectedEnvelopeCount);
                _lines.Add("commands accepted=" + _session._host.AcceptedCommandBatchCount +
                    "  refused=" + _session._host.RejectedCommandBatchCount);
                _lines.Add("sink batches=" + _session._sink.AppliedBatches +
                    "  commands=" + _session._sink.AppliedCommands +
                    "  slots=" + _session._sink.KnownSlotCount);
                // The loot-sync readbacks: a peer press the host declined is visible HERE, with the
                // first broken link named, instead of reading as "the client pressed and nothing
                // happened".
                _lines.Add("interacts applied=" + (_session._interactSink != null ? _session._interactSink.AppliedOpens : 0) +
                    "  refused=" + (_session._interactSink != null ? _session._interactSink.RefusedOpens : 0));
                // The door-sync readbacks: a peer's door press the host declined is visible HERE, with
                // the first broken link named, instead of reading as "the client pressed E and the
                // door ignored her".
                _lines.Add("doors applied=" + (_session._interactSink != null ? _session._interactSink.AppliedDoorToggles : 0) +
                    "  refused=" + (_session._interactSink != null ? _session._interactSink.RefusedDoorToggles : 0));
                _lines.Add("interactRefusal: " +
                    (_session._interactSink != null ? _session._interactSink.LastRefusal : "no sink"));
            }
            else if (_session._client != null)
            {
                _lines.Add("joined=" + _session._client.IsJoined + "  peer=" + _session._client.PeerId +
                    "  session=" + _session._client.SessionId);
                _lines.Add("snapshots=" + _session._client.Receiver.AcceptedSnapshotCount +
                    "  acks=" + _session._client.AcksSent + "  chunks=" + _session._client.BaselineChunksReceived +
                    "  baselines=" + _session._client.AssembledBaselineCount);
                _lines.Add("command batches=" + _session._client.CommandBatchesSent +
                    "  commands=" + _session._client.CommandsSent +
                    "  refused=" + _session._client.RejectedCommandSendCount);
                _lines.Add("tiles=" + _session._applier.AppliedCells +
                    "  rebuilds=" + _session._applier.RebuildCount +
                    "  unknownRoom=" + _session._applier.SkippedUnknownRoom +
                    "  rooms=" + _session._applier.KnownRoomCount +
                    "  badHash=0x" + _session._applier.LastUnknownRoomHash.ToString("X16"));
                // The loot-sync readbacks: the client's half of "containers drop loot for both".
                // spawned stays 0 after a host-opened chest means the drop set never landed here;
                // unknownContent > 0 means the two builds carry different item tables.
                _lines.Add("drops spawned=" + _session._applier.SpawnedReplicatedDrops +
                    "  removed=" + _session._applier.RemovedReplicatedDrops +
                    "  updated=" + _session._applier.UpdatedReplicatedDrops +
                    "  unknownContent=" + _session._applier.SkippedUnknownDropContent +
                    "  badSet=" + _session._applier.RefusedMalformedDropSets);
                // The door-sync readbacks: a host-toggled door must move applied on every peer in the
                // room; noPresenter>0 means the state landed on the record but the visuals were not
                // built here (a presentation lag the next rebuild clears).
                _lines.Add("doorStates applied=" + _session._applier.AppliedDoorStates +
                    "  noPresenter=" + _session._applier.SkippedDoorNoPresenter +
                    "  unknownObject=" + _session._applier.SkippedUnknownObject);
                // The enemy-replication readbacks. `mirroring` climbing to the room's population is
                // the whole feature working; `noUnit` staying high means the host reports hashes this
                // machine never spawned (a world or content divergence, not packet loss); `stale` and
                // `deadReg` are the guards turning away out-of-order records and are expected to move
                // under lossy delivery. `rebuilds` climbing in a quiet room means units are churning.
                if (_session._unitMirror != null)
                {
                    _lines.Add("units applied=" + _session._unitMirror.Applied +
                        "  mirroring=" + _session._unitMirror.MirroringCount +
                        // Beside `mirroring` because it is the same story and must be read as a
                        // pair: `mirroring=N motor=N` means every mirrored unit's motor stood
                        // down, while `motor=0` beside a non-zero `mirroring` is the flicker —
                        // the motor is still integrating the body the snapshot owns.
                        "  motor=" + _session._unitMirror.MotorStopped +
                        "  noUnit=" + _session._unitMirror.SkippedNoUnit +
                        "  stale=" + _session._unitMirror.SkippedStale +
                        "  deadReg=" + _session._unitMirror.SkippedDeadRegression +
                        "  self=" + _session._unitMirror.SkippedLocalPlayer +
                        // A peer's player record is the body channel's, not the mirror's. Printed
                        // next to `noUnit` so the two can never again be confused: `noUnit` is a
                        // unit this machine should have had; `peerPlayer` is one it never should.
                        "  peerPlayer=" + _session._unitMirror.SkippedRemotePlayer +
                        // `hides` is CUMULATIVE — one per unit that ever went hidden — so
                        // `hides=26` beside `mirroring=32` is room churn, not 26 units stuck
                        // invisible, and reading it as a current count sent a review looking for a
                        // stuck visibility flag that was never there. `hiddenNow` is the count
                        // that answers "why can I not see the enemies".
                        "  hides=" + _session._unitMirror.Hidden +
                        "  hiddenNow=" + _session._unitMirror.HiddenNow +
                        "  removed=" + _session._unitMirror.Removed +
                        // The two diagnoses a flipping sprite cannot tell apart: a non-zero
                        // `facingContest` is a LOCAL writer undoing the snapshot (a wiring fault),
                        // a zero one with a visibly flipping sprite is the host oscillating the
                        // facing (a producer fault). See PfeUnitMirror.FacingContested.
                        "  facingContest=" + _session._unitMirror.FacingContested +
                        "  remUnknown=" + _session._unitMirror.RemovedUnknown +
                        "  rebuilds=" + _session._unitMirror.IndexRebuilds +
                        // `views=-1` is the mirror having no live-view registry at all — every host
                        // record is then unresolvable and no NPC can ever be mirrored, which is a
                        // completely different fault from a hash mismatch (`noUnit` climbing with
                        // `views` healthy). `known` is the index the mirror actually built.
                        "  views=" + (_session._unitMirror.HasViewRegistry ? _session._unitMirror.ViewCount : -1) +
                        "  known=" + _session._unitMirror.KnownUnitCount);
                }
                // The local-player correction. `samples` must climb every snapshot the player is in
                // the room the host put it in; `snaps` should be ~0 in steady play and 1 per room
                // transition; `errPx` is the distance the correction is working on.
                //
                // `errPx`, not `err=…px`: the harness reads these tokens as numbers, and a value
                // with a unit glued to it parses as the integer part of the distance - so a 1.5 px
                // error would have been read as 1 and a 0.4 px one as 0. The unit moved into the
                // key name, which is where the machine-readable half can carry it without ambiguity.
                _lines.Add("reconcile samples=" + _session._reconcileSamples +
                    "  smooth=" + _session._reconcileSmooth +
                    "  snaps=" + _session._reconcileSnaps +
                    "  ignored=" + _session._reconcileIgnored +
                    "  errPx=" + _session._reconcileErrorPixels.ToString("F2", CultureInfo.InvariantCulture));
                _lines.Add("interest rooms=" + _session._interest.RoomsDeclared +
                    "  builds=" + _session._interest.Builds +
                    "  retries=" + _session._interestRetries);
                _lines.Add("rejects env=" + _session._client.RejectedEnvelopeCount +
                    "  snap=" + _session._client.RejectedSnapshotCount +
                    "  join=" + _session._client.LastJoinRejectReason);
            }

            // A body that was never built, never driven, or never placed must be visible here.
            // Wire/host/client counters alone say "nothing wrong" for all three.
            _lines.Add("bodies built=" + _session._bodiesBuilt + "  failed=" + _session._bodyFailures +
                "  removed=" + _session._bodiesRemoved + "  live=" + _session._bodies.Count +
                "  indexed=" + _session._bodyBySlot.Count);
            for (int i = 0; i < _session._bodies.Count; i++)
            {
                PfeRemoteBody body = _session._bodies[i];
                if (body == null) continue;
                _lines.Add("  slot " + body.Slot + (body.IsSimulated ? " sim" : " view") +
                    " cmd=" + body.AppliedCommands + " state=" + body.AppliedStates +
                    " anim=" + body.AnimStatesApplied +
                    // `frames` is the animation's own proof of life: `anim` counts poses that
                    // took, which a single frozen frame also does. Zero here beside a healthy
                    // `anim` is a still image, and it names the producer as the owner. It is the
                    // SHAPE-AWARE counter — the drawn rig on a `sim` body, the applied poses on a
                    // `view` one — because the display-path counter is structurally 0 on the host
                    // and a host body reading `frames=0` while animating normally was the whole of
                    // play-test #9's "the peer is a still image". The row names the shape, so the
                    // number is attributable to one path.
                    " frames=" + body.AnimationFrameChanges +
                    // `samples` is counted on ENTRY to ApplyState, so unlike the three above it is
                    // meaningful for a simulated body too — those return before their counters are
                    // reachable and therefore always read 0 on the host. `face` is drawn/recorded
                    // facing: equal and wrong means the rule is wrong, drawn 1 beside recorded -1
                    // means the mirror never ran, and `(no unit)` means there is no record to read —
                    // a VIEW body has none, and printing its absent 0 as a facing was a lie.
                    " samples=" + body.StateSamples +
                    // Where this machine DRAWS the peer, in Unity world units - the same space the
                    // scenario CSV's posX/posY columns use for the local player, so a movement
                    // assertion can compare them without a conversion nobody would remember to do.
                    // Until this token existed the panel could say a body was built, driven and
                    // animating while saying nothing about whether it was in the right PLACE, and
                    // "the peer's body never moves here" was unanswerable from every artifact.
                    " peerX=" + body.WorldPosition.x.ToString("F2", CultureInfo.InvariantCulture) +
                    " peerY=" + body.WorldPosition.y.ToString("F2", CultureInfo.InvariantCulture) +
                    " face=" + body.RootFacing + "/" + body.RecordFacing +
                    (body.HasUnit ? "" : "(no unit)") +
                    // Where the gun is drawn relative to the body root, in game pixels, and how far
                    // the display has drifted from the newest replicated sample. `wpnOff` is the
                    // attach-radius readback: a gun parented to the body sits within a body's width
                    // of the root, so a detached one reads tens of pixels and one nobody parented
                    // reads the distance from the origin. `drift` is the expected-vs-actual error the
                    // overlay tethers, published as a number so a harness can gate it without video.
                    " wpnOff=" + WeaponOffsetPixels(body).ToString("F1", CultureInfo.InvariantCulture) +
                    " drift=" + body.DisplayDriftPixels.ToString("F1", CultureInfo.InvariantCulture) +
                    (body.WeaponView != null
                        ? " wpn=" + body.WeaponView.CurrentHash.ToString("X4") +
                          " sprites=" + body.WeaponView.SpriteChanges +
                          // The fire clip. `fire` is clips this gun has been told to play and
                          // `shoot` is frames of clip still to draw: a trigger held on the other
                          // machine with `fire=0` here is the signal never arriving, and
                          // `fire>0` with a motionless gun is the clip not being drawn.
                          " fire=" + body.WeaponView.FireTriggers +
                          " shoot=" + body.WeaponView.ShootFramesRemaining
                        : "") +
                    (body.IsSimulated
                        ? " mount=" + (body.IsWeaponArmed ? "armed" : "none") +
                          " trig=" + (body.WeaponTriggerHeld ? "1" : "0") +
                          " shots=" + body.WeaponShotsFired +
                          // The aim pair. `aimCmd` is what the peer's newest command carried,
                          // `aimUse` is what the mount was pointed with; a `aimUse` pinned at 0
                          // while `aimCmd` swings is the "my rounds always fly right" fault.
                          " aimCmd=" + body.LastCommandAimDegrees.ToString("F0") +
                          " aimUse=" + body.LastMountedAimDegrees.ToString("F0")
                        : "") +
                    " stale=" + body.SkippedStaleCommands +
                    " foreign=" + body.SkippedForeignStates);
            }
            _lines.Add("bodyError: " + _session._lastBodyError);

            // The slice-3 readbacks: a firefight in view must move spawned/updated on the client,
            // and a round that impacted on the host must move destroyed. stale>0 is expected under
            // lossy delivery (out-of-order snapshots); live>0 long after the fight ended is a ghost.
            if (_session._projectiles != null)
            {
                _lines.Add("projView spawned=" + _session._projectiles.Spawned +
                    "  updated=" + _session._projectiles.Updated +
                    "  destroyed=" + _session._projectiles.Destroyed +
                    // `held` is the control for `destroyed`: a view that missed a snapshot but
                    // survived the grace budget. If rounds still vanish while `held` stays 0, the
                    // sweep is not what kills them and the budget is not the fix.
                    "  held=" + _session._projectiles.GraceHeld +
                    "  live=" + _session._projectiles.LiveCount +
                    // The client's fire-animation routing, read as a pair with the gun's own
                    // `fire=` on the body line: `routed` climbing means rounds are resolving to a
                    // peer body and its gun is being told to fire. `unowned` is a round with no
                    // launcher (a producer with no damage context); `unknown` is one whose
                    // launcher names no body here (an NPC, or a hash divergence). Both look like
                    // "the gun does not animate" on screen and are different faults.
                    "  routed=" + _session._roundsRoutedToGun +
                    "  unowned=" + _session._projectiles.RoundSpawnedAnonymous +
                    "  unknown=" + _session._roundsFromUnknownLauncher +
                    "  stale=" + _session._projectiles.RejectedStale +
                    "  skipRoom=" + _session._projectiles.SkippedForeignRoom +
                    "  skipRec=" + _session._projectiles.SkippedUndisplayable +
                    "  noDef=" + _session._projectiles.UnresolvedDefinitions +
                    // The first transient record this machine accepted, verbatim: the wire pixel
                    // and the room it arrived in. A round drawn at the origin is either a producer
                    // sending the origin or a consumer placing it wrong, and this one sample
                    // separates the two without a debugger. `catalog` is the weapon index the
                    // projectile art and the peer's gun both resolve through — 0 on a machine that
                    // should hold a few hundred means the Resources scan ran before the folder was
                    // available.
                    "  first=" + (_session._firstProjectileLogged
                        ? "(" + _session._firstProjectilePx.ToString("F0") + "," + _session._firstProjectilePy.ToString("F0") +
                          ")@0x" + _session._firstProjectileRoom.ToString("X4")
                        : "none") +
                    // The shooter's position at that instant, so "the round is at the origin" can be
                    // separated from "the shooter is at the origin" without opening the CSV.
                    "  firstPeer=" + (_session._firstProjectileShooterValid
                        ? "(" + _session._firstProjectileShooterPx.ToString("F0") + "," +
                          _session._firstProjectileShooterPy.ToString("F0") + ")"
                        : "none") +
                    "  catalog=" + PfeRemoteWeaponCatalog.Count);
            }

            // The room-transition readbacks: sent>0 with applied=0 on the host names the broken
            // link (receive, admission or room lookup) instead of "the peer moved and nothing
            // followed". refused>0 means the Wave 2B bounds gate turned a declaration away — the
            // named room was unknown or the arrival position sat outside that room's bounds, which
            // is a world mismatch or a corrupted packet, not a lost one. transitionError names the
            // exact reason and the offending coordinates.
            _lines.Add("roomTx sent=" + _session._roomTransitionsSent +
                "  applied=" + _session._roomTransitionsApplied +
                "  relocated=" + _session._roomRelocations +
                "  refused=" + _session._roomTransitionRefused +
                "  unknownRoom=" + _session._roomTransitionUnknownRooms);
            _lines.Add("transitionError: " + _session._lastTransitionError);

            // The content-id readbacks. Both sides print these, so one dump comparison says which
            // side's interned tables are wrong instead of leaving it ambiguous: `wpn=0000` on the
            // host and `noDef` on the client are BOTH explainable by either side's table being
            // empty, and the counts are the only thing that separates them. `retries` is how often
            // a table was built before the content load and rejected — a non-zero value beside a
            // non-zero count is the race that used to poison the session silently.
            _lines.Add("intern weapons=" + PFE.Core.ContentInternContext.Weapons.Count +
                "  units=" + PFE.Core.ContentInternContext.Units.Count +
                "  retries=" + PFE.Core.ContentInternContext.EmptyBuilds +
                "  loot=" + PFE.Sim.State.SimLootHashContext.Count +
                "  lootRetries=" + PFE.Sim.State.SimLootHashContext.EmptyBuilds +
                "  catalog=" + PfeRemoteWeaponCatalog.Count);

            // The contract is the only thing that can say "these two processes are in different
            // worlds". Wire and host counters stay healthy in exactly that case.
            _lines.Add("world=" + PfeWorldContractRules.Describe(_session.World.Verdict) +
                "  localRooms=" + PfeReplicationSession.RoomCount(_session.World.LocalContract) +
                "  hostRooms=" + PfeReplicationSession.RoomCount(_session.World.HostContract));
            _lines.Add("world contract rx=" + _session.World.ContractsReceived +
                "  tx=" + _session.World.ContractsSent + "  bad=" + _session.World.ContractErrors +
                "  blocked=" + _session.World.AppliesSkipped);
            _lines.Add("worldReason: " + _session.World.Reason);

            _lines.Add("decodeFail=" + _session._decodeFailures + "  recvFail=" + _session._receiveFailures +
                "  recvRefused=" + _session._receiveRefusals);
            _lines.Add("error: " + _session._lastError);
            _lines.Add("args: -pfe-net-host | -pfe-net-client [-pfe-net-address A] " +
                "[-pfe-net-port P] [-pfe-net-nonce N]");

            // Hand the fresh rows to the debug overlay's Net tab. Copied once per rebuild
            // (4 Hz), not per OnGUI pass: the tab is an IMGUI surface too, and reading a
            // shared list from two OnGUI callbacks would need a lock to be safe.
            PFE.Core.Scripting.NetReplicationDebugPanel.Publish(_lines);
        }

        /// <summary>
        /// How far the drawn weapon sits from the body's root, in game pixels, or <c>-1</c> when this
        /// body draws no weapon at all.
        ///
        /// <para><b>Why -1 and not 0.</b> "No gun" and "a gun exactly on the body's origin" are
        /// different faults — the first is a body without a mount, the second is the detached-gun bug
        /// where the presenter never got a hold point — and a zero would collapse them into one
        /// number that reads as healthy in a range check.</para>
        ///
        /// <para><b>Why the hold point and not the renderer's transform.</b> The hold point is the
        /// value the gun is actually DRAWN at (<c>WeaponHoldPointMath.Resolve</c>), so it is the same
        /// number the player sees. The renderer transform lags it by a LateUpdate and is written in
        /// the parent's space.</para>
        /// </summary>
        private static float WeaponOffsetPixels(PfeRemoteBody body)
        {
            Vector2 hold;
            if (!body.TryGetWeaponHoldWorld(out hold)) return -1f;
            Vector3 root = body.WorldPosition;
            float dx = hold.x - root.x;
            float dy = hold.y - root.y;
            // World units -> game pixels. The conversion is 100 px/unit (WorldCoordinates), and it is
            // spelled out here rather than inlined as *100f so the constant has a name at the site
            // where a reader would otherwise wonder why a distance of 0.3 became 30.
            const float PixelsPerUnit = 100f;
            return Mathf.Sqrt(dx * dx + dy * dy) * PixelsPerUnit;
        }
    }
}
