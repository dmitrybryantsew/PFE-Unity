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
PHASE_MOVE = 14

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

    return side


def _read(path):
    with io.open(path, encoding="utf-8", errors="replace") as fh:
        return fh.read()


# ── Assertions ──────────────────────────────────────────────────────────────────────────────
# Each returns (ok, detail). `detail` must quote the numbers, because the whole point of a red line
# in this output is that the reader can decide whether to believe it without opening the dump.

class Checker(object):
    def __init__(self, host, client, scenario, room_requested=True, suite=None):
        self.host = host
        self.client = client
        self.scenario = scenario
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
            ("fire/peer-saw-shot", self.check_fire, "control/peer-blind-to-shot"),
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
                 peer_late_frames=0):
    """A CSV in the shape the scenario writes, including the optional suite steps.

    `walk_world` is how far the LOCAL player travels during the move phase and `peer_world` how far
    the peer's body does. They are separate parameters because the whole point of the move assertion
    is that those two numbers come from different machines: a control that zeroed both at once would
    not show which link it had broken.
    """
    rows = ["frame,unityFrame,phase,inputX,inputY,posX,posY,shot,netTicks,localProj,projUnits,"
            "projPlayers,sync,live,roomTxApplied,snapOther,snapSelf,peerX,peerY,"
            "peerShots,peerFire,peerProjectiles"]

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

        pos_x = 100.0 + walk * walk_world
        # The peer's body exists from the enemy phase on; before that the scenario writes NaN, and a
        # control that left it NaN forever is how "the body was never published" gets exercised.
        # `peer_late_frames` pushes its arrival a few rows into the MOVE phase, which is the shape a
        # real run has when BodyBuilt lands just after the enemy phase ends.
        if peer_absent or frame < 120 or (160 <= frame < 160 + peer_late_frames):
            peer_x, peer_y = "NaN", "NaN"
        else:
            peer_x = "%.4f" % (200.0 + walk * peer_world)
            peer_y = "200.0000"

        # The peer's fire evidence begins when the fire phase does. Zero before that: a body nobody
        # has asked to fire yet is not evidence of a broken wire, and a fixture that was already
        # firing during the move phase would let a control pass for the wrong reason.
        firing = frame >= 210
        shots_value = peer_shots if firing else 0
        fire_value = peer_fire if firing else 0
        proj_value = peer_projectiles if firing else 0

        rows.append("%d,%d,%d,%s,%s,%.4f,%.4f,-1,%d,%d,%d,%d,%d,%d,%d,0,%d,%s,%s,%d,%d,%d" % (
            frame, 1000 + frame, phase,
            "0.000" if frame < 40 else "5.000",       # inputX
            "0.000" if frame < 80 else "1.000",       # inputY
            pos_x, 100.0,                             # posX, posY
            0 if frame < 40 else 5,                   # netTicks
            0 if frame < 80 else 1,                   # localProj
            0 if frame < 40 else 9,                   # projUnits
            0 if frame < 40 else 1,                   # projPlayers
            0 if frame < 200 else 9,                  # sync
            0 if frame < 80 else 9,                   # live
            0 if frame < 110 else room_applied,       # roomTxApplied
            0 if frame < 120 else 1,                  # snapSelf (snapOther is the literal 0)
            peer_x, peer_y,
            shots_value, fire_value, proj_value))
    return "\n".join(rows) + "\n"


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
    host.parse_csv(_fixture_csv())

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
    client.parse_csv(_fixture_csv(room_applied=0))

    if mutate:
        mutate(host, client)
    return host, client


def self_test(verbose=False):
    """Every assertion must PASS on the healthy fixture and FAIL on its own broken copy."""
    failures = []
    cases = Checker(*_build_fixture(), scenario=None).cases()

    # The suite the controls run with. It has to be non-empty here or the three suite assertions
    # short-circuit to "not requested" and every control aimed at them passes without testing
    # anything - the exact shape of a green suite that proves nothing.
    SUITE = ["move", "fire"]

    # The healthy fixture: everything must be green, or the controls below prove nothing.
    host, client = _build_fixture()
    healthy = Checker(host, client, "complete", suite=SUITE).run()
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
        result = next((r for r in Checker(host, client, "complete", suite=suite).run()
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

    summary = os.path.join(args.run, "scenario.txt")

    print("netcheck: " + os.path.abspath(args.run))
    results = Checker(host, client, summary, room_requested=args.room_requested,
                      suite=suite).run()
    print(format_results(results))

    failures = [r for r in results if not r.ok]
    if failures:
        reasons = triage(host, client)
        if reasons:
            print("")
            print("--- triage ---")
            for line in reasons:
                print("  " + line)
        print("")
        print("  netcheck FAILED (%d red). Each line above names the readback that decided it." %
              len(failures))
        return 1

    print("")
    print("  netcheck PASSED.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
