"""netcheck.py - the verdict half of the LAN multiplayer harness.

WHAT THIS READS
  <run>/host/pfe_net_forensics_*.txt     NetForensics.BuildReport output (prose + scalars block)
  <run>/host/pfe_netcheck_*.txt          PfeNetCheck sidecar (session readbacks, key = value)
  <run>/client/...                       the same two, for the client
  <run>/scenario_*.csv                   PfeScenarioTest netcheck phase log (per frame)

WHAT IT DECIDES
  A fixed list of assertions, each of which names the ONE fault it detects and the readback it
  detects it from. The output is a per-assertion PASS/FAIL with the numbers that decided it, then a
  single exit code (0 = every assertion passed).

WHY A TRIAGE FOOTER
  The assertions say WHAT failed and quote the number that decided it; they cannot say WHY, because
  the reason is a sentence the session wrote ("the door was refused because the room is unknown") and
  a sentence is not an assertion. On a red verdict the checker therefore prints the non-`none`
  `reason.*` values from both sidecars plus up to ten matching log lines, under `--- triage ---`.
  On a green run it prints nothing: a footer on a clean run is the noise that teaches people to skip
  the end of the output.

WHY EVERY ASSERTION HAS A NEGATIVE CONTROL
  "The run went green" only means something if the same code can go red. self_test() builds, from the
  fixtures below, a deliberately broken copy of the run for each assertion - the host dump with its
  snapshot counter zeroed, the client with a zero shared-id count, a CSV whose room step never
  happened - and requires the assertion to FAIL against it. If a broken fixture ever passes, the
  checker reports the checker, not the build. Run it with `python netcheck.py --self-test`; the
  orchestrator runs it before every real check.

WHY THE SCALARS BLOCK AND NOT THE PROSE
  The report's human sections are conditional: a diagnostic sentence only appears when its
  precondition holds, so a scraper inherits those branches as parsing rules and goes green on a file
  whose shape changed. The `-- scalars --` block is unconditional - one line per value, same on both
  sides - and a missing key is a hard failure here rather than a default. A checker that honoured a
  default would be able to pass against a process that never published the readback at all.

WHAT THIS DELIBERATELY DOES NOT ASSERT
  Frame counts as thresholds. "applied within 300 frames" is a number measured on one machine; it
  belongs in a report, not in a gate. The assertions here are about ORDER and PRESENCE (a snapshot
  arrived, the room transition moved, an enemy exists in both processes), which hold on any machine.
  The frames are printed next to every verdict so a slow machine is visible without failing the run.
"""

import argparse
import csv
import glob
import io
import json
import os
import re
import sys

# ── Vocabulary ────────────────────────────────────────────────────────────────────────────────
# Required scalar keys, per side. A report from an older build that lacks the `scalars` section is
# rejected by name rather than parsed leniently: a lenient read of a schema-less file is exactly how
# a checker starts voting on files it does not understand.
REQUIRED_REPORT_SCALARS = (
    "scalar.report_version",
    "scalar.role",
    "scalar.recording_s",
    "scalar.events_ever",
    "scalar.host_units",
    "scalar.local_units",
    "scalar.shared_units",
    "counter.SnapshotReceived",
    "counter.SnapshotRefused",
    "counter.SessionStart",
    "counter.SessionEnd",
    "counter.WorldVerdict",
    "counter.AnimPoseApplied",
)

# Sidecar keys the phase judgement needs. `row.*` keys come from the session's own panel rows; they
# are required only once the session has published at least one row, which the sidecar reports as
# panel_publishers - a process where the session never initialised is a different failure (and is
# asserted separately) rather than a missing-key error here.
REQUIRED_STATUS_KEYS = (
    "schema",
    "tag",
    "role",
    "armed",
    "frame",
    "dump_frame",
    "scene_loads",
    "batchmode",
    "debug_build",
    "player_present",
    "panel_lines",
    "panel_publishers",
    "build",
    "machine",
)

HOST_ONLY_STATUS_KEYS = ("row.projUnits", "row.projTick", "row.live", "row.id",
                         "row.failed", "row.decodeFail", "row.recvFail", "row.undelivered")
# Every key here is emitted by PfeReplicationSession's panel rows. `row.message` used to be on this
# list because the synthetic fixture in this file emitted it - the fixture was written to match the
# checker instead of the session, so the checker demanded a key no build has ever published and
# `artifacts/schema` was red on every real run. A required key must be one the writer produces.
#
# The unit-mirror keys are client-only by construction: the host SIMULATES its bodies and has no
# UnitMirror, so it publishes no `units applied=` row at all.
CLIENT_ONLY_STATUS_KEYS = ("row.localProj", "row.projPlayers", "row.room",
                           "row.motor", "row.mirroring", "row.noUnit",
                           "row.facingContest", "row.hiddenNow",
                           "row.failed", "row.decodeFail", "row.recvFail", "row.undelivered")

SCALAR_LINE = re.compile(r"^\s*([A-Za-z_][A-Za-z0-9_.]*)\s*=\s*(.*?)\s*$")
PHASE_DONE = 17
PHASE_FAILED = 18
PHASE_ENEMIES = 13
PHASE_MOVE = 14
PHASE_FIRE = 15
PHASE_HOLD = 16

# ── Schema ────────────────────────────────────────────────────────────────────────────────────
# The scenario CSV schema this checker reads. Bumped when COLUMNS ARE ADDED, never when a value
# changes meaning (that is what phase_schema is for). A player that writes schema 2 has no
# reconcileErrPx / facingPeer / bytesOutBps columns at all, and reading them out of it reports "the
# peer never animated" about a file that has no such column - a confident diagnosis of the artifact
# instead of the honest one, "this player is older than this checker".
#
# 4 adds scriptLock / modalBlocked / pipOpen: WHY the input gate was shut, one column per cause,
# plus the one blocker that never closes it. `control` is a single bit with two causes
# (ControlActive = ScriptControlEnabled and not ModalInputBlocked), so a run with 338 shut rows could
# not say whether a cutscene or a popup had stopped the walk - and the two need different fixes.
NET_CSV_SCHEMA = 4

# The frame-series schema, which the recorder owns. 2 is the first version that carries per-frame
# frame timings; anything lower has no ftCpuMain_ms to average.
FRAMESERIES_SCHEMA_MIN = 2

# ── Steady-state window ───────────────────────────────────────────────────────────────────────
# The netcheck phases whose frames are a measurement rather than a handshake. The recorder opens its
# own window when the enemy phase COMPLETES (PfeScenarioTest.NotifyNetSteadyState), and it publishes
# the frame it did so on as `scalar.steady_state_frame` - so the exact boundary is a readback, not a
# guess. These phases are the belt to that braces: a row labelled `wait-connect` is never steady no
# matter what the recorder thinks.
STEADY_PHASES = (PHASE_ENEMIES, PHASE_MOVE, PHASE_FIRE, PHASE_HOLD)

# ── Phase 2 gates ────────────────────────────────────────────────────────────────────────────
# Every number below is a bound on a FAULT, not a target to tune against. They are deliberately loose
# enough to pass on a slow machine with a bad frame and tight enough that the fault they name is
# unmistakable: a peer drawn 200 px from where the host says it is, a gun parented at the origin, an
# animation that never advanced.
#
# LAN and WAN get different numbers for the two quantities a network legitimately moves - the error
# the interpolator is working on and the residual the reconciler corrects. Nothing else relaxes: a
# detached weapon is a wiring fault at any latency, and an animation that never ticked is not "slow".
POSITION_AGREE_PX_LAN = 24.0
POSITION_AGREE_PX_WAN = 120.0
# The game's pixel-per-unit scale (WorldCoordinates). The CSV's position columns are Unity WORLD
# units while every bound here is quoted in game pixels, because that is the unit a person reads a
# drift in. Converting in one place keeps the two from being silently mixed.
PIXELS_PER_UNIT = 100.0
RECONCILE_ERR_P95_PX_LAN = 8.0
RECONCILE_ERR_P95_PX_WAN = 64.0
# How many hard corrections are tolerated inside the steady window. Zero on a clean LAN: a snap is the
# reconciler abandoning the smooth path, and in settled play there is nothing to abandon. Under a
# simulated WAN a snap is a legitimate response to a sample that arrived too late to ease toward, so
# the budget is a small number rather than zero - a budget, not a licence.
RECONCILE_SNAP_BUDGET_LAN = 0
RECONCILE_SNAP_BUDGET_WAN = 3
# The share of move-phase rows on which the two machines may disagree about which way the peer faces.
# Not zero: the first frames of the step are before the peer's body has been told anything, and a
# gate that demanded perfection there would be red on every healthy run.
FACING_AGREE_FRACTION = 0.90
# A gun is parented to the body root, so its hold point sits within a body's width of that root -
# but "a body's width" is the GAME's, not a guess. `WeaponHoldPointMath` puts the player's hold at
# `feetY + scY * 0.7`, which for a player with scY = 1.0 is exactly 70 px, and the same rule may
# push the gun a whole body width sideways once the cursor is past the snout (`weaponX = X + scX *
# storona`). So a correct value is 70 px standing still and up to ~120 px aiming outward.
#
# The fault this catches is not "a bit far": a gun left at the origin reads the distance from (0,0),
# which on this map is 400+ px, and one nobody parented reads the sprite's own single-digit offset.
# The bound therefore sits between 120 and 400 rather than just above 70.
#
# Measured 2026-12-09 on a healthy run: 70.0 px on both sides, constant. The first version of this
# gate said 48 and failed both sides of a correct run - a threshold set from an imagined body rather
# than from the rule that draws the gun.
WEAPON_ATTACH_MAX_PX = 200.0
# The first replicated round must appear near the shooter. The failure this catches is a spawn at
# (0,0) - a projectile constructed without a position - which on this map is 400+ px away.
PROJECTILE_ORIGIN_MAX_PX = 220.0
# Smoothness. A move phase where more than this fraction of frames reverses the peer's travel is a
# rubber band, not a walk; a single frame that jumps this far is a snap or a teleport.
SMOOTH_BACKTRACK_FRACTION = 0.12
SMOOTH_TELEPORT_PX = 64.0
# How far the peer's body must travel before its ANIMATION can be judged. Below this the question is
# unanswerable rather than answered: a body that stepped 15 px over half a second may legitimately
# have stayed on one frame, and calling that "a still image" is a confident diagnosis of a walk that
# barely happened. The client's own walk in a healthy run covers ~0.87 units, so this bar is met
# whenever the two machines actually walk together.
ANIM_MIN_TRAVEL_UNITS = 0.30
# How far the camera may sit from its own player, in world units (100 px/unit).
#
# `CameraFollow` is a first-order lag: `Lerp(pos, target, smoothSpeed * dt)` with smoothSpeed 5, so a
# player walking at ~3 units/s trails the camera by ~0.6 units and the lag collapses the moment the
# player stops. A bound of 2 units is therefore loose against a healthy follow and still an order of
# magnitude below the fault it exists for: in play-test #13 the client's camera sat 5.5 units BELOW
# its player for 250 frames, the room became a strip along the top of the screen, and no counter in
# the artifact could see it - the only evidence was the video.
CAMERA_MAX_DIST_UNITS = 2.0
# Orthographic size may not change during a run. Nothing outside `CameraFollow`'s room-static branch
# writes it, so a healthy run reports one value twice; a change means that branch engaged (the F2 tab
# or a mode flip), which repositions the camera as well as reframing it. The ratio, not the size, so
# the bound does not have to know the scene's authored framing.
CAMERA_MAX_ZOOM_RATIO = 1.10
# Wire. Bytes/sec are measured, not estimated, so the bound is a runaway detector rather than a
# budget: a snapshot stream for one peer is a few KB/s and the spike this catches is an order up.
BANDWIDTH_MAX_BPS = 512 * 1024
SNAP_JITTER_MS_MAX = 400.0

# The smallest steady window that is a measurement rather than a coincidence. At the harness's 60 Hz
# pin this is half a second; an unthrottled perf run reaches it in a few frames. Below it the
# percentiles are the sample count, not the build.
STEADY_MIN_ROWS = 30

# How many steady-window rows the PipBuck may stay on screen for.
#
# The device acquires the interface pause gate, so while it is open the room does not step: every
# position, animation and timing row inside that window describes a FROZEN world. That is not a
# cosmetic overlay, it is the measurement being replaced by the device. The harness closes it (one
# Tab press, then a ten-frame cooldown), so a correct run spends at most a dozen rows here and this
# bound is the difference between "it was closed" and "it stayed up". Measured 2026-12-09 22:51: the
# device opened at row 1910 of 2154 and was still open when the run gave up, because nothing in the
# harness knew how to close it.
PIP_OPEN_BUDGET_ROWS = 30

# The phase numbering the player must be writing for the numbers above to mean anything. The suite
# phases were inserted BEFORE `hold`, so 14/15 used to mean hold/done and now mean move/fire - an
# older player's CSV read with this checker is not "a run that ended in the fire phase", it is a run
# whose numbers mean something else. Only the writer can say which numbering it used.
PHASE_SCHEMA = 2

# Phase names, used only to say which step stalled in a message. These are the numbers the scenario
# machine in PfeScenarioTest.cs assigns, and they are ordered the way it walks them - the two suite
# steps sit between `wait-enemies` and `hold` because that is when they run. Renumbering one side
# without the other is caught by the self-test: the fixture's healthy run must end on PHASE_DONE.
PHASES = {
    10: "wait-connect",
    11: "wait-baseline",
    12: "enter-room",
    13: "wait-enemies",
    14: "move",
    15: "fire",
    16: "hold",
    17: "done",
    18: "failed",
}

# How far the peer's body must travel for the move step to count as replicated, in Unity WORLD units.
# The scenario's own threshold is 12 game pixels and the game runs at 100 px to the unit, so this is
# the same distance expressed in the unit the CSV's peerX/peerY columns are written in. Duplicated
# here on purpose: the checker must be able to disagree with the scenario, and a checker that imported
# the scenario's constant would agree with a scenario that had the wrong one.
MOVE_MIN_WORLD = 0.12

# The suite vocabulary, in the order the player's `all` runs them. The checker keeps its own copy
# rather than importing the player's: a checker that asked the player what "all" means would agree
# with a player that had forgotten a step, and the point is to be able to disagree. A lint compares
# this tuple against PfeScenarioTest.NetStepTable and Run-NetCheck.ps1's $stepWindows, so the three
# can drift only by going red.
KNOWN_SUITE_STEPS = ("move", "fire")


def expand_suite(tokens):
    """Expand `all` and separate unknown tokens from the list.

    Returns (steps, unknown). Unknown tokens are reported, never dropped: silently dropping them is
    how a typo becomes a green run. Every step assertion asks `"move" not in self.suite` and reports
    "not requested" when absent - so an unrecognised token produced a clean verdict for a run that
    performed no steps at all, which is the exact failure mode this harness exists to remove.
    """
    steps = []
    unknown = []
    for token in tokens:
        name = (token or "").strip().lower()
        if not name:
            continue
        if name == "all":
            for known in KNOWN_SUITE_STEPS:
                if known not in steps:
                    steps.append(known)
        elif name in KNOWN_SUITE_STEPS:
            if name not in steps:
                steps.append(name)
        else:
            unknown.append(name)
    return steps, unknown


class Side(object):
    """One process's artifacts, parsed. Missing artifacts are recorded as errors, never as defaults."""

    def __init__(self, name):
        self.name = name
        self.dir = None
        self.report_path = None
        self.status_path = None
        self.csv_path = None
        self.report = {}
        self.status = {}
        self.csv = []
        self.errors = []

        # The frame series (PfeFrameSeriesRecorder). A separate artifact from the scenario CSV and
        # written by a separate component: this one carries the FRAME's cost, that one carries what
        # the session did. Neither can be derived from the other, which is why both are read.
        self.frames_path = None
        self.frames_txt_path = None
        self.frames = []
        self.frames_scalars = {}
        self.tickables = {}
        # The player log lives BESIDE the side directory (<run>/host.log), not in it. It is not an
        # artifact this checker parses for numbers; it is the only place a refused bootstrap appears.
        self.log_path = None
        self.log_text = ""

    # ── parsing ──────────────────────────────────────────────────────────────────────────────

    def parse_report(self, text):
        """The scalars block only. Prose is ignored on purpose - see the module docstring."""
        lines = text.splitlines()
        starts = [i for i, line in enumerate(lines) if line.startswith("-- scalars")]
        if not starts:
            self.errors.append("report has no `-- scalars` section (pre-harness build?)")
            return
        for line in lines[starts[-1] + 1:]:
            if line.startswith("-- "):          # the next section begins
                break
            m = SCALAR_LINE.match(line)
            if m:
                self.report[m.group(1)] = m.group(2)

    def parse_status(self, text):
        for line in text.splitlines():
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            if " = " not in line:
                continue
            key, value = line.split(" = ", 1)
            self.status[key.strip()] = value.strip()

    def parse_csv(self, text):
        reader = csv.DictReader(io.StringIO(text))
        for row in reader:
            self.csv.append(row)

    def parse_frames(self, text):
        """The frame-series CSV. Same DictReader discipline as parse_csv, different artifact."""
        reader = csv.DictReader(io.StringIO(text))
        for row in reader:
            self.frames.append(row)

    def parse_frames_report(self, text):
        """The frame-series sidecar: `-- scalars --` and `-- tickables_tsv --` sections.

        Two sections in one file, both machine-readable, and both delimited by their own sentinel
        lines. Parsed by section rather than by position so a future section cannot shift either.
        """
        section = None
        header = None
        for line in text.splitlines():
            stripped = line.strip()
            if stripped.startswith("-- scalars"):
                section = "scalars"
                continue
            if stripped.startswith("-- end scalars"):
                section = None
                continue
            if stripped.startswith("-- tickables_tsv"):
                section = "tickables"
                header = None
                continue
            if stripped.startswith("-- end tickables_tsv"):
                section = None
                continue
            if not stripped:
                continue

            if section == "scalars":
                m = SCALAR_LINE.match(line)
                if m:
                    self.frames_scalars[m.group(1)] = m.group(2)
            elif section == "tickables":
                parts = line.split("\t")
                if header is None:
                    # The first non-blank line of the section is the header, not a row. Treating it
                    # as a row would publish a tickable literally named "type".
                    header = [p.strip() for p in parts]
                    continue
                if len(parts) != len(header):
                    continue
                row = dict(zip(header, [p.strip() for p in parts]))
                name = row.get("type")
                if name:
                    self.tickables[name] = row

    # ── accessors ────────────────────────────────────────────────────────────────────────────

    def s(self, key, default=None):
        """A sidecar value as int, or `default` when absent/non-numeric."""
        try:
            return int(self.status[key])
        except (KeyError, ValueError):
            return default

    def r(self, key, default=None):
        try:
            return int(self.report[key])
        except (KeyError, ValueError):
            return default

    def last(self, column):
        """The last non-empty integer in a CSV column, or None."""
        for row in reversed(self.csv):
            value = row.get(column)
            if value not in (None, ""):
                try:
                    return int(value)
                except ValueError:
                    continue
        return None

    def first_frame_where(self, column, predicate):
        for row in self.csv:
            try:
                value = int(row.get(column, ""))
            except (ValueError, TypeError):
                continue
            if predicate(value):
                return int(row["frame"])
        return None

    def max_of(self, column):
        best = None
        for row in self.csv:
            try:
                value = int(row.get(column, ""))
            except (ValueError, TypeError):
                continue
            if best is None or value > best:
                best = value
        return best

    # ── frame-series accessors ───────────────────────────────────────────────────────────────

    def fs(self, key, default=None):
        """A frame-series scalar as int, or `default`."""
        try:
            return int(self.frames_scalars[key])
        except (KeyError, ValueError):
            return default

    def steady_start(self):
        """The first frame the recorder considered steady state, or None when it never opened.

        A readback rather than a constant: the boundary is "the frame the enemy phase completed",
        which only the player knows. `-1` is what the recorder writes when its window never opened,
        and treating that as frame 0 would make every boot frame part of the measurement.
        """
        start = self.fs("scalar.steady_state_frame", None)
        return start if start is not None and start >= 0 else None

    def steady_rows(self):
        """The frame rows that are a measurement: at or after the steady frame, in a steady phase.

        Both conditions are required and neither implies the other. The frame index says the recorder
        had opened its window; the phase says the scenario had finished its handshake. A row can be
        late and still be `wait-connect` (a client that never joined), and a row can be early and
        labelled `move` (impossible today, but the cost of the second test is one comparison).
        """
        start = self.steady_start()
        if start is None:
            return []
        out = []
        for row in self.frames:
            frame = _as_int(row.get("frame"))
            phase = _as_int(row.get("phase"))
            if frame is None or phase is None:
                continue
            if frame >= start and phase in STEADY_PHASES:
                out.append(row)
        return out

    def frame_column(self, rows, column, tick_only=False):
        """One numeric column from frame rows, as floats.

        `tick_only` keeps only the rows where the sim actually ticked. Only ~12 % of steady frames
        tick, so `simTick_ms` is 0 on the other 88 % - averaging it over all rows divides a per-tick
        cost by eight and reports a tick that is eight times cheaper than it is.
        """
        values = []
        for row in rows:
            if tick_only:
                delta = _as_int(row.get("ticksDelta"))
                if delta is None or delta <= 0:
                    continue
            raw = row.get(column)
            if raw in (None, "", "NaN"):
                continue
            try:
                values.append(float(raw))
            except (TypeError, ValueError):
                continue
        return values

    def tickable(self, name, field="avg_ms"):
        """One tickable's average or max cost from the TSV, or None when it is not in the table.

        Absent is a legitimate answer - a tickable that never ran is not in the table at all - so this
        returns None rather than 0. A 0 would read as "it ran and cost nothing".
        """
        row = self.tickables.get(name)
        if row is None:
            return None
        try:
            return float(row.get(field))
        except (TypeError, ValueError):
            return None


# ── Loading ──────────────────────────────────────────────────────────────────────────────────

def _newest(pattern):
    hits = sorted(glob.glob(pattern))
    return hits[-1] if hits else None


def load(side_root, name):
    side = Side(name)
    side.dir = side_root

    if not os.path.isdir(side_root):
        side.errors.append("side directory missing: " + side_root)
        return side

    side.report_path = _newest(os.path.join(side_root, "pfe_net_forensics_*.txt"))
    side.status_path = _newest(os.path.join(side_root, "pfe_netcheck_*.txt"))
    side.csv_path = _newest(os.path.join(side_root, "scenario_*.csv"))
    side.frames_path = _newest(os.path.join(side_root, "frames_*.csv"))
    side.frames_txt_path = _newest(os.path.join(side_root, "frames_*.txt"))

    side.log_path = os.path.join(os.path.dirname(side_root), name + ".log")
    if os.path.isfile(side.log_path):
        side.log_text = _read(side.log_path)

    if side.report_path is None:
        side.errors.append("no pfe_net_forensics_*.txt (was -pfe-forensics passed?)")
    else:
        side.parse_report(_read(side.report_path))

    if side.status_path is None:
        side.errors.append("no pfe_netcheck_*.txt (the sidecar writer did not run)")
    else:
        side.parse_status(_read(side.status_path))

    if side.csv_path is None:
        side.errors.append("no scenario_*.csv (was -pfe-scenario netcheck passed?)")
    else:
        side.parse_csv(_read(side.csv_path))

    # The frame series is NOT added to `errors` when absent. A plain netcheck run does not pass
    # -pfe-scenario, so the recorder never attaches and there is nothing to read - and failing
    # `artifacts/*-loaded` for it would make the default run red for a file it never asked for. The
    # perf assertions below are the ones that require it, and they say so by name.
    if side.frames_path is not None:
        side.parse_frames(_read(side.frames_path))
    if side.frames_txt_path is not None:
        side.parse_frames_report(_read(side.frames_txt_path))

    return side


def _read(path):
    with io.open(path, encoding="utf-8", errors="replace") as fh:
        return fh.read()


# ── Assertions ──────────────────────────────────────────────────────────────────────────────
# Each returns (ok, detail). `detail` must quote the numbers, because the whole point of a red line
# in this output is that the reader can decide whether to believe it without opening the dump.

class Checker(object):
    def __init__(self, host, client, scenario, room_requested=True, suite=None,
                 baseline=None, goals=None, enforce_goals=False):
        self.host = host
        self.client = client
        self.scenario = scenario
        # The previous run's Sides, or None. A pair rather than a path so the self-test can hand in a
        # fixture baseline without a directory on disk - and so the loading (and its failure) happens
        # in one place, in main(), rather than inside an assertion that would then report a missing
        # directory as a perf regression.
        self.baseline = baseline
        self.goals = goals
        self.enforce_goals = enforce_goals
        # The scorecard and the A/B table are printed by main(), not by an assertion - but the
        # assertion still has to read them, so the tables are built here and kept.
        self.perf_table = []
        self.goal_table = []
        # Whether this run asked for a room transition at all. The orchestrator knows (it either
        # passed -pfe-scenario-net-room-x/y or it did not) and passes it here, so a default run is not
        # failed by an assertion about a step nobody requested.
        self.room_requested = room_requested
        # Which optional steps the run was asked to perform, as a list of words. Passed in rather than
        # inferred from the CSV: "no row has phase 14" is ambiguous between "the step was not
        # requested" and "the step was requested and the run died before reaching it", and only the
        # caller can tell those apart. `all` is expanded here rather than by the caller, so a caller
        # that hands this class the literal string "all" gets both steps instead of neither.
        self.suite, self.suite_unknown = expand_suite(suite or [])
        self.results = []

    def run(self):
        for case in self.cases():
            name, fn, control = case
            try:
                ok, detail = fn()
            except Exception as exc:                      # a checker crash is a red line, not a traceback
                ok, detail = False, "checker raised %s: %s" % (type(exc).__name__, exc)
            self.results.append(Result(name, ok, detail, control))
        return self.results

    def cases(self):
        return [
            ("artifacts/host-loaded", self.check_host_artifacts, "control/missing-report"),
            ("artifacts/client-loaded", self.check_client_artifacts, "control/missing-sidecar"),
            ("artifacts/schema", self.check_schema, "control/pre-harness-report"),
            ("harness/both-armed", self.check_armed, "control/unarmed"),
            ("harness/same-build", self.check_build, "control/build-mismatch"),
            ("harness/session-not-refused", self.check_logs, "control/log-refused"),
            ("session/host-started", self.check_host_session, "control/no-session-start"),
            ("session/client-started", self.check_client_session, "control/client-no-session-start"),
            ("wire/client-received-snapshots", self.check_snapshots, "control/zero-snapshots"),
            ("world/verdict", self.check_world, "control/world-mismatch"),
            ("projection/client-local-player", self.check_local_projection, "control/local-proj-zero"),
            ("projection/host-projects-units", self.check_host_projection, "control/host-proj-zero"),
            ("identity/shared-ids", self.check_shared, "control/zero-shared"),
            ("identity/no-unmatched-records", self.check_identity, "control/unmatched-unit"),
            ("units/no-motor-fight", self.check_units, "control/motor-fighting"),
            ("bodies/built-and-armed", self.check_bodies, "control/body-not-built"),
            ("wire/clean-decode", self.check_decode, "control/decode-failures"),
            ("logs/no-tick-exceptions", self.check_tick_exceptions, "control/tick-threw"),
            ("room/transition-applied", self.check_room, "control/room-not-applied"),
            ("room/peer-room-matches", self.check_room_match, "control/room-diverged"),
            ("suite/vocabulary", self.check_suite_vocabulary, "control/unknown-suite-step"),
            ("move/peer-followed", self.check_move, "control/peer-stood-still"),
            ("move/input-arrived", self.check_walk_input, "control/walk-without-key"),
            ("ui/overlay-cleared", self.check_overlay, "control/overlay-left-open"),
            ("fire/peer-saw-shot", self.check_fire, "control/peer-blind-to-shot"),
            ("enemies/projected", self.check_enemies, "control/no-enemies"),
            ("scenario/phase-completed", self.check_phases, "control/phase-stalled"),
            # ── Phase 2: sync accuracy, smoothness, visual invariants ───────────────────────────
            ("sync/peer-position-agrees", self.check_position_agreement, "control/peer-offset"),
            ("move/overlaps", self.check_move_overlap, "control/skewed-walk"),
            ("move/smoothness", self.check_smoothness, "control/rubber-band"),
            ("reconcile/health", self.check_reconcile, "control/reconcile-snapping"),
            ("visual/animation-alive", self.check_animation, "control/frozen-animation"),
            ("visual/camera-follows-player", self.check_camera, "control/camera-parked"),
            ("visual/facing-agrees", self.check_facing, "control/facing-flipped"),
            ("visual/weapon-attached", self.check_weapon, "control/detached-weapon"),
            ("visual/projectile-origin", self.check_projectile_origin, "control/projectile-at-origin"),
            ("wire/bandwidth-sane", self.check_bandwidth, "control/bandwidth-runaway"),
            # ── Phase 1: automated performance, A/B and goals ──────────────────────────────────
            ("perf/pacing", self.check_pacing, "control/throttled-perf"),
            ("perf/frame-series", self.check_frame_series, "control/no-steady-window"),
            ("perf/steady", self.check_steady_cost, "control/no-frame-timings"),
            ("perf/baseline", self.check_baseline, "control/perf-regressed"),
            ("perf/goals", self.check_goals, "control/goal-unmet"),
        ]

    # ── artifacts ────────────────────────────────────────────────────────────────────────────

    def check_host_artifacts(self):
        if self.host.errors:
            return False, "; ".join(self.host.errors)
        return True, "%s | %s" % (os.path.basename(self.host.report_path),
                                  os.path.basename(self.host.status_path))

    def check_client_artifacts(self):
        if self.client.errors:
            return False, "; ".join(self.client.errors)
        return True, "%s | %s" % (os.path.basename(self.client.report_path),
                                  os.path.basename(self.client.status_path))

    def check_schema(self):
        missing = []
        for side in (self.host, self.client):
            for key in REQUIRED_REPORT_SCALARS:
                if key not in side.report:
                    missing.append("%s:%s" % (side.name, key))
            for key in REQUIRED_STATUS_KEYS:
                if key not in side.status:
                    missing.append("%s:%s" % (side.name, key))

            # The session's own rows, but only on a side where a session published at all. A process
            # with zero publishers is caught by harness/both-armed below; demanding its rows here
            # would report the same fault twice under a name that reads like a schema problem.
            if side.s("panel_publishers", 0) > 0:
                for key in (HOST_ONLY_STATUS_KEYS if side.name == "host" else CLIENT_ONLY_STATUS_KEYS):
                    if key not in side.status:
                        missing.append("%s:%s" % (side.name, key))

        if missing:
            return False, "missing keys: " + ", ".join(sorted(missing)[:12])
        return True, "report schema %s, sidecar schema %s" % (
            self.host.report.get("scalar.report_version"), self.host.status.get("schema"))

    # ── harness ──────────────────────────────────────────────────────────────────────────────

    def check_armed(self):
        problems = []
        for side in (self.host, self.client):
            if side.s("armed", 0) != 1:
                problems.append("%s: armed=%s" % (side.name, side.status.get("armed", "(absent)")))
            if side.s("panel_publishers", 0) < 1:
                problems.append("%s: panel_publishers=%s (session never initialised)" % (
                    side.name, side.status.get("panel_publishers", "(absent)")))
            if side.r("scalar.events_ever", 0) < 1:
                problems.append("%s: events_ever=0 (recorder held nothing)" % side.name)
        if problems:
            return False, "; ".join(problems)
        return True, "host events=%d, client events=%d" % (
            self.host.r("scalar.events_ever", 0), self.client.r("scalar.events_ever", 0))

    def check_build(self):
        hb = self.host.status.get("build")
        cb = self.client.status.get("build")
        if not hb or not cb:
            return False, "build stamp absent (host=%r client=%r)" % (hb, cb)
        if "editor" in hb or "editor" in cb:
            # An editor dump and a player dump are never comparable, and two editor processes in one
            # project are not a LAN session at all. This is a harness mistake, reported as one.
            return False, "a dump came from the editor: host=%s client=%s" % (hb, cb)
        if hb != cb:
            return False, "different builds: host=%s client=%s" % (hb, cb)
        return True, hb

    def check_logs(self):
        """Did either player refuse to start a network session at all?

        Every other assertion here reads a readback the SESSION published, so a session that never
        started has nothing to say and they all report their own missing precondition. The reason is
        one line in the player log, and it is not visible anywhere else: `PfeNetCommandLine` rejects
        any -pfe-net-* argument it does not recognise, so a harness flag in that namespace makes
        Bootstrap() disable the session - which then reads as "connect: no session tick after 20.0s"
        on both sides, i.e. as a slow client rather than as a harness that tested nothing.
        """
        refused = []
        seen = 0
        for side in (self.host, self.client):
            if not side.log_text:
                continue
            seen += 1
            for line in side.log_text.splitlines():
                if "invalid -pfe-net-" in line or "command-line network session disabled" in line:
                    refused.append("%s: %s" % (side.name, line.strip()))
        if refused:
            return False, "; ".join(refused)
        if seen == 0:
            # Without this the assertion is satisfied by an empty string, i.e. by never having looked.
            return False, ("no player logs in the run directory (%s, %s) - was the run launched by "
                           "Run-NetCheck.ps1?" % (self.host.log_path, self.client.log_path))
        return True, "neither player log reports a refused network bootstrap"

    # ── session ─────────────────────────────────────────────────────────────────────────────

    def check_host_session(self):
        return self._session(self.host, "host")

    def check_client_session(self):
        return self._session(self.client, "client")

    def _session(self, side, expected_role):
        role = side.report.get("scalar.role") or side.status.get("role")
        if role != expected_role:
            return False, "role=%r, expected %r (files on the wrong side?)" % (role, expected_role)
        started = side.r("counter.SessionStart", 0)
        if started < 1:
            return False, "SessionStart=%d (the session object never initialised)" % started
        return True, "role=%s, SessionStart=%d, recording=%.1fs" % (
            role, started, _float(side.report.get("scalar.recording_s"), 0.0))

    def check_snapshots(self):
        received = self.client.r("counter.SnapshotReceived", 0)
        refused = self.client.r("counter.SnapshotRefused", 0)
        if received < 1:
            return False, "client SnapshotReceived=%d refused=%d (nothing crossed the wire)" % (
                received, refused)
        return True, "client snapshots received=%d refused=%d" % (received, refused)

    def check_world(self):
        rowtext = self.client.status.get("rowtext.world")
        row_val = self.client.status.get("row.world")
        if rowtext and "world=" in rowtext:
            verdict = rowtext.split("world=", 1)[1].split("  ")[0].strip()
        elif row_val:
            verdict = row_val.strip()
        elif rowtext:
            return False, "client `rowtext.world` has no `world=` token: %s" % rowtext
        else:
            return False, "client published no `world=` row"
        if "MISMATCH" in verdict.upper() or "diverged" in verdict.lower():
            return False, "client world verdict: %s" % verdict
        if "pending" in verdict.lower():
            # Not a green: the contract never resolved, so nothing downstream can be attributed to
            # replication rather than to "the two processes never agreed what world this is".
            return False, "client world verdict never resolved: %s" % verdict
        return True, "client world verdict: %s" % verdict

    # ── projection ──────────────────────────────────────────────────────────────────────────

    def check_local_projection(self):
        peak = self.client.max_of("localProj")
        if peak is None:
            return False, "no localProj column in the client CSV"
        if peak < 1:
            return False, "client localProj peaked at %d (its own player was never projected)" % peak
        return True, "client localProj peak=%d" % peak

    def check_host_projection(self):
        peak = self.host.max_of("projUnits")
        if peak is None:
            return False, "no projUnits column in the host CSV"
        if peak < 1:
            return False, "host projUnits peaked at %d (the host projected no units at all)" % peak
        return True, "host projUnits peak=%d" % peak

    def check_shared(self):
        # Every number below is the CLIENT's. The host emits unit records and receives none, so its
        # own `shared_units` is zero by construction and its `host_units` is zero by construction.
        # Reading either from the host made this assertion misdiagnose every real failure: it always
        # took the "client saw no host unit records" branch, because the host's counter it consulted
        # is permanently 0 on a healthy host too.
        client_shared = self.client.r("scalar.shared_units", 0)
        host_units = self.client.r("scalar.host_units", 0)
        local_units = self.client.r("scalar.local_units", 0)
        host_side_shared = self.host.r("scalar.shared_units", 0)

        if client_shared >= 1:
            return True, "client shared=%d (host_units=%d local_units=%d)" % (
                client_shared, host_units, local_units)
        if host_units == 0:
            return False, "client saw no host unit records at all (client host_units=0)"
        if local_units == 0:
            return False, "client local_units=0: no local unit carries an id, so nothing can resolve"
        return False, ("client shared=0 with host_units=%d local_units=%d: the two processes minted "
                       "different ids for the same units (host-side shared=%d, always 0 by design)" % (
                           host_units, local_units, host_side_shared))

    # ── room & enemies ──────────────────────────────────────────────────────────────────────

    def check_identity(self):
        """Every host record resolved — `shared >= 1` passes with 25 of 26 unmatched.

        `UnmatchedUnit` counts host records whose hash matched no local unit, and it is the counter
        that answers "the two machines hold separate instances". `UnitMirrored` counts records that
        were accepted INTO a unit. Non-zero and equal is the only shape that says every record the
        host sent became something the client can draw; the two numbers come from different paths,
        so one cannot be inferred from the other.
        """
        unmatched = self.client.r("counter.UnmatchedUnit")
        seen = self.client.r("counter.HostUnitSeen")
        mirrored = self.client.r("counter.UnitMirrored")
        no_unit = self.client.s("row.noUnit")

        if None in (unmatched, seen, mirrored) or no_unit is None:
            return False, ("identity counters absent: unmatched=%r hostUnitSeen=%r unitMirrored=%r "
                           "noUnit=%r" % (unmatched, seen, mirrored, no_unit))
        if seen < 1:
            return False, "the host sent no unit records at all (HostUnitSeen=%d)" % seen
        if unmatched != 0:
            return False, ("%d of %d host record(s) matched no local unit: the two machines hold "
                           "separate instances" % (unmatched, seen))
        if mirrored != seen:
            return False, ("%d host record(s) seen but only %d accepted into a unit: a record that "
                           "resolves and is not mirrored is a body nobody can draw"
                           % (seen, mirrored))
        if no_unit != 0:
            return False, "%d mirrored unit(s) have no unit record (noUnit=%d)" % (no_unit, no_unit)
        return True, "unmatched=0, %d/%d records mirrored, noUnit=0" % (mirrored, seen)

    def check_units(self):
        """A mirrored unit must have stood its own motor down.

        `motor` is `UnitMirror.MotorStopped`, so the healthy shape is `mirroring=N motor=N`: every
        mirrored body's motor stood down and the snapshot owns the transform. `motor=0` beside a
        non-zero `mirroring` is the flicker — the motor is still integrating the body the snapshot
        is writing. `hiddenNow` is a visibility DECISION that outlived the reason for it (a hidden
        body stays hidden for the session), and `facingContest` is both sides writing the facing in
        the same tick.
        """
        motor = self.client.s("row.motor")
        mirroring = self.client.s("row.mirroring")
        contest = self.client.s("row.facingContest")
        hidden = self.client.s("row.hiddenNow")

        if None in (motor, mirroring, contest, hidden):
            return False, ("unit readbacks absent: motor=%r mirroring=%r facingContest=%r "
                           "hiddenNow=%r" % (motor, mirroring, contest, hidden))
        if mirroring < 1:
            return False, ("the client mirrors %d units, so this invariant was never exercised"
                           % mirroring)
        if motor != mirroring:
            return False, ("%d unit(s) mirrored but only %d motor(s) stood down: the motor is still "
                           "integrating a body the snapshot owns (the flicker)"
                           % (mirroring, motor))
        if contest != 0:
            return False, "facingContest=%d: both sides wrote the facing in the same tick" % contest
        if hidden != 0:
            return False, ("hiddenNow=%d: a hide decision outlived the reason for it, and a hidden "
                           "body is invisible for the rest of the session" % hidden)
        return True, "mirroring=%d motor=%d facingContest=0 hiddenNow=0" % (mirroring, motor)

    def check_bodies(self):
        """Both sides built the peer's body, and neither failed to arm it.

        A body that exists but never armed still replicates position, so every movement assertion
        passes while the peer carries an invisible weapon. `BodyArmFailed` carries the reason code
        (0 catalog miss, 1 definition unarmed, 2 no projectile factory, 3 no mount).
        """
        problems = []
        for side in (self.host, self.client):
            built = side.r("counter.BodyBuilt")
            failed = side.s("row.failed")
            arm_failed = side.r("counter.BodyArmFailed")
            if built is None or failed is None or arm_failed is None:
                problems.append("%s: counters absent (BodyBuilt=%r failed=%r BodyArmFailed=%r)"
                                % (side.name, built, failed, arm_failed))
                continue
            if built < 1:
                problems.append("%s: built no body for its peer (BodyBuilt=0)" % side.name)
            if failed != 0:
                problems.append("%s: %d body build(s) failed" % (side.name, failed))
            if arm_failed != 0:
                problems.append("%s: %d mount(s) refused to arm" % (side.name, arm_failed))
        if problems:
            return False, "; ".join(problems)

        # Only the HOST arms the peer's mount: the client's copy of the host is a display body with
        # no simulation to drive a weapon, so asking the client for BodyArmed>=1 would be red
        # forever on a healthy run.
        host_armed = self.host.r("counter.BodyArmed")
        if host_armed is None or host_armed < 1:
            return False, ("the host never armed the peer's mount (BodyArmed=%r): the body exists "
                           "but the weapon does not" % host_armed)
        return True, "bodies built on both sides, host armed=%d, arm failures=0" % host_armed

    def check_decode(self):
        """Nothing on the wire failed to decode, and no pose was dropped for want of a rig."""
        problems = []
        for side in (self.host, self.client):
            for key in ("row.decodeFail", "row.recvFail", "row.undelivered"):
                value = side.s(key)
                if value is None:
                    problems.append("%s: %s absent" % (side.name, key))
                elif value != 0:
                    problems.append("%s: %s=%d" % (side.name, key, value))
            for counter in ("counter.AnimPoseNoRig", "counter.AnimPoseRefused"):
                value = side.r(counter)
                if value is None:
                    problems.append("%s: %s absent" % (side.name, counter))
                elif value != 0:
                    problems.append("%s: %s=%d" % (side.name, counter, value))
        if problems:
            return False, "; ".join(problems)
        return True, "decodeFail=0 recvFail=0 undelivered=0 on both sides, no pose dropped"

    def check_tick_exceptions(self):
        """A tick that threw is caught and counted, so the run still finishes - and still "passes".

        `PfeScenarioTest.Update` wraps every tick in a try/catch and logs only the first three, so
        an exception during the netcheck phases is invisible in every artifact except the log: the
        phases would then be judged on readbacks that quietly stopped moving.
        """
        hits = []
        seen = 0
        for side in (self.host, self.client):
            if not side.log_text:
                continue
            seen += 1
            for line in side.log_text.splitlines():
                if "[Scenario] tick threw" in line or "Unhandled exception" in line:
                    hits.append("%s: %s" % (side.name, line.strip()))
        if hits:
            return False, "; ".join(hits)
        if seen == 0:
            return False, "no player logs in the run directory, so nothing was scanned"
        return True, "no scenario tick threw on either side"

    def check_room(self):
        scene = self.client.status.get("scene")
        room = self.client.status.get("row.room")
        applied = self.client.last("roomTxApplied")
        host_applied = self.host.last("roomTxApplied")

        if not self.room_requested:
            # No transition was asked for, so "no transition was applied" is the expected result.
            # Asserting on it here failed every default run by design - the harness was reporting the
            # absence of a step it had deliberately not requested. What still has to hold is that each
            # side HAS a room: with no active room the projection has nowhere to put a unit, and every
            # later enemy assertion would be describing that instead of replication.
            if room in (None, "", "none"):
                return False, ("no transition requested, but the client has no active room either "
                               "(row.room=%r, scene=%r)" % (room, scene))
            return True, "no transition requested (by design); client room=%s scene=%s" % (
                room, scene)

        # A count of ONE is not evidence of the requested transition: every client declares its boot
        # room on join (PublishLocalRoomTransition is id-change based and fires once as soon as the
        # local room resolves), and the host applies that declaration before the request is ever made.
        # So "the requested transition was applied" means the host's counter moved PAST the boot
        # declaration. This assertion passed on applied=1 for a run whose teleport had been refused
        # outright, which is the same false green the phase machine was fixed for.
        if host_applied is not None and host_applied < 2:
            return False, ("host roomTxApplied=%d: that is the boot declaration every client sends on "
                           "join, not the transition this run requested" % host_applied)

        if room in (None, "", "none"):
            # No active room means the projection has nowhere to put a unit; whatever the enemy
            # assertion says after this is about the room, not about replication.
            return False, "client has no active room (row.room=%r, scene=%r)" % (room, scene)

        if applied is not None and applied >= 0:
            return True, "client applied=%d host applied=%d room=%s scene=%s" % (
                applied, host_applied if host_applied is not None else -1, room, scene)
        return True, "client room=%s scene=%s (transition counter not in the CSV)" % (room, scene)

    # ── the optional suite steps ───────────────────────────────────────────────────────────────

    def check_suite_vocabulary(self):
        """Every step the run was asked for must be a step the checker knows how to verify.

        Without this, an unrecognised token is invisible: `check_move` asks `"move" not in self.suite`
        and reports "not requested" when it is absent, so `--suite mov` produced a verdict in which
        every step assertion passed by not running. The step the typo meant was never tested, and
        nothing in the output said so.

        This is also the assertion that makes `all` meaningful: if `all` expanded to less than the
        vocabulary, the missing step would be "not requested" rather than "asked for and unverified",
        and the two are indistinguishable downstream.
        """
        if self.suite_unknown:
            return False, ("the run asked for step(s) the checker cannot verify: %s (known: %s)"
                           % (", ".join(self.suite_unknown), ", ".join(KNOWN_SUITE_STEPS)))
        if self.suite:
            return True, "verifying %s" % ", ".join(self.suite)
        return True, "no optional steps requested"

    def check_room_match(self):
        """Both sides must name the SAME room.

        `room/transition-applied` is satisfied by one side's own counter moving, and that counter can
        move while the peer still draws the old room - which is exactly what a player reports as "we
        are in different rooms". No per-side counter can see it, because each side is reporting its
        own truth. Comparing the two is the only assertion that can.

        Composed deliberately with the assertion above: this one proves the two sides AGREE, that one
        proves a transition HAPPENED. Neither implies the other, and a run can pass either alone.
        """
        rooms = {}
        for side in (self.host, self.client):
            room = side.status.get("row.room")
            if room in (None, "", "none"):
                return False, ("%s published no active room (row.room=%r): there is nothing to agree on"
                               % (side.name, room))
            rooms[side.name] = room

        if rooms["host"] != rooms["client"]:
            return False, ("the two sides are in different rooms: host=%s client=%s"
                           % (rooms["host"], rooms["client"]))
        return True, "both sides in room %s" % rooms["host"]

    def check_move(self):
        """The peer's BODY must have travelled, not merely the local player.

        The scenario CSV carries two positions per frame: `posX`/`posY` is this machine's own player,
        `peerX`/`peerY` is where this machine draws the peer. A move step that only looked at the
        local column would pass on a machine whose commands never left it, so both are required - and
        they are compared separately so the failure says which link broke.

        Both sides are checked, because both walk: the host proving it saw the client move and the
        client proving it saw the host move are different assertions about different directions of
        the same wire.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        for side in (self.host, self.client):
            rows = _step_rows(side.csv, PHASE_MOVE)
            if len(rows) < 2:
                problems.append("%s: only %d row(s) in the move phase, so nothing was walked"
                                % (side.name, len(rows)))
                continue

            local = _quantised(_displacement(rows[0], rows[-1], "posX", "posY"))
            if local is None:
                problems.append("%s: posX/posY missing from the move rows" % side.name)
            elif local < MOVE_MIN_WORLD:
                problems.append("%s: its own player moved %.3f units, below the %.2f threshold: the "
                                "walk itself never happened" % (side.name, local, MOVE_MIN_WORLD))

            # The peer's body does not exist on the step's first ticks: the scenario writes NaN until
            # a body row carries a position, and BodyBuilt lands within a frame or two of the enemy
            # phase ending. Measuring from rows[0] therefore read None and reported "never published"
            # about a body that appeared a frame later and then tracked the walk correctly. So the
            # peer's track is measured across the rows that HAVE a position, and the failure is
            # "fewer than two such rows" - which is the honest statement that there is no track.
            peer_rows = [r for r in rows if _has_coord(r, "peerX", "peerY")]
            if len(peer_rows) < 2:
                problems.append("%s: peerX/peerY published on only %d of %d move row(s), so the "
                                "peer's body has no measurable track"
                                % (side.name, len(peer_rows), len(rows)))
            else:
                peer = _quantised(_displacement(peer_rows[0], peer_rows[-1], "peerX", "peerY"))
                if peer is None:
                    problems.append("%s: peerX/peerY missing from the move rows" % side.name)
                elif peer < MOVE_MIN_WORLD:
                    problems.append("%s: the peer's body moved only %.3f units (threshold %.2f): the "
                                    "movement did not replicate" % (side.name, peer, MOVE_MIN_WORLD))

        if problems:
            return False, "; ".join(problems)
        return True, "both sides walked and both saw the peer's body follow"

    def check_walk_input(self):
        """The walk must have been DRIVEN by the key, not by the body being pushed.

        `move/peer-followed` measures displacement and cannot tell a walk from a depenetration: a
        body squeezed out of a wall travels a few pixels with no input at all, and a body falling
        through the floor travels a great deal. The scenario writes the RAW move axis per frame
        (`inputX`, before either gate), so the displacement can be attributed - if no move-phase row
        carried a non-zero axis, then something other than the key moved the body.

        Measured 2026-12-06: the host's body covered 0.1536 units in 8 frames at the very end of the
        move phase and then stopped dead for the remaining 1700 frames, which is the shape of a body
        being pushed out of geometry rather than walking. This assertion is what separates the two.

        A missing column is a FAILURE, not a skip. "The CSV has no input column" is not evidence that
        the walk was driven - it is the absence of the only evidence there is, and passing on it
        would be a pass that cannot fail.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        peaks = {}
        for side in (self.host, self.client):
            # The STRICT move-phase window, not `_step_rows`: the decision frame belongs to the phase
            # the machine moved into, so counting its input would let a run whose key was released at
            # the boundary pass on the next phase's keystroke.
            rows = [r for r in side.csv if _as_int(r.get("phase")) == PHASE_MOVE]
            if not rows:
                problems.append("%s: no move rows at all, so no walk to attribute" % side.name)
                continue
            if "inputX" not in rows[0]:
                problems.append("%s: the move rows carry no inputX column, so nothing says the walk "
                                "was driven by the key" % side.name)
                continue
            peak = 0.0
            for row in rows:
                value = _coord(row, "inputX")
                if value is not None:
                    peak = max(peak, abs(value))
            peaks[side.name] = peak
            if peak <= 0.01:
                problems.append("%s: the move axis was at rest for every move-phase row (peak "
                                "|inputX|=%.3f), so the body was moved by something other than the key"
                                % (side.name, peak))

        if problems:
            return False, "; ".join(problems)
        return True, "both sides held the move axis (host peak |inputX|=%.3f, client %.3f)" % (
            peaks.get("host", 0.0), peaks.get("client", 0.0))

    def check_overlay(self):
        """No interface may be left on screen through the steady window.

        The PipBuck is not an overlay in the cosmetic sense. `PipBuckManager` acquires the interface
        pause gate when it opens, and the gate stops the room stepping - so every row inside that
        window describes a frozen world, and a run that keeps the device up through its steady
        window is measuring the device. The harness presses Tab to close it (gated on the device's
        own `IsOpen`, because the key is a toggle), so a correct run spends at most a press plus its
        cooldown here.

        Measured 2026-12-09 22:51: the device opened at row 1910 of 2154 - an attack click with a
        vendor under the cursor opened its trade page - and stayed open until the run gave up. The
        checker could not see it: `paused` was the only trace, and `paused` is also S.A.T.S. That is
        what `pipOpen` is for.

        The other two blockers are REPORTED, not failed on. A cutscene control lock is the game
        holding the player on purpose, and a run that fails because the campaign had something to
        say is a false red; the counts are printed because they are the answer to "why did the walk
        not happen", which is the question this family of columns exists to answer.
        """
        problems = []
        facts = []
        for side in (self.host, self.client):
            rows = [r for r in side.csv if _as_int(r.get("phase")) in STEADY_PHASES]
            if not rows:
                continue
            if "pipOpen" not in rows[0]:
                # Not a skip dressed as a pass: the schema gate above has already refused a player
                # that cannot write this column, so reaching here means the column is genuinely
                # absent from a file that claims to have it.
                problems.append("%s: the steady rows carry no pipOpen column, so nothing says "
                                "whether an interface was on screen" % side.name)
                continue

            longest = run = 0
            open_rows = 0
            for row in rows:
                if _as_int(row.get("pipOpen")) == 1:
                    run += 1
                    open_rows += 1
                    longest = max(longest, run)
                else:
                    run = 0

            script_rows = sum(1 for r in rows if _as_int(r.get("scriptLock")) == 1)
            modal_rows = sum(1 for r in rows if _as_int(r.get("modalBlocked")) == 1)
            facts.append("%s: PipBuck on %d/%d steady row(s) (longest run %d), "
                         "cutscene lock %d, modal popup %d"
                         % (side.name, open_rows, len(rows), longest, script_rows, modal_rows))

            if longest > PIP_OPEN_BUDGET_ROWS:
                problems.append("%s: the PipBuck was on screen for %d consecutive steady rows "
                                "(budget %d): the pause gate froze the world for that window, so "
                                "the rows inside it measure a device rather than the game"
                                % (side.name, longest, PIP_OPEN_BUDGET_ROWS))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(facts) if facts else "no steady rows to judge"

    def check_fire(self):
        """The peer must have SEEN the shot, and the two sides see it through different evidence.

        The host owns the peer's simulated body, so its evidence is rounds that body actually fired
        (`peerShots`). The client owns a display body with no simulation behind it, so its evidence is
        the fire clip being triggered (`peerFire`), a round arriving on the stream
        (`counter.ProjectileAccepted`), or a view being built for one (`peerProjectiles`). Demanding
        the same token of both sides is the mistake that made earlier gates unsatisfiable on one role.

        Read from the CSV SERIES rather than a sidecar row, and that is not a stylistic choice. The
        host outlives the client, the client's departure destroys the peer body, and the panel the
        sidecar is harvested from then has no body row left to carry `shots=`. The evidence is real
        but it exists only in the frames before the disconnect, so the series is the only place it
        survives. A sidecar row read once at the end reported "row.shots absent" on every healthy
        run - a failure about the artifact, not about replication.
        """
        if "fire" not in self.suite:
            return True, "the fire step was not requested"

        host_shots = self.host.max_of("peerShots")
        client_fire = self.client.max_of("peerFire")
        # `projCaptured` used to stand here and could not work: it is the LOCAL projector's count, so
        # on the client it counts what this machine projected, not what arrived from the host.
        # `ProjectileAccepted` is bumped by the remote-projectile display itself, once per applied
        # state of a round that came off the wire.
        client_accepted = self.client.r("counter.ProjectileAccepted")
        # The third client signal, and the one that is a CSV SERIES rather than a single number:
        # projectile views built for rounds from the stream. Measured 2026-12-06 the client's
        # `peerFire` was 0 for an entire healthy run while 701 of these were spawned, so the clip is
        # not a signal a client can be held to on its own.
        client_views = self.client.max_of("peerProjectiles")

        problems = []
        if host_shots is None:
            problems.append("host: no peerShots column, so nothing says the peer's body fired")
        elif host_shots < 1:
            problems.append("host: the peer's body fired 0 rounds (max peerShots=%d)" % host_shots)

        if client_fire is None and client_accepted is None and client_views is None:
            problems.append("client: none of peerFire, counter.ProjectileAccepted or peerProjectiles "
                            "is published, so nothing says the host's shot reached it")
        elif not ((client_fire or 0) >= 1 or (client_accepted or 0) >= 1 or (client_views or 0) >= 1):
            problems.append("client: no fire clip, no accepted remote round and no remote round "
                            "displayed (peerFire=%r accepted=%r views=%r)"
                            % (client_fire, client_accepted, client_views))

        if problems:
            return False, "; ".join(problems)
        return True, ("host saw %d round(s) from the peer; client saw peerFire=%s accepted=%s "
                      "views=%s" % (host_shots, client_fire, client_accepted, client_views))

    def check_enemies(self):
        sync_peak = self.client.max_of("sync")
        host_units = self.client.r("scalar.host_units", 0)
        pose = self.client.r("counter.AnimPoseApplied", 0)

        if sync_peak is None:
            return False, "no sync column in the client CSV"
        # `sync` counts stamped units on the client, local player included. More than one stamped unit
        # while the host has named at least one unit record is the concrete meaning of "an enemy
        # arrived"; either number alone can be true on a run where nothing was replicated.
        if sync_peak < 2:
            return False, "client sync peaked at %d (only the local player was ever stamped)" % sync_peak
        if host_units < 1:
            return False, "client saw 0 host unit records (nothing to mirror)"
        return True, "client sync peak=%d host_units=%d poses applied=%d" % (
            sync_peak, host_units, pose)

    # ── scenario ────────────────────────────────────────────────────────────────────────────

    def check_phases(self):
        # The summary file is a convenience that names the run; the CSV's last `phase` column is the
        # authority on where the run ended. Asserting on the summary's presence would make this the
        # one assertion a fixture cannot supply, i.e. a check that fails for a reason unrelated to
        # the build.
        #
        # The numbering itself is checked FIRST. The suite phases were inserted before `hold`, so 14
        # and 15 changed meaning; without this guard an older player's finished run reads as "the run
        # ended in the fire phase", which is a confident statement about a run that finished cleanly.
        # A stale player must be reported as a stale player.
        for side in (self.host, self.client):
            written = side.s("phase_schema")
            if written is None:
                return False, ("%s publishes no phase_schema, so its phase numbers are from a build "
                               "that predates the suite steps: rebuild the player (this checker reads "
                               "14=move, 15=fire, 16=hold, 17=done)" % side.name)
            if written < PHASE_SCHEMA:
                return False, ("%s writes phase_schema=%d but this checker reads %d: the player is "
                               "older than the harness. Rebuild it - phase 14/15 mean different "
                               "things in the two numberings." % (side.name, written, PHASE_SCHEMA))

        stalled = []
        for side in (self.host, self.client):
            if not side.csv:
                stalled.append("%s: no CSV rows" % side.name)
                continue
            last_phase = int(side.csv[-1].get("phase", "-1"))
            if last_phase == PHASE_FAILED:
                stalled.append("%s: run ended in the failure phase" % side.name)
            if last_phase not in (PHASE_DONE,):
                stalled.append("%s: final phase %d (%s)" % (
                    side.name, last_phase, PHASES.get(last_phase, "?")))
        if stalled:
            return False, "; ".join(stalled)
        return True, "both sides reached phase %d (%s)" % (PHASE_DONE, PHASES[PHASE_DONE])

    # ── Phase 2: sync accuracy, smoothness, visual invariants ────────────────────────────────

    def _wan(self):
        """True when this run installed the fault injector at all.

        Presence, not value: the `wireFault` row is published only when the injector exists, and
        `lag=0` is a legal configuration of an injector that is still jittering and dropping. Reading
        the value would call a `-JitterMs 30` run "LAN" and hold it to the LAN bounds.
        """
        for side in (self.host, self.client):
            if "row.lag" in side.status or "row.jitter" in side.status:
                return True
        return False

    def _settled_rows(self, side):
        """The rows of the settled window: `hold` if the run has one, else the last steady phase.

        Hold is where both bodies are stationary and the interpolator has had seconds to converge, so
        a residual there is a real disagreement rather than the interpolation window.

        <para><b>Why not the last `move` rows.</b> That was the first fallback and it is the wrong
        one: the final frames of the walk are the LEAST settled instant there is - the body has just
        stopped and the interpolator has had no time to converge on the last sample. Measured
        2026-12-09 on a real run: reading `move[-3:]` reported the client drawing the host 40.5 px
        away, while one phase later the same pair agreed to 0.45 px. The host had walked 0.87 units
        and the client's copy was still catching up; the "disagreement" was the interpolation doing
        its job. A run that reached `fire` therefore has a far better settled window than a run that
        did not, and the fallback should prefer it.

        `move[-3:]` survives only for a run that died inside the walk, where it is the closest thing
        to a settled window that exists - and the caller is told which window was used.
        """
        hold = [r for r in side.csv if _as_int(r.get("phase")) == PHASE_HOLD]
        if hold:
            return hold, "hold"
        for phase in (PHASE_FIRE, PHASE_MOVE):
            rows = [r for r in side.csv if _as_int(r.get("phase")) == phase]
            if rows:
                return rows[-3:], PHASES.get(phase, "?")
        return [], "none"

    def check_position_agreement(self):
        """The host's authoritative position and the machine drawing it must be the same place.

        Two directions of the same wire, and they are different assertions:
            host posX/posY  vs  client peerX/peerY   -> does the CLIENT draw the host where it is
            client posX/posY vs  host peerX/peerY    -> does the HOST draw the client where it is

        Every movement assertion above measures a DISPLACEMENT, and a displacement is blind to a
        constant offset: a peer drawn 400 px away that walks 0.9 units in step with the truth passes
        `move/peer-followed` perfectly. This is the assertion that sees the offset.

        Measured on the settled window, not during the walk. While both bodies are moving they are
        legitimately a snapshot apart - that is what interpolation IS - and holding a moving pair to
        a settled bound would fail every healthy run for doing its job.
        """
        wan = self._wan()
        tolerance = (POSITION_AGREE_PX_WAN if wan else POSITION_AGREE_PX_LAN) / PIXELS_PER_UNIT

        problems = []
        worst = 0.0
        window = None
        for owner, viewer, label in ((self.host, self.client, "client draws the host"),
                                     (self.client, self.host, "host draws the client")):
            owner_rows, owner_window = self._settled_rows(owner)
            viewer_rows, _ = self._settled_rows(viewer)
            window = owner_window
            if not owner_rows or not viewer_rows:
                problems.append("%s: %s has no settled rows, so there is nothing to compare"
                                % (label, owner.name if not owner_rows else viewer.name))
                continue
            truth = owner_rows[-1]
            drawn = viewer_rows[-1]
            if not _has_coord(truth, "posX", "posY"):
                problems.append("%s: %s published no posX/posY in its settled window"
                                % (label, owner.name))
                continue
            if not _has_coord(drawn, "peerX", "peerY"):
                problems.append("%s: %s published no peerX/peerY in its settled window, so it drew "
                                "no peer body at all" % (label, viewer.name))
                continue
            dx = _coord(truth, "posX") - _coord(drawn, "peerX")
            dy = _coord(truth, "posY") - _coord(drawn, "peerY")
            drift = (dx * dx + dy * dy) ** 0.5
            worst = max(worst, drift)
            if drift > tolerance:
                problems.append("%s: %.1f px apart (%s at %.3f,%.3f; %s draws it at %.3f,%.3f)"
                                % (label, drift * PIXELS_PER_UNIT,
                                   owner.name, _coord(truth, "posX"), _coord(truth, "posY"),
                                   viewer.name, _coord(drawn, "peerX"), _coord(drawn, "peerY")))

        if problems:
            return False, "; ".join(problems)
        return True, ("worst disagreement %.1f px over the %s window (bound %.0f px%s)"
                      % (worst * PIXELS_PER_UNIT, window or "?",
                         tolerance * PIXELS_PER_UNIT, ", WAN" if wan else ""))

    def check_smoothness(self):
        """The peer's body must move like a body, not like a rubber band.

        Two faults, both invisible to `move/peer-followed` because it only reads the endpoints:

        BACKTRACK  the drawn position reverses while the body is travelling one way. A little is the
                   interpolator easing onto a new sample; a sustained reversal is the reconciler and
                   the interpolator fighting, and it is what a player calls rubber banding.
        TELEPORT   a frame in which the drawn position does not move at all, followed by one that
                   jumps SMOOTH_TELEPORT_PX. That is a stall-then-snap: the samples stopped arriving
                   and the display was corrected in one step.

        The window is the peer's OWN travel (see `_travel_window`), not the frames on which the local
        move key was held. Those are different windows in a real run - the two machines do not walk
        at the same time - and keying on the local input made this gate report "the peer never moved"
        about a walk that had replicated perfectly.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        summary = []
        for side in (self.host, self.client):
            rows = _travel_rows(side.csv, "peerX", "peerY")
            if not rows:
                problems.append("%s: the peer's body never moved anywhere in the steady window, so "
                                "there is no shape to judge" % side.name)
                continue
            if len(rows) < 8:
                problems.append("%s: the peer's body was only in motion for %d row(s), so there is "
                                "no shape to judge" % (side.name, len(rows)))
                continue

            steps = []
            for prev, cur in zip(rows, rows[1:]):
                steps.append((_coord(cur, "peerX") - _coord(prev, "peerX"),
                              _coord(cur, "peerY") - _coord(prev, "peerY")))

            # Direction, per step, as the sign of the dominant axis of the FIRST non-zero step. The
            # walk is one axis in practice; taking the dominant one keeps this working if the
            # scenario ever walks diagonally.
            forward = None
            for dx, dy in steps:
                if abs(dx) > 1e-6 or abs(dy) > 1e-6:
                    forward = (1 if dx > 0 else -1, 1 if dy > 0 else -1)
                    break
            if forward is None:
                problems.append("%s: the peer's body never moved at all during the walk" % side.name)
                continue

            reversals = 0
            for dx, dy in steps:
                if abs(dx) <= 1e-6 and abs(dy) <= 1e-6:
                    continue
                if (dx * forward[0] < -1e-6) or (dy * forward[1] < -1e-6):
                    reversals += 1
            fraction = reversals / float(len(steps))
            if fraction > SMOOTH_BACKTRACK_FRACTION:
                problems.append("%s: the peer's body reversed direction on %d of %d travel frames "
                                "(%.0f%%, bound %.0f%%): that is rubber banding, not a walk"
                                % (side.name, reversals, len(steps), fraction * 100.0,
                                   SMOOTH_BACKTRACK_FRACTION * 100.0))

            stalls = 0
            teleport_px = SMOOTH_TELEPORT_PX / PIXELS_PER_UNIT
            for i in range(len(steps) - 1):
                dx, dy = steps[i]
                if abs(dx) > 1e-6 or abs(dy) > 1e-6:
                    continue
                ndx, ndy = steps[i + 1]
                if (ndx * ndx + ndy * ndy) ** 0.5 > teleport_px:
                    stalls += 1
            if stalls:
                problems.append("%s: %d stall-then-jump frame(s) (a frame with no movement followed "
                                "by one over %.0f px): the samples stopped and the display was "
                                "corrected in one step" % (side.name, stalls, SMOOTH_TELEPORT_PX))

            travel = _displacement(rows[0], rows[-1], "peerX", "peerY") or 0.0
            summary.append("%s %.0f px of travel over %d frames, %d reversal(s), %d jump(s)"
                           % (side.name, travel * PIXELS_PER_UNIT, len(steps), reversals, stalls))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_move_overlap(self):
        """Both machines must be walking at the same TIME, not merely eventually.

        Every other move assertion survives a skewed pair: a displacement only needs the peer to have
        moved at some point, and `sync/peer-position-agrees` only needs a settled instant afterwards.
        Smoothness and animation do not - they ask what the peer's body did while it was travelling,
        and if the two sides never travel together those questions are answered about a body that was
        standing still.

        The test is local and needs no shared clock: within ONE process's own CSV, the rows where MY
        body moved must overlap the rows where the PEER's body moved. Two processes that walk at
        different times fail this on the side that walked first, and the message names both windows.

        Measured 2026-12-09 on a real run, and this is why the assertion exists: the host's walk was
        rows 2..3222 and the client's body did not start moving until row 3298, because the client's
        own body does not attach until ~10 s of its boot while the host's is live immediately. Every
        input-held row on the host had a stationary peer, and three assertions went red about a
        replication link that was working.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        summary = []
        for side in (self.host, self.client):
            # ONE index space for both tracks: a window measured over per-column selections would be
            # in a different coordinate system on each side of the comparison, and the overlap test
            # would then be comparing indices that do not line up.
            shared = [r for r in side.csv
                      if _as_int(r.get("phase")) in STEADY_PHASES
                      and _has_coord(r, "posX", "posY") and _has_coord(r, "peerX", "peerY")]
            if not shared:
                problems.append("%s: no row carries both a position and a peer position, so the two "
                                "walks cannot be lined up" % side.name)
                continue
            mine = _travel_window(side.csv, "posX", "posY", selection=shared)
            theirs = _travel_window(side.csv, "peerX", "peerY", selection=shared)
            if mine is None:
                problems.append("%s: this side's own body never moved, so the peer had nothing to "
                                "follow (see move/input-arrived)" % side.name)
                continue
            if theirs is None:
                problems.append("%s: the peer's body never moved, so there is no walk to line up "
                                "(see move/peer-followed)" % side.name)
                continue
            _, my_first, my_last = mine
            _, peer_first, peer_last = theirs
            # Overlap of the ACTUAL MOTION INTERVALS, strictly interior. Two ranges that merely touch
            # (my last motion step at the same index as the peer's first, so overlap_start == overlap_end)
            # are one stopping as the other starts, which is the skew this assertion catches.
            #
            # Exact single-frame index intersection (`set(my_moves) & set(peer_moves)`) fails healthy
            # unthrottled `-Perf` runs: `posX` steps at 30 Hz (SimTick, every ~20 render frames at
            # 600+ FPS) while `peerX` steps at 4 Hz (the debug panel's 0.25 s rebuild, every ~165
            # frames). Measured 2026-12-11: host walked rows 164..1774 while peer moved 288..1823
            # (92% simultaneous overlap, 65 local and 9 peer steps inside [288, 1774]), yet exact
            # same-frame coincidence was 0. Requiring `overlap_start < overlap_end` over actual
            # motion indices AND motion steps from BOTH sides inside that shared interval proves
            # simultaneous travel at any frame rate while still failing both disjoint and
            # boundary-touching walks.
            my_moves = _motion_indices(shared, "posX", "posY")
            peer_moves = _motion_indices(shared, "peerX", "peerY")
            overlap_start = max(my_moves[0], peer_moves[0])
            overlap_end = min(my_moves[-1], peer_moves[-1])
            mine_in = [i for i in my_moves if overlap_start <= i <= overlap_end]
            peer_in = [i for i in peer_moves if overlap_start <= i <= overlap_end]
            if not (overlap_start < overlap_end and mine_in and peer_in):
                problems.append("%s: this side walked on rows %d..%d but the peer's body moved on "
                                "rows %d..%d, with no overlapping travel - the two machines did not "
                                "walk together, so nothing here says how the peer's body behaves "
                                "while it is being driven"
                                % (side.name, my_first, my_last, peer_first, peer_last))
                continue
            summary.append("%s walked %d..%d, peer %d..%d, overlap %d..%d (%d/%d steps)"
                           % (side.name, my_first, my_last, peer_first, peer_last,
                              overlap_start, overlap_end, len(mine_in), len(peer_in)))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_reconcile(self):
        """The client's own correction must be small, and must not fire in settled play.

        `reconcileErrPx` is the distance `PfeLocalPlayerReconciler.Reconcile` is working on and
        `reconcileSnaps` is the number of times it gave up on the smooth path. Both are published on
        the panel and copied into the client's CSV per frame.

        The snap count is CUMULATIVE from session start, so the assertion measures the DELTA across
        the steady window. Comparing the absolute value failed every run that had requested a room
        transition - the transition itself snaps, legitimately, in the enter-room phase - which is
        why the delta is the only shape of this question that means what it says.
        """
        client = self.client
        if "reconcileSnaps" not in (client.csv[0] if client.csv else {}):
            return False, ("the client CSV carries no reconcileSnaps column: this player is older "
                           "than the checker (schema %s, expected %s)"
                           % (client.status.get("net_csv_schema", "?"), NET_CSV_SCHEMA))

        rows = [r for r in client.csv if _as_int(r.get("phase")) in STEADY_PHASES]
        snaps = [_as_int(r.get("reconcileSnaps")) for r in rows]
        snaps = [s for s in snaps if s is not None and s >= 0]
        if len(snaps) < 2:
            return False, ("the client published %d reconcile sample(s) in the steady window, so the "
                           "correction was never exercised" % len(snaps))

        delta = snaps[-1] - snaps[0]
        budget = RECONCILE_SNAP_BUDGET_WAN if self._wan() else RECONCILE_SNAP_BUDGET_LAN
        if delta > budget:
            return False, ("the client snapped %d time(s) during the steady window (budget %d): the "
                           "correction is abandoning the smooth path in settled play"
                           % (delta, budget))

        errors = [_coord(r, "reconcileErrPx") for r in rows]
        errors = [e for e in errors if e is not None and e >= 0]
        p95 = _percentile(errors, 0.95)
        bound = RECONCILE_ERR_P95_PX_WAN if self._wan() else RECONCILE_ERR_P95_PX_LAN
        if p95 is None:
            return False, "the client published no reconcileErrPx in the steady window"
        if p95 > bound:
            return False, ("the client's reconcile error p95 is %.1f px (bound %.0f px): it is "
                           "permanently out of agreement with the host"
                           % (p95, bound))
        return True, "snaps +%d (budget %d), err p95 %.1f px (bound %.0f px), %d sample(s)" % (
            delta, budget, p95, bound, len(errors))

    def check_animation(self):
        """The peer's animation must ADVANCE while its body travels.

        `animFrames` is `PfeRemoteBody.AnimationFrameChanges` - frames the body's rig actually moved
        to. `anim=` counts poses that took, which a single frozen pose also does, so a body drawn at
        frame 0 for the whole run satisfies every position assertion and every pose counter while
        being a still image. This is the only readback that can tell the two apart.

        The number is SHAPE-AWARE, and both halves are needed: a view body counts applied pose
        deltas (it is drawn from snapshots), a simulated host body counts its own rig's frame
        changes (it animates under its own driver and never applies a snapshot). Before that split
        the host published the view counter, which is structurally 0 on that path - so a host row
        read "0 frames over 473 px" for a body that was animating correctly, and this assertion
        could only ever have judged the client.

        Measured over the peer's OWN travel (`_travel_window`), and only when that travel is worth
        judging: a body that stepped 15 px over half a second may legitimately have stayed on one
        frame, and calling that "a still image" is a confident diagnosis of a walk that barely
        happened. Below `ANIM_MIN_TRAVEL_UNITS` this reports that it could not judge - which is not a
        pass that cannot fail, because the moment the peer really walks (the healthy case, and the
        fixture's) the gate is decisive.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        summary = []
        for side in (self.host, self.client):
            rows = _travel_rows(side.csv, "peerX", "peerY")
            if not rows:
                problems.append("%s: the peer's body never moved anywhere in the steady window, so "
                                "its animation was never exercised (see move/peer-followed)"
                                % side.name)
                continue
            travel = _displacement(rows[0], rows[-1], "peerX", "peerY") or 0.0
            values = [_as_int(r.get("animFrames")) for r in rows]
            values = [v for v in values if v is not None and v >= 0]
            if not values:
                problems.append("%s: no animFrames column beside the peer's travel, so nothing says "
                                "whether its animation ran" % side.name)
                continue
            advance = max(values) - min(values)
            if travel < ANIM_MIN_TRAVEL_UNITS:
                summary.append("%s not judged: the peer travelled only %.0f px (needs %.0f), "
                               "animation advanced %d frame(s) over it"
                               % (side.name, travel * PIXELS_PER_UNIT,
                                  ANIM_MIN_TRAVEL_UNITS * PIXELS_PER_UNIT, advance))
                continue
            if advance < 1:
                # Name the path the number came from. On the host this is the simulated body's own
                # rig (a frozen body: the driver never advanced, or it has no assembler); on the
                # client it is the applied-pose stream (a frozen POSE: the host's PoseFrame never
                # changed, which is a capture fault rather than a draw fault).
                path = ("the simulated body's own rig" if side is self.host
                        else "the applied pose stream")
                problems.append("%s: the peer's animation advanced 0 frames over %.0f px of travel "
                                "across %d row(s) on %s: the body is a still image"
                                % (side.name, travel * PIXELS_PER_UNIT, len(values), path))
                continue
            summary.append("%s +%d frames over %.0f px" % (side.name, advance,
                                                           travel * PIXELS_PER_UNIT))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_camera(self):
        """The camera must stay on its own player, at one framing, for the whole run.

        The camera was the one view element nothing observed: `PfeScenarioTest` publishes the peer's
        position, its facing, its animation and its gun, but not where the picture is pointed. That
        gap is why play-test #13's "the client's view dropped" could only be described from the video
        - and a pixel shift measured in a 640x360 capture cannot say whether the camera left the
        player (a follow defect) or the view zoomed out (a mode defect).

        Three readbacks, three different faults:
          * `camera.max_dist` - how far the camera ever got from its player. A follow defect.
          * `camera.follows_player` - whether the driver's target IS the player at all.
          * `camera.ortho_min/max` - whether the framing changed. Only `CameraFollow`'s room-static
            branch writes orthographic size, so a change means that branch engaged, which repositions
            the camera too.
        """
        problems = []
        summary = []
        for side in (self.host, self.client):
            # Read from the STATUS sidecar, not the forensics report: these are written by
            # PfeNetCheck.BuildStatus beside `net_csv_schema`, and `r()` reads the other artifact.
            # Floats, so `s()` (int-only) would turn every one of them into a missing key.
            dist = _float(side.status.get("camera.max_dist"), -1.0)
            if dist < 0.0:
                problems.append("%s: the sidecar carries no camera readback (camera.max_dist), so "
                                "nothing says where this machine's view was pointed" % side.name)
                continue

            # ONE claim - "the camera is on this machine's player" - and every way of being off it
            # reported together. Three separate gates would need three controls to prove each can
            # fail, and only one of them describes a fault that has actually happened; reporting
            # them as one failure with a message that names the cause keeps the gate honest and the
            # diagnosis specific.
            faults = []
            static = side.s("camera.static") == 1
            where = " while the room-static branch was engaged" if static else ""

            if side.s("camera.follows_player") == 0:
                target = side.status.get("camera.target") or "something else"
                faults.append("the driver is following %s, not the local player" % target)

            lo = _float(side.status.get("camera.ortho_min"), -1.0)
            hi = _float(side.status.get("camera.ortho_max"), -1.0)
            if lo > 0.0 and hi > 0.0 and hi > lo * CAMERA_MAX_ZOOM_RATIO:
                faults.append("the view zoomed from ortho %.2f to %.2f (ratio %.2f, bound %.2f)%s"
                              % (lo, hi, hi / lo, CAMERA_MAX_ZOOM_RATIO, where))

            if dist > CAMERA_MAX_DIST_UNITS:
                frame = side.s("camera.max_dist_frame")
                faults.append("it was %.2f units from its player at frame %s (bound %.2f)%s"
                              % (dist, frame if frame is not None else "?",
                                 CAMERA_MAX_DIST_UNITS, where))

            if faults:
                problems.append("%s: the camera left the body it is supposed to follow - %s"
                                % (side.name, "; ".join(faults)))
                continue

            summary.append("%s max %.2f units, ortho %.2f-%.2f" % (side.name, dist, lo, hi))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_facing(self):
        """The peer must be drawn facing the way it walks, and both machines must agree.

        `facingLocal` is the sign of this machine's OWN body root scale; `facingPeer` is the sign of
        the peer body's root - the same convention the session writes on both body shapes, so the two
        numbers are directly comparable.

        Both sides are given the SAME direction keys by the move step, so both bodies walk the same
        way and the two facings must match. A mismatch means one machine drew the peer facing the
        wrong way; a 0 means the token was absent. Neither is visible in a position series, because a
        flipped sprite stands in exactly the right place.
        """
        if "move" not in self.suite:
            return True, "the move step was not requested"

        problems = []
        summary = []
        for side in (self.host, self.client):
            rows = [r for r in side.csv if _as_int(r.get("phase")) == PHASE_MOVE]
            pairs = [(_as_int(r.get("facingLocal")), _as_int(r.get("facingPeer"))) for r in rows]
            pairs = [(a, b) for a, b in pairs if a is not None and b is not None and a != 0 and b != 0]
            if not pairs:
                problems.append("%s: the move rows carry no facing pair, so nothing says which way "
                                "either body was drawn" % side.name)
                continue
            agree = sum(1 for a, b in pairs if a == b)
            fraction = agree / float(len(pairs))
            if fraction < FACING_AGREE_FRACTION:
                disagree = len(pairs) - agree
                problems.append("%s: local and peer facing disagreed on %d of %d move row(s) "
                                "(%.0f%% agree, bound %.0f%%): one machine draws the peer backwards"
                                % (side.name, disagree, len(pairs), fraction * 100.0,
                                   FACING_AGREE_FRACTION * 100.0))
                continue
            summary.append("%s %d/%d agree" % (side.name, agree, len(pairs)))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_weapon(self):
        """The peer's gun must be drawn ON the peer.

        `wpnOffPx` is the pixel distance from the body root to the weapon's computed hold point. A gun
        parented to the body sits within a body's width of the root; a detached one reads the distance
        from the origin (hundreds of px), and one nobody parented reads the sprite's own offset.

        This is the readback for the "my gun floats in the corner of the screen" fault, which every
        counter in the session reports as healthy: the weapon exists, its hash is stable, its sprites
        change, and it is in the wrong place.
        """
        problems = []
        summary = []
        for side in (self.host, self.client):
            offsets = [_coord(r, "wpnOffPx") for r in side.csv]
            offsets = [o for o in offsets if o is not None and o >= 0]
            if not offsets:
                problems.append("%s: published no wpnOffPx, so nothing says where the gun is drawn"
                                % side.name)
                continue
            worst = max(offsets)
            if worst > WEAPON_ATTACH_MAX_PX:
                problems.append("%s: the peer's weapon is drawn %.1f px from its body root (bound "
                                "%.0f px): it is not attached" % (side.name, worst,
                                                                  WEAPON_ATTACH_MAX_PX))
                continue
            summary.append("%s max %.1f px" % (side.name, worst))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_projectile_origin(self):
        """The first replicated round must appear near the shooter.

        `rowtext.projView` carries `firstPeer=(x,y)` - the position the first round built from the
        stream was spawned at, and the shooter's position at that moment. A round constructed without
        a position lands at (0,0), which on this map is hundreds of pixels from anybody, and no
        projectile counter can see it: the round exists, it moves, and it is drawn in the wrong place.

        Absent (`firstPeer=none`) is not a pass. It means no round from the stream was ever built, so
        this invariant was never exercised - and reporting that as green is a pass that cannot fail.
        """
        problems = []
        summary = []
        for side in (self.host, self.client):
            row = side.status.get("rowtext.projView")
            if not row:
                problems.append("%s: published no projView row" % side.name)
                continue
            m = re.search(r"firstPeer=\(([-\d.]+),([-\d.]+)\)", row)
            if not m:
                if "firstPeer=none" in row:
                    problems.append("%s: no round from the stream was ever built, so the spawn "
                                    "position was never exercised" % side.name)
                else:
                    problems.append("%s: projView row carries no firstPeer token (older player?)"
                                    % side.name)
                continue
            spawn_x, spawn_y = float(m.group(1)), float(m.group(2))
            # The shooter's own position, from this side's own settled rows - the peer is stationary
            # once the walk step ends, and the first round is fired after it.
            rows, _window = self._settled_rows(side)
            if not rows or not _has_coord(rows[-1], "peerX", "peerY"):
                problems.append("%s: no peer position to compare the round's spawn against"
                                % side.name)
                continue
            # `firstPeer` is in GAME PIXELS, the same unit as the `first=` spawn token beside it -
            # the row is internally consistent for a human reading the panel. The CSV's position
            # columns are Unity WORLD units, so the conversion happens here, once, rather than being
            # left to a reader who would compare 10090 against 100.9 and see a 10 000 px fault.
            shooter_x = _coord(rows[-1], "peerX") * PIXELS_PER_UNIT
            shooter_y = _coord(rows[-1], "peerY") * PIXELS_PER_UNIT
            dx = spawn_x - shooter_x
            dy = spawn_y - shooter_y
            distance = (dx * dx + dy * dy) ** 0.5
            if distance > PROJECTILE_ORIGIN_MAX_PX:
                problems.append("%s: the first replicated round spawned %.0f px from the shooter "
                                "(at %.0f,%.0f; shooter at %.0f,%.0f): it was built without a "
                                "position" % (side.name, distance, spawn_x, spawn_y,
                                              shooter_x, shooter_y))
                continue
            summary.append("%s %.0f px" % (side.name, distance))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    def check_bandwidth(self):
        """Measured bytes per second and snapshot arrival jitter must not run away.

        Both are read from the wire itself (`PfeWireTelemetry` counts payload bytes at the transport),
        not estimated from the snapshot cadence, so the number here is the number that crossed the
        socket. A rate rather than a total, because a total says how long the run was.

        The bound is a runaway detector, not a budget: one peer's snapshot stream is a few KB/s, and
        the fault this catches is a resend loop or a per-frame command batch, both of which are an
        order of magnitude up.
        """
        problems = []
        summary = []
        for side in (self.host, self.client):
            out_rates = [_coord(r, "bytesOutBps") for r in side.csv]
            out_rates = [v for v in out_rates if v is not None and v >= 0]
            in_rates = [_coord(r, "bytesInBps") for r in side.csv]
            in_rates = [v for v in in_rates if v is not None and v >= 0]
            jitter = [_coord(r, "snapJitterMs") for r in side.csv]
            jitter = [v for v in jitter if v is not None and v >= 0]

            if not out_rates and not in_rates:
                problems.append("%s: published no bytesOutBps/bytesInBps, so the wire's cost was "
                                "never measured" % side.name)
                continue

            peak_out = max(out_rates) if out_rates else 0.0
            peak_in = max(in_rates) if in_rates else 0.0
            if peak_out > BANDWIDTH_MAX_BPS:
                problems.append("%s: outbound peaked at %.0f B/s (bound %d): something is resending "
                                "or batching per frame" % (side.name, peak_out, BANDWIDTH_MAX_BPS))
            if peak_in > BANDWIDTH_MAX_BPS:
                problems.append("%s: inbound peaked at %.0f B/s (bound %d)"
                                % (side.name, peak_in, BANDWIDTH_MAX_BPS))
            if jitter:
                peak_jitter = max(jitter)
                if peak_jitter > SNAP_JITTER_MS_MAX:
                    problems.append("%s: snapshot arrival jitter peaked at %.0f ms (bound %.0f): the "
                                    "peer's samples are arriving unevenly"
                                    % (side.name, peak_jitter, SNAP_JITTER_MS_MAX))
                summary.append("%s out %.0f / in %.0f B/s, jitter %.0f ms"
                               % (side.name, peak_out, peak_in, peak_jitter))
            else:
                summary.append("%s out %.0f / in %.0f B/s (no jitter readback)"
                               % (side.name, peak_out, peak_in))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(summary)

    # ── Phase 1: pacing, frame series, A/B, goals ────────────────────────────────────────────

    PACING_KEYS = ("vsync_count", "target_frame_rate", "unthrottled", "perf_mode",
                   "visual_debug", "record_fps", "net_csv_schema", "git_rev", "git_dirty")

    def check_pacing(self):
        """The run must be able to SAY how it was paced, and must be clean if it claims to be perf.

        Three separate questions, in the order that makes the answer usable:

        1. Does the sidecar carry the block at all? A player built before this block writes none of
           it, and every perf number in its artifacts is unattributable - so this is a STALE PLAYER,
           reported as one rather than as a pacing fault.
        2. Does the CSV schema match? Same reason, one layer down.
        3. If the run claims `perf_mode=1`, is it actually clean? Unthrottled, not recorded, no
           overlay. A perf run that quietly recorded is a baseline with a periodic spike, and the
           whole point of the flag is that this cannot happen silently.
        """
        problems = []
        facts = []
        for side in (self.host, self.client):
            missing = [k for k in self.PACING_KEYS if k not in side.status]
            if missing:
                problems.append("%s: sidecar has no pacing block (missing %s) - this player predates "
                                "it; rebuild the player" % (side.name, ", ".join(missing)))
                continue

            schema = side.s("net_csv_schema", 0)
            if schema < NET_CSV_SCHEMA:
                problems.append("%s: net_csv_schema=%d but this checker reads %d - the player is "
                                "older than the harness, so the smoothness and bandwidth columns "
                                "are absent" % (side.name, schema, NET_CSV_SCHEMA))
                continue

            perf = side.s("perf_mode", 0)
            unthrottled = side.s("unthrottled", 0)
            record = side.s("record_fps", 0)
            overlay = side.s("visual_debug", 0)
            facts.append("%s perf=%d unthrottled=%d record=%d overlay=%d"
                         % (side.name, perf, unthrottled, record, overlay))

            if perf:
                if not unthrottled:
                    problems.append("%s: perf_mode=1 but unthrottled=0 (vsync_count=%s "
                                    "target_frame_rate=%s): the run was frame-capped, so every timing "
                                    "column describes the cap" % (
                                        side.name, side.status.get("vsync_count"),
                                        side.status.get("target_frame_rate")))
                if record:
                    problems.append("%s: perf_mode=1 with record_fps=%d: the recorder renders and "
                                    "encodes inside the measured frame" % (side.name, record))
                if overlay:
                    problems.append("%s: perf_mode=1 with visual_debug=1: the overlay draws per body "
                                    "per frame inside the measured frame" % side.name)

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(facts)

    def check_frame_series(self):
        """Both sides must have produced a frame series with a usable steady window.

        A frame series is not a netcheck artifact the way the scenario CSV is - it exists only when
        the recorder attached - so its absence is reported here, by name, rather than making
        `artifacts/*-loaded` red for a file the default run never asked for.

        `droppedTicks` is part of this assertion and not a separate one because it invalidates the
        window rather than being a finding about it: a frame where the sim could not catch up is a
        frame whose sim cost is not the sim's cost, and averaging it in measures the hitch.
        """
        problems = []
        facts = []
        for side in (self.host, self.client):
            if side.frames_path is None:
                problems.append("%s: no frames_*.csv (was the run started with -pfe-scenario?)"
                                % side.name)
                continue
            if side.frames_txt_path is None:
                problems.append("%s: no frames_*.txt (the recorder's scalars and tickable table are "
                                "missing, so nothing can be attributed)" % side.name)
                continue
            schema = side.fs("scalar.frameseries_schema", 0)
            if schema < FRAMESERIES_SCHEMA_MIN:
                problems.append("%s: frameseries_schema=%d (this checker reads %d)"
                                % (side.name, schema, FRAMESERIES_SCHEMA_MIN))
                continue
            start = side.steady_start()
            if start is None:
                problems.append("%s: steady_state_frame=%s - the recorder's window never opened, so "
                                "every row describes boot" % (
                                    side.name, side.frames_scalars.get("scalar.steady_state_frame")))
                continue
            rows = side.steady_rows()
            if len(rows) < STEADY_MIN_ROWS:
                problems.append("%s: only %d steady row(s) (need %d): the window is too short to "
                                "average" % (side.name, len(rows), STEADY_MIN_ROWS))
                continue
            dropped = side.fs("scalar.dropped_ticks_measured", None)
            if dropped is None:
                problems.append("%s: the recorder published no dropped_ticks_measured" % side.name)
                continue
            if dropped != 0:
                problems.append("%s: %d dropped tick(s) inside the measured window, so its sim cost "
                                "is a hitch and not a cost" % (side.name, dropped))
                continue
            facts.append("%s %d steady row(s) from frame %d" % (side.name, len(rows), start))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(facts)

    def check_steady_cost(self):
        """The steady window must contain MEASURED frame timings, and they must be finite.

        `rec_main_thread=0` is the shape of a run whose `FrameTimingManager` never captured - a
        batchmode player, or a build without the Frame Timing Stats setting. Every `ftCpuMain_ms` in
        that run is 0, and 0 is the most flattering number a timing column can report: it compares as
        "no regression" against any baseline. This assertion exists so that shape cannot be a green
        perf run.
        """
        problems = []
        facts = []
        for side in (self.host, self.client):
            if not side.frames:
                problems.append("%s: no frame series to measure" % side.name)
                continue
            if side.fs("scalar.rec_main_thread", 0) != 1:
                problems.append("%s: the main-thread frame-timing recorder never captured "
                                "(rec_main_thread=0), so every ftCpuMain_ms in this run is 0"
                                % side.name)
                continue
            rows = side.steady_rows()
            cpu = side.frame_column(rows, "ftCpuMain_ms")
            if not cpu:
                problems.append("%s: no ftCpuMain_ms in the steady window" % side.name)
                continue
            p50 = _percentile(cpu, 0.50)
            p95 = _percentile(cpu, 0.95)
            if not p50 or p50 <= 0.0:
                problems.append("%s: ftCpuMain p50 is %r ms - the column is present but empty"
                                % (side.name, p50))
                continue
            facts.append("%s p50 %.2f / p95 %.2f ms over %d frame(s)"
                         % (side.name, p50, p95, len(cpu)))

        if problems:
            return False, "; ".join(problems)
        return True, "; ".join(facts)

    def check_baseline(self):
        """The A/B gate. Only meaningful with `--baseline`, and it says so when there is none.

        Both sides are compared independently: the host and the client do different work, and a
        single "the run got slower" number would average a host-side serialisation regression against
        a client-side decode win and report nothing at all.

        The comparison REFUSES to run across different pacing. Two runs where one was frame-capped
        and one was not differ by the cap, not by the build, and that difference would be reported as
        a regression in every column.
        """
        if self.baseline is None:
            return True, "no baseline given (a first run has nothing to regress against)"

        base_host, base_client = self.baseline
        rows = []
        problems = []

        for base, cur, label in ((base_host, self.host, "host"), (base_client, self.client, "client")):
            bp = base.s("perf_mode", 0)
            cp = cur.s("perf_mode", 0)
            bu = base.s("unthrottled", 0)
            cu = cur.s("unthrottled", 0)
            br = base.s("record_fps", 0) or 0
            cr = cur.s("record_fps", 0) or 0
            bo = base.s("visual_debug", 0) or 0
            co = cur.s("visual_debug", 0) or 0
            if (bp, bu, br, bo) != (cp, cu, cr, co):
                problems.append("%s: pacing differs between the runs (baseline perf=%d unthrottled=%d "
                                "record=%d overlay=%d; current perf=%d unthrottled=%d record=%d "
                                "overlay=%d) - the delta would measure the cap, not the build"
                                % (label, bp, bu, br, bo, cp, cu, cr, co))
                continue

            base_metrics = collect_metrics(base)
            cur_metrics = collect_metrics(cur)
            self.perf_table.append((label, base_metrics, cur_metrics))
            for key, name, unit, pct_limit, abs_floor in PERF_METRICS:
                regressed, delta, pct = compare_perf(base_metrics.get(key), cur_metrics.get(key),
                                                     pct_limit, abs_floor)
                if regressed:
                    problems.append("%s %s: %s -> %s %s (%+.1f%%, limit %.0f%%, floor %.2f)"
                                    % (label, name, _fmt_metric(base_metrics.get(key), unit),
                                       _fmt_metric(cur_metrics.get(key), unit), unit, pct,
                                       pct_limit, abs_floor))
                elif delta is not None:
                    # `pct` can be None when the baseline value is 0 - a metric that was absent and
                    # is now measured is an improvement with no percentage, not a crash.
                    rows.append("%s %s %s -> %s %s (%s)"
                                % (label, name, _fmt_metric(base_metrics.get(key), unit),
                                   _fmt_metric(cur_metrics.get(key), unit), unit,
                                   "n/a" if pct is None else "%+.1f%%" % pct))

        if problems:
            return False, "; ".join(problems)
        return True, "%d metric(s) compared, none regressed" % len(rows)

    def check_goals(self):
        """The goal scorecard. Reports by default; votes only with --enforce-goals.

        A goal is a STATEMENT ABOUT THE BUILD's distance from where it should be, which is a
        different question from "did this change make it worse". Gating on it by default would make
        every run red until the build reached its target, which is how a gate stops being read.
        """
        if not self.goals:
            return True, "no goal config (pass --goal to score against one)"

        goals = self.goals.get("goals") or {}
        base_metrics = {}
        if self.baseline is not None:
            base_metrics = {
                "host": collect_metrics(self.baseline[0]),
                "client": collect_metrics(self.baseline[1]),
            }
        cur_metrics = {"host": collect_metrics(self.host), "client": collect_metrics(self.client)}

        unmet = []
        scored = 0
        for key in sorted(goals):
            spec = goals[key] or {}
            target = spec.get("goal")
            unit = spec.get("unit", "")
            if target is None:
                continue
            side_name, _, metric = key.partition(".")
            if side_name not in cur_metrics or metric not in cur_metrics[side_name]:
                self.goal_table.append((key, None, None, target, unit, None, "NO DATA"))
                continue
            current = cur_metrics[side_name][metric]
            baseline = base_metrics.get(side_name, {}).get(metric) if base_metrics else None
            scored += 1
            progress = None
            if current is None:
                status = "NO DATA"
            elif current <= target:
                progress = 100.0
                status = "PASS"
            elif baseline is not None and baseline > target:
                progress = max(0.0, min(100.0, (baseline - current) / (baseline - target) * 100.0))
                status = "OPEN"
            else:
                status = "OPEN"
            self.goal_table.append((key, baseline, current, target, unit, progress, status))
            if status != "PASS":
                unmet.append("%s %s (goal %s%s)" % (
                    key, _fmt_metric(current, unit), _fmt_metric(target, unit), unit))

        if not scored:
            return False, ("the goal config names %d metric(s) and none of them is published by this "
                           "run: check the keys in %s" % (len(goals), "the config"))
        if unmet and self.enforce_goals:
            return False, "%d goal(s) unmet (enforced): %s" % (len(unmet), "; ".join(unmet))
        if unmet:
            return True, "%d/%d goal(s) met; %d open (reported, not enforced)" % (
                scored - len(unmet), scored, len(unmet))
        return True, "%d/%d goal(s) met" % (scored, scored)


class Result(object):
    def __init__(self, name, ok, detail, control):
        self.name = name
        self.ok = ok
        self.detail = detail
        self.control = control


def _float(text, default):
    try:
        return float(text)
    except (TypeError, ValueError):
        return default


def _as_int(text):
    """An integer, or None. None for an empty cell and for the literal "NaN"."""
    if text in (None, "", "NaN"):
        return None
    try:
        return int(text)
    except ValueError:
        return None


def _coord(row, key):
    """One coordinate from a CSV row, or None when it is absent.

    NaN is the absent marker the scenario writes for "no body row carried a position". It has to be
    rejected explicitly: `float("nan")` parses happily, and every comparison against it is False, so
    a naive reader would report "moved less than the threshold" - a movement failure - when the truth
    is that the peer's body was never published at all.
    """
    raw = row.get(key)
    if raw in (None, "", "NaN"):
        return None
    try:
        value = float(raw)
    except (TypeError, ValueError):
        return None
    return None if value != value else value  # NaN is the only value unequal to itself


def _has_coord(row, xkey, ykey):
    """True when this row carries a real position on both axes."""
    return _coord(row, xkey) is not None and _coord(row, ykey) is not None


def _displacement(first, last, xkey, ykey):
    """Straight-line distance between two CSV rows, or None when either coordinate is absent."""
    ax, ay = _coord(first, xkey), _coord(first, ykey)
    bx, by = _coord(last, xkey), _coord(last, ykey)
    if None in (ax, ay, bx, by):
        return None
    return ((bx - ax) ** 2 + (by - ay) ** 2) ** 0.5


def _travel_window(csv_rows, xkey, ykey, phases=STEADY_PHASES, selection=None):
    """Where one body's track actually MOVED: (selection, first index, last index) or None.

    Returns the rows that carry the track (in phase order), and the first/last index at which the
    position differs from the row before it. Everything between those two indices is the body's
    travel; everything outside it is it standing still.

    `selection` lets a caller compare TWO tracks on one index space. That matters for
    `move/overlaps`, which asks whether my walk and the peer's travel overlap: the two columns are
    absent on different rows (the peer is NaN until its body exists), so windows measured over
    per-column selections are in different coordinate systems and their indices are not comparable.

    <para><b>Why this exists rather than "rows where the local input was held".</b> The first version
    of the smoothness and animation gates selected on the LOCAL input, on the theory that a peer told
    to stop is allowed to stop. That is true, and it silently assumes both machines walk at the same
    time - which they do not: the client's own body attaches ~10 s after the host's, so the host
    finishes its walk before the client starts. Measured 2026-12-09 on a healthy run: every
    input-held row on the host had a stationary peer, and the gate reported "the peer's body never
    moved at all" about a walk that had replicated perfectly. Selecting on the PEER's own motion
    measures the thing the assertion is named after and cannot be fooled by when it happened.</para>
    """
    if selection is None:
        selection = [r for r in csv_rows
                     if _as_int(r.get("phase")) in phases and _has_coord(r, xkey, ykey)]
    first = last = None
    for i in range(1, len(selection)):
        if (_coord(selection[i], xkey) != _coord(selection[i - 1], xkey)
                or _coord(selection[i], ykey) != _coord(selection[i - 1], ykey)):
            if first is None:
                first = i - 1
            last = i
    if first is None:
        return None
    return selection, first, last


def _motion_indices(selection, xkey, ykey):
    """The indices at which this track changed, within one shared selection.

    Separate from `_travel_window` because "when did it move" and "how far did it get" are different
    questions: the window is a span, and a span says two bodies walked together whenever their
    ranges touch. `move/overlaps` needs the intersection of the actual motion.
    """
    indices = []
    for i in range(1, len(selection)):
        if (_coord(selection[i], xkey) != _coord(selection[i - 1], xkey)
                or _coord(selection[i], ykey) != _coord(selection[i - 1], ykey)):
            indices.append(i)
    return indices


def _travel_rows(csv_rows, xkey, ykey, phases=STEADY_PHASES):
    """The rows of one body's travel, or None when it never moved."""
    window = _travel_window(csv_rows, xkey, ykey, phases)
    if window is None:
        return None
    selection, first, last = window
    return selection[first:last + 1]


def _quantised(value):
    """A displacement at the precision the CSV actually carries.

    The scenario writes positions with "F4", so 8.52 - 8.40 arrives as 0.11999999999999966. Comparing
    that against a 0.12 threshold reports a 0.12-unit walk as "below 0.12" - a verdict decided by
    float representation rather than by anything the game did. Measured 2026-12-06: the host's walk
    was exactly the threshold and read as a failure by 3.4e-16 of a unit.
    """
    return None if value is None else round(value, 4)


def _step_rows(csv_rows, phase):
    """The rows of one step phase, PLUS the frame that decided the step's verdict.

    The scenario writes each row AFTER advancing its phase machine, so the tick that satisfied a
    step's condition is labelled with the phase it moved INTO. A window that stops at the last row
    labelled `move` therefore stops one frame short of the walk's own decision, and can disagree with
    the player's own "move ok" line about the same run.

    Measured 2026-12-06: the host's scenario logged `move ok: local=12px` while this checker measured
    0.060 units (6 px) from the same CSV and called the walk a failure. One frame of movement was the
    whole difference, and it was the frame the verdict was reached on.
    """
    index = [i for i, row in enumerate(csv_rows) if _as_int(row.get("phase")) == phase]
    if not index:
        return []
    rows = [csv_rows[i] for i in index]
    after = index[-1] + 1
    if after < len(csv_rows):
        rows.append(csv_rows[after])
    return rows


# ── Statistics ──────────────────────────────────────────────────────────────────────────────
# Small and local on purpose: this file has no third-party dependency and adding one to a checker
# that must run before every real check would make "the checker will not start" a new failure mode.

def _mean(values):
    return sum(values) / float(len(values)) if values else None


def _percentile(values, fraction):
    """The nearest-rank percentile, or None for an empty series.

    Nearest-rank rather than interpolated: these series are frame counts, and "the 95th percentile
    frame" is a frame that happened. Interpolating invents a frame between two that did.
    """
    if not values:
        return None
    ordered = sorted(values)
    rank = int(round(fraction * (len(ordered) - 1)))
    return ordered[max(0, min(len(ordered) - 1, rank))]


def _pct_change(baseline, current):
    if baseline in (None, 0):
        return None
    return (current - baseline) / float(abs(baseline)) * 100.0


# ── Perf metrics ────────────────────────────────────────────────────────────────────────────
# One table of what is measured, its unit, and how much change counts as a regression. Mirrors
# tools/perfcheck/perfcheck.py's `check_metric`: a change must exceed BOTH the relative limit and the
# absolute floor, so a 30 % move in a 0.05 ms number is not reported as a regression and a 2 % move in
# a 40 ms one is.
#
# (key, label, unit, pct_limit, abs_floor)
PERF_METRICS = (
    ("ftCpuMain.p50", "ftCpuMain p50", "ms", 8.0, 0.50),
    ("ftCpuMain.p95", "ftCpuMain p95", "ms", 8.0, 0.50),
    ("ftGpu.p95", "ftGpu p95", "ms", 10.0, 0.50),
    ("wallFrame.p95", "wallFrame p95", "ms", 10.0, 0.50),
    ("simTick.avg", "simTick avg", "ms", 10.0, 0.25),
    ("simTick.p95", "simTick p95", "ms", 12.0, 0.50),
    ("gcAlloc.kb_per_frame", "gcAlloc/frame", "KiB", 20.0, 1.00),
    ("batches.mean", "batches", "n", 15.0, 5.0),
    ("setPass.mean", "setPass", "n", 15.0, 3.0),
    ("replication.avg_ms", "replication tickable", "ms", 12.0, 0.05),
    ("projector.avg_ms", "projector tickable", "ms", 12.0, 0.05),
)

# The two tickables the net path adds. Named rather than pattern-matched: a checker that guessed at
# names would silently stop finding one after a rename and report nothing instead of "absent".
TICKABLE_REPLICATION = "PfeReplicationSession"
TICKABLE_PROJECTOR = "SimProjectileSnapshotProjector"


def collect_metrics(side):
    """Every perf number this checker compares, for one side, from its steady-state window.

    A value is None when its source column is absent or its series is empty - never 0. The difference
    matters: a metric that is 0 because nothing was recorded would compare as "no regression" against
    any baseline, which is the shape of a gate that cannot fail.
    """
    rows = side.steady_rows()
    tick_rows = [r for r in rows if (_as_int(r.get("ticksDelta")) or 0) > 0]

    cpu = side.frame_column(rows, "ftCpuMain_ms")
    gpu = side.frame_column(rows, "ftGpu_ms")
    wall = side.frame_column(rows, "wallFrame_ms")
    gc = side.frame_column(rows, "gcAlloc_bytes")
    batches = side.frame_column(rows, "batches")
    set_pass = side.frame_column(rows, "setPassCalls")
    sim_tick = side.frame_column(tick_rows, "simTick_ms")

    return {
        "ftCpuMain.p50": _percentile(cpu, 0.50),
        "ftCpuMain.p95": _percentile(cpu, 0.95),
        "ftGpu.p95": _percentile(gpu, 0.95),
        "wallFrame.p95": _percentile(wall, 0.95),
        "simTick.avg": _mean(sim_tick),
        "simTick.p95": _percentile(sim_tick, 0.95),
        "gcAlloc.kb_per_frame": (None if _mean(gc) is None else _mean(gc) / 1024.0),
        "batches.mean": _mean(batches),
        "setPass.mean": _mean(set_pass),
        "replication.avg_ms": side.tickable(TICKABLE_REPLICATION, "avg_ms"),
        "projector.avg_ms": side.tickable(TICKABLE_PROJECTOR, "avg_ms"),
        # Not compared - reported, so a reader can see the window the numbers came from.
        "window.frames": float(len(rows)),
        "window.ticks": float(len(tick_rows)),
    }


def _fmt_metric(value, unit):
    if value is None:
        return "(absent)"
    if unit == "n":
        return "%.1f" % value
    if unit == "KiB":
        return "%.2f" % value
    return "%.3f" % value


def compare_perf(baseline, current, pct_limit, abs_floor):
    """One metric, baseline vs current. Returns (regressed, delta, pct).

    The BOTH-conditions rule is the whole point: a percentage alone fires on noise around zero and an
    absolute floor alone fires on a genuinely large move in a metric whose scale nobody agreed on.
    """
    if baseline is None or current is None:
        return False, None, None
    delta = current - baseline
    pct = _pct_change(baseline, current)
    regressed = delta > abs_floor and pct is not None and pct > pct_limit
    return regressed, delta, pct


def load_goals(path):
    """The goal config, or None. Malformed is an error the caller reports, never a silent default."""
    with io.open(path, encoding="utf-8") as fh:
        data = json.load(fh)
    goals = data.get("goals")
    if not isinstance(goals, dict) or not goals:
        raise ValueError("goal config has no `goals` object: %s" % path)
    return data


# ── Report ──────────────────────────────────────────────────────────────────────────────────

def format_results(results):
    width = max(len(r.name) for r in results)
    lines = []
    for r in results:
        lines.append("  %s  %-*s  %s" % ("PASS" if r.ok else "FAIL", width, r.name, r.detail))
    passed = sum(1 for r in results if r.ok)
    lines.append("")
    lines.append("  %d/%d assertions passed" % (passed, len(results)))
    return "\n".join(lines)


# ── Triage ──────────────────────────────────────────────────────────────────────────────────
# The per-assertion lines above say WHAT failed and quote the number that decided it. They cannot say
# WHY, because the reason lives in a sentence the session wrote to its panel - "the door was refused
# because the room is unknown" - and a sentence is not an assertion. Without this footer a red verdict
# sends the reader into two sidecars and two logs to find the one line that explains it.
#
# It is printed ONLY when something is red. A footer on a green run is noise, and noise is what makes
# people stop reading the part of the output that matters.

# The prose reasons the sidecar republishes as `reason.<name>` (PfeNetCheck.AppendReason).
TRIAGE_REASONS = ("error", "bodyError", "transitionError", "worldReason", "interactRefusal")

# The healthy values, in the panel's own words. `none` is what the session writes when nothing went
# wrong; `no sink` is what the host panel says before its interaction sink exists, which is a startup
# state rather than a fault. Anything else is worth printing.
TRIAGE_HEALTHY = ("", "none", "no sink", "no sink yet", "-")

# The three log lines that explain a failure the readbacks cannot: the phase machine's own verdict,
# an exception that aborted a tick, and anything the runtime logged as an Exception.
TRIAGE_LOG = re.compile(r"\[Scenario\] netcheck FAILED|\[Scenario\] tick threw|Exception")
TRIAGE_LOG_LIMIT = 10
TRIAGE_WIDTH = 170


def triage(host, client):
    """The reasons behind a red verdict, as lines. Empty when nothing says anything.

    Deliberately returns lines rather than printing: the caller decides whether the run was red
    enough to deserve them, and the self-test can assert on the content without capturing stdout.
    """
    lines = []

    for side in (host, client):
        for name in TRIAGE_REASONS:
            value = (side.status.get("reason." + name) or "").strip()
            if value.lower() in TRIAGE_HEALTHY:
                continue
            if len(value) > TRIAGE_WIDTH:
                value = value[:TRIAGE_WIDTH - 3] + "..."
            lines.append("%-7s %-15s %s" % (side.name + ":", name, value))

    # Host first, then client: when both sides report, the host's line is the one that explains the
    # client's, and a reader scans downward looking for the first cause.
    log_lines = []
    for side in (host, client):
        for line in side.log_text.splitlines():
            if not TRIAGE_LOG.search(line):
                continue
            text = line.strip()
            if len(text) > TRIAGE_WIDTH:
                text = text[:TRIAGE_WIDTH - 3] + "..."
            log_lines.append("%-7s %s" % (side.name + ":", text))

    for line in log_lines[:TRIAGE_LOG_LIMIT]:
        lines.append(line)

    if len(log_lines) > TRIAGE_LOG_LIMIT:
        lines.append("        (%d more matching log line(s) suppressed)"
                     % (len(log_lines) - TRIAGE_LOG_LIMIT))

    return lines


# ── Self-test: a negative control per assertion ─────────────────────────────────────────────
# The fixtures below are written to PASS a correct checker and to FAIL exactly one assertion when
# broken. They are synthetic on purpose: a control that needs a live session cannot run on every
# invocation, and a control that runs "sometimes" is a control nobody trusts.

def _fixture_report(role, host_units, local_units, shared, snapshots=42, poses=7, verdict=1):
    lines = [
        "=== PFE net forensics ===========================================================",
        "%s port 7770  ·  2026-12-04 17:00:00  ·  MACHINE  ·  build 12345678 v0.1" % role.upper(),
        "-- scalars (key = value; read by tools/netcheck/netcheck.py) ---------------------",
        "scalar.report_version = 1",
        "scalar.role = " + role,
        "scalar.recording_s = 31.40",
        "scalar.enabled = 1",
        "scalar.events_ever = 91",
        "scalar.host_units = %d" % host_units,
        "scalar.local_units = %d" % local_units,
        "scalar.shared_units = %d" % shared,
        "scalar.host_keys_dropped = 0",
        "scalar.local_keys_dropped = 0",
        "counter.SessionStart = 1",
        "counter.SessionEnd = 0",
        "counter.WorldVerdict = %d" % verdict,
        "counter.SnapshotReceived = %d" % snapshots,
        "counter.SnapshotRefused = 0",
        "counter.AnimPoseApplied = %d" % poses,
        # The identity counters. `HostUnitSeen` and `UnitMirrored` are incremented by different
        # paths, so the fixture carries both rather than deriving one from the other.
        "counter.HostUnitSeen = %d" % (shared if role == "client" else 0),
        "counter.UnmatchedUnit = 0",
        "counter.UnitMirrored = %d" % (shared if role == "client" else 0),
        "counter.BodyBuilt = 1",
        "counter.BodyArmed = %d" % (1 if role == "host" else 0),
        "counter.BodyArmFailed = 0",
        "counter.AnimPoseNoRig = 0",
        "counter.AnimPoseRefused = 0",
        # Client-only, for the same reason BodyArmed is host-only: the counter is bumped by the
        # remote-projectile display, and the host has no remote display for its own rounds.
        "counter.ProjectileAccepted = %d" % (1 if role == "client" else 0),
        "-- identity key spaces ----------------------------------------------------------",
    ]
    return "\n".join(lines) + "\n"


def _fixture_status(role, build="build 12345678 v0.1", perf_mode=1, unthrottled=1,
                    record_fps=0, visual_debug=0, net_csv_schema=NET_CSV_SCHEMA):
    """A sidecar in the shape PfeNetCheck.BuildStatus actually writes.

    The shape matters more than the values. An earlier version emitted `row.message` - a key the
    session has never published - so the fixture agreed with the checker while both disagreed with
    the player, and the mismatch only surfaced on a real run.

    The fixture is a PERF run (`perf_mode=1`) because that is the strictest shape: it is the only one
    that makes `perf/pacing` demand an unthrottled, unrecorded, overlay-free run. A pinned run is the
    weaker claim and is covered by the same branch.
    """
    proj_row = ("projTick=880  rooms=1  stream=yes  live=9  sync=9  worldSlots=16  id=9  unattr=0"
                if role == "host" else
                "projUnits=9  projPlayers=1  localProj=1  roomSkip=0  projRemoved=0")
    room_row = ("room=11:7  source=transition" if role == "client" else "room=11:7  source=host")
    # The shooter's own position at the instant the first replicated round was built, in GAME PIXELS -
    # the same unit as the `first=` spawn token beside it. The peer's track ends at world
    # (200.80, 200.00) on the host and (100.90, 100.00) on the client, i.e. x100 in pixels. A round
    # spawned at the shooter's feet is the healthy shape; the (0,0) that
    # `control/projectile-at-origin` writes is 14 000 px away.
    first_peer = "(10090,10000)" if role == "client" else "(20080,20000)"
    lines = [
        "# PFE netcheck status",
        "schema = 1",
        # The phase numbering this "player" writes. Bumping it is what lets the checker tell a stale
        # player from a stalled run, and the fixture carries it so a control can remove it.
        "phase_schema = %d" % PHASE_SCHEMA,
        "tag = " + role,
        "reason = budget",
        "role = " + role,
        "armed = 1",
        "frame = 900",
        "dump_frame = 900",
        "dumps = 1",
        "scene_loads = 2",
        "batchmode = 0",
        "debug_build = 1",
        "scene = SampleScene",
        "player_present = 1",
        "unscaled_time = 31.40",
        "machine = MACHINE",
        "build = " + build,
        # ── the pacing & provenance block ──
        "vsync_count = 0",
        "target_frame_rate = -1" if unthrottled else "target_frame_rate = 60",
        "unthrottled = %d" % unthrottled,
        "perf_mode = %d" % perf_mode,
        "visual_debug = %d" % visual_debug,
        "record_fps = %d" % record_fps,
        "net_csv_schema = %d" % net_csv_schema,
        "git_rev = deadbee",
        "git_dirty = 0",
        "panel_lines = 24",
        "panel_publishers = 1",
        # The camera readback. Healthy shape: the follow lag while walking (~0.6 units at the
        # harness's walk speed), one framing for the whole run, and the driver's target is the
        # player. `camera.target` is prose for a human; the checker reads `follows_player`.
        "camera.target = Player [the player]",
        "camera.max_dist = 0.61",
        "camera.max_dist_frame = 420",
        "camera.ortho_min = 5.000",
        "camera.ortho_max = 5.000",
        "camera.static = 0",
        "camera.follows_player = 1",
        # `row.room` is the first key of the room row; `rowtext.room` is the whole row, which is what
        # check_world and a human both read.
        "row.room = 11:7",
        "rowtext.room = " + room_row,
        "rowtext.world = world=match  localRooms=14  hostRooms=14",
        "row.world = match",
        # The projectile row's whole text, because `firstPeer=(x,y)` is a PAIR rather than a number
        # and the flat `row.*` writer would have published only its first token.
        "rowtext.projView = projView spawned=3  updated=9  destroyed=2  firstPeer=" + first_peer,
        # One `row.` line per key, as BuildStatus writes them - first occurrence only, because the
        # writer now refuses to overwrite a key it has already emitted.
        "row.projTick = 880",
        "row.live = 9",
        "row.sync = 9",
        "row.id = 9",
        "row.projUnits = 9",
        "row.projPlayers = 1",
        "row.localProj = 1",
        # Published by both sides.
        "row.failed = 0",
        "row.decodeFail = 0",
        "row.recvFail = 0",
        "row.undelivered = 0",
    ]
    if role == "client":
        # The unit-mirror row is client-only: the host simulates its bodies and has no UnitMirror,
        # so it never publishes these and requiring them of it would be red on every run.
        lines += [
            "row.motor = 9",
            "row.mirroring = 9",
            "row.noUnit = 0",
            "row.facingContest = 0",
            "row.hiddenNow = 0",
            # The client's half of "the peer saw the shot": a display body has no simulation behind
            # it, so a fire CLIP and a captured round are the only evidence it can have.
            "row.fire = 2",
            "row.projCaptured = 1",
        ]
    else:
        # The host's half: it owns the peer's simulated body and can count the rounds it fired.
        # `row.fire` is absent here on purpose - a host body has no WeaponView, so demanding the
        # client's token of the host is the role mistake that makes a gate unsatisfiable.
        lines += [
            "row.shots = 3",
        ]
    return "\n".join(lines) + "\n"


def _fixture_csv(phase_final=PHASE_DONE, room_applied=2, walk_world=0.9, peer_world=0.8,
                 peer_absent=False, peer_shots=3, peer_fire=2, peer_projectiles=0,
                 peer_late_frames=0, role="host", reconcile_err=0.4, reconcile_snaps=0,
                 facing_peer=1, anim_advance=True, weapon_offset=12.0, bytes_out=4000,
                 bytes_in=6000, jitter_ms=8.0):
    """A CSV in the shape the scenario writes, including the optional suite steps.

    `walk_world` is how far the LOCAL player travels during the move phase and `peer_world` how far
    the peer's body does. They are separate parameters because the whole point of the move assertion
    is that those two numbers come from different machines: a control that zeroed both at once would
    not show which link it had broken.

    `role` decides WHICH TRACK each side writes, and it exists so the two files agree about a shared
    world: the host's `posX` and the client's `peerX` are the same body seen from two processes, so
    they have to be the same numbers or `sync/peer-position-agrees` fails on a healthy fixture. The
    host owns the track at x=100 and draws the client at x=200; the client owns x=200 and draws the
    host at x=100.
    """
    rows = ["frame,unityFrame,phase,inputX,inputY,posX,posY,shot,netTicks,localProj,projUnits,"
            "projPlayers,sync,live,roomTxApplied,snapOther,snapSelf,peerX,peerY,"
            "peerShots,peerFire,peerProjectiles,"
            # Schema 3. Appended, so the columns above keep their positions and a reader written
            # against schema 2 keeps working on the columns it knows.
            "reconcileErrPx,reconcileSnaps,facingLocal,facingPeer,"
            "animFrames,wpnOffPx,bytesOutBps,bytesInBps,snapJitterMs,"
            # Schema 4: why the gate was shut, and whether a device was on screen. The healthy
            # fixture is "nothing was blocking anything", which is what the assertions expect.
            "scriptLock,modalBlocked,pipOpen"]

    # The two tracks. `self` is the body this process owns, `peer` the one it draws.
    self_base = 100.0 if role == "host" else 200.0
    peer_base = 200.0 if role == "host" else 100.0

    for frame in range(0, 300):
        if frame < 40:
            phase = 10
        elif frame < 80:
            phase = 11
        elif frame < 120:
            phase = 12
        elif frame < 160:
            phase = 13
        elif frame < 200:
            phase = 14          # the move step
        elif frame < 240:
            phase = 15          # the fire step
        elif frame < 290:
            phase = 16          # hold
        else:
            phase = phase_final

        # 0..1 across the move phase, then held. A ramp rather than a step, because the assertion
        # measures first-row to last-row displacement and a single jump would be indistinguishable
        # from a teleport - a different fault with a different cause.
        walk = min(max(frame - 160, 0), 40) / 40.0

        pos_x = self_base + walk * walk_world
        # The peer's body exists from the enemy phase on; before that the scenario writes NaN, and a
        # control that left it NaN forever is how "the body was never published" gets exercised.
        # `peer_late_frames` pushes its arrival a few rows into the MOVE phase, which is the shape a
        # real run has when BodyBuilt lands just after the enemy phase ends.
        if peer_absent or frame < 120 or (160 <= frame < 160 + peer_late_frames):
            peer_x, peer_y = "NaN", "NaN"
        else:
            peer_x = "%.4f" % (peer_base + walk * peer_world)
            peer_y = "%.4f" % peer_base

        # The peer's fire evidence begins when the fire phase does. Zero before that: a body nobody
        # has asked to fire yet is not evidence of a broken wire, and a fixture that was already
        # firing during the move phase would let a control pass for the wrong reason.
        firing = frame >= 210
        shots_value = peer_shots if firing else 0
        fire_value = peer_fire if firing else 0
        proj_value = peer_projectiles if firing else 0

        # The reconciler only exists on the client, so the host writes the -1 sentinel - the same
        # value a real host writes, which is what makes "no reconcile error" impossible to claim
        # about a host.
        if role == "client":
            err_value = "%.2f" % reconcile_err
            snaps_value = str(reconcile_snaps)
        else:
            err_value = "-1.00"
            snaps_value = "-1"

        # The animation advances once every four frames from the move step on. Frozen (all zeros) is
        # what `control/frozen-animation` produces.
        anim = (frame // 4) if (anim_advance and frame >= 160) else 0

        rows.append("%d,%d,%d,%s,%s,%.4f,%.4f,-1,%d,%d,%d,%d,%d,%d,%d,0,%d,%s,%s,%d,%d,%d,"
                    "%s,%s,%d,%d,%d,%.1f,%d,%d,%.2f,0,0,0" % (
                        frame, 1000 + frame, phase,
                        "0.000" if frame < 40 else "5.000",       # inputX
                        "0.000" if frame < 80 else "1.000",       # inputY
                        pos_x, self_base,                         # posX, posY
                        0 if frame < 40 else 5,                   # netTicks
                        0 if frame < 80 else 1,                   # localProj
                        0 if frame < 40 else 9,                   # projUnits
                        0 if frame < 40 else 1,                   # projPlayers
                        0 if frame < 200 else 9,                  # sync
                        0 if frame < 80 else 9,                   # live
                        0 if frame < 110 else room_applied,       # roomTxApplied
                        0 if frame < 120 else 1,                  # snapSelf (snapOther is the literal 0)
                        peer_x, peer_y,
                        shots_value, fire_value, proj_value,
                        err_value, snaps_value,
                        1,                                        # facingLocal: walking right
                        facing_peer,
                        anim,
                        weapon_offset,
                        bytes_out, bytes_in, jitter_ms))
    return "\n".join(rows) + "\n"


def _fixture_frames(role="host", steady_frame=200, cpu_ms=8.0, gpu_ms=6.0, sim_tick_ms=2.0,
                    gc_bytes=0, batches=40, set_pass=12, dropped_ticks=0, main_thread=True,
                    replication_avg=0.35, projector_avg=0.05, frames=300):
    """The frame-series pair: a CSV and a sidecar, in the shape PfeFrameSeriesRecorder writes.

    Returned as (csv_text, txt_text) because that is what the loader reads - two files, one writer.
    The CSV's `phase` column carries the netcheck phase numbers, which is what lets the steady window
    be sliced by phase as well as by frame.
    """
    header = ("frame,unityFrame,phase,wallFrame_ms,ftCpuMain_ms,ftGpu_ms,gcAlloc_bytes,"
              "batches,setPassCalls,simFrame_ms,simTick_ms,ticksDelta,tickableCount,"
              "droppedTicks,posX,posY")
    rows = [header]
    for frame in range(frames):
        if frame < 40:
            phase = 10
        elif frame < 80:
            phase = 11
        elif frame < 120:
            phase = 12
        elif frame < 160:
            phase = 13
        elif frame < 200:
            phase = 14
        elif frame < 240:
            phase = 15
        elif frame < 290:
            phase = 16
        else:
            phase = PHASE_DONE
        # ~12 % of frames tick, which is what a 60 Hz display over a 7 Hz sim actually does - and the
        # reason simTick_ms must be averaged over ticking rows only.
        ticks_delta = 1 if (frame % 8 == 0 and phase in STEADY_PHASES) else 0
        rows.append("%d,%d,%d,%.3f,%.3f,%.3f,%d,%d,%d,%.3f,%.3f,%d,%d,%d,%.4f,%.4f" % (
            frame, 1000 + frame, phase,
            1000.0 / 60.0, cpu_ms, gpu_ms, gc_bytes, batches, set_pass,
            sim_tick_ms * 0.2, sim_tick_ms if ticks_delta else 0.0,
            ticks_delta, 120, dropped_ticks, 100.0, 100.0))

    txt = "\n".join([
        "=== PFE frame series =========================================================",
        "%s  ·  build 12345678" % role.upper(),
        "",
        "-- scalars --",
        "scalar.frameseries_schema = 2",
        "scalar.tag = " + role,
        "scalar.is_debug_build = 1",
        "scalar.batchmode = 0",
        "scalar.quality_level = 3",
        "scalar.quality_name = High",
        "scalar.vsync_count = 0",
        "scalar.target_frame_rate = -1",
        "scalar.refresh_rate_hz = 60.00",
        "scalar.graphics_device = MACHINE GPU",
        "scalar.graphics_api = Direct3D11",
        "scalar.frames_recorded = %d" % frames,
        "scalar.steady_state_frame = %d" % steady_frame,
        "scalar.measured_frames = %d" % max(0, frames - steady_frame),
        "scalar.updates = 600",
        "scalar.exceptions = 0",
        "scalar.frame_timing_enabled = 1",
        "scalar.rec_main_thread = %d" % (1 if main_thread else 0),
        "scalar.rec_gc_alloc = 1",
        "scalar.rec_batches = 1",
        "scalar.rec_set_pass = 1",
        "scalar.rec_draw_calls = 1",
        "scalar.rec_room_visuals = 1",
        "scalar.rec_fog_mask = 1",
        "scalar.simloop_resolved = 1",
        "scalar.tickable_count = 120",
        "scalar.tickables_calls = 2400",
        "scalar.tickables_invalidated = 0",
        "scalar.dropped_ticks_measured = %d" % dropped_ticks,
        "scalar.renderers_last = 480",
        "scalar.wall_seconds = 5.000",
        "-- end scalars --",
        "",
        "-- tickables_tsv --",
        "type\tinstances\tcalls\ttotal_ms\tavg_ms\tmax_ms",
        "%s\t1\t120\t%.3f\t%.4f\t%.3f" % (TICKABLE_REPLICATION, replication_avg * 120.0,
                                          replication_avg, replication_avg * 3.0),
        "%s\t1\t120\t%.3f\t%.4f\t%.3f" % (TICKABLE_PROJECTOR, projector_avg * 120.0,
                                          projector_avg, projector_avg * 3.0),
        "SimMovementTickable\t1\t120\t240.000\t2.0000\t3.500",
        "-- end tickables_tsv --",
        "",
    ])
    return "\n".join(rows) + "\n", txt


def _build_fixture(mutate=None):
    host = Side("host")
    host.report_path = "host_report.txt"
    host.status_path = "host_status.txt"
    host.csv_path = "host.csv"
    # A healthy run always has player logs, and the log assertion reads them; leaving them empty in
    # the fixture would make that assertion green for the same reason a missing file would.
    host.log_path = "host.log"
    host.log_text = "[PfeNet] host session started on port 7770\n"
    host.parse_report(_fixture_report("host", host_units=12, local_units=12, shared=0))
    host.parse_status(_fixture_status("host"))
    host.parse_csv(_fixture_csv(role="host"))
    # The frame series. `role` decides nothing about the shape, only the label - the two sides differ
    # in what they DO, and the fixture's cost numbers are deliberately identical so a control aimed at
    # one side cannot fail because of the other's numbers.
    frames_csv, frames_txt = _fixture_frames(role="host")
    host.frames_path = "host_frames.csv"
    host.frames_txt_path = "host_frames.txt"
    host.parse_frames(frames_csv)
    host.parse_frames_report(frames_txt)

    client = Side("client")
    client.report_path = "client_report.txt"
    client.status_path = "client_status.txt"
    client.csv_path = "client.csv"
    client.log_path = "client.log"
    client.log_text = "[PfeNet] client joined 127.0.0.1:7770\n"
    client.parse_report(_fixture_report("client", host_units=12, local_units=11, shared=11))
    client.parse_status(_fixture_status("client"))
    # A client never applies a transition - Apply() returns immediately when it is not the host - so
    # its counter stays 0 even on a run where the host applied two.
    client.parse_csv(_fixture_csv(room_applied=0, role="client"))
    frames_csv, frames_txt = _fixture_frames(role="client")
    client.frames_path = "client_frames.csv"
    client.frames_txt_path = "client_frames.txt"
    client.parse_frames(frames_csv)
    client.parse_frames_report(frames_txt)

    if mutate:
        mutate(host, client)
    return host, client


# The baseline fixture, built once. A module-level pair rather than a directory because the self-test
# has to be able to hand the A/B gate a previous run without writing one to disk.
def _baseline_fixture(cpu_ms=8.0, replication_avg=0.35, sim_tick_ms=2.0):
    host, client = _build_fixture()
    for side in (host, client):
        frames_csv, frames_txt = _fixture_frames(role=side.name, cpu_ms=cpu_ms,
                                                 sim_tick_ms=sim_tick_ms,
                                                 replication_avg=replication_avg)
        side.frames = []
        side.frames_scalars = {}
        side.tickables = {}
        side.parse_frames(frames_csv)
        side.parse_frames_report(frames_txt)
    return host, client


# The goal config the self-test scores against. Small on purpose: every key here is one a control can
# move, and a scorecard nobody can make fail is a scorecard nobody reads.
_FIXTURE_GOALS = {
    "version": 1,
    "note": "self-test fixture",
    "goals": {
        "host.ftCpuMain.p95": {"goal": 6.0, "unit": "ms"},
        "client.ftCpuMain.p95": {"goal": 6.0, "unit": "ms"},
        "host.simTick.avg": {"goal": 1.0, "unit": "ms"},
        "client.replication.avg_ms": {"goal": 0.1, "unit": "ms"},
    },
}


def self_test(verbose=False):
    """Every assertion must PASS on the healthy fixture and FAIL on its own broken copy."""
    failures = []
    cases = Checker(*_build_fixture(), scenario=None).cases()

    # The suite the controls run with. It has to be non-empty here or the three suite assertions
    # short-circuit to "not requested" and every control aimed at them passes without testing
    # anything - the exact shape of a green suite that proves nothing.
    SUITE = ["move", "fire"]

    # The A/B baseline and the goal config, built ONCE and handed to every Checker the self-test
    # constructs. Both are constructor arguments rather than readbacks, so without this the two
    # assertions that read them would short-circuit to "not requested" and every control aimed at
    # them would pass without testing anything - the same shape of green that `--suite` guards
    # against one layer down.
    BASELINE = _baseline_fixture()
    GOALS = _FIXTURE_GOALS

    # The healthy fixture: everything must be green, or the controls below prove nothing.
    host, client = _build_fixture()
    healthy = Checker(host, client, "complete", suite=SUITE, baseline=BASELINE, goals=GOALS).run()
    for r in healthy:
        if not r.ok:
            failures.append("healthy fixture FAILED %s: %s" % (r.name, r.detail))

    # One broken copy per control id. Each mutator breaks exactly one readback.
    def zero_snapshots(h, c):
        h.parse_report(_fixture_report("host", 12, 12, 0))
        c.parse_report(_fixture_report("client", 12, 11, 11, snapshots=0))

    def world_mismatch(h, c):
        c.status["rowtext.world"] = "world=WORLD MISMATCH  localRooms=14  hostRooms=9"
        c.status["row.world"] = "WORLD MISMATCH"

    def local_proj_zero(h, c):
        for row in c.csv:
            row["localProj"] = "0"

    def host_proj_zero(h, c):
        for row in h.csv:
            row["projUnits"] = "0"

    def zero_shared(h, c):
        c.parse_report(_fixture_report("client", host_units=12, local_units=11, shared=0))

    def room_not_applied(h, c):
        c.status["row.room"] = "none"
        for row in c.csv:
            row["roomTxApplied"] = "0"
        for row in h.csv:
            row["roomTxApplied"] = "0"

    def room_zeroed_only(h, c):
        """Zeroed transition counters with the room still active - the shape of a DEFAULT run."""
        for row in c.csv:
            row["roomTxApplied"] = "0"
        for row in h.csv:
            row["roomTxApplied"] = "0"

    def no_enemies(h, c):
        for row in c.csv:
            row["sync"] = "1"

    def phase_stalled(h, c):
        c.parse_csv(_fixture_csv(phase_final=PHASE_FAILED))

    def unarmed(h, c):
        h.status["armed"] = "0"

    def build_mismatch(h, c):
        c.status["build"] = "build 87654321 v0.1"

    def log_refused(h, c):
        """The shape of the 2026-12-05 run: the harness's own flag made the session refuse to start."""
        h.log_text = ("Mono path[0] = 'PFE_Unity_Data/Managed'\n"
                      "[PfeNet] invalid -pfe-net-* arguments; command-line network session disabled.\n"
                      "[FrameSeries] start tag=host\n")

    def no_session_start(h, c):
        h.parse_report(_fixture_report("host", 0, 12, 0).replace("counter.SessionStart = 1",
                                                                "counter.SessionStart = 0"))

    def missing_report(h, c):
        h.report_path = None
        h.errors.append("no pfe_net_forensics_*.txt (was -pfe-forensics passed?)")

    def missing_sidecar(h, c):
        c.status_path = None
        c.status.clear()
        c.errors.append("no pfe_netcheck_*.txt (the sidecar writer did not run)")

    def client_no_session_start(h, c):
        c.parse_report(_fixture_report("client", 12, 11, 11).replace(
            "counter.SessionStart = 1", "counter.SessionStart = 0"))

    def pre_harness(h, c):
        h.report = {k: v for k, v in h.report.items() if not k.startswith("scalar.")}

    # ── the identity / mirror / body / wire assertions ──────────────────────────────────────
    # Each breaks the ONE readback its assertion exists to read, not a neighbouring one: a control
    # that also trips the assertion above it proves nothing about the assertion it is paired with.

    def unmatched_unit(h, c):
        """One host record whose hash matched no local unit - two machines, two instances."""
        c.report["counter.UnmatchedUnit"] = "3"

    def motor_fighting(h, c):
        """Mirrored units whose motor never stood down: the flicker, from the client's own row."""
        c.status["row.motor"] = "0"

    def body_not_built(h, c):
        c.report["counter.BodyBuilt"] = "0"

    def body_unarmed(h, c):
        """Built but never armed: replicates position fine, carries an invisible weapon."""
        h.report["counter.BodyArmed"] = "0"

    def decode_failures(h, c):
        c.status["row.decodeFail"] = "2"

    def tick_threw(h, c):
        """The shape `PfeScenarioTest.Update`'s catch writes - one line, first three only."""
        c.log_text += ("[Scenario] tick threw (frame 412): System.NullReferenceException: "
                       "Object reference not set to an instance of an object\n")

    # ── the suite steps ─────────────────────────────────────────────────────────────────────

    def room_diverged(h, c):
        """The host applied the transition and the client is still in the old room."""
        c.status["row.room"] = "rooms_rbl/room_1_0_0_0_0"

    def peer_stood_still(h, c):
        """The local player walked; the peer's copy of it never moved. Zeroes only the peer column,
        because zeroing both would not say which link broke."""
        for row in c.csv:
            if row.get("peerX") not in (None, "", "NaN"):
                row["peerX"] = "200.0000"
                row["peerY"] = "200.0000"

    def peer_blind_to_shot(h, c):
        """Neither side has any evidence the shot crossed the wire.

        Broken in every place the assertion can read, because any one of them alone would still
        satisfy it: the host's series, the client's clip, the client's accepted-round counter and the
        client's remote-round views.
        """
        for row in h.csv:
            row["peerShots"] = "0"
        for row in c.csv:
            row["peerFire"] = "0"
            row["peerProjectiles"] = "0"
        c.report["counter.ProjectileAccepted"] = "0"

    def walk_without_key(h, c):
        """The body travelled with the move axis at rest: a push, not a walk.

        Only the axis is zeroed, never the positions - the displacement has to stay healthy or this
        control would be testing `move/peer-followed` instead of the assertion it is paired with.
        """
        for side in (h, c):
            for row in side.csv:
                if _as_int(row.get("phase")) == PHASE_MOVE:
                    row["inputX"] = "0.000"
                    row["inputY"] = "0.000"

    def stale_player(h, c):
        """A player built before the suite phases: its 15 means `done`, this checker's means `fire`.

        The run's own numbers are otherwise perfect, which is the point - the guard has to fire on
        the numbering alone, or it only ever fires on runs that were already failing.
        """
        for side in (h, c):
            side.status.pop("phase_schema", None)

    def unknown_suite_step(h, c):
        """The run asked for a step the checker cannot verify.

        The suite is a constructor argument, not a readback, so this control reaches the Checker
        through the one channel a mutator has: an attribute the control loop reads. It is the only
        way to make `suite/vocabulary` fail, and an assertion nothing can make fail is not a test.
        """
        c.suite_override = ["move", "bogus"]

    # ── Phase 2: sync accuracy, smoothness, visual invariants ───────────────────────────────
    # Each breaks the ONE column its assertion reads. They are deliberately surgical: a control that
    # also tripped the assertion above it would prove nothing about the one it is paired with.

    def peer_offset(h, c):
        """The client draws the host 100 px from where the host says it is.

        Only the CLIENT's peerX moves, and only by a constant - so `move/peer-followed` stays green
        (the displacement is unchanged) and the smoothness shape is unchanged. That is the point: a
        constant offset is invisible to every endpoint measurement in this file.
        """
        for row in c.csv:
            if row.get("peerX") not in (None, "", "NaN"):
                row["peerX"] = "%.4f" % (float(row["peerX"]) + 1.0)

    def rubber_band(h, c):
        """The client's copy of the host walks with a reversal every third frame.

        Net forward travel stays above the move threshold on purpose: this control must fail the
        SHAPE assertion without failing the displacement one, or it would be testing `move/peer-followed`
        for the second time.
        """
        rows = [r for r in c.csv
                if _as_int(r.get("phase")) == PHASE_MOVE
                and r.get("peerX") not in (None, "", "NaN")]
        pos = 100.0
        for i, row in enumerate(rows):
            pos += 0.03 if (i % 3) else -0.02
            row["peerX"] = "%.4f" % pos

    def skewed_walk(h, c):
        """The client's copy of the host does not start moving until AFTER the client's own walk.

        Both walks are real and both replicate; they just do not happen at the same time. That is the
        shape a real run has when one side's body attaches ~10 s after the other's, and it is
        invisible to every displacement assertion - which is why `move/overlaps` exists.

        The peer's ramp is moved from `move` into `fire` and lands on the same final value, so the
        settled window (which is where `sync/peer-position-agrees` reads) is untouched and this
        control fails exactly one assertion.
        """
        move_rows = [r for r in c.csv if _as_int(r.get("phase")) == PHASE_MOVE]
        fire_rows = [r for r in c.csv if _as_int(r.get("phase")) == PHASE_FIRE]
        if not move_rows or not fire_rows:
            return
        base = _coord(move_rows[0], "peerX")
        end = _coord(move_rows[-1], "peerX")
        if base is None or end is None:
            return
        for row in move_rows:
            row["peerX"] = "%.4f" % base
        span = float(max(1, len(fire_rows) - 1))
        for i, row in enumerate(fire_rows):
            row["peerX"] = "%.4f" % (base + (end - base) * (i / span))

    def reconcile_snapping(h, c):
        """The client's reconciler snaps on every steady frame - cumulative, so a ramp is the shape."""
        n = 0
        for row in c.csv:
            if _as_int(row.get("phase")) in STEADY_PHASES:
                n += 1
                row["reconcileSnaps"] = str(n)

    def frozen_animation(h, c):
        """The peer's body is drawn at one animation frame for the whole run.

        Every steady row, not just `move`: the travel window's LAST row is the one where the last
        step landed, and the scenario labels that row with the phase it advanced INTO - so a mutator
        confined to `move` leaves one phase-15 row carrying a live frame count and the assertion
        reads max - min = 50 instead of 0. Measured 2026-12-09: that made this control pass.
        """
        for side in (h, c):
            for row in side.csv:
                if _as_int(row.get("phase")) in STEADY_PHASES:
                    row["animFrames"] = "0"

    def overlay_left_open(h, c):
        """The PipBuck stayed on screen through the whole steady window.

        This is the shape of the run of 2026-12-09 22:51, where an attack click with a vendor under
        the cursor opened the device's trade page and nothing closed it. The device holds the
        interface pause gate, so those rows are a frozen world - and before `pipOpen` existed the
        only trace was `paused`, which is also S.A.T.S.
        """
        for side in (h, c):
            for row in side.csv:
                if _as_int(row.get("phase")) in STEADY_PHASES:
                    row["pipOpen"] = "1"

    def facing_flipped(h, c):
        """The client draws the peer facing left while both bodies walk right."""
        for row in c.csv:
            if _as_int(row.get("phase")) == PHASE_MOVE:
                row["facingPeer"] = "-1"

    def detached_weapon(h, c):
        """The client draws the peer's gun 320 px from its body root."""
        for row in c.csv:
            row["wpnOffPx"] = "320.0"

    def projectile_at_origin(h, c):
        """The first replicated round was built without a position: it spawned at (0,0)."""
        c.status["rowtext.projView"] = ("projView spawned=3  updated=9  destroyed=2  "
                                        "firstPeer=(0,0)")

    def bandwidth_runaway(h, c):
        """The client's inbound stream runs at 2 MB/s - a resend loop or a per-frame batch."""
        for row in c.csv:
            row["bytesInBps"] = "2000000"

    # ── Phase 1: pacing, frame series, A/B, goals ───────────────────────────────────────────

    def throttled_perf(h, c):
        """A run that claims to be perf while the frame limiter is still on."""
        c.status["unthrottled"] = "0"
        c.status["target_frame_rate"] = "60"

    def camera_parked(h, c):
        """The client's camera stopped following its player and sat 5.5 units away.

        This is play-test #13's shape, taken from the artifact rather than invented: the room became
        a strip along the top of the screen for 250 frames because the camera was 5.5 units BELOW the
        body it follows, and every other counter in the run stayed healthy. Only the distance moves -
        the framing is untouched - so this control fails `visual/camera-follows-player` without
        touching the zoom half of the same check.
        """
        c.status["camera.max_dist"] = "5.53"
        c.status["camera.max_dist_frame"] = "119"
        c.status["camera.follows_player"] = "1"
        c.status["camera.ortho_min"] = "5.000"
        c.status["camera.ortho_max"] = "5.000"
        c.status["camera.static"] = "0"

    def no_steady_window(h, c):
        """The recorder's window never opened, so every row describes boot."""
        c.frames_scalars["scalar.steady_state_frame"] = "-1"

    def no_frame_timings(h, c):
        """FrameTimingManager never captured, so every ftCpuMain_ms is 0 - the most flattering lie."""
        c.frames_scalars["scalar.rec_main_thread"] = "0"
        for row in c.frames:
            row["ftCpuMain_ms"] = "0.000"

    def perf_regressed(h, c):
        """The current run's frame cost is 40 % up on the baseline's, past both limits."""
        for row in c.frames:
            row["ftCpuMain_ms"] = "11.200"

    def goal_unmet(h, c):
        """The goals are missed AND enforced.

        Enforcement is a constructor argument, so like `unknown_suite_step` this control reaches the
        Checker through an attribute the control loop reads. Without it the scorecard can only ever
        report, and an assertion that can only report is an assertion that cannot fail.
        """
        c.enforce_goals_override = True

    mutators = {
        "control/missing-report": missing_report,
        "control/missing-sidecar": missing_sidecar,
        "control/pre-harness-report": pre_harness,
        "control/unarmed": unarmed,
        "control/build-mismatch": build_mismatch,
        "control/log-refused": log_refused,
        "control/no-session-start": no_session_start,
        "control/client-no-session-start": client_no_session_start,
        "control/zero-snapshots": zero_snapshots,
        "control/world-mismatch": world_mismatch,
        "control/local-proj-zero": local_proj_zero,
        "control/host-proj-zero": host_proj_zero,
        "control/zero-shared": zero_shared,
        "control/room-not-applied": room_not_applied,
        "control/no-enemies": no_enemies,
        "control/phase-stalled": phase_stalled,
        "control/unmatched-unit": unmatched_unit,
        "control/motor-fighting": motor_fighting,
        "control/body-not-built": body_not_built,
        "control/decode-failures": decode_failures,
        "control/unknown-suite-step": unknown_suite_step,
        "control/tick-threw": tick_threw,
        "control/room-diverged": room_diverged,
        "control/peer-stood-still": peer_stood_still,
        "control/peer-blind-to-shot": peer_blind_to_shot,
        "control/walk-without-key": walk_without_key,
        "control/overlay-left-open": overlay_left_open,
        "control/peer-offset": peer_offset,
        "control/skewed-walk": skewed_walk,
        "control/rubber-band": rubber_band,
        "control/reconcile-snapping": reconcile_snapping,
        "control/frozen-animation": frozen_animation,
        "control/facing-flipped": facing_flipped,
        "control/detached-weapon": detached_weapon,
        "control/projectile-at-origin": projectile_at_origin,
        "control/bandwidth-runaway": bandwidth_runaway,
        "control/camera-parked": camera_parked,
        "control/throttled-perf": throttled_perf,
        "control/no-steady-window": no_steady_window,
        "control/no-frame-timings": no_frame_timings,
        "control/perf-regressed": perf_regressed,
        "control/goal-unmet": goal_unmet,
    }

    # The DEFAULT shape - a run that asks for no room transition, so both sides stay in their boot
    # room and no transition is ever applied. This used to be red by design, which meant the one
    # configuration the orchestrator runs by default was the one configuration that could never pass.
    # Checking it as a WHOLE run, not just the room assertion, is what makes the gate real: it proves
    # no other assertion quietly depends on a transition having happened.
    host, client = _build_fixture(room_zeroed_only)
    for r in Checker(host, client, "complete", room_requested=False).run():
        if not r.ok:
            failures.append("default run (no room requested) FAILED %s: %s" % (r.name, r.detail))

    # And the mirror image: a run that DID ask for a transition must not be satisfied by the boot
    # declaration. Every client declares its boot room on join, so host applied=1 means "the client
    # joined", not "the room changed" - a run whose teleport was refused ("LandMap not available")
    # reported exactly that shape and passed this assertion.
    host, client = _build_fixture(lambda h, c: (h.parse_csv(_fixture_csv(room_applied=1)),
                                                c.parse_csv(_fixture_csv(room_applied=0))))
    boot_only = next((r for r in Checker(host, client, "complete", room_requested=True).run()
                      if r.name == "room/transition-applied"), None)
    if boot_only is None:
        failures.append("assertion room/transition-applied vanished")
    elif boot_only.ok:
        failures.append("control boot-declaration-only did NOT fail room/transition-applied "
                        "(it reported: %s)" % boot_only.detail)

    # `bodies/built-and-armed` makes two claims that fail independently, and the mutator registry
    # keys one control per assertion - so the arm half gets its own copy. It needs one: a body that
    # was built but never armed still replicates position, so every movement assertion stays green
    # while the peer carries an invisible weapon. That is the half nothing else can see.
    host, client = _build_fixture(body_unarmed)
    unarmed_body = next((r for r in Checker(host, client, "complete").run()
                         if r.name == "bodies/built-and-armed"), None)
    if unarmed_body is None:
        failures.append("assertion bodies/built-and-armed vanished")
    elif unarmed_body.ok:
        failures.append("control body-unarmed did NOT fail bodies/built-and-armed "
                        "(it reported: %s)" % unarmed_body.detail)

    # `scenario/phase-completed` has two independent failure modes and the registry keys one control
    # per assertion, so the stale-player half gets its own copy. It needs one: a player built before
    # the suite phases writes 15 for `done`, and this checker reads 15 as `fire` - so the run looks
    # like it stalled in a step it never had, which is a confident lie about a clean run.
    host, client = _build_fixture(stale_player)
    stale = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                  if r.name == "scenario/phase-completed"), None)
    if stale is None:
        failures.append("assertion scenario/phase-completed vanished")
    elif stale.ok:
        failures.append("control stale-player did NOT fail scenario/phase-completed "
                        "(it reported: %s)" % stale.detail)

    # ── the A/B gate's refusals ────────────────────────────────────────────────────────────────
    # `perf/baseline` has two independent ways to be right and only one of them is "a metric got
    # worse". The other is refusing to compare at all, and it needs its own check: an A/B that
    # happily compares a frame-capped run against an unthrottled one reports the cap as a regression
    # in every column, which is a confident, wrong, and very believable answer.
    host, client = _build_fixture(throttled_perf)
    refused = next((r for r in Checker(host, client, "complete", suite=SUITE, baseline=BASELINE,
                                       goals=GOALS).run() if r.name == "perf/baseline"), None)
    if refused is None:
        failures.append("assertion perf/baseline vanished")
    elif refused.ok:
        failures.append("a baseline compared a frame-capped run against an unthrottled one "
                        "(it reported: %s)" % refused.detail)
    elif "pacing differs" not in refused.detail:
        failures.append("perf/baseline refused the mismatch for the wrong reason: %s" % refused.detail)

    # And the reverse: a run with NO baseline must be green, not red. A first run has nothing to
    # regress against, and failing it would make the gate something people switch off.
    host, client = _build_fixture()
    first = next((r for r in Checker(host, client, "complete", suite=SUITE, goals=GOALS).run()
                  if r.name == "perf/baseline"), None)
    if first is None:
        failures.append("assertion perf/baseline vanished")
    elif not first.ok:
        failures.append("a first run (no baseline) failed perf/baseline: %s" % first.detail)

    # ── the goal scorecard's two modes ─────────────────────────────────────────────────────────
    # Reporting is the default and it must NOT vote: the fixture's own numbers miss every goal in
    # _FIXTURE_GOALS, and the healthy run above is green because of it. That is asserted here in the
    # positive direction too, because "the scorecard is red until the build is fast" is the exact
    # failure mode that makes people stop reading it.
    host, client = _build_fixture()
    reporting = next((r for r in Checker(host, client, "complete", suite=SUITE, goals=GOALS).run()
                      if r.name == "perf/goals"), None)
    if reporting is None:
        failures.append("assertion perf/goals vanished")
    elif not reporting.ok:
        failures.append("an unmet goal failed the run WITHOUT --enforce-goals: %s"
                        % reporting.detail)

    # A goal config that names metrics this run does not publish must be red. The alternative is a
    # scorecard that prints a header and no rows and reports success, which is worse than no
    # scorecard: it looks like a measurement.
    host, client = _build_fixture()
    empty = next((r for r in Checker(host, client, "complete", suite=SUITE,
                                     goals={"goals": {"host.noSuchMetric": {"goal": 1.0}}}).run()
                  if r.name == "perf/goals"), None)
    if empty is None:
        failures.append("assertion perf/goals vanished")
    elif empty.ok:
        failures.append("a goal config naming only unpublished metrics PASSED perf/goals "
                        "(it reported: %s)" % empty.detail)

    # ── the suite vocabulary, tested as a function ──────────────────────────────────────────────
    # These cannot go through the mutator registry: the suite is a constructor argument, and what
    # `all` means is a property of the expansion rather than of any artifact. Tested directly,
    # because a fixture control over an argument would be a control that cannot fail.
    all_steps, all_unknown = expand_suite(["all"])
    if all_unknown or all_steps != list(KNOWN_SUITE_STEPS):
        failures.append("expand_suite(['all']) gave %r (unknown %r), expected %r" % (
            all_steps, all_unknown, list(KNOWN_SUITE_STEPS)))

    # Order is a decision, not a detail: `fire,all` must fire first and then walk, so `all` appends
    # what is missing rather than replacing what was asked for.
    ordered, _ = expand_suite(["fire", "all", "fire"])
    if ordered != ["fire", "move"]:
        failures.append("expand_suite did not append `all` in request order: got %r, "
                        "expected ['fire', 'move']" % (ordered,))

    _, bogus = expand_suite(["move", "bogus"])
    if bogus != ["bogus"]:
        failures.append("expand_suite dropped an unknown step silently (got %r)" % (bogus,))

    # Every step in the vocabulary must have at least one assertion that can fail for it. Without
    # this, a step can be accepted by all three parsers and verified by none: `--suite interact`
    # would expand, run, and produce a verdict in which nothing examined `interact` - the same green
    # that cannot fail, one layer up from where the last three assertions guard.
    registered = set(name.split("/", 1)[0] for name, _fn, _ctl in cases)
    for step in KNOWN_SUITE_STEPS:
        if step not in registered:
            failures.append("step %r has no assertion in cases(): --suite %s would expand and then "
                            "verify nothing" % (step, step))

    # ── the peer's body arriving late ───────────────────────────────────────────────────────────
    # A move CSV whose first two move-phase rows carry NaN for the peer's position, then a valid
    # track. The step must PASS: that is what a real run looks like when BodyBuilt lands just after
    # the enemy phase ends. Measuring from rows[0] reported "never published" about a body that was
    # published one frame later and then tracked the walk correctly.
    #
    # Mutated IN PLACE rather than by re-parsing a fresh CSV: `parse_csv` appends to `side.csv`, so a
    # second parse leaves the healthy rows in front of the broken ones and the control silently tests
    # nothing.
    def blank_peer_positions(side, count):
        rows = [r for r in side.csv if _as_int(r.get("phase")) == 14]
        for row in rows[:count]:
            row["peerX"] = "NaN"
            row["peerY"] = "NaN"

    host, client = _build_fixture()
    blank_peer_positions(host, 2)
    blank_peer_positions(client, 2)
    late = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                 if r.name == "move/peer-followed"), None)
    if late is None:
        failures.append("assertion move/peer-followed vanished")
    elif not late.ok:
        failures.append("a LATE peer body failed move/peer-followed: %s" % late.detail)

    # And the mirror image: a body that never arrives must still be red, or the filter above would
    # have turned "no peer at all" into a pass - a control that cannot fail.
    host, client = _build_fixture()
    blank_peer_positions(host, len(host.csv))
    blank_peer_positions(client, len(client.csv))
    absent = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                   if r.name == "move/peer-followed"), None)
    if absent is None:
        failures.append("assertion move/peer-followed vanished")
    elif absent.ok:
        failures.append("control peer-never-arrived did NOT fail move/peer-followed (it reported: %s)"
                        % absent.detail)

    # ── the walk's attribution ─────────────────────────────────────────────────────────────────
    # `move/input-arrived` is the assertion that separates "walked" from "was pushed", and it has two
    # ways to be wrong, so it gets two checks here. The healthy fixture must satisfy it (covered by
    # the whole-run default check above, and restated below for the frame it depends on), and a body
    # that travelled with the axis at rest must fail it - otherwise the assertion is a pass that
    # cannot fail, and every depenetration would read as a walk.
    host, client = _build_fixture()
    healthy_walk = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                         if r.name == "move/input-arrived"), None)
    if healthy_walk is None:
        failures.append("assertion move/input-arrived vanished")
    elif not healthy_walk.ok:
        failures.append("a HEALTHY walk failed move/input-arrived: %s" % healthy_walk.detail)

    host, client = _build_fixture(walk_without_key)
    pushed = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                   if r.name == "move/input-arrived"), None)
    if pushed is None:
        failures.append("assertion move/input-arrived vanished")
    elif pushed.ok:
        failures.append("control walk-without-key did NOT fail move/input-arrived (it reported: %s)"
                        % pushed.detail)

    # And a CSV that carries no axis at all must be red rather than skipped: the column is the only
    # evidence that the displacement was input-driven, so its absence is the absence of a verdict.
    host, client = _build_fixture()
    for side in (host, client):
        for row in side.csv:
            row.pop("inputX", None)
    unmeasurable = next((r for r in Checker(host, client, "complete", suite=SUITE).run()
                         if r.name == "move/input-arrived"), None)
    if unmeasurable is None:
        failures.append("assertion move/input-arrived vanished")
    elif unmeasurable.ok:
        failures.append("a CSV with no inputX column PASSED move/input-arrived (it reported: %s)"
                        % unmeasurable.detail)

    # ── the triage footer ──────────────────────────────────────────────────────────────────────
    # Not a registry control: triage reads reasons and logs rather than an assertion's readback, so
    # it is tested as a function. Both directions are required - a footer that never prints is
    # useless, and a footer that prints on a clean run is the noise that teaches people to skip the
    # end of the output.
    host, client = _build_fixture()
    if triage(host, client):
        failures.append("triage printed on a healthy run: %r" % (triage(host, client),))

    host, client = _build_fixture()
    host.status["reason.error"] = "FishNet NetworkManager did not initialise"
    host.status["reason.bodyError"] = "none"
    client.status["reason.transitionError"] = "room 99 unknown at (5,5)"
    footer = triage(host, client)
    if not any("FishNet NetworkManager" in line for line in footer):
        failures.append("triage dropped a published reason: %r" % (footer,))
    if not any("room 99 unknown" in line for line in footer):
        failures.append("triage dropped the client's reason: %r" % (footer,))
    if any("bodyError" in line for line in footer):
        failures.append("triage printed a reason whose value is `none`: %r" % (footer,))

    # `bodyError: …` contains `error: …`. The sidecar's writer anchors the match (AppendReason); this
    # is the reader's half - one reason must produce exactly one line, under its own name.
    host, client = _build_fixture()
    host.status["reason.bodyError"] = "slot 3: no mount"
    footer = [line for line in triage(host, client) if "no mount" in line]
    if len(footer) != 1:
        failures.append("one bodyError produced %d triage line(s): %r" % (len(footer), footer))
    elif "bodyError" not in footer[0]:
        failures.append("bodyError was reported under another name: %r" % (footer[0],))

    # The log half: only the three shapes that explain a failure, and never the surrounding noise.
    host, client = _build_fixture()
    host.log_text = "\n".join([
        "Unrelated startup noise",
        "[Scenario] netcheck FAILED move: the peer's body never appeared here",
        "NullReferenceException: boom",
        "Unrelated teardown noise",
    ])
    footer = triage(host, client)
    if not any("netcheck FAILED move" in line for line in footer):
        failures.append("triage dropped the phase machine's own verdict: %r" % (footer,))
    if not any("NullReferenceException" in line for line in footer):
        failures.append("triage dropped an exception: %r" % (footer,))
    if any("noise" in line for line in footer):
        failures.append("triage printed an unrelated log line: %r" % (footer,))

    # The cap is a cap: a run that threw on every tick must not bury the verdict under its own log.
    host, client = _build_fixture()
    host.log_text = "\n".join("[Scenario] tick threw %d" % i for i in range(TRIAGE_LOG_LIMIT + 5))
    footer = triage(host, client)
    printed = [line for line in footer if "tick threw" in line]
    if len(printed) != TRIAGE_LOG_LIMIT:
        failures.append("triage printed %d log lines, expected %d"
                        % (len(printed), TRIAGE_LOG_LIMIT))
    if not any("suppressed" in line for line in footer):
        failures.append("triage truncated the log without saying so: %r" % (footer,))

    for name, fn, control in cases:
        mutator = mutators.get(control)
        if mutator is None:
            failures.append("assertion %s names a control with no mutator: %s" % (name, control))
            continue

        host, client = _build_fixture(mutator)
        # A mutator can override the suite, because the suite is a constructor argument and not a
        # readback - there is no fixture field to break. `control/unknown-suite-step` uses this; every
        # other control leaves it unset and gets the healthy suite.
        suite = getattr(client, "suite_override", SUITE)
        # Same channel for the two other constructor arguments, for the same reason.
        baseline = getattr(client, "baseline_override", BASELINE)
        enforce = getattr(client, "enforce_goals_override", False)
        result = next((r for r in Checker(host, client, "complete", suite=suite, baseline=baseline,
                                         goals=GOALS, enforce_goals=enforce).run()
                       if r.name == name), None)
        if result is None:
            failures.append("control %s: assertion %s vanished" % (control, name))
            continue
        if result.ok:
            failures.append("control %s did NOT fail %s (it reported: %s)" % (
                control, name, result.detail))
        elif verbose:
            print("  ok   %-*s <- %s" % (32, name, control))

    if failures:
        print("SELF-TEST FAILED")
        for f in failures:
            print("  " + f)
        return 1

    print("self-test: %d assertions, %d negative controls, all behaved" % (len(cases), len(mutators)))
    return 0


# ── Entry ───────────────────────────────────────────────────────────────────────────────────

def _latest_complete_run(root):
    """The newest sibling run under <root>/.. that has a complete perf sidecar on both sides.

    "Complete" is a readback, not a guess: a run directory whose players never launched has no
    sidecar, and picking it as a baseline would compare against nothing. Sorted by name, because the
    directories are stamped yyyyMMdd_HHmmss and a name sort is a time sort.
    """
    parent = os.path.dirname(os.path.abspath(root))
    candidates = sorted(d for d in glob.glob(os.path.join(parent, "*")) if os.path.isdir(d))
    for path in reversed(candidates):
        if os.path.abspath(path) == os.path.abspath(root):
            continue
        ok = True
        for name in ("host", "client"):
            side_dir = os.path.join(path, name)
            if not os.path.isdir(side_dir):
                ok = False
                break
            if _newest(os.path.join(side_dir, "pfe_netcheck_*.txt")) is None:
                ok = False
                break
            if _newest(os.path.join(side_dir, "frames_*.csv")) is None:
                ok = False
                break
        if ok:
            return path
    return None


def _print_perf_table(checker):
    """The A/B table and the goal scorecard, printed by main() rather than by an assertion.

    An assertion's detail line is one line by construction, and a comparison of eleven metrics on two
    sides is not. The assertions above still VOTE on these tables; this only shows them.
    """
    if checker.perf_table:
        print("")
        print("--- perf A/B (steady window, baseline -> current) ---")
        header = "  %-6s %-20s %12s %12s %9s" % ("side", "metric", "baseline", "current", "delta")
        print(header)
        for label, base, cur in checker.perf_table:
            for key, name, unit, pct_limit, _floor in PERF_METRICS:
                regressed, delta, pct = compare_perf(base.get(key), cur.get(key), pct_limit, 0.0)
                flag = "  REGRESSED" if regressed else ""
                print("  %-6s %-20s %12s %12s %9s%s" % (
                    label, name, _fmt_metric(base.get(key), unit),
                    _fmt_metric(cur.get(key), unit),
                    "n/a" if pct is None else "%+.1f%%" % pct, flag))

    if checker.goal_table:
        print("")
        print("--- perf goals (baseline -> current -> goal) ---")
        print("  %-34s %10s %10s %10s %8s  %s" % ("metric", "baseline", "current", "goal",
                                                  "to goal", "status"))
        for key, base, cur, target, unit, progress, status in checker.goal_table:
            print("  %-34s %10s %10s %10s %8s  %s" % (
                key, _fmt_metric(base, unit), _fmt_metric(cur, unit),
                _fmt_metric(target, unit),
                "n/a" if progress is None else "%.0f%%" % progress, status))


def main(argv):
    parser = argparse.ArgumentParser(description="PFE LAN multiplayer netcheck")
    parser.add_argument("--run", help="run directory containing host/ and client/")
    parser.add_argument("--self-test", action="store_true", help="verify the checker's own controls")
    parser.add_argument("--room-requested", action="store_true",
                        help="the run asked for a room transition, so one must be applied")
    parser.add_argument("--suite", default="",
                        help="comma list of the optional steps the run was asked to perform "
                             "(move, fire, all). Passed in rather than inferred from the CSV, because "
                             "'no row has phase 14' cannot tell 'not requested' from 'died first'. "
                             "'all' expands to every known step; an unknown step exits 2.")
    parser.add_argument("--baseline", default="",
                        help="a previous run directory, or 'latest'. Gates the relative change per "
                             "metric, independently for host and client. Two runs whose pacing "
                             "differs are REFUSED rather than compared.")
    parser.add_argument("--goal", default="",
                        help="goal config (tools/netcheck/net_goals.json). Prints a baseline -> "
                             "current -> goal scorecard; reports by default, votes only with "
                             "--enforce-goals.")
    parser.add_argument("--enforce-goals", action="store_true",
                        help="make an unmet goal fail the run. Off by default: a scorecard that is "
                             "red until the build is fast is a scorecard nobody reads.")
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args(argv)

    if args.self_test:
        return self_test(args.verbose)

    if not args.run:
        parser.error("--run <dir> is required (or use --self-test)")

    # Validated BEFORE the artifacts are read. A typo here is the caller's mistake, and the useful
    # answer is "that step does not exist", not twenty assertions about a run that performed none of
    # the steps it was asked for. Exit 2, not 1: 1 means "the run failed", and this run never happened.
    suite, unknown = expand_suite(args.suite.split(","))
    if unknown:
        print("netcheck: unknown suite step(s): %s (known: %s, all)"
              % (", ".join(unknown), ", ".join(KNOWN_SUITE_STEPS)))
        return 2

    host = load(os.path.join(args.run, "host"), "host")
    client = load(os.path.join(args.run, "client"), "client")

    # The baseline, resolved before any assertion runs so a missing directory is a usage error and
    # not a red verdict about the current build.
    baseline = None
    if args.baseline:
        base_dir = args.baseline
        if base_dir == "latest":
            base_dir = _latest_complete_run(args.run)
            if base_dir is None:
                print("netcheck: --baseline latest found no complete run beside %s" % args.run)
                return 2
        elif not os.path.isdir(base_dir):
            print("netcheck: --baseline %s is not a directory" % base_dir)
            return 2
        print("netcheck: baseline " + os.path.abspath(base_dir))
        baseline = (load(os.path.join(base_dir, "host"), "host"),
                    load(os.path.join(base_dir, "client"), "client"))

    goals = None
    if args.goal:
        try:
            goals = load_goals(args.goal)
        except (OSError, ValueError) as exc:
            print("netcheck: cannot read goal config: %s" % exc)
            return 2

    summary = os.path.join(args.run, "scenario.txt")

    print("netcheck: " + os.path.abspath(args.run))
    checker = Checker(host, client, summary, room_requested=args.room_requested,
                      suite=suite, baseline=baseline, goals=goals,
                      enforce_goals=args.enforce_goals)
    results = checker.run()
    print(format_results(results))

    failures = [r for r in results if not r.ok]
    if failures:
        reasons = triage(host, client)
        if reasons:
            print("")
            print("--- triage ---")
            for line in reasons:
                print("  " + line)
        _print_perf_table(checker)
        print("")
        print("  netcheck FAILED (%d red). Each line above names the readback that decided it." %
              len(failures))
        return 1

    # The tables are printed on a green run too, and only when there is something in them. A perf
    # run's answer is a table, not a verdict, and a reader who only sees it on failure never learns
    # what the build's numbers actually are.
    _print_perf_table(checker)

    print("")
    print("  netcheck PASSED.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
