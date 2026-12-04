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

HOST_ONLY_STATUS_KEYS = ("row.projUnits", "row.projTick", "row.live", "row.id")
# Every key here is emitted by PfeReplicationSession's panel rows. `row.message` used to be on this
# list because the synthetic fixture in this file emitted it - the fixture was written to match the
# checker instead of the session, so the checker demanded a key no build has ever published and
# `artifacts/schema` was red on every real run. A required key must be one the writer produces.
CLIENT_ONLY_STATUS_KEYS = ("row.localProj", "row.projPlayers", "row.room")

SCALAR_LINE = re.compile(r"^\s*([A-Za-z_][A-Za-z0-9_.]*)\s*=\s*(.*?)\s*$")
PHASE_DONE = 15
PHASE_FAILED = 16

# Phase names, used only to say which step stalled in a message.
PHASES = {
    10: "wait-connect",
    11: "wait-baseline",
    12: "enter-room",
    13: "wait-enemies",
    14: "hold",
    15: "done",
    16: "failed",
}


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

    if side.report_path is None:
        side.errors.append("no pfe_net_forensics_*.txt (was -pfe-net-forensics passed?)")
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

    return side


def _read(path):
    with io.open(path, encoding="utf-8", errors="replace") as fh:
        return fh.read()


# ── Assertions ──────────────────────────────────────────────────────────────────────────────
# Each returns (ok, detail). `detail` must quote the numbers, because the whole point of a red line
# in this output is that the reader can decide whether to believe it without opening the dump.

class Checker(object):
    def __init__(self, host, client, scenario, room_requested=True):
        self.host = host
        self.client = client
        self.scenario = scenario
        # Whether this run asked for a room transition at all. The orchestrator knows (it either
        # passed -pfe-scenario-net-room-x/y or it did not) and passes it here, so a default run is not
        # failed by an assertion about a step nobody requested.
        self.room_requested = room_requested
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
            ("session/host-started", self.check_host_session, "control/no-session-start"),
            ("session/client-started", self.check_client_session, "control/client-no-session-start"),
            ("wire/client-received-snapshots", self.check_snapshots, "control/zero-snapshots"),
            ("world/verdict", self.check_world, "control/world-mismatch"),
            ("projection/client-local-player", self.check_local_projection, "control/local-proj-zero"),
            ("projection/host-projects-units", self.check_host_projection, "control/host-proj-zero"),
            ("identity/shared-ids", self.check_shared, "control/zero-shared"),
            ("room/transition-applied", self.check_room, "control/room-not-applied"),
            ("enemies/projected", self.check_enemies, "control/no-enemies"),
            ("scenario/phase-completed", self.check_phases, "control/phase-stalled"),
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
        text = self.client.status.get("rowtext.world") or self.client.status.get("row.world")
        if not text:
            return False, "client published no `world=` row"
        verdict = text.split("world=", 1)[1].split("  ")[0].strip()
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

        if host_applied is not None and host_applied < 1:
            return False, "host roomTxApplied=%d: the requested transition was never applied" % host_applied

        if room in (None, "", "none"):
            # No active room means the projection has nowhere to put a unit; whatever the enemy
            # assertion says after this is about the room, not about replication.
            return False, "client has no active room (row.room=%r, scene=%r)" % (room, scene)

        if applied is not None and applied >= 0:
            return True, "client applied=%d host applied=%d room=%s scene=%s" % (
                applied, host_applied if host_applied is not None else -1, room, scene)
        return True, "client room=%s scene=%s (transition counter not in the CSV)" % (room, scene)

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
        "-- identity key spaces ----------------------------------------------------------",
    ]
    return "\n".join(lines) + "\n"


def _fixture_status(role, build="build 12345678 v0.1"):
    """A sidecar in the shape PfeNetCheck.BuildStatus actually writes.

    The shape matters more than the values. An earlier version emitted `row.message` - a key the
    session has never published - so the fixture agreed with the checker while both disagreed with
    the player, and the mismatch only surfaced on a real run.
    """
    proj_row = ("projTick=880  rooms=1  stream=yes  live=9  sync=9  worldSlots=16  id=9  unattr=0"
                if role == "host" else
                "projUnits=9  projPlayers=1  localProj=1  roomSkip=0  projRemoved=0")
    room_row = ("room=11:7  source=transition" if role == "client" else "room=11:7  source=host")
    lines = [
        "# PFE netcheck status",
        "schema = 1",
        "tag = " + role,
        "reason = budget",
        "role = " + role,
        "armed = 1",
        "frame = 900",
        "dump_frame = 900",
        "dumps = 1",
        "scene_loads = 2",
        "batchmode = 1",
        "debug_build = 1",
        "scene = SampleScene",
        "player_present = 1",
        "unscaled_time = 31.40",
        "machine = MACHINE",
        "build = " + build,
        "panel_lines = 24",
        "panel_publishers = 1",
        # `row.room` is the first key of the room row; `rowtext.room` is the whole row, which is what
        # check_world and a human both read.
        "row.room = 11:7",
        "rowtext.room = " + room_row,
        "rowtext.world = world=match  localRooms=14  hostRooms=14",
        "row.world = match",
        # One `row.` line per key, as BuildStatus writes them - first occurrence only, because the
        # writer now refuses to overwrite a key it has already emitted.
        "row.projTick = 880",
        "row.live = 9",
        "row.sync = 9",
        "row.id = 9",
        "row.projUnits = 9",
        "row.projPlayers = 1",
        "row.localProj = 1",
    ]
    return "\n".join(lines) + "\n"


def _fixture_csv(phase_final=PHASE_DONE):
    rows = ["frame,unityFrame,phase,inputX,inputY,posX,posY,shot,netTicks,localProj,projUnits,"
            "projPlayers,sync,live,roomTxApplied,snapOther,snapSelf"]
    for frame in range(0, 300):
        phase = 10 if frame < 40 else 11 if frame < 80 else 12 if frame < 120 else \
            13 if frame < 200 else 14 if frame < 290 else phase_final
        rows.append("%d,%d,%d,0,0,100.0,100.0,-1,%d,%d,%d,%d,%d,%d,%d,0,%d" % (
            frame, 1000 + frame, phase,
            0 if frame < 40 else 5,
            0 if frame < 80 else 1,
            0 if frame < 40 else 9,
            0 if frame < 40 else 1,
            0 if frame < 200 else 9,
            0 if frame < 80 else 9,
            0 if frame < 110 else 1,
            0 if frame < 120 else 1))
    return "\n".join(rows) + "\n"


def _build_fixture(mutate=None):
    host = Side("host")
    host.report_path = "host_report.txt"
    host.status_path = "host_status.txt"
    host.csv_path = "host.csv"
    host.parse_report(_fixture_report("host", host_units=12, local_units=12, shared=0))
    host.parse_status(_fixture_status("host"))
    host.parse_csv(_fixture_csv())

    client = Side("client")
    client.report_path = "client_report.txt"
    client.status_path = "client_status.txt"
    client.csv_path = "client.csv"
    client.parse_report(_fixture_report("client", host_units=12, local_units=11, shared=11))
    client.parse_status(_fixture_status("client"))
    client.parse_csv(_fixture_csv())

    if mutate:
        mutate(host, client)
    return host, client


def self_test(verbose=False):
    """Every assertion must PASS on the healthy fixture and FAIL on its own broken copy."""
    failures = []
    cases = Checker(*_build_fixture(), scenario=None).cases()

    # The healthy fixture: everything must be green, or the controls below prove nothing.
    host, client = _build_fixture()
    healthy = Checker(host, client, "complete").run()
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

    def no_session_start(h, c):
        h.parse_report(_fixture_report("host", 0, 12, 0).replace("counter.SessionStart = 1",
                                                                "counter.SessionStart = 0"))

    def missing_report(h, c):
        h.report_path = None
        h.errors.append("no pfe_net_forensics_*.txt (was -pfe-net-forensics passed?)")

    def missing_sidecar(h, c):
        c.status_path = None
        c.status.clear()
        c.errors.append("no pfe_netcheck_*.txt (the sidecar writer did not run)")

    def client_no_session_start(h, c):
        c.parse_report(_fixture_report("client", 12, 11, 11).replace(
            "counter.SessionStart = 1", "counter.SessionStart = 0"))

    def pre_harness(h, c):
        h.report = {k: v for k, v in h.report.items() if not k.startswith("scalar.")}

    mutators = {
        "control/missing-report": missing_report,
        "control/missing-sidecar": missing_sidecar,
        "control/pre-harness-report": pre_harness,
        "control/unarmed": unarmed,
        "control/build-mismatch": build_mismatch,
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

    for name, fn, control in cases:
        mutator = mutators.get(control)
        if mutator is None:
            failures.append("assertion %s names a control with no mutator: %s" % (name, control))
            continue

        host, client = _build_fixture(mutator)
        result = next((r for r in Checker(host, client, "complete").run() if r.name == name), None)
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

def main(argv):
    parser = argparse.ArgumentParser(description="PFE LAN multiplayer netcheck")
    parser.add_argument("--run", help="run directory containing host/ and client/")
    parser.add_argument("--self-test", action="store_true", help="verify the checker's own controls")
    parser.add_argument("--room-requested", action="store_true",
                        help="the run asked for a room transition, so one must be applied")
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args(argv)

    if args.self_test:
        return self_test(args.verbose)

    if not args.run:
        parser.error("--run <dir> is required (or use --self-test)")

    host = load(os.path.join(args.run, "host"), "host")
    client = load(os.path.join(args.run, "client"), "client")

    summary = os.path.join(args.run, "scenario.txt")

    print("netcheck: " + os.path.abspath(args.run))
    results = Checker(host, client, summary, room_requested=args.room_requested).run()
    print(format_results(results))

    failures = [r for r in results if not r.ok]
    if failures:
        print("")
        print("  netcheck FAILED (%d red). Each line above names the readback that decided it." %
              len(failures))
        return 1

    print("")
    print("  netcheck PASSED.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
