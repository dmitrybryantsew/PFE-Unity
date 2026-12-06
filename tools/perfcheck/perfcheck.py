"""perfcheck.py - the validator and A/B regression checker for the gameplay performance harness.

WHAT THIS READS
  <run>/perf_status_*.txt        PfePerfScenario sidecar (key = value, no prose)
  <run>/frames_*.txt             PfeFrameSeriesRecorder summary (reads ONLY `-- scalars --` and
                                 `-- tickables_tsv --`; parses zero prose)
  <run>/frames_*.csv             Per-frame 29-column series (phase, wallFrame_ms, ftCpuMain_ms,
                                 ftGpu_ms, gcAlloc_bytes, batches, setPassCalls, drawCalls,
                                 simFrame_ms, simTick_ms, view markers, ticksDelta, posX/posY)

WHAT IT DECIDES
  1. Single-run mode (`--run <dir>`): asserts INSTRUMENT HEALTH and SCENARIO COMPLETION (never
     absolute millisecond budgets — a Development build on a dev machine is not a shipping target),
     and prints a structured per-phase + tick-vs-idle + top-tickables report.
  2. Baseline comparison mode (`--run <dir> --baseline <base>`): runs an A/B regression gate on
     relative deltas (with absolute noise floors so 0.02 ms -> 0.04 ms jitter never false-positives).
  3. Self-test mode (`--self-test`): builds synthetic runs and mutates one fault at a time to prove
     every assertion and regression detector actually fails on broken input.
"""

import argparse
import csv
import glob
import math
import os
import re
import shutil
import sys
import tempfile

# ── Vocabulary (cross-checked against PfePerfScenario.cs and Run-PerfCheck.ps1 by lint tests) ──

PHASE_SCHEMA = 1
FRAMESERIES_SCHEMA = 1

PHASE_WAIT_WORLD = 20
PHASE_ENTER_ROOM = 21
PHASE_WARMUP = 22
PHASE_IDLE = 23
PHASE_MOVE = 24
PHASE_FIRE = 25
PHASE_TRANSITION = 26
PHASE_DONE = 27
PHASE_FAILED = 28

PHASES = {
    20: "wait-world",
    21: "enter-room",
    22: "warmup",
    23: "idle",
    24: "move",
    25: "fire",
    26: "transition",
    27: "done",
    28: "failed",
}

STEP_TO_PHASE = {
    "idle": PHASE_IDLE,
    "move": PHASE_MOVE,
    "fire": PHASE_FIRE,
    "transition": PHASE_TRANSITION,
}

KNOWN_SUITE_STEPS = ("idle", "move", "fire", "transition")

REQUIRED_STATUS_KEYS = (
    "schema",
    "phase_schema",
    "tag",
    "suite",
    "final_phase",
    "final_phase_name",
    "fail_reason",
    "debug_build",
    "batchmode",
    "screen_width",
    "screen_height",
    "scene",
    "room_start",
    "room_end",
    "boot_seconds",
    "wall_seconds",
    "total_frames",
    "exceptions",
    "move_peak_px",
    "build",
    "machine",
)

REQUIRED_SCALARS = (
    "scalar.frameseries_schema",
    "scalar.is_debug_build",
    "scalar.batchmode",
    "scalar.frames_recorded",
    "scalar.steady_state_frame",
    "scalar.measured_frames",
    "scalar.exceptions",
    "scalar.frame_timing_enabled",
    "scalar.rec_gc_alloc",
    "scalar.rec_batches",
    "scalar.rec_set_pass",
    "scalar.rec_draw_calls",
    "scalar.rec_room_visuals",
    "scalar.rec_fog_mask",
    "scalar.simloop_resolved",
    "scalar.tickable_count",
    "scalar.tickables_calls",
    "scalar.tickables_invalidated",
    "scalar.dropped_ticks_measured",
    "scalar.renderers_last",
)

REQUIRED_CSV_COLUMNS = (
    "frame",
    "unityFrame",
    "phase",
    "sampledRenderer",
    "wallFrame_ms",
    "cpuMainThread_ms",
    "ftCpuMain_ms",
    "ftCpuFrame_ms",
    "ftGpu_ms",
    "gcAlloc_bytes",
    "batches",
    "setPassCalls",
    "drawCalls",
    "simFrame_ms",
    "simTick_ms",
    "simTickSelf_ms",
    "viewRoomVisualsLate_ms",
    "viewObjectVisuals_ms",
    "viewFogMask_ms",
    "viewCameraLate_ms",
    "viewHud_ms",
    "viewNpcAnim_ms",
    "ticksDelta",
    "tickIndex",
    "droppedTicks",
    "tickableCount",
    "renderers",
    "posX",
    "posY",
)

VIEW_COLUMNS = (
    "viewRoomVisualsLate_ms",
    "viewObjectVisuals_ms",
    "viewFogMask_ms",
    "viewCameraLate_ms",
    "viewHud_ms",
    "viewNpcAnim_ms",
)

MOVE_MIN_PX = 12.0
KV_RE = re.compile(r"^\s*([A-Za-z_][A-Za-z0-9_.]*)\s*=\s*(.*?)\s*$")


# ── Helpers ───────────────────────────────────────────────────────────────────────────────────


def expand_suite(tokens):
    steps = []
    unknown = []
    for raw in tokens:
        name = (raw or "").strip().lower()
        if not name:
            continue
        if name == "all":
            for s in KNOWN_SUITE_STEPS:
                if s not in steps:
                    steps.append(s)
        elif name in KNOWN_SUITE_STEPS:
            if name not in steps:
                steps.append(name)
        else:
            unknown.append(name)
    return steps, unknown


def percentile(values, p):
    if not values:
        return 0.0
    s = sorted(values)
    idx = max(0, min(len(s) - 1, math.ceil(p * len(s)) - 1))
    return s[idx]


def latest_file(directory, pattern):
    hits = glob.glob(os.path.join(directory, pattern))
    if not hits:
        return None
    hits.sort(key=lambda p: (os.path.getmtime(p), p))
    return hits[-1]


def parse_kv_file(path):
    data = {}
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            stripped = line.strip()
            if not stripped or stripped.startswith("#"):
                continue
            m = KV_RE.match(stripped)
            if m:
                data[m.group(1)] = m.group(2)
    return data


def parse_frames_txt(path):
    scalars = {}
    tickables = {}
    section = None
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        for raw in f:
            line = raw.rstrip("\r\n")
            s = line.strip()
            if s == "-- scalars --":
                section = "scalars"
                continue
            if s == "-- end scalars --":
                section = None
                continue
            if s == "-- tickables_tsv --":
                section = "tickables"
                continue
            if s == "-- end tickables_tsv --":
                section = None
                continue

            if section == "scalars":
                m = KV_RE.match(s)
                if m:
                    scalars[m.group(1)] = m.group(2)
            elif section == "tickables":
                if not s or s.startswith("type\t"):
                    continue
                parts = line.split("\t")
                if len(parts) >= 6:
                    try:
                        tickables[parts[0]] = {
                            "type": parts[0],
                            "instances": int(parts[1]),
                            "calls": int(parts[2]),
                            "total_ms": float(parts[3]),
                            "avg_ms": float(parts[4]),
                            "max_ms": float(parts[5]),
                        }
                    except ValueError:
                        pass
    return scalars, tickables


def parse_frames_csv(path):
    with open(path, "r", encoding="utf-8", newline="") as f:
        reader = csv.DictReader(f)
        fieldnames = tuple(reader.fieldnames or ())
        rows = []
        for row in reader:
            parsed = {}
            for k, v in row.items():
                if k is None:
                    continue
                try:
                    parsed[k] = float(v)
                except (TypeError, ValueError):
                    parsed[k] = 0.0
            rows.append(parsed)
    return fieldnames, rows


def as_int(mapping, key, default=-1):
    try:
        return int(float(mapping[key]))
    except (KeyError, ValueError, TypeError):
        return default


def as_float(mapping, key, default=0.0):
    try:
        return float(mapping[key])
    except (KeyError, ValueError, TypeError):
        return default


# ── Loaded run model ──────────────────────────────────────────────────────────────────────────


class PerfRun:
    def __init__(self, directory):
        self.dir = directory
        self.status_path = latest_file(directory, "perf_status_*.txt")
        self.frames_txt_path = latest_file(directory, "frames_*.txt")
        self.frames_csv_path = latest_file(directory, "frames_*.csv")

        self.status = parse_kv_file(self.status_path) if self.status_path else {}
        if self.frames_txt_path:
            self.scalars, self.tickables = parse_frames_txt(self.frames_txt_path)
        else:
            self.scalars, self.tickables = {}, {}

        if self.frames_csv_path:
            self.csv_columns, self.rows = parse_frames_csv(self.frames_csv_path)
        else:
            self.csv_columns, self.rows = (), []

    def is_headless(self):
        return as_int(self.status, "batchmode", 0) == 1

    def steady_rows(self):
        # Steady-state measured rows: every row in an active step phase (idle/move/fire/transition),
        # falling back to rows at or after scalar.steady_state_frame.
        step_phases = set(STEP_TO_PHASE.values())
        by_phase = [r for r in self.rows if int(r.get("phase", 0)) in step_phases]
        if by_phase:
            return by_phase
        start = max(0, as_int(self.scalars, "scalar.steady_state_frame", 0))
        return self.rows[start:]

    def steady_non_transition_rows(self):
        # Steady-state gameplay frames excluding intentional room-load hitches in phase 26.
        steady = {PHASE_IDLE, PHASE_MOVE, PHASE_FIRE}
        rows = [r for r in self.rows if int(r.get("phase", 0)) in steady]
        return rows if rows else self.steady_rows()

    def phase_rows(self, phase_code):
        return [r for r in self.rows if int(r.get("phase", 0)) == phase_code]

    def column_stats(self, col, rows=None):
        src = self.steady_non_transition_rows() if rows is None else rows
        vals = [r.get(col, 0.0) for r in src]
        if not vals:
            return {"n": 0, "mean": 0.0, "p50": 0.0, "p95": 0.0, "p99": 0.0, "max": 0.0}
        return {
            "n": len(vals),
            "mean": sum(vals) / len(vals),
            "p50": percentile(vals, 0.50),
            "p95": percentile(vals, 0.95),
            "p99": percentile(vals, 0.99),
            "max": max(vals),
        }

    def suite_steps(self):
        raw = self.status.get("suite", "")
        steps, _ = expand_suite(raw.split(","))
        return steps


# ── Validation & regression gate ──────────────────────────────────────────────────────────────


class CheckResult:
    def __init__(self):
        self.assertions = []  # (name, passed, detail)
        self.warnings = []

    def add(self, name, passed, detail):
        self.assertions.append((name, bool(passed), detail))

    def warn(self, msg):
        self.warnings.append(msg)

    @property
    def passed(self):
        return all(ok for _, ok, _ in self.assertions)


def validate_run(run, expected_suite=None, prefix=""):
    res = CheckResult()
    p = (prefix + "/") if prefix else ""

    # 1. Artifacts present
    missing_files = []
    if not run.status_path:
        missing_files.append("perf_status_*.txt")
    if not run.frames_txt_path:
        missing_files.append("frames_*.txt")
    if not run.frames_csv_path:
        missing_files.append("frames_*.csv")
    res.add(
        p + "artifacts/present",
        len(missing_files) == 0 and len(run.rows) > 0,
        f"rows={len(run.rows)}" if not missing_files else "missing: " + ", ".join(missing_files),
    )
    if missing_files:
        return res

    # 2. Schema completeness
    miss_status = [k for k in REQUIRED_STATUS_KEYS if k not in run.status]
    miss_scalars = [k for k in REQUIRED_SCALARS if k not in run.scalars]
    miss_cols = [c for c in REQUIRED_CSV_COLUMNS if c not in run.csv_columns]
    phase_schema = as_int(run.status, "phase_schema", -1)
    fs_schema = as_int(run.scalars, "scalar.frameseries_schema", -1)
    schema_ok = (
        not miss_status
        and not miss_scalars
        and not miss_cols
        and phase_schema == PHASE_SCHEMA
        and fs_schema == FRAMESERIES_SCHEMA
    )
    schema_bits = []
    if miss_status:
        schema_bits.append("status:" + ",".join(miss_status[:4]))
    if miss_scalars:
        schema_bits.append("scalars:" + ",".join(miss_scalars[:4]))
    if miss_cols:
        schema_bits.append("csv:" + ",".join(miss_cols[:4]))
    if phase_schema != PHASE_SCHEMA:
        schema_bits.append(f"phase_schema={phase_schema}!=expected {PHASE_SCHEMA}")
    if fs_schema != FRAMESERIES_SCHEMA:
        schema_bits.append(f"frameseries_schema={fs_schema}!=expected {FRAMESERIES_SCHEMA}")
    res.add(
        p + "artifacts/schema",
        schema_ok,
        f"phase_schema={phase_schema} fs_schema={fs_schema} cols={len(run.csv_columns)}"
        if schema_ok
        else "; ".join(schema_bits),
    )

    # 3. Development build check (Release builds compile away ProfilerMarkers silently)
    st_dbg = as_int(run.status, "debug_build", 0)
    sc_dbg = as_int(run.scalars, "scalar.is_debug_build", 0)
    res.add(
        p + "build/development",
        st_dbg == 1 and sc_dbg == 1,
        f"status.debug_build={st_dbg} recorder.is_debug_build={sc_dbg}",
    )

    # 4. Zero harness exceptions
    st_exc = as_int(run.status, "exceptions", -1)
    sc_exc = as_int(run.scalars, "scalar.exceptions", -1)
    res.add(
        p + "run/clean",
        st_exc == 0 and sc_exc == 0,
        f"scenario_exceptions={st_exc} recorder_exceptions={sc_exc}",
    )

    # 5. Scenario completed
    final_phase = as_int(run.status, "final_phase", -1)
    fail_reason = run.status.get("fail_reason", "")
    res.add(
        p + "scenario/completed",
        final_phase == PHASE_DONE and fail_reason == "none",
        f"final_phase={final_phase} ({PHASES.get(final_phase, '?')}) fail_reason={fail_reason}",
    )

    # 6. Requested suite steps actually executed
    if expected_suite:
        req_steps, unknown = expand_suite(expected_suite)
    else:
        req_steps, unknown = run.suite_steps(), []
    missing_steps = []
    step_counts = []
    for step in req_steps:
        code = STEP_TO_PHASE[step]
        cnt = len(run.phase_rows(code))
        step_counts.append(f"{step}={cnt}")
        if cnt <= 0:
            missing_steps.append(step)
    res.add(
        p + "scenario/suite-executed",
        len(unknown) == 0 and len(req_steps) > 0 and len(missing_steps) == 0,
        (", ".join(step_counts) if step_counts else "empty suite")
        + (f"; unknown={unknown}" if unknown else "")
        + (f"; missing_rows={missing_steps}" if missing_steps else ""),
    )

    # 7. Move step actually moved the player (guards against dead key bindings)
    if "move" in req_steps:
        move_px = as_float(run.status, "move_peak_px", 0.0)
        res.add(
            p + "scenario/move-happened",
            move_px >= MOVE_MIN_PX,
            f"move_peak_px={move_px:.1f} (min {MOVE_MIN_PX:.0f})",
        )

    # 8. Instrument health (recorders + SimLoop + GPU if windowed)
    headless = run.is_headless()
    ft_on = as_int(run.scalars, "scalar.frame_timing_enabled", 0) == 1
    gc_ok = as_int(run.scalars, "scalar.rec_gc_alloc", 0) == 1
    rv_ok = as_int(run.scalars, "scalar.rec_room_visuals", 0) == 1
    fm_ok = as_int(run.scalars, "scalar.rec_fog_mask", 0) == 1
    sim_ok = as_int(run.scalars, "scalar.simloop_resolved", 0) == 1
    tc_calls = as_int(run.scalars, "scalar.tickables_calls", 0)
    bat_ok = as_int(run.scalars, "scalar.rec_batches", 0) == 1
    sp_ok = as_int(run.scalars, "scalar.rec_set_pass", 0) == 1
    dc_ok = as_int(run.scalars, "scalar.rec_draw_calls", 0) == 1

    gpu_stats = run.column_stats("ftGpu_ms")
    gpu_ok = headless or gpu_stats["max"] > 0.0

    rec_problems = []
    if not ft_on:
        rec_problems.append("frameTiming=0")
    if not gc_ok:
        rec_problems.append("gcAlloc=0")
    if not rv_ok:
        rec_problems.append("roomVisuals=0")
    if not fm_ok:
        rec_problems.append("fogMask=0")
    if not sim_ok:
        rec_problems.append("simloop=0")
    if tc_calls <= 0:
        rec_problems.append(f"tickables_calls={tc_calls}")
    if not headless:
        if not bat_ok:
            rec_problems.append("batches=0")
        if not sp_ok:
            rec_problems.append("setPass=0")
        if not dc_ok:
            rec_problems.append("drawCalls=0")
        if not gpu_ok:
            rec_problems.append("ftGpu_ms=0(windowed)")

    res.add(
        p + "instrument/recorders",
        len(rec_problems) == 0,
        f"mode={'headless' if headless else 'windowed'} tickables_calls={tc_calls} gpu_p50={gpu_stats['p50']:.2f}ms"
        if not rec_problems
        else "faults: " + ", ".join(rec_problems),
    )

    # 9. Sim catch-up spiral check
    dropped = as_int(run.scalars, "scalar.dropped_ticks_measured", 0)
    res.add(
        p + "sim/no-spiral",
        dropped == 0,
        f"dropped_ticks_measured={dropped}",
    )

    # 10. Tickable invalidation warning (expected if a room transition ran)
    if as_int(run.scalars, "scalar.tickables_invalidated", 0) == 1:
        if "transition" in req_steps:
            res.warn("TickableCostTable invalidated during room transition (expected when changing rooms).")
        else:
            res.warn("TickableCostTable invalidated mid-window (an entity spawned/despawned during steady state).")

    return res


def compare_runs(base, cur, max_pct=15.0, max_gc_pct=20.0, max_render_pct=15.0):
    res = CheckResult()
    rows = []  # (metric, base_val, cur_val, delta, pct, unit, ok)

    # Compatibility gate: never compare headless against windowed
    same_mode = base.is_headless() == cur.is_headless()
    res.add(
        "compare/compatible",
        same_mode,
        f"baseline={'headless' if base.is_headless() else 'windowed'} "
        f"current={'headless' if cur.is_headless() else 'windowed'}",
    )
    if not same_mode:
        return res, rows

    if (
        base.status.get("screen_width") != cur.status.get("screen_width")
        or base.status.get("screen_height") != cur.status.get("screen_height")
    ):
        res.warn(
            f"Resolution differs: baseline={base.status.get('screen_width')}x{base.status.get('screen_height')} "
            f"vs current={cur.status.get('screen_width')}x{cur.status.get('screen_height')}"
        )

    if base.status.get("room_end") != cur.status.get("room_end"):
        res.warn(
            f"Room differs: baseline={base.status.get('room_end')} vs current={cur.status.get('room_end')}"
        )

    def check_metric(name, b_val, c_val, pct_limit, abs_floor, unit):
        delta = c_val - b_val
        pct = (delta / b_val * 100.0) if b_val > 1e-9 else (100.0 if delta > abs_floor else 0.0)
        regressed = (delta > abs_floor) and (pct > pct_limit)
        rows.append((name, b_val, c_val, delta, pct, unit, not regressed))
        res.add(
            "regress/" + name,
            not regressed,
            f"base={b_val:.2f}{unit} cur={c_val:.2f}{unit} delta={delta:+.2f}{unit} ({pct:+.1f}%, limit +{pct_limit:.0f}% / +{abs_floor:.2f}{unit})",
        )

    b_wall = base.column_stats("wallFrame_ms")
    c_wall = cur.column_stats("wallFrame_ms")
    check_metric("wallFrame_ms_p50", b_wall["p50"], c_wall["p50"], max_pct, 0.50, "ms")
    check_metric("wallFrame_ms_p95", b_wall["p95"], c_wall["p95"], max_pct, 0.75, "ms")

    b_cpu = base.column_stats("ftCpuMain_ms")
    c_cpu = cur.column_stats("ftCpuMain_ms")
    check_metric("ftCpuMain_ms_p50", b_cpu["p50"], c_cpu["p50"], max_pct, 0.50, "ms")
    check_metric("ftCpuMain_ms_p95", b_cpu["p95"], c_cpu["p95"], max_pct, 0.75, "ms")

    if not cur.is_headless():
        b_gpu = base.column_stats("ftGpu_ms")
        c_gpu = cur.column_stats("ftGpu_ms")
        check_metric("ftGpu_ms_p50", b_gpu["p50"], c_gpu["p50"], max_pct, 0.50, "ms")
        check_metric("ftGpu_ms_p95", b_gpu["p95"], c_gpu["p95"], max_pct, 0.75, "ms")

    b_sim = base.column_stats("simFrame_ms")
    c_sim = cur.column_stats("simFrame_ms")
    check_metric("simFrame_ms_p50", b_sim["p50"], c_sim["p50"], max_pct, 0.25, "ms")
    check_metric("simFrame_ms_p95", b_sim["p95"], c_sim["p95"], max_pct, 0.25, "ms")

    b_gc = base.column_stats("gcAlloc_bytes")
    c_gc = cur.column_stats("gcAlloc_bytes")
    check_metric("gcAlloc_bytes_p50", b_gc["p50"], c_gc["p50"], max_gc_pct, 4096.0, "B")
    check_metric("gcAlloc_bytes_p95", b_gc["p95"], c_gc["p95"], max_gc_pct, 8192.0, "B")

    if not cur.is_headless():
        b_bat = base.column_stats("batches")
        c_bat = cur.column_stats("batches")
        b_sp = base.column_stats("setPassCalls")
        c_sp = cur.column_stats("setPassCalls")
        check_metric("batches_p50", b_bat["p50"], c_bat["p50"], max_render_pct, 5.0, "")
        check_metric("setPassCalls_p50", b_sp["p50"], c_sp["p50"], max_render_pct, 5.0, "")

    # Tickable per-call avg regression check (only for significant tickables >= 5 ms total)
    regressed_tickables = []
    for name, c_entry in cur.tickables.items():
        if c_entry["total_ms"] < 5.0 or c_entry["calls"] < 10:
            continue
        b_entry = base.tickables.get(name)
        if not b_entry or b_entry["calls"] < 10:
            continue
        b_avg = b_entry["avg_ms"]
        c_avg = c_entry["avg_ms"]
        delta = c_avg - b_avg
        pct = (delta / b_avg * 100.0) if b_avg > 1e-9 else 100.0
        if delta > 0.02 and pct > max_pct:
            regressed_tickables.append(f"{name}({b_avg:.3f}->{c_avg:.3f}ms, {pct:+.0f}%)")
    res.add(
        "regress/tickables",
        len(regressed_tickables) == 0,
        "all steady" if not regressed_tickables else "slower: " + ", ".join(regressed_tickables[:5]),
    )

    return res, rows


# ── Formatting ────────────────────────────────────────────────────────────────────────────────


def format_run_report(run, check_res, compare_res=None, compare_rows=None):
    lines = []
    overall_ok = check_res.passed and (compare_res is None or compare_res.passed)
    lines.append(("PASS" if overall_ok else "FAIL") + "  perfcheck")
    lines.append(
        f"  run      : {run.dir}  (tag={run.status.get('tag', '?')} "
        f"mode={'headless' if run.is_headless() else 'windowed'} "
        f"{run.status.get('screen_width', '?')}x{run.status.get('screen_height', '?')} "
        f"build={run.status.get('build', '?')})"
    )
    lines.append(
        f"  room     : start={run.status.get('room_start', '?')}  "
        f"end={run.status.get('room_end', '?')}  "
        f"size={run.status.get('room_size', '?')}  "
        f"boot={run.status.get('boot_seconds', '?')}s  "
        f"suite={run.status.get('suite', '?')}"
    )
    enter_cmd = run.status.get("enter_cmd", "(none)")
    if enter_cmd and enter_cmd != "(none)":
        lines.append(f"  enter_cmd: {enter_cmd}")
    rec_fps = as_int(run.status, "record_fps", 0)
    if rec_fps > 0:
        rec_frames = as_int(run.status, "record_frames", 0)
        rec_errs = as_int(run.status, "record_errors", 0)
        lines.append(
            f"  record   : ON ({rec_fps} fps, {rec_frames} frames, errors={rec_errs} "
            f"-- GPU readback overhead included; do not use as A/B baseline)"
        )
    lines.append("")

    lines.append("--- assertions ---")
    for name, ok, detail in check_res.assertions:
        lines.append(f"  [{'PASS' if ok else 'FAIL'}] {name:28s} {detail}")
    if compare_res is not None:
        for name, ok, detail in compare_res.assertions:
            lines.append(f"  [{'PASS' if ok else 'FAIL'}] {name:28s} {detail}")

    all_warnings = list(check_res.warnings) + (list(compare_res.warnings) if compare_res else [])
    if all_warnings:
        lines.append("")
        lines.append("--- warnings ---")
        for w in all_warnings:
            lines.append("  ! " + w)

    if run.rows:
        enter_rows = run.phase_rows(PHASE_ENTER_ROOM)
        if enter_rows:
            ew = run.column_stats("wallFrame_ms", enter_rows)
            ec = run.column_stats("ftCpuMain_ms", enter_rows)
            egc = run.column_stats("gcAlloc_bytes", enter_rows)
            total_ms = sum(r.get("wallFrame_ms", 0.0) for r in enter_rows)
            lines.append("")
            lines.append("--- enter-room spike (phase 21) ---")
            lines.append(
                f"  frames={len(enter_rows)}  total_wall={total_ms:.1f} ms  "
                f"max_wall_frame={ew['max']:.1f} ms  max_ftCpu={ec['max']:.1f} ms  "
                f"max_gc={egc['max'] / 1024.0:.1f} KiB"
            )

        steady = run.steady_non_transition_rows()
        lines.append("")
        lines.append("--- steady-state metrics (excluding boot, warmup, transition) ---")
        lines.append(f"  {'metric':24s} {'n':>5s} {'p50':>9s} {'p95':>9s} {'p99':>9s} {'max':>9s}")
        for col in (
            "wallFrame_ms",
            "ftCpuMain_ms",
            "ftGpu_ms",
            "simFrame_ms",
            "simTick_ms",
            "gcAlloc_bytes",
            "batches",
            "setPassCalls",
            "drawCalls",
        ) + VIEW_COLUMNS:
            st = run.column_stats(col, steady)
            lines.append(
                f"  {col:24s} {st['n']:5d} {st['p50']:9.2f} {st['p95']:9.2f} {st['p99']:9.2f} {st['max']:9.2f}"
            )

        # Tick frames vs idle frames split (zero-lag wallFrame_ms)
        idle_f = [r["wallFrame_ms"] for r in steady if r.get("ticksDelta", 0.0) <= 0.0]
        tick_f = [r["wallFrame_ms"] for r in steady if r.get("ticksDelta", 0.0) > 0.0]
        lines.append("")
        lines.append("--- tick vs idle frames (wallFrame_ms) ---")
        lines.append(
            f"  idle frames (0 ticks): n={len(idle_f):4d}  "
            f"p50={percentile(idle_f, 0.50):6.2f} ms  p95={percentile(idle_f, 0.95):6.2f} ms"
        )
        lines.append(
            f"  tick frames (>0 tick): n={len(tick_f):4d}  "
            f"p50={percentile(tick_f, 0.50):6.2f} ms  p95={percentile(tick_f, 0.95):6.2f} ms"
        )

        # Per-phase breakdown
        lines.append("")
        lines.append("--- per-phase breakdown ---")
        lines.append(
            f"  {'phase':12s} {'n':>5s} {'wall_p50':>9s} {'wall_p95':>9s} {'cpu_p50':>8s} "
            f"{'gpu_p50':>8s} {'sim_p50':>8s} {'gc_KiB':>8s} {'batches':>8s}"
        )
        for step in KNOWN_SUITE_STEPS:
            code = STEP_TO_PHASE[step]
            pr = run.phase_rows(code)
            if not pr:
                continue
            w = run.column_stats("wallFrame_ms", pr)
            c = run.column_stats("ftCpuMain_ms", pr)
            g = run.column_stats("ftGpu_ms", pr)
            s = run.column_stats("simFrame_ms", pr)
            gc = run.column_stats("gcAlloc_bytes", pr)
            b = run.column_stats("batches", pr)
            lines.append(
                f"  {step:12s} {len(pr):5d} {w['p50']:9.2f} {w['p95']:9.2f} {c['p50']:8.2f} "
                f"{g['p50']:8.2f} {s['p50']:8.2f} {gc['p50'] / 1024.0:8.1f} {b['p50']:8.0f}"
            )

        # Top tickables
        if run.tickables:
            ranked = sorted(run.tickables.values(), key=lambda e: e["total_ms"], reverse=True)[:10]
            lines.append("")
            lines.append("--- top tickables (steady-state) ---")
            lines.append(f"  {'type':32s} {'inst':>5s} {'calls':>7s} {'total_ms':>9s} {'avg_ms':>8s} {'max_ms':>8s}")
            for e in ranked:
                lines.append(
                    f"  {e['type']:32s} {e['instances']:5d} {e['calls']:7d} "
                    f"{e['total_ms']:9.1f} {e['avg_ms']:8.3f} {e['max_ms']:8.3f}"
                )

    if compare_rows:
        lines.append("")
        lines.append("--- baseline vs current ---")
        lines.append(f"  {'metric':22s} {'baseline':>10s} {'current':>10s} {'delta':>10s} {'pct':>8s}  status")
        for name, bv, cv, dv, pct, unit, ok in compare_rows:
            lines.append(
                f"  {name:22s} {bv:10.2f} {cv:10.2f} {dv:+10.2f} {pct:+7.1f}%  {'OK' if ok else 'REGRESSED'}"
            )

    return "\n".join(lines)


# ── Self-test with negative controls ──────────────────────────────────────────────────────────


def _write_fixture(
    directory,
    status_overrides=None,
    scalar_overrides=None,
    csv_drop_col=None,
    csv_phase_filter=None,
    wall_ms=10.0,
    cpu_ms=4.0,
    gpu_ms=8.0,
    sim_ms=1.0,
    gc_bytes=16384.0,
    batches=120.0,
    set_pass=40.0,
    draw_calls=130.0,
    tickable_avg=0.050,
    drop_status_key=None,
):
    os.makedirs(directory, exist_ok=True)
    status = {
        "schema": "1",
        "phase_schema": str(PHASE_SCHEMA),
        "tag": "fixture",
        "suite": "idle,move,fire",
        "final_phase": str(PHASE_DONE),
        "final_phase_name": "done",
        "fail_reason": "none",
        "debug_build": "1",
        "batchmode": "0",
        "screen_width": "1280",
        "screen_height": "720",
        "scene": "SampleScene",
        "room_start": "room_0_0",
        "room_after_enter": "(none)",
        "room_end": "room_0_0",
        "boot_seconds": "4.200",
        "wall_seconds": "15.000",
        "total_frames": "180",
        "updates": "180",
        "exceptions": "0",
        "last_exception": "(none)",
        "move_dir": "right",
        "move_peak_px": "120.00",
        "move_end_px": "120.00",
        "unity_version": "6000.3.10f1",
        "machine": "TESTBOX",
        "build": "build deadbeef",
    }
    if status_overrides:
        status.update(status_overrides)
    if drop_status_key and drop_status_key in status:
        del status[drop_status_key]

    with open(os.path.join(directory, "perf_status_fixture_2026-12-06_00-00-00.txt"), "w", encoding="utf-8") as f:
        for k, v in status.items():
            f.write(f"{k} = {v}\n")

    scalars = {
        "scalar.frameseries_schema": str(FRAMESERIES_SCHEMA),
        "scalar.tag": "fixture",
        "scalar.is_debug_build": "1",
        "scalar.batchmode": status.get("batchmode", "0"),
        "scalar.frames_recorded": "120",
        "scalar.steady_state_frame": "30",
        "scalar.measured_frames": "90",
        "scalar.updates": "120",
        "scalar.exceptions": "0",
        "scalar.frame_timing_enabled": "1",
        "scalar.rec_main_thread": "1",
        "scalar.rec_gc_alloc": "1",
        "scalar.rec_batches": "1",
        "scalar.rec_set_pass": "1",
        "scalar.rec_draw_calls": "1",
        "scalar.rec_room_visuals": "1",
        "scalar.rec_fog_mask": "1",
        "scalar.simloop_resolved": "1",
        "scalar.tickable_count": "20",
        "scalar.tickables_calls": "1200",
        "scalar.tickables_invalidated": "0",
        "scalar.dropped_ticks_measured": "0",
        "scalar.renderers_last": "350",
        "scalar.wall_seconds": "15.000",
    }
    if scalar_overrides:
        scalars.update(scalar_overrides)

    with open(os.path.join(directory, "frames_fixture_2026-12-06_00-00-00.txt"), "w", encoding="utf-8") as f:
        f.write("===== PFE FRAME SERIES =====\n-- scalars --\n")
        for k, v in scalars.items():
            f.write(f"{k} = {v}\n")
        f.write("-- end scalars --\n\n-- tickables_tsv --\n")
        f.write("type\tinstances\tcalls\ttotal_ms\tavg_ms\tmax_ms\n")
        f.write(f"TilePhysicsController\t20\t600\t{tickable_avg * 600:.3f}\t{tickable_avg:.4f}\t{tickable_avg * 2:.3f}\n")
        f.write("TinyTickable\t1\t600\t0.100\t0.0002\t0.001\n")
        f.write("-- end tickables_tsv --\n")

    cols = [c for c in REQUIRED_CSV_COLUMNS if c != csv_drop_col]
    phases = [PHASE_WARMUP] * 30 + [PHASE_IDLE] * 30 + [PHASE_MOVE] * 30 + [PHASE_FIRE] * 30
    if csv_phase_filter:
        phases = [p for p in phases if p not in csv_phase_filter]

    with open(os.path.join(directory, "frames_fixture_2026-12-06_00-00-00.csv"), "w", encoding="utf-8", newline="") as f:
        w = csv.DictWriter(f, fieldnames=cols)
        w.writeheader()
        for idx, ph in enumerate(phases):
            tick = 1 if idx % 2 == 0 else 0
            row = {
                "frame": idx,
                "unityFrame": idx + 10,
                "phase": ph,
                "sampledRenderer": 1 if idx % 60 == 0 else 0,
                "wallFrame_ms": wall_ms + (1.0 if tick else 0.0),
                "cpuMainThread_ms": cpu_ms,
                "ftCpuMain_ms": cpu_ms,
                "ftCpuFrame_ms": wall_ms,
                "ftGpu_ms": gpu_ms,
                "gcAlloc_bytes": gc_bytes,
                "batches": batches,
                "setPassCalls": set_pass,
                "drawCalls": draw_calls,
                "simFrame_ms": sim_ms if tick else 0.02,
                "simTick_ms": sim_ms if tick else 0.0,
                "simTickSelf_ms": sim_ms * 0.2 if tick else 0.0,
                "viewRoomVisualsLate_ms": 0.15,
                "viewObjectVisuals_ms": 0.12,
                "viewFogMask_ms": 0.01,
                "viewCameraLate_ms": 0.01,
                "viewHud_ms": 0.02,
                "viewNpcAnim_ms": 0.03,
                "ticksDelta": tick,
                "tickIndex": idx // 2,
                "droppedTicks": 0,
                "tickableCount": 20,
                "renderers": 350,
                "posX": float(idx) * 0.05 if ph == PHASE_MOVE else 0.0,
                "posY": 0.0,
            }
            w.writerow({c: row[c] for c in cols})


def self_test():
    tmp = tempfile.mkdtemp(prefix="perfcheck_selftest_")
    failures = []
    controls = 0

    def expect_single_fail(label, target_assertion, **kwargs):
        nonlocal controls
        controls += 1
        d = os.path.join(tmp, label)
        _write_fixture(d, **kwargs)
        r = validate_run(PerfRun(d))
        by_name = {n: ok for n, ok, _ in r.assertions}
        if by_name.get(target_assertion, True):
            failures.append(f"{label}: expected '{target_assertion}' to FAIL, got {by_name.get(target_assertion)}")

    def expect_compare_fail(label, target_assertion, base_kw, cur_kw):
        nonlocal controls
        controls += 1
        bd = os.path.join(tmp, label + "_base")
        cd = os.path.join(tmp, label + "_cur")
        _write_fixture(bd, **base_kw)
        _write_fixture(cd, **cur_kw)
        cr, _ = compare_runs(PerfRun(bd), PerfRun(cd))
        by_name = {n: ok for n, ok, _ in cr.assertions}
        if by_name.get(target_assertion, True):
            failures.append(f"{label}: expected '{target_assertion}' to FAIL, got {by_name.get(target_assertion)}")

    try:
        # Positive control: clean single run + identical baseline comparison must PASS
        controls += 1
        clean_a = os.path.join(tmp, "clean_a")
        clean_b = os.path.join(tmp, "clean_b")
        _write_fixture(clean_a)
        _write_fixture(clean_b)
        ra = validate_run(PerfRun(clean_a))
        if not ra.passed:
            failures.append("clean_a failed single validation: " + str([x for x in ra.assertions if not x[1]]))
        cr, _ = compare_runs(PerfRun(clean_a), PerfRun(clean_b))
        if not cr.passed:
            failures.append("clean_a vs clean_b failed comparison: " + str([x for x in cr.assertions if not x[1]]))

        # Noise-floor positive control: tiny +0.05 ms jitter (+5% or even +50% on tiny values below floor) passes
        controls += 1
        noisy_b = os.path.join(tmp, "noisy_b")
        _write_fixture(noisy_b, wall_ms=10.2, cpu_ms=4.2, sim_ms=1.1, gc_bytes=17000.0)
        cr_noise, _ = compare_runs(PerfRun(clean_a), PerfRun(noisy_b))
        if not cr_noise.passed:
            failures.append("noise-floor control should PASS, got: " + str([x for x in cr_noise.assertions if not x[1]]))

        # Single-run negative controls
        expect_single_fail("neg_release", "build/development", status_overrides={"debug_build": "0"})
        expect_single_fail("neg_missing_status", "artifacts/schema", drop_status_key="move_peak_px")
        expect_single_fail("neg_missing_csv_col", "artifacts/schema", csv_drop_col="drawCalls")
        expect_single_fail("neg_phase_schema", "artifacts/schema", status_overrides={"phase_schema": "99"})
        expect_single_fail("neg_exceptions", "run/clean", status_overrides={"exceptions": "2"})
        expect_single_fail("neg_failed_phase", "scenario/completed", status_overrides={"final_phase": str(PHASE_FAILED), "fail_reason": "boot: timeout"})
        expect_single_fail("neg_missing_fire", "scenario/suite-executed", csv_phase_filter={PHASE_FIRE})
        expect_single_fail("neg_no_move", "scenario/move-happened", status_overrides={"move_peak_px": "0.00"})
        expect_single_fail("neg_no_tickables", "instrument/recorders", scalar_overrides={"scalar.tickables_calls": "0"})
        expect_single_fail("neg_zero_gpu_windowed", "instrument/recorders", gpu_ms=0.0)
        expect_single_fail("neg_dropped_ticks", "sim/no-spiral", scalar_overrides={"scalar.dropped_ticks_measured": "4"})

        # Regression negative controls
        expect_compare_fail("neg_reg_wall", "regress/wallFrame_ms_p50", {}, {"wall_ms": 14.0})
        expect_compare_fail("neg_reg_cpu", "regress/ftCpuMain_ms_p50", {}, {"cpu_ms": 6.0})
        expect_compare_fail("neg_reg_gpu", "regress/ftGpu_ms_p50", {}, {"gpu_ms": 11.0})
        expect_compare_fail("neg_reg_sim", "regress/simFrame_ms_p95", {}, {"sim_ms": 2.0})
        expect_compare_fail("neg_reg_gc", "regress/gcAlloc_bytes_p50", {}, {"gc_bytes": 32768.0})
        expect_compare_fail("neg_reg_batches", "regress/batches_p50", {}, {"batches": 160.0})
        expect_compare_fail("neg_reg_tickable", "regress/tickables", {}, {"tickable_avg": 0.120})
        expect_compare_fail(
            "neg_mode_mismatch",
            "compare/compatible",
            {"status_overrides": {"batchmode": "0"}},
            {"status_overrides": {"batchmode": "1"}, "gpu_ms": 0.0},
        )

        # Baseline-usability controls. The defect these pin: a red baseline used to copy its own
        # failing assertions into the current run, so a healthy build reported `move_peak_px=696.1
        # PASS` and `FAIL` on the same line, and the timing delta was silently skipped.
        controls += 1
        red_base = os.path.join(tmp, "bl_red_base")
        red_cur = os.path.join(tmp, "bl_red_cur")
        _write_fixture(red_base, status_overrides={"move_peak_px": "0.00"})
        _write_fixture(red_cur)
        cur_run = PerfRun(red_cur)
        cur_res = validate_run(cur_run)
        comp_res, comp_rows = apply_baseline(cur_run, cur_res, PerfRun(red_base))
        by_name = {n: ok for n, ok, _ in cur_res.assertions}
        if by_name.get("baseline/usable", True):
            failures.append(
                "bl_red: a red baseline must be reported as 'baseline/usable' FAIL, got "
                + str(by_name.get("baseline/usable"))
            )
        if not by_name.get("scenario/move-happened", False):
            failures.append("bl_red: this run's own move assertion was overwritten by the baseline")
        failing = sorted(n for n, ok, _ in cur_res.assertions if not ok)
        if failing != ["baseline/usable"]:
            failures.append(
                "bl_red: the baseline must contribute exactly one line, got failing=" + str(failing)
            )
        if comp_res is not None or comp_rows is not None:
            failures.append("bl_red: a red baseline must not be diffed (its world differs)")

        # Positive control: the same path with a healthy baseline must diff and must NOT add any
        # assertion of its own - otherwise 'baseline/usable' would be emitted unconditionally and
        # the control above would prove nothing.
        controls += 1
        ok_base = os.path.join(tmp, "bl_ok_base")
        ok_cur = os.path.join(tmp, "bl_ok_cur")
        _write_fixture(ok_base)
        _write_fixture(ok_cur)
        cur_run = PerfRun(ok_cur)
        cur_res = validate_run(cur_run)
        comp_res, comp_rows = apply_baseline(cur_run, cur_res, PerfRun(ok_base))
        if comp_res is None or not comp_res.passed:
            failures.append("bl_ok: a healthy baseline must diff and pass")
        if comp_rows is None:
            failures.append("bl_ok: a healthy baseline must produce the delta rows")
        if not cur_res.passed:
            failures.append("bl_ok: a healthy baseline must not touch this run's own assertions")
        if any(n == "baseline/usable" for n, _, _ in cur_res.assertions):
            failures.append("bl_ok: 'baseline/usable' was emitted for a healthy baseline")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    if failures:
        print(f"self-test: FAIL ({len(failures)}/{controls} controls broken)")
        for f in failures:
            print("  ! " + f)
        return 1
    print(f"self-test: PASS ({controls}/{controls} controls verified)")
    return 0


# ── Baseline A/B ──────────────────────────────────────────────────────────────────────────────


def apply_baseline(cur, cur_res, base, expected_suite=None, max_pct=15.0, max_gc_pct=20.0,
                   max_render_pct=15.0):
    """Validate the baseline, then either diff against it or record why no diff happened.

    Returns (comparison_result, rows) - (None, None) when no timing delta could be computed.

    Why the baseline's failures are NOT copied into this run: the previous form did that
    (`cur_res.add(name, False, detail)` for every red baseline assertion), and two defects followed.

    (1) A red baseline condemned a healthy run. On 2026-12-06 the post-fix run reported
        `scenario/move-happened move_peak_px=696.1` PASS *and* FAIL on the same name, because the
        pre-fix baseline had `move_peak_px=0.0`. A reader cannot tell which run the verdict is about.
    (2) It also skipped `compare_runs`, so the timing delta table silently disappeared exactly when
        it was most wanted: the baseline you most need is the one taken before the fix, and that one
        is necessarily red.

    A red baseline still must not be diffed - its numbers describe a different world (a frozen
    player reveals no rooms, so batch counts and fog cost are not comparable) - so the comparison is
    refused, but under its own assertion name and with the reason spelled out. The exit code still
    fails: an A/B that was asked for and could not be performed must not read as "no regression
    found".
    """
    base_res = validate_run(base, expected_suite=expected_suite, prefix="baseline")
    if not base_res.passed:
        red = [f"{name} ({detail})" for name, ok, detail in base_res.assertions if not ok]
        cur_res.add(
            "baseline/usable",
            False,
            "baseline is red, so no timing delta was computed: " + "; ".join(red),
        )
        cur_res.warn(
            "baseline is red - timing deltas skipped. Re-record the baseline from a healthy run; "
            "this run's own assertions above are unaffected."
        )
        return None, None

    if not cur_res.passed:
        return None, None

    return compare_runs(
        base,
        cur,
        max_pct=max_pct,
        max_gc_pct=max_gc_pct,
        max_render_pct=max_render_pct,
    )


# ── CLI ───────────────────────────────────────────────────────────────────────────────────────


def main(argv=None):
    ap = argparse.ArgumentParser(description="Validate and diff PFE performance harness runs.")
    ap.add_argument("--run", help="Path to a perfcheck run directory.")
    ap.add_argument("--baseline", help="Optional baseline perfcheck run directory for A/B diff.")
    ap.add_argument("--suite", help="Expected comma-separated suite steps.")
    ap.add_argument("--max-pct", type=float, default=15.0, help="Max allowed timing regression %% (default 15).")
    ap.add_argument("--max-gc-pct", type=float, default=20.0, help="Max allowed GC alloc regression %% (default 20).")
    ap.add_argument("--max-render-pct", type=float, default=15.0, help="Max allowed batches/SetPass regression %% (default 15).")
    ap.add_argument("--self-test", action="store_true", help="Run built-in negative controls and exit.")
    args = ap.parse_args(argv)

    if args.self_test:
        return self_test()

    if not args.run:
        ap.error("--run is required unless --self-test is given")

    expected = args.suite.split(",") if args.suite else None
    cur = PerfRun(args.run)
    cur_res = validate_run(cur, expected_suite=expected)

    comp_res = None
    comp_rows = None
    if args.baseline:
        comp_res, comp_rows = apply_baseline(
            cur,
            cur_res,
            PerfRun(args.baseline),
            expected,
            max_pct=args.max_pct,
            max_gc_pct=args.max_gc_pct,
            max_render_pct=args.max_render_pct,
        )

    print(format_run_report(cur, cur_res, comp_res, comp_rows))
    ok = cur_res.passed and (comp_res is None or comp_res.passed)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
