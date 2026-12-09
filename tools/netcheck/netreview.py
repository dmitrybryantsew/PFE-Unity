"""netreview.py - review media built from a netcheck run's artifacts, after the fact.

WHAT THIS PRODUCES
  <run>/anomalies.png        one side-by-side HOST | CLIENT contact sheet of the run's most
                             informative frames, annotated with the numbers that made them interesting
  <run>/telemetry.ass        a subtitle track with one cue per captured frame
  <run>/review_telemetry.webm  review.webm with that track burned in (only with --strip, and only
                             when the local ffmpeg can draw subtitles)

WHY POST-PROCESSED AND NOT IN-WORLD
  Both products answer "what did the two players SEE, and what were the numbers at that instant" -
  which is the question the per-frame overlay answers, but for a run that is already over. Rendering
  them in the game would make every measured frame more expensive, and the whole point of this
  harness is that a measured frame is the same frame a player gets. So the game writes three cheap
  artifacts (PNG series, frame series, scenario CSV) and everything here is derived from those.

WHY A CONTACT SHEET AND NOT A VIDEO
  A 33-second video of a healthy session shows nothing, because nothing happens in it. The four to
  six frames that matter are the ones with a spike, a drift or a snap, and finding them by scrubbing
  is how a review turns into an afternoon. This picks them by number.

THE JOIN
  Three artifacts, three clocks, one key:
    scenario_*.csv  `unityFrame` and `frame`   - what the session did
    frames_*.csv    `unityFrame` and `frame`   - what the frame cost
    frames.txt      `file,scenarioFrame,phase` - which PNG shows which scenario frame
  `unityFrame` is `Time.frameCount`, which is the same counter in both CSVs of the same process, so
  it is the join that cannot drift. The manifest is keyed by the SCENARIO's frame number, so that is
  what a picked row is resolved through.

WHY IT NEVER FAILS THE RUN
  Exit code 0 on every path that produced something, and a one-line reason on every path that did
  not. A reviewer aid that could not be produced must not change a verdict about replication.
"""

import argparse
import csv
import glob
import io
import os
import subprocess
import sys

try:
    from PIL import Image, ImageDraw, ImageFont
except ImportError:                                     # pragma: no cover - environment dependent
    Image = None
    ImageDraw = None
    ImageFont = None

# The same bounds tools/netcheck/netcheck.py gates on. Duplicated on purpose: this file draws a
# PASS/FAIL badge, and a badge derived from the checker's constants would agree with a checker that
# had the wrong ones. A disagreement between the two shows up as a red assertion beside a green
# badge, which is a bug report rather than a silent one.
RECONCILE_ERR_P95_PX_LAN = 8.0
SMOOTH_TELEPORT_PX = 64.0
FRAME_SPIKE_MS = 33.3            # two 60 Hz frames: past this a frame was visibly late

# Layout. Deliberately small: a contact sheet is read on a laptop, and a 4K sheet is a file nobody
# opens. Each cell is one PNG scaled to fit.
#
# The heights are set from the FONT sizes rather than guessed: a 15 px title needs 20 px of line, a
# 12 px caption needs 16. Getting this wrong does not throw - it overlaps two lines of text and the
# sheet still "works", which is why it is written down here.
CELL_W = 480
CELL_H = 270
HEADER_H = 68                   # title (20) + note (18) + column labels (16) + padding
LABEL_H = 36                    # two caption lines under each cell
GUTTER = 8
MARGIN = 10
MAX_MOMENTS = 6


# ── Loading ──────────────────────────────────────────────────────────────────────────────────

def _read_csv(path):
    with io.open(path, encoding="utf-8", errors="replace") as fh:
        return list(csv.DictReader(fh))


def _newest(pattern):
    hits = sorted(glob.glob(pattern))
    return hits[-1] if hits else None


def _int(text, default=None):
    try:
        return int(text)
    except (TypeError, ValueError):
        return default


def _float(text, default=None):
    if text in (None, "", "NaN"):
        return default
    try:
        value = float(text)
        return value if value == value else default
    except (TypeError, ValueError):
        return default


class Side(object):
    """One process's review artifacts: the scenario rows, the frame rows and the PNG manifest."""

    def __init__(self, name, root):
        self.name = name
        self.root = root
        self.scenario = []
        self.frames = []
        self.manifest = {}          # scenario frame -> png path
        self.pngs = []
        self._load()

    def _load(self):
        path = _newest(os.path.join(self.root, "scenario_*.csv"))
        if path:
            self.scenario = _read_csv(path)
        path = _newest(os.path.join(self.root, "frames_*.csv"))
        if path:
            self.frames = _read_csv(path)

        # The PNG series and its manifest. `frames.txt` is written by the scenario and maps a capture
        # to the scenario frame it was taken on; without it the PNG numbering (a capture index) is
        # unrelated to anything in the CSVs.
        frame_dir = os.path.join(self.root, "frames")
        manifest = os.path.join(frame_dir, "frames.txt")
        if os.path.isfile(manifest):
            with io.open(manifest, encoding="utf-8", errors="replace") as fh:
                for row in csv.DictReader(fh):
                    scenario_frame = _int(row.get("scenarioFrame"))
                    name = row.get("file")
                    if scenario_frame is None or not name:
                        continue
                    candidate = os.path.join(frame_dir, os.path.basename(name))
                    if os.path.isfile(candidate):
                        self.manifest[scenario_frame] = candidate
                        self.pngs.append(scenario_frame)
        if not self.pngs:
            # No manifest: fall back to the bare series, ordered by name. The join is then a guess, so
            # it is only used for "there is a picture at all" - never for a numbered claim.
            bare = sorted(glob.glob(os.path.join(frame_dir, "frame_*.png")))
            for i, path in enumerate(bare):
                self.manifest[i] = path
                self.pngs.append(i)

    def has_pictures(self):
        return bool(self.pngs)

    def png_for(self, scenario_frame):
        """The PNG closest to a scenario frame, or None.

        Closest rather than exact: the recorder captures every Nth frame, so the frame a criterion
        picked is usually BETWEEN two captures. A picture from 3 frames either side of the spike is
        still the picture of the spike.
        """
        if not self.pngs or scenario_frame is None:
            return None
        best = min(self.pngs, key=lambda f: abs(f - scenario_frame))
        return self.manifest.get(best)

    def row_at(self, scenario_frame):
        """The scenario row nearest a frame number, or None."""
        if not self.scenario or scenario_frame is None:
            return None
        best = min(self.scenario, key=lambda r: abs((_int(r.get("frame"), 0) or 0) - scenario_frame))
        return best

    def frame_at(self, scenario_frame):
        """The frame-series row for the same Unity frame as a scenario row.

        Joined on `unityFrame`, not on `frame`: the two CSVs are written by different components and
        their own frame counters are not the same number. `unityFrame` is `Time.frameCount` in both.
        """
        row = self.row_at(scenario_frame)
        if row is None or not self.frames:
            return None
        want = _int(row.get("unityFrame"))
        if want is None:
            return None
        for candidate in self.frames:
            if _int(candidate.get("unityFrame")) == want:
                return candidate
        return None


# ── Moment selection ────────────────────────────────────────────────────────────────────────

def _steady_phases():
    return (13, 14, 15, 16)


def _pick_moments(host, client):
    """The frames worth looking at, as (label, host_frame, client_frame, note, failed).

    Ordered by how much a reviewer wants to see them, not by time: the spike first, then the two
    drifts, then the two moments that show the feature working. A sheet whose first cell is "mid
    move" and whose last is "the worst frame" buries the finding under the context.

    `failed` drives the PASS/FAIL badge. It is True only for a moment whose numbers violate a bound
    the checker also gates on - so a red badge beside a green verdict is a real disagreement and not
    a second opinion.
    """
    moments = []

    # 1. The worst frame, per side, inside the measured window. Two different frames is correct: each
    #    side has its own worst frame, and showing one side's spike on the other side's picture would
    #    be a caption about the wrong process. The OTHER side still gets a cell - at the same ordinal -
    #    because a contact sheet with a blank half reads as a missing capture rather than as "this
    #    moment belongs to one side".
    for side, other in ((host, client), (client, host)):
        rows = [r for r in side.frames if _int(r.get("phase")) in _steady_phases()]
        timed = [(r, _float(r.get("ftCpuMain_ms"))) for r in rows]
        timed = [(r, v) for r, v in timed if v is not None]
        if not timed:
            continue
        worst, value = max(timed, key=lambda pair: pair[1])
        # The frame-series `frame` is the recorder's, not the scenario's. Resolve through unityFrame.
        scenario_frame = _scenario_frame_for(side, _int(worst.get("unityFrame")))
        paired = _paired_frame(other, side, scenario_frame)
        moments.append(("%s: worst frame %.1f ms" % (side.name, value),
                        scenario_frame if side is host else paired,
                        scenario_frame if side is client else paired,
                        "peak ftCpuMain in the measured window",
                        value > FRAME_SPIKE_MS))

    # 2. The largest reconcile error the client reported. The host has no reconciler, so its cell
    #    shows the frame of the same ordinal - the same moment, from the other process.
    errors = [(r, _float(r.get("reconcileErrPx"))) for r in client.scenario]
    errors = [(r, v) for r, v in errors if v is not None and v >= 0]
    if errors:
        worst, value = max(errors, key=lambda pair: pair[1])
        frame = _int(worst.get("frame"))
        moments.append(("client: reconcile %.1f px" % value,
                        _paired_frame(host, client, frame), frame,
                        "peak reconcileErrPx",
                        value > RECONCILE_ERR_P95_PX_LAN))

    # 3. The first snap. One snap per room transition is expected and legitimate; a snap in the middle
    #    of a settled walk is the reconciler giving up, and it is a single frame that no average shows.
    previous = None
    for row in client.scenario:
        snaps = _int(row.get("reconcileSnaps"))
        if snaps is None or snaps < 0:
            continue
        if previous is not None and snaps > previous:
            frame = _int(row.get("frame"))
            moments.append(("client: first snap (#%d)" % snaps,
                            _paired_frame(host, client, frame), frame,
                            "reconcileSnaps incremented", False))
            break
        previous = snaps

    # 4/5. The feature working, at the middle of each step. These are the "is this a healthy run at
    #    all" cells: without them a sheet of anomalies has no baseline to be anomalous against.
    for phase, label in ((14, "mid-move"), (15, "mid-fire"), (16, "last-hold")):
        rows = [r for r in host.scenario if _int(r.get("phase")) == phase]
        if not rows:
            continue
        row = rows[-1] if phase == 16 else rows[len(rows) // 2]
        frame = _int(row.get("frame"))
        moments.append(("%s (host frame %d)" % (label, frame or -1),
                        frame, _paired_frame(client, host, frame),
                        "phase %d" % phase, False))

    # Cap, keeping the first N: the list is ordered by interest, so truncation drops the context cells
    # rather than the findings.
    return moments[:MAX_MOMENTS]


def _scenario_frame_for(side, unity_frame):
    """The scenario frame number whose `unityFrame` matches, or the nearest one."""
    if unity_frame is None or not side.scenario:
        return None
    for row in side.scenario:
        if _int(row.get("unityFrame")) == unity_frame:
            return _int(row.get("frame"))
    # Fall back to the ordinal: both CSVs start at 0 and advance one per frame, so the index is the
    # same moment even when the counters were seeded a frame apart.
    if side.frames:
        for i, row in enumerate(side.frames):
            if _int(row.get("unityFrame")) == unity_frame and i < len(side.scenario):
                return _int(side.scenario[i].get("frame"))
    return None


def _paired_frame(target, source, frame):
    """The frame in `source` that is the same MOMENT as `frame` in `target`.

    Matched by ordinal rather than by number, because the two processes have independent frame
    counters: the host starts its session before the client joins, so frame 800 on one side is not
    frame 800 on the other. The ordinal is the position in the run, which is the same run.
    """
    if frame is None or not target.scenario or not source.scenario:
        return None
    index = None
    for i, row in enumerate(target.scenario):
        if _int(row.get("frame")) == frame:
            index = i
            break
    if index is None:
        return None
    if index >= len(source.scenario):
        index = len(source.scenario) - 1
    return _int(source.scenario[index].get("frame"))


# ── Drawing ─────────────────────────────────────────────────────────────────────────────────

def _font(size):
    for candidate in ("C:/Windows/Fonts/arial.ttf", "C:/Windows/Fonts/segoeui.ttf",
                      "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"):
        if os.path.isfile(candidate):
            try:
                return ImageFont.truetype(candidate, size)
            except OSError:
                continue
    return ImageFont.load_default()


def _cell_metrics(side, scenario_frame):
    """The two caption lines drawn under one cell. Absent values print as `-`, never as 0.

    Two lines rather than one because a single strip of eight numbers runs past the cell's width and
    is silently clipped - and a clipped caption is worse than a shorter one, because the reader
    cannot tell that something is missing.
    """
    row = side.row_at(scenario_frame)
    frame_row = side.frame_at(scenario_frame)
    if row is None:
        return "no scenario row", ""
    top = "phase %s   tick %s   cpu %s ms   sim %s ms" % (
        row.get("phase") or "?",
        row.get("netTicks") or "?",
        _fmt(frame_row.get("ftCpuMain_ms"), "%.2f") if frame_row is not None else "-",
        _fmt(frame_row.get("simTick_ms"), "%.2f") if frame_row is not None else "-")

    parts = []
    err = _float(row.get("reconcileErrPx"))
    if err is not None and err >= 0:
        parts.append("reconcile %.1f px" % err)
    snaps = _int(row.get("reconcileSnaps"))
    if snaps is not None and snaps >= 0:
        parts.append("snaps %d" % snaps)
    peer_x = _float(row.get("peerX"))
    own_x = _float(row.get("posX"))
    if peer_x is not None and own_x is not None:
        parts.append("own x %.2f" % own_x)
        parts.append("peer x %.2f" % peer_x)
    return top, "   ".join(parts)


def _fmt(text, spec):
    value = _float(text)
    return "-" if value is None else spec % value


def build_sheet(run_dir, out_path, moments):
    """Compose the contact sheet. Returns (path, cells drawn) or (None, reason)."""
    if Image is None:
        return None, "Pillow is not installed (pip install pillow) - no contact sheet"

    host = Side("host", os.path.join(run_dir, "host"))
    client = Side("client", os.path.join(run_dir, "client"))
    if not host.has_pictures() and not client.has_pictures():
        return None, ("no captured frames on either side - was the run started with -Record? "
                      "(a -Perf or default run renders nothing to keep)")

    rows = len(moments)
    width = MARGIN * 2 + GUTTER + CELL_W * 2
    height = MARGIN * 2 + rows * (HEADER_H + CELL_H + LABEL_H + GUTTER)
    sheet = Image.new("RGB", (width, height), (18, 18, 20))
    draw = ImageDraw.Draw(sheet)
    title_font = _font(15)
    small_font = _font(12)
    badge_font = _font(13)

    drawn = 0
    for i, (label, host_frame, client_frame, note, failed) in enumerate(moments):
        top = MARGIN + i * (HEADER_H + CELL_H + LABEL_H + GUTTER)
        # The moment's own header, across both columns: the label, then what made it interesting.
        draw.text((MARGIN, top + 2), label, font=title_font, fill=(230, 230, 235))
        draw.text((MARGIN, top + 24), note, font=small_font, fill=(150, 150, 158))
        badge = "FAIL" if failed else "PASS"
        badge_fill = (170, 40, 40) if failed else (30, 110, 60)
        badge_w = 54
        draw.rectangle([width - MARGIN - badge_w, top + 4, width - MARGIN, top + 26],
                       fill=badge_fill)
        draw.text((width - MARGIN - badge_w + 10, top + 7), badge, font=badge_font,
                  fill=(255, 255, 255))

        for col, (side, frame) in enumerate(((host, host_frame), (client, client_frame))):
            left = MARGIN + col * (CELL_W + GUTTER)
            cell_top = top + HEADER_H
            # The column label sits in the header band, above the picture and below the note - not at
            # `cell_top - 16`, which is where the note already is.
            draw.text((left, cell_top - 18), side.name.upper(), font=small_font,
                      fill=(120, 190, 230))
            png = side.png_for(frame)
            if png is None:
                draw.rectangle([left, cell_top, left + CELL_W, cell_top + CELL_H],
                               fill=(28, 28, 32))
                draw.text((left + 10, cell_top + 10),
                          "no captured frame near %s" % (frame if frame is not None else "?"),
                          font=small_font, fill=(160, 160, 168))
            else:
                try:
                    image = Image.open(png).convert("RGB")
                    image = image.resize((CELL_W, CELL_H))
                    sheet.paste(image, (left, cell_top))
                    drawn += 1
                except (OSError, ValueError) as exc:
                    draw.text((left + 10, cell_top + 10), "unreadable: %s" % exc,
                              font=small_font, fill=(200, 120, 120))
            line1, line2 = _cell_metrics(side, frame if frame is not None else 0)
            draw.text((left, cell_top + CELL_H + 3), line1, font=small_font,
                      fill=(205, 205, 210))
            draw.text((left, cell_top + CELL_H + 19), line2, font=small_font,
                      fill=(165, 165, 172))

    sheet.save(out_path)
    return out_path, drawn


# ── Telemetry strip ─────────────────────────────────────────────────────────────────────────

ASS_HEADER = """[Script Info]
ScriptType: v4.00+
PlayResX: 1280
PlayResY: 360
WrapStyle: 2
ScaledBorderAndShadow: yes

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Tel,Arial,16,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,3,1,0,2,8,8,6,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
"""


def _ass_time(seconds):
    if seconds < 0:
        seconds = 0.0
    hours = int(seconds // 3600)
    minutes = int((seconds % 3600) // 60)
    secs = seconds % 60
    return "%d:%02d:%05.2f" % (hours, minutes, secs)


def build_telemetry(run_dir, out_path, fps):
    """One subtitle cue per captured frame, from the manifest and the two CSVs.

    ASS rather than SRT because it carries positioning and a background box, and burned-in text on a
    video needs both to stay readable over a dark room. Written even when nothing can burn it: the
    file is the telemetry, and the video is one consumer of it.
    """
    host = Side("host", os.path.join(run_dir, "host"))
    client = Side("client", os.path.join(run_dir, "client"))
    # The two sides capture independently, so the shared timeline is the HOST's capture series: it
    # starts first and ends last, and a client frame is resolved by ordinal against it.
    if not host.pngs:
        return None, "no captured frames on the host side - nothing to caption"

    frames = sorted(host.pngs)
    lines = [ASS_HEADER]
    for index, scenario_frame in enumerate(frames):
        start = index / float(fps)
        end = (index + 1) / float(fps)
        client_frame = _paired_frame(client, host, scenario_frame)
        host_text = _strip_text(host, scenario_frame)
        client_text = _strip_text(client, client_frame)
        # `\N` is ASS's hard line break; the two sides stack so the eye can compare them positionally.
        text = "HOST   %s\\NCLIENT %s" % (host_text, client_text)
        lines.append("Dialogue: 0,%s,%s,Tel,,0,0,0,,%s"
                     % (_ass_time(start), _ass_time(end), text))

    with io.open(out_path, "w", encoding="utf-8", newline="\n") as fh:
        fh.write("\n".join(lines) + "\n")
    return out_path, len(frames)


def _strip_text(side, scenario_frame):
    """One side's line of the telemetry strip.

    Deliberately NOT a "drift" number. The scenario CSV carries where this machine DRAWS the peer
    (`peerX`) but not where the host says the peer IS, so a drift computed here would be the
    distance between the two PLAYERS - a thousand pixels of perfectly healthy separation reported as
    an error. The only per-frame drift this artifact can honestly show is the client's own reconcile
    error, and it is labelled as that.
    """
    row = side.row_at(scenario_frame)
    frame_row = side.frame_at(scenario_frame)
    if row is None:
        return "-"
    phase = row.get("phase") or "?"
    tick = row.get("netTicks") or "?"
    cpu = _fmt(frame_row.get("ftCpuMain_ms"), "%.1f") if frame_row is not None else "-"
    err = _float(row.get("reconcileErrPx"))
    err_text = "%.1f" % err if err is not None and err >= 0 else "-"
    peer_x = _float(row.get("peerX"))
    peer_y = _float(row.get("peerY"))
    peer_text = ("%.1f,%.1f" % (peer_x, peer_y)) if peer_x is not None and peer_y is not None else "-"
    return "ph %s | tick %s | cpu %s ms | peer %s | reconcile %s px" % (
        phase, tick, cpu, peer_text, err_text)


def burn_strip(run_dir, ass_path, out_path):
    """Burn the telemetry track into review.webm. Every failure is a reason, never an exception."""
    source = os.path.join(run_dir, "review.webm")
    if not os.path.isfile(source):
        return None, "no review.webm to caption (was ffmpeg available for the stitch?)"
    ffmpeg = _ffmpeg()
    if not ffmpeg:
        return None, "ffmpeg not found on PATH or in C:\\ffmpeg\\bin"

    # The `subtitles` filter needs libass. It is present in every mainstream Windows build, but this
    # checks rather than assumes: a build without it fails the encode, and the useful output then is
    # the .ass file and a sentence, not a stack of ffmpeg noise.
    # Forward slashes and an escaped colon: the filter parser treats ':' as an option separator.
    filt = "subtitles='%s'" % ass_path.replace("\\", "/").replace(":", "\\:")
    args = [ffmpeg, "-y", "-loglevel", "error", "-i", source,
            "-vf", filt, "-c:v", "libvpx-vp9", "-b:v", "0", "-crf", "36",
            "-deadline", "good", "-cpu-used", "4", "-pix_fmt", "yuv420p", out_path]
    try:
        proc = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    except OSError as exc:
        return None, "ffmpeg could not be started: %s" % exc
    if proc.returncode != 0 or not os.path.isfile(out_path):
        detail = (proc.stdout or b"").decode("utf-8", "replace").strip().splitlines()
        return None, ("ffmpeg could not burn the telemetry track (%s); the .ass file is still on "
                      "disk" % (detail[-1] if detail else "exit %d" % proc.returncode))
    return out_path, os.path.getsize(out_path)


def _ffmpeg():
    for candidate in ("ffmpeg", "C:/ffmpeg/bin/ffmpeg.exe"):
        if candidate == "ffmpeg":
            for path in os.environ.get("PATH", "").split(os.pathsep):
                full = os.path.join(path, "ffmpeg.exe")
                if os.path.isfile(full):
                    return full
        elif os.path.isfile(candidate):
            return candidate
    return None


# ── Entry ───────────────────────────────────────────────────────────────────────────────────

def main(argv):
    parser = argparse.ArgumentParser(description="PFE netcheck review media")
    parser.add_argument("--run", required=True, help="run directory containing host/ and client/")
    parser.add_argument("--sheet", default="", help="contact sheet path (default <run>/anomalies.png)")
    parser.add_argument("--strip", action="store_true",
                        help="also write telemetry.ass and try to burn it into review.webm")
    parser.add_argument("--fps", type=int, default=10, help="capture cadence, for the .ass timeline")
    args = parser.parse_args(argv)

    run_dir = args.run
    if not os.path.isdir(run_dir):
        print("netreview: no such directory: %s" % run_dir)
        return 2

    host = Side("host", os.path.join(run_dir, "host"))
    client = Side("client", os.path.join(run_dir, "client"))
    moments = _pick_moments(host, client)

    sheet_path = args.sheet or os.path.join(run_dir, "anomalies.png")
    path, info = build_sheet(run_dir, sheet_path, moments)
    if path:
        print("sheet    : %s  (%d moment(s), %d cell(s) with a picture)" % (path, len(moments), info))
    else:
        print("sheet    : skipped - %s" % info)

    if args.strip:
        ass_path = os.path.join(run_dir, "telemetry.ass")
        path, info = build_telemetry(run_dir, ass_path, max(1, args.fps))
        if path:
            print("telemetry: %s  (%d cue(s))" % (path, info))
            out = os.path.join(run_dir, "review_telemetry.webm")
            burned, detail = burn_strip(run_dir, ass_path, out)
            if burned:
                print("video    : %s  (%.1f MB)" % (burned, detail / (1024.0 * 1024.0)))
            else:
                print("video    : %s" % detail)
        else:
            print("telemetry: skipped - %s" % info)

    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
