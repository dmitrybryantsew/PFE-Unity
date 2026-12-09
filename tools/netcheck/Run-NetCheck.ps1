# Run-NetCheck.ps1 - one command that runs a LAN session and decides whether it was healthy.
#
# What it does, in order:
#   1. Locates the Development player and refuses to run against a build older than the harness
#      (see "STALENESS" below - this is the one failure mode that silently tests the wrong code).
#   2. Runs netcheck.py --self-test, so the checker's own negative controls are proven before they
#      are believed.
#   3. Starts HOST and CLIENT as headless processes, in their own output directories, with the
#      forensics arming hook and the netcheck scenario phases.
#   4. Waits for both, then runs netcheck.py over the artifacts.
#   5. Prints the verdict, writes it into the run directory, and exits with the checker's status.
#
# STALENESS
#   A player build is not rebuilt by this script - Unity locks the project, and the CLI build path on
#   this machine is broken in a documented way (Assets/Editor/HeadlessBuilder.cs). So the script
#   checks instead: if the player's managed assemblies are older than the newest source file under
#   Assets/PfeNet or Assets/_PFE/Core/Profiling, it stops and says so. Running the harness against a
#   stale build produces a green run about code that no longer exists, which is worse than no run.
#   -SkipStaleCheck overrides it, deliberately and loudly.
#
# WHY TWO PROCESSES AND NOT ONE EDITOR SESSION
#   FishNet on one machine needs two independent players: one host socket and one client socket. Two
#   editor windows with the same project would share the Library and the player's persistentDataPath,
#   and their dumps would collide. Two players in separate run directories keep every artifact of each
#   side separate, which is what makes a paired dump diff meaningful at all.
#
# EXAMPLES
#   powershell -File tools/netcheck/Run-NetCheck.ps1
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -RoomX 11 -RoomY 7 -Port 7780
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -EnemySeconds 60 -ClientTotalSeconds 240
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -SkipSelfTest          # debugging the checker
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -Suite all -Record      # every step, with video
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -Suite all -Perf -Baseline latest   # A/B perf
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -Suite all -Record -VisualDebug     # overlay+video
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -SkipSelfTest -KeepOpen # debugging the checker
#
# PERF MODE (-Perf)
#   The default run pins the frame rate to 60 Hz (PfeNetCheck.HarnessFrameRate), which makes a frame
#   a predictable slice of wall time - and also makes every frame 16.67 ms of idle, so a 4 ms
#   regression is invisible: the frame cannot finish faster than the pin. -Perf leaves the limiter at
#   "uncapped" (vSyncCount 0, targetFrameRate -1), renders into a fixed-size window so the GPU work
#   is comparable between runs, and drops -nographics (a headless player has no swapchain to time).
#   The pacing facts go into each side's sidecar (vsync_count, target_frame_rate, unthrottled,
#   perf_mode, record_fps, visual_debug, git_rev, git_dirty) and the checker REFUSES to compare two
#   runs unless both were unthrottled, both rendered, and neither was recorded or overlay-debugged.
#
#   -Perf and -Record/-VisualDebug are mutually exclusive and this script refuses the combination
#   before launching anything: recording and the overlay both draw and allocate per frame, so a run
#   with either is not a baseline. There is no "warn and continue" - a contaminated baseline is worse
#   than no baseline, because it is a number somebody will compare against.
#
#   -Baseline <dir|latest> turns the run into an A/B: the checker loads that run's artifacts and gates
#   the relative change per metric (mirroring tools/perfcheck/perfcheck.py's limits and noise floors),
#   independently for Host and Client. `latest` picks the newest run under Logs/netcheck that has a
#   complete perf sidecar on both sides.
#
#   -Goal <json> prints a `baseline -> current -> goal` progress table on every -Perf run, from
#   tools/netcheck/net_goals.json by default. It is a SCORECARD, not a gate: it reports `% to goal`
#   and PASS/OPEN without changing the exit code, so a run that is merely not-yet-fast is still a
#   green run. -EnforceGoals is the opt-in switch that makes an unmet goal fail the run.

param(
    [string]$PlayerExe = '',
    [string]$Python = 'python',
    [int]$Port = 7770,
    [int]$RoomX = -99999,
    [int]$RoomY = -99999,
    # 0 = derive from the seconds budget below. Kept because the scenario's CSV arrays and the
    # forensics recorder are still frame-indexed; the phase gates are not.
    [int]$Frames = 0,
    # Phase timeouts, in WALL-CLOCK SECONDS. These used to be frame counts, which was meaningless:
    # a Development player is not a UNITY_SERVER build, so the server-side frame-rate clamp is
    # compiled out and the same "600 frames" was 1.2s on a fast host and 20s on a slow one.
    [int]$ConnectSeconds = 20,
    [int]$BaselineSeconds = 25,
    [int]$EnemySeconds = 30,
    [int]$HoldSeconds = 3,
    # The optional steps to run after the room and enemy phases: a comma list of `move`, `fire`, or
    # `all`. Empty keeps the base chain, which is what every earlier run measured.
    [string]$Suite = '',
    # How long each step is given, in seconds. The move step needs long enough for the snapshot
    # cadence to carry the displacement, and the fire step long enough for a round to cross the wire.
    [int]$MoveSeconds = 4,
    [int]$FireSeconds = 3,
    # Run-level caps. The host's must outlive the client's, because the host stays up until its
    # peer leaves (a host that quits first tears the session down under a running client).
    # 0 means "derive from the phase budget". A fixed default cannot fit every suite: the base chain
    # needs 108 s and -Suite all needs 175, so any single number is either too small for one or
    # needlessly long for the other - and 150 refused to start the suite this harness exists for.
    [int]$ClientTotalSeconds = 0,
    [int]$HostTotalSeconds = 0,
    [int]$ClientDelaySeconds = 5,
    # ── Simulated WAN ───────────────────────────────────────────────────────────────────────
    # Opt-in and off by default. When all three are zero the flags are not appended at all, so an
    # ordinary run's command line is identical to what it was before this option existed - and the
    # player installs no injector, which is what makes the LAN path free rather than merely cheap.
    #
    # These are NOT in the -pfe-net-* namespace on purpose: PfeNetCommandLine claims that whole
    # prefix and returns false for an argument it does not recognise, which silently disables the
    # session. The player reads -pfe-wire-* itself.
    [int]$LagMs = 0,
    [int]$JitterMs = 0,
    [int]$LossPct = 0,
    # ── Review recording ────────────────────────────────────────────────────────────────────
    # Off by default, and not free when on: the players have to RENDER, so -nographics is dropped and
    # each side spends a GPU readback plus a PNG encode per captured frame. That is why it is opt-in
    # and why the frame rate defaults to 10 rather than to the session's 60.
    [switch]$Record,
    [int]$RecordFps = 10,
    # Keep the per-side PNG series after stitching. Off by default: 600 frames on each side is tens of
    # megabytes of intermediate that the video already contains.
    [switch]$KeepFrames,
    # ── Unthrottled perf mode ───────────────────────────────────────────────────────────────
    # See "PERF MODE" in the header. This is the switch that makes the frame columns describe the
    # build rather than the 60 Hz pin.
    [switch]$Perf,
    # Fixed render size for a perf run, per side. Fixed because a resize changes the GPU load and
    # the two sides are stacked in review.webm, so a pair of different sizes is not a comparison.
    [int]$PerfWidth = 1280,
    [int]$PerfHeight = 720,
    # ── In-world expected-vs-actual overlay ─────────────────────────────────────────────────
    # Opt-in, renders, and therefore not free. Refused together with -Perf for that reason.
    [switch]$VisualDebug,
    # ── A/B and goal scorecard ──────────────────────────────────────────────────────────────
    # A previous run directory, or `latest`. Empty means "no comparison" - a first run has nothing to
    # regress against, and inventing a baseline out of the current run would always pass.
    [string]$Baseline = '',
    # Goal config. Empty means tools/netcheck/net_goals.json when that file exists.
    [string]$Goal = '',
    # Off by default: the scorecard reports, it does not vote. See the header.
    [switch]$EnforceGoals,
    # 0 = derive from the budgets above.
    [int]$TimeoutSeconds = 0,
    [switch]$SkipSelfTest,
    [switch]$SkipStaleCheck,
    [switch]$KeepOpen,
    [string]$RunDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$checker = Join-Path $PSScriptRoot 'netcheck.py'

# Windows PowerShell 5.1 reports a native program's non-zero exit as a terminating error under
# 'Stop'. Every tool this script calls (the checker, its self-test) uses a non-zero code to mean
# "red", which is a result to read rather than a script failure - so native exit codes are checked
# by hand and the preference is raised back afterwards.
#
# RETURNS ONE OBJECT, ALWAYS. The previous version returned `$LASTEXITCODE` from a function whose
# native call had already written the program's stdout to the pipeline, so the "exit code" was
# actually @("self-test: 15 assertions...", 0). `$rc -ne 0` then filtered that array down to the
# string, which is truthy, and the self-test step failed on a healthy checker. Returning a single
# object with .Code and .Output makes that confusion impossible to write.
function Invoke-Native {
    param(
        [Parameter(Mandatory)][string]$Exe,
        [string[]]$Arguments = @()
    )

    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $lines = @()
    $code = 0
    try {
        # Splatting an array passes each element as one argument, so a path with spaces survives.
        $lines = @(& $Exe @Arguments 2>&1)
        $code = $LASTEXITCODE
    } catch {
        $lines = @("$($_.Exception.Message)")
        $code = -1
    } finally {
        $ErrorActionPreference = $previous
    }

    [pscustomobject]@{ Code = $code; Output = $lines }
}

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Note($text) { Write-Host "   $text" -ForegroundColor DarkGray }
function Fail($text) { Write-Host "`n!! $text" -ForegroundColor Red; exit 2 }

# Stitches the two per-side PNG series into <RunDir>/review.webm, side by side, HOST | CLIENT.
#
# Every failure here is a Note, never a Fail: the video is a REVIEW aid, and a run whose verdict is
# sound must not be reported as broken because ffmpeg was missing or the fonts would not load. The
# caller wraps this in try/catch for the same reason, and the checker's exit code is what the script
# exits with regardless.
function Join-ReviewVideo {
    param(
        [string]$RunDir,
        [string]$HostDir,
        [string]$ClientDir,
        [int]$Fps,
        [switch]$KeepFrames
    )

    $hostFrames = Join-Path $HostDir 'frames'
    $clientFrames = Join-Path $ClientDir 'frames'
    $hostCount = @(Get-ChildItem $hostFrames -Filter 'frame_*.png' -File -ErrorAction SilentlyContinue).Count
    $clientCount = @(Get-ChildItem $clientFrames -Filter 'frame_*.png' -File -ErrorAction SilentlyContinue).Count

    if ($hostCount -eq 0 -or $clientCount -eq 0) {
        Note "no frames captured (host=$hostCount client=$clientCount): nothing to stitch"
        Note 'check the player summaries for `record frames` - a player with -nographics renders nothing'
        return
    }

    $ffmpeg = $null
    $cmd = Get-Command ffmpeg -CommandType Application -ErrorAction SilentlyContinue |
           Select-Object -First 1
    if ($cmd) { $ffmpeg = $cmd.Source }
    elseif (Test-Path 'C:\ffmpeg\bin\ffmpeg.exe') { $ffmpeg = 'C:\ffmpeg\bin\ffmpeg.exe' }
    if (-not $ffmpeg) {
        Note 'ffmpeg not found on PATH or in C:\ffmpeg\bin: frames kept, video skipped'
        return
    }

    # The two sides rarely produce the same count: the host stays up until its peer leaves, so it
    # captures a few frames more. The shorter one bounds the video, because hstack needs both inputs
    # to still have a frame - and -frames:v is what turns "one side ended" from an error into a
    # shorter clip.
    $frames = [Math]::Min($hostCount, $clientCount)
    $video = Join-Path $RunDir 'review.webm'

    $inputs = @(
        '-y', '-loglevel', 'error',
        '-framerate', "$Fps", '-start_number', '0', '-i', (Join-Path $hostFrames 'frame_%06d.png'),
        '-framerate', "$Fps", '-start_number', '0', '-i', (Join-Path $clientFrames 'frame_%06d.png')
    )
    $encode = @('-frames:v', "$frames", '-pix_fmt', 'yuv420p')

    # Three filter graphs, tried in order. The labelled ones are what a reviewer wants - without them
    # the two halves are the same picture to anyone who did not start the run. A failed filter is not
    # a failed run, so every one of them is a Note on the way past.
    #
    # NAMING THE FONT IS NOT COSMETIC. drawtext without fontfile asks fontconfig for a default font,
    # and on this machine fontconfig has no default config: ffmpeg does not return an error, it
    # ABORTS (exit 139, SIGSEGV) - and a crash mid-encode also leaves no video. An explicit fontfile
    # bypasses fontconfig completely, which is why it is tried first. The fontfile-less variant stays
    # for a build where the font path below does not exist but fontconfig does, and the plain graph
    # stays for a build with no freetype at all.
    $fontFile = $null
    foreach ($candidate in @('C:\Windows\Fonts\arial.ttf', 'C:\Windows\Fonts\segoeui.ttf')) {
        if (Test-Path $candidate) { $fontFile = $candidate; break }
    }

    $graphs = @()
    if ($fontFile) {
        # ffmpeg's filter parser needs the drive colon escaped and forward slashes; the single quotes
        # are part of the filter syntax, not PowerShell quoting (the argument is passed as one argv
        # element, so nothing re-splits it).
        $ff = $fontFile.Replace('\', '/').Replace(':', '\:')
        $graphs += @{
            Labelled = $true
            Graph = ("[0:v]drawtext=fontfile='$ff':text=''HOST'':x=8:y=8:fontsize=18:fontcolor=white:box=1:boxcolor=black@0.55[a];" +
                     "[1:v]drawtext=fontfile='$ff':text=''CLIENT'':x=8:y=8:fontsize=18:fontcolor=white:box=1:boxcolor=black@0.55[b];" +
                     "[a][b]hstack=inputs=2")
        }
    }
    $graphs += @{
        Labelled = $true
        Graph = '[0:v]drawtext=text=''HOST'':x=8:y=8:fontsize=18:fontcolor=white:box=1:boxcolor=black@0.55[a];' +
                '[1:v]drawtext=text=''CLIENT'':x=8:y=8:fontsize=18:fontcolor=white:box=1:boxcolor=black@0.55[b];' +
                '[a][b]hstack=inputs=2'
    }
    $graphs += @{ Labelled = $false; Graph = '[0:v][1:v]hstack=inputs=2' }

    $encoders = @(
        @('-c:v', 'libvpx-vp9', '-b:v', '0', '-crf', '36', '-deadline', 'good', '-cpu-used', '4'),
        @('-c:v', 'libvpx', '-b:v', '2M')
    )

    foreach ($graph in $graphs) {
        $filter = $graph.Graph
        foreach ($encoder in $encoders) {
            $ffArgs = $inputs + @('-filter_complex', $filter) + $encode + $encoder + @($video)
            $run = Invoke-Native $ffmpeg $ffArgs
            if ($run.Code -eq 0 -and (Test-Path $video)) {
                $bytes = (Get-Item $video).Length
                # KB below a megabyte: a short clip rounds to "0 MB", which reads as an empty file
                # and sends the reader looking for a problem that is not there.
                $size = if ($bytes -ge 1MB) { "{0:0.0} MB" -f ($bytes / 1MB) }
                        else { "{0:0} KB" -f ($bytes / 1KB) }
                Note ("review  : $video  ($size, $frames frames, $Fps fps, " + $encoder[1] + ")")
                if (-not $graph.Labelled) { Note 'labels  : dropped (this ffmpeg cannot draw text)' }
                if (-not $KeepFrames) {
                    # Only the files this step produced, then the directory if it is now empty. Not
                    # -Recurse over a path a flag built: a wrong -RunDir must not be able to delete
                    # something that was never a frame.
                    foreach ($dir in @($hostFrames, $clientFrames)) {
                        Get-ChildItem $dir -Filter 'frame_*.png' -File -ErrorAction SilentlyContinue |
                            Remove-Item -Force -ErrorAction SilentlyContinue
                        $manifest = Join-Path $dir 'frames.txt'
                        if (Test-Path $manifest) { Remove-Item $manifest -Force -ErrorAction SilentlyContinue }
                        if (@(Get-ChildItem $dir -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                            Remove-Item $dir -Force -ErrorAction SilentlyContinue
                        }
                    }
                }
                return
            }
            Note ("ffmpeg refused $($encoder[1]) with this filter: " +
                  (($run.Output | Select-Object -Last 1) -join ''))
        }
    }

    Note "ffmpeg could not encode the review video; the PNG series is still in $hostFrames and $clientFrames"
}

# ── 0. Flag validation ──────────────────────────────────────────────────────────────────────
# Before anything is located, launched or deleted. A refused combination must cost nothing, and the
# alternative - discovering it after two players have burned their budgets - leaves a run directory
# full of artifacts for a measurement that was never valid.
Step 'Checking the flag combination'

if ($Perf -and $Record) {
    Fail ("-Perf and -Record cannot be combined.`n`n" +
          "   Recording renders a frame, encodes a PNG and reads it back once every $RecordFps frame(s)," +
          " on the same thread the timing columns measure.`n" +
          "   A run with both is a baseline with a periodic spike, which is worse than no baseline:" +
          " it is a number somebody will compare against.`n`n" +
          "   Run them separately: -Perf for the numbers, -Record for the video.")
}
if ($Perf -and $VisualDebug) {
    Fail ("-Perf and -VisualDebug cannot be combined.`n`n" +
          "   The overlay draws markers, tethers and labels in OnGUI for every peer body, every" +
          " frame. That is exactly the per-frame work a perf run is trying to attribute.`n`n" +
          "   Run -Perf for the numbers, then -VisualDebug (optionally with -Record) to SEE the" +
          " same fault.")
}
if ($Perf -and $RecordFps -ne 10) {
    # -RecordFps is only meaningful with -Record, and it is silently ignored without it. Say so
    # rather than letting a caller believe a perf run was recorded at 30 fps.
    Note "record  : -RecordFps $RecordFps ignored (no -Record)"
}
if ($EnforceGoals -and [string]::IsNullOrEmpty($Goal)) {
    # The default goal file is resolved below; a missing one is fatal only when it was demanded.
    Note 'goals   : -EnforceGoals with no -Goal; the default goal config will be used if present'
}

# Resolve the goal config HERE, not with the checker arguments further down. -EnforceGoals with no
# config to enforce is a request the run cannot honour, and discovering that after two players have
# run their budgets is a wasted run for a typo.
if ([string]::IsNullOrEmpty($Goal)) {
    $defaultGoal = Join-Path $PSScriptRoot 'net_goals.json'
    if (Test-Path $defaultGoal) { $Goal = $defaultGoal }
} elseif (-not (Test-Path $Goal)) {
    Fail "-Goal '$Goal' does not exist."
}
if ($EnforceGoals -and [string]::IsNullOrEmpty($Goal)) {
    Fail ("-EnforceGoals needs a goal config, and none was found at " +
          (Join-Path $PSScriptRoot 'net_goals.json') + ".`n`n" +
          "   The scorecard is printed on every -Perf run when that file exists; -EnforceGoals is " +
          "what turns an unmet goal into a failure, and it cannot do that with nothing to compare.")
}
if (-not [string]::IsNullOrEmpty($Goal)) { Note "goals   : $Goal" }

# Anything that makes the player RENDER. Used for three decisions: whether -batchmode/-nographics
# are dropped, whether the window is hidden, and whether a frame budget derived from the 60 Hz pin
# is the right one.
$renders = [bool]($Record -or $VisualDebug -or $Perf)

# The frame rate a run is expected to reach, for deriving frame budgets from wall-clock seconds.
# A perf run is uncapped, so the 60 Hz figure under-counts its frames by however fast the machine
# is - and an under-sized forensics budget dumps the report before the run is over.
$expectedFps = if ($Perf) { 600 } else { 60 }
if ($Perf) {
    Note ("perf    : unthrottled, ${PerfWidth}x${PerfHeight} per side, no record, no overlay")
}

# ── 1. Player ────────────────────────────────────────────────────────────────────────────────
Step 'Locating the Development player'

if ([string]::IsNullOrEmpty($PlayerExe)) {
    $PlayerExe = Join-Path $root 'Builds/PFE_Dev/PFE_Unity.exe'
}
if (-not (Test-Path $PlayerExe)) {
    Fail "Player not found: $PlayerExe`n   Build it from the Editor: Tools/PFE/Build Development Player"
}
$playerData = Join-Path (Split-Path -Parent $PlayerExe) 'PFE_Unity_Data/Managed'
$viewDll = Join-Path $playerData 'PFE.View.dll'
if (-not (Test-Path $viewDll)) {
    Fail "Player is built, but PFE.View.dll is missing under: $playerData`n   That folder is where the harness code lives (PFE.Core.Profiling), so a player without it cannot run netcheck."
}
Note "player : $PlayerExe"
Note ("built  : " + (Get-Item $viewDll).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))

if (-not $SkipStaleCheck) {
    $watch = @(
        (Join-Path $root 'Assets/PfeNet'),
        (Join-Path $root 'Assets/_PFE/Core/Profiling'),
        (Join-Path $root 'Assets/_PFE/Core/Scripting/NetForensics.cs')
    )
    $newest = $null
    foreach ($path in $watch) {
        if (-not (Test-Path $path)) { continue }
        $item = Get-Item $path
        if ($item.PSIsContainer) {
            $hit = Get-ChildItem $path -Recurse -File -Include *.cs |
                   Sort-Object LastWriteTime -Descending | Select-Object -First 1
        } else {
            $hit = $item
        }
        if ($hit -and (-not $newest -or $hit.LastWriteTime -gt $newest.LastWriteTime)) { $newest = $hit }
    }
    if ($newest -and $newest.LastWriteTime -gt (Get-Item $viewDll).LastWriteTime) {
        $msg = "The player is OLDER than the harness source - this run would test code that no longer exists.`n`n" +
               "   newest source : " + $newest.FullName + "`n" +
               "                   " + $newest.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + "`n" +
               "   player        : " + (Get-Item $viewDll).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + "`n`n" +
               "   Rebuild from the Editor (Tools/PFE/Build Development Player), then re-run.`n" +
               "   To run anyway (and accept that the artifacts describe the old code): -SkipStaleCheck"
        Fail $msg
    }
    Note "staleness : ok (player is not older than $($newest.Name))"
}

# ── 2. Checker self-test ─────────────────────────────────────────────────────────────────────
if (-not $SkipSelfTest) {
    Step 'Proving the checker can fail (self-test)'
    $st = Invoke-Native $Python @($checker, '--self-test')
    $st.Output | ForEach-Object { Write-Host "   $_" -ForegroundColor DarkGray }
    if ($st.Code -ne 0) {
        Fail 'netcheck.py self-test failed - do not trust a verdict from this checker.'
    }
} else {
    Write-Host "`n== Checker self-test SKIPPED (-SkipSelfTest)" -ForegroundColor Yellow
}

# ── 2b. Time budget ────────────────────────────────────────────────────────────────────────
# The scenario stops at its run-level cap whether or not the phases have satisfied their gates, so a
# cap smaller than the sum of the phase timeouts turns every stall into "ended mid-phase" instead of
# the named failure that says which gate never held. The room phase spends the enemy timeout (it has
# no budget of its own), hence 2x.
$phaseBudget = $ConnectSeconds + $BaselineSeconds + (2 * $EnemySeconds) + $HoldSeconds

# The suite, validated HERE rather than in the player. A typo would otherwise be discovered after
# two headless players had already been launched, burned their budgets, and written a run directory
# full of artifacts for a test that never ran.
#
# `$stepWindows` is the single source of the vocabulary: the known names, `all`'s expansion, the
# budget and the messages are all derived from it. A switch with a case per step plus an `all` branch
# that names them again is a list that silently stops covering a step added to the player - and then
# `-Suite all` launches a run that tests less than all and still reports a verdict. The player keeps
# the same table in PfeScenarioTest.NetStepTable; a lint compares the two.
$stepWindows = [ordered]@{ move = $MoveSeconds; fire = $FireSeconds }
$knownSteps = @($stepWindows.Keys)

$suiteSteps = @()
foreach ($token in ($Suite -split ',')) {
    $t = $token.Trim().ToLowerInvariant()
    if ([string]::IsNullOrEmpty($t)) { continue }
    if ($t -eq 'all') {
        foreach ($k in $knownSteps) { if ($suiteSteps -notcontains $k) { $suiteSteps += $k } }
    }
    elseif ($knownSteps -contains $t) {
        if ($suiteSteps -notcontains $t) { $suiteSteps += $t }
    }
    else {
        Fail ("-Suite '$Suite' names an unknown step '$t'.`n`n" +
              "   known steps: " + ($knownSteps -join ', ') + ", all`n" +
              "   A step the player silently ignored would be a run that tested less than it " +
              "was asked to, and still reported a verdict.")
    }
}
$Suite = ($suiteSteps -join ',')

# Each step gets its own window plus the enemy timeout as grace, which is how the phase machine
# bounds them (see PhaseNetMove/PhaseNetFire). Charging only the step window would make a healthy
# run that took a moment longer fail the run-level cap instead of its own phase.
foreach ($k in $suiteSteps) { $phaseBudget += $stepWindows[$k] + $EnemySeconds }

# 0 means "derive from the phase budget". An EXPLICIT value is still validated: the point of the
# check is to catch a caller who asked for too little, not to reject a caller who asked for nothing.
if ($ClientTotalSeconds -le 0) {
    $ClientTotalSeconds = $phaseBudget
}
elseif ($ClientTotalSeconds -lt $phaseBudget) {
    Fail ("-ClientTotalSeconds $ClientTotalSeconds is smaller than the phase budget ($phaseBudget s).`n`n" +
          "   connect $ConnectSeconds + baseline $BaselineSeconds + room $EnemySeconds + " +
          "enemies $EnemySeconds + hold $HoldSeconds" +
          $(if ($suiteSteps.Count -gt 0) {
                " + steps $(($suiteSteps) -join '/') (" +
                (($suiteSteps | ForEach-Object { "$_ $($stepWindows[$_])" }) -join ', ') + ", " +
                "each plus the $EnemySeconds grace)"
            } else { "" }) + "`n" +
          "   The client would end mid-phase and report the phase it was in rather than the gate " +
          "that failed. Raise -ClientTotalSeconds, or lower the phase timeouts.")
}
# The host's budget must outlive the client's ENTIRE run, not merely the sum of the phase timeouts:
# the client may legitimately spend all of its own budget, and it starts ClientDelaySeconds late. A
# host that expires first tears the session down under a client that is still running, and that
# client then fails for a reason that has nothing to do with replication.
$hostNeeded = $ClientDelaySeconds + $ClientTotalSeconds
# A derived host budget carries a teardown margin: expiring at exactly $hostNeeded would have the
# host die at the same instant the client quits, before it could notice and dump.
$HostTeardownMarginSeconds = 30
if ($HostTotalSeconds -le 0) {
    $HostTotalSeconds = $hostNeeded + $HostTeardownMarginSeconds
}
elseif ($HostTotalSeconds -lt $hostNeeded) {
    Fail ("-HostTotalSeconds $HostTotalSeconds is smaller than what the host has to outlive ($hostNeeded s).`n`n" +
          "   client delay $ClientDelaySeconds + client budget $ClientTotalSeconds`n" +
          "   The host stays up until its peer leaves, so it must outlast the client's whole run. " +
          "A host that gives up first kills the session under a client that is still running.")
}
Note "budget  : phases $phaseBudget s, client $ClientTotalSeconds s, host $HostTotalSeconds s"

if ($Frames -le 0) {
    # $expectedFps is the harness frame cap for a pinned run and an assumed ceiling for a perf run.
    # The headroom covers a machine that runs below the figure, where the same wall-clock budget
    # takes fewer frames - and, in perf mode, the opposite: a machine faster than the ceiling would
    # need MORE rows than this, which is why the player also has a hard guard that turns an
    # exhausted CSV into a named failure rather than an exception.
    $Frames = ($HostTotalSeconds * $expectedFps) + 900
}
if ($TimeoutSeconds -le 0) {
    # Enough for the client to be launched, run its whole budget, and be reaped - plus a margin for
    # process teardown and the dump flush.
    $TimeoutSeconds = $ClientDelaySeconds + $HostTotalSeconds + 30
}
Note "frames  : $Frames (CSV arrays + forensics recorder, at $expectedFps fps)"
Note "reap    : $TimeoutSeconds s"

# ── 3. Run directory ─────────────────────────────────────────────────────────────────────────
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
if ([string]::IsNullOrEmpty($RunDir)) {
    $RunDir = Join-Path $root ("Logs/netcheck/" + $stamp)
}
New-Item -ItemType Directory -Force $RunDir | Out-Null
$hostDir = Join-Path $RunDir 'host'
$clientDir = Join-Path $RunDir 'client'
New-Item -ItemType Directory -Force $hostDir | Out-Null
New-Item -ItemType Directory -Force $clientDir | Out-Null
$hostLog = Join-Path $RunDir 'host.log'
$clientLog = Join-Path $RunDir 'client.log'

Step 'Starting the session'
Note "run dir : $RunDir"
Note "port    : $Port"

# -batchmode IS ALSO A "DO NOT RENDER" FLAG, and that is not obvious: it is documented as "do not
# display anything", and a player launched with it writes frames that are uniformly black even with
# the graphics device initialised. Measured 2026-12-06 with the player's own shots mode, same scene,
# same build:
#     -batchmode (no -nographics)  2/2 RT shots written, mean=0.00 std=0.00   -> pure black
#     windowed                     4/4 shots non-blank, mean=55.7 std=34.8, 4 distinct frames
# So a recording run drops BOTH flags. The cost is a real window for the length of the run; the
# benefit is that review.webm shows the session instead of 33 seconds of black.
$RecordWidth = 640
$RecordHeight = 360
$common = @()
if (-not $renders) {
    # No window, no back buffer, no compositor: what made every earlier run cheap.
    $common += @('-batchmode', '-nographics')
} elseif ($Perf) {
    # A perf run has to RENDER - a headless player has no swapchain, so its frame time describes an
    # empty pipeline - but it must render the SAME amount every run or the two are not comparable.
    # Hence a fixed size, windowed (a hidden window renders nothing, measured 2026-12-06), and no
    # -batchmode (it blanks the back buffer the same way).
    $common += @('-screen-width', "$PerfWidth", '-screen-height', "$PerfHeight",
                 '-screen-fullscreen', '0')
    Note "render  : ${PerfWidth}x${PerfHeight} per side, windowed, uncapped"
} else {
    # Pinned so the two sides stack to a known 1280x360.
    $common += @('-screen-width', "$RecordWidth", '-screen-height', "$RecordHeight",
                 '-screen-fullscreen', '0')
    Note "render  : ${RecordWidth}x${RecordHeight} per side, windowed"
}
if ($Record) {
    $common += @('-pfe-scenario-record-fps', "$RecordFps",
                 '-pfe-scenario-record-width', "$RecordWidth",
                 '-pfe-scenario-record-height', "$RecordHeight")
    Note "record  : ${RecordFps} fps at ${RecordWidth}x${RecordHeight} per side -> review.webm"
}
if ($VisualDebug) {
    # Its own flag, not a value of -Record: recording renders the frame, the overlay also draws into
    # it, and a perf baseline has to be able to reject either one independently.
    $common += @('-pfe-scenario-visual-debug')
    Note 'overlay : expected-vs-actual markers ON (-VisualDebug)'
}
if ($Perf) {
    # The player's half of perf mode: leaves the frame limiter at "uncapped" instead of re-pinning
    # 60 Hz every frame. The re-pin exists because FishNet writes 500 back on connect; in perf mode
    # that same enforcement writes -1 instead.
    $common += @('-pfe-scenario-perf')
}

# Provenance. A player cannot run git and the build directory has no .git beside it, so the tree
# state has to be passed in. Without it an A/B between two builds reports the difference between the
# builds as a regression, which is the one thing a perf gate must never do.
$gitRev = ''
$gitDirty = 0
$gitOut = Invoke-Native 'git' @('-C', $root, 'rev-parse', '--short', 'HEAD')
if ($gitOut.Code -eq 0 -and $gitOut.Output.Count -gt 0) { $gitRev = ([string]$gitOut.Output[0]).Trim() }
$dirtyOut = Invoke-Native 'git' @('-C', $root, 'status', '--porcelain')
if ($dirtyOut.Code -eq 0) {
    $gitDirty = if (@($dirtyOut.Output | Where-Object { "$_".Trim().Length -gt 0 }).Count -gt 0) { 1 } else { 0 }
}
if ([string]::IsNullOrEmpty($gitRev)) {
    Note 'git     : (no revision - A/B provenance will be reported as missing)'
} else {
    Note ("git     : {0}{1}" -f $gitRev, $(if ($gitDirty -eq 1) { ' + dirty' } else { '' }))
}
$common += @('-pfe-forensics-git-rev', $(if ([string]::IsNullOrEmpty($gitRev)) { 'unknown' } else { $gitRev }),
             '-pfe-forensics-git-dirty', "$gitDirty")

$common += @(
    # -pfe-autostart clicks Start on the menu scene, which loads SampleScene; the replication session
    # bootstraps there and the scenario hooks fire on that load. Without it a batchmode player sits on
    # the main menu forever and every netcheck phase would time out against a session that never began.
    '-pfe-autostart',
    '-pfe-scenario', 'netcheck',
    '-pfe-scenario-frames', "$Frames",
    '-pfe-scenario-net-connect-seconds', "$ConnectSeconds",
    '-pfe-scenario-net-baseline-seconds', "$BaselineSeconds",
    '-pfe-scenario-net-enemy-seconds', "$EnemySeconds",
    '-pfe-scenario-net-hold-seconds', "$HoldSeconds"
)
if ($RoomX -ne -99999 -and $RoomY -ne -99999) {
    $common += @('-pfe-scenario-net-room-x', "$RoomX", '-pfe-scenario-net-room-y', "$RoomY")
    Note "room    : ($RoomX, $RoomY)"
} else {
    Note 'room    : (none - each side stays in its boot room)'
}

if ($suiteSteps.Count -gt 0) {
    $common += @('-pfe-scenario-net-suite', "$Suite",
                 '-pfe-scenario-net-move-seconds', "$MoveSeconds",
                 '-pfe-scenario-net-fire-seconds', "$FireSeconds")
    Note "suite   : $Suite (move ${MoveSeconds}s, fire ${FireSeconds}s)"
} else {
    Note 'suite   : (none - base chain only)'
}

# Both sides get the same simulated network. A one-sided fault would be a different test: the run
# would ask "does a host with a clean wire accept a client on a bad one", which is not what a WAN is.
# Loss is applied by the player only to the kinds the protocol repairs (snapshot, command batch,
# heartbeat), so a must-arrive message cannot be dropped and the verdict stays about the game.
if ($LagMs -gt 0 -or $JitterMs -gt 0 -or $LossPct -gt 0) {
    $common += @('-pfe-wire-lag-ms', "$LagMs",
                 '-pfe-wire-jitter-ms', "$JitterMs",
                 '-pfe-wire-loss-pct', "$LossPct")
    Note "wan     : ${LagMs}ms +-${JitterMs}ms jitter, ${LossPct}% loss on unreliable kinds"
} else {
    Note 'wan     : (none - real loopback)'
}

function Quote([string]$item) {
    # Start-Process joins -ArgumentList with single spaces and Unity's own parser splits on them.
    # Every value here is a switch, an int, or a path this script created; quoting only the paths with
    # spaces keeps the two parsers agreeing without a nested-quoting layer.
    if ($item -match '\s') { return '"' + $item + '"' }
    return $item
}

$hostArgs = $common + @(
    '-logFile', (Quote $hostLog),
    '-pfe-net-host', '-pfe-net-port', "$Port",
    # The host's own run-level cap. It is deliberately larger than the client's: the host does not
    # leave the hold phase while a peer is bound, so its budget has to cover the client's whole run.
    '-pfe-scenario-net-total-seconds', "$HostTotalSeconds",
    # The scenario's CSV and summary go to THIS side's directory. Without this they land in the
    # player's persistentDataPath, which is one folder shared by both processes - the harness would
    # find neither file, and the two sides would overwrite each other's summary.
    '-pfe-scenario-dir', (Quote $hostDir),
    '-pfe-scenario-tag', 'host',
    '-pfe-forensics', 'host',
    '-pfe-forensics-frames', "$Frames",
    '-pfe-forensics-dir', (Quote $hostDir)
)

$clientArgs = $common + @(
    '-logFile', (Quote $clientLog),
    '-pfe-net-client', '-pfe-net-address', '127.0.0.1', '-pfe-net-port', "$Port",
    '-pfe-scenario-net-total-seconds', "$ClientTotalSeconds",
    '-pfe-scenario-dir', (Quote $clientDir),
    '-pfe-scenario-tag', 'client',
    '-pfe-forensics', 'client',
    '-pfe-forensics-frames', "$Frames",
    '-pfe-forensics-dir', (Quote $clientDir)
)

# A HIDDEN WINDOW RENDERS NOTHING, so it is only used when there is nothing to capture. Measured
# 2026-12-06 with the player's own shots mode, same scene and build, launched through Start-Process:
#     -WindowStyle Hidden   0/4 shots non-blank (mean=0.00 std=0.00, 1 distinct fingerprint)
#     -WindowStyle Normal   4/4 shots non-blank (mean=55.8 std=34.8, 4 distinct fingerprints)
# A recording run therefore shows two real windows for its duration. That is the price of the video;
# -batchmode is not an alternative (it blanks the capture the same way, measured separately).
$windowStyle = if ($renders) { 'Normal' } else { 'Hidden' }

$hostProc = Start-Process -FilePath $PlayerExe -ArgumentList $hostArgs -PassThru -WindowStyle $windowStyle
Note "host    : pid $($hostProc.Id)"
Start-Sleep -Seconds $ClientDelaySeconds

$clientProc = Start-Process -FilePath $PlayerExe -ArgumentList $clientArgs -PassThru -WindowStyle $windowStyle
Note "client  : pid $($clientProc.Id) (started ${ClientDelaySeconds}s after the host)"

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
foreach ($p in @($hostProc, $clientProc)) {
    $remaining = [int](New-TimeSpan -Start (Get-Date) -End $deadline).TotalSeconds
    if ($remaining -le 0) { break }
    $exited = $p.WaitForExit($remaining * 1000)
    if (-not $exited) {
        Note ("pid " + $p.Id + " did not exit in time; killing it (any dump it wrote is still on disk)")
        try { $p.Kill() } catch { }
    }
}

# The players write their own dumps; give the file system a moment to settle before reading them.
Start-Sleep -Milliseconds 500

# ── 4. Surface the scenario summaries in the run root ──────────────────────────────────────
# Each player writes scenario_<tag>_<stamp>.txt beside its CSV under the same per-side directory the
# forensics directory replaces - so collect the human summary into the root for a one-file read.
foreach ($side in @(@{ Name = 'host'; Dir = $hostDir }, @{ Name = 'client'; Dir = $clientDir })) {
    $summary = Get-ChildItem $side.Dir -Filter 'scenario_*.txt' -File -ErrorAction SilentlyContinue |
               Sort-Object LastWriteTime | Select-Object -Last 1
    if ($summary) {
        $dest = Join-Path $RunDir ('scenario_' + $side.Name + '.txt')
        Copy-Item $summary.FullName $dest -Force
    }
}

# ── 5. Verdict ──────────────────────────────────────────────────────────────────────────────
Step 'Verdict'
$verdictFile = Join-Path $RunDir 'netcheck.txt'

$checkArgs = @($checker, '--run', $RunDir)
if ($RoomX -ne -99999 -and $RoomY -ne -99999) {
    # Tells the checker that a transition WAS asked for, so "none was applied" is a failure. Without
    # the flag the room assertion is skipped, because a default run requests no transition and would
    # otherwise be failed for not doing something it never asked to do.
    $checkArgs += '--room-requested'
}
if ($suiteSteps.Count -gt 0) {
    # The steps the run was ASKED for, so the checker can tell "not requested" from "requested and
    # never reached". It cannot infer that from the CSV: an absent phase row is both.
    $checkArgs += @('--suite', "$Suite")
}

# ── A/B and goals ───────────────────────────────────────────────────────────────────────────
# The checker owns the comparison (it is the only thing that reads both runs' artifacts the same
# way), so this script only validates the paths and forwards them. `latest` is resolved there too:
# "the newest run with a complete perf sidecar on both sides" needs the sidecars, and guessing it
# here from directory timestamps would pick up a run that failed to launch.
if (-not [string]::IsNullOrEmpty($Baseline)) {
    if ($Baseline -ne 'latest' -and -not (Test-Path $Baseline)) {
        Fail ("-Baseline '$Baseline' does not exist.`n`n" +
              "   Pass a run directory (Logs/netcheck/<stamp>) or 'latest' to let the checker pick" +
              " the newest complete run.")
    }
    # A baseline is only meaningful for a run whose pacing is comparable, so the comparison is
    # refused by the checker unless both were unthrottled - or both were pinned. Say which this run
    # is, here, so a mismatched pair is obvious before the artifacts are read.
    if (-not $Perf) {
        Note ("baseline: $Baseline  (this run is PINNED to 60 Hz; the comparison is valid only " +
              "against another pinned run)")
    } else {
        Note "baseline: $Baseline"
    }
    $checkArgs += @('--baseline', "$Baseline")
}

if (-not [string]::IsNullOrEmpty($Goal)) {
    $checkArgs += @('--goal', "$Goal")
}
if ($EnforceGoals) {
    # Opt-in, and it only means anything with a goal config to enforce - which section 0 has already
    # guaranteed exists, before anything was launched.
    $checkArgs += '--enforce-goals'
}

$verdict = Invoke-Native $Python $checkArgs
$verdict.Output | ForEach-Object { Write-Host $_ }
# NOT Tee-Object: under PowerShell 5.1 it writes UTF-16LE with a BOM, which made netcheck.txt the one
# artifact in the run that `grep`/`head`/`diff` showed as garbage (every other file here is UTF-8,
# written by Unity or by python). Written BOM-less on purpose: a BOM would still defeat a `^PASS`
# anchor on the first line.
[System.IO.File]::WriteAllLines($verdictFile, [string[]]$verdict.Output,
                                (New-Object System.Text.UTF8Encoding($false)))
$code = $verdict.Code

# ── 6. Review video ─────────────────────────────────────────────────────────────────────────
# After the verdict, so the answer is on screen before the encoding starts, and inside try/catch so a
# missing ffmpeg or an unloadable font cannot replace the checker's exit code with a script error.
if ($Record) {
    # ── 6a. Review media that costs the GAME nothing ────────────────────────────────────────
    # Post-processed from artifacts that already exist (the PNG series and the two frames_*.csv/.txt),
    # so it adds no per-frame work to the measured run - which is the whole reason it is not an
    # in-world overlay. It runs BEFORE the stitch because the stitch deletes the PNG series when
    # -KeepFrames is absent, and a contact sheet built from deleted frames is an empty picture.
    # Same failure policy as the video: a Note, never a Fail, because a reviewer aid that could not be
    # produced must not change the verdict.
    Step 'Building the anomaly contact sheet'
    $reviewer = Join-Path $PSScriptRoot 'netreview.py'
    if (-not (Test-Path $reviewer)) {
        Note "netreview.py not found at $reviewer - skipping the contact sheet"
    } else {
        try {
            $rev = Invoke-Native $Python @($reviewer, '--run', $RunDir)
            $rev.Output | ForEach-Object { Write-Host "   $_" -ForegroundColor DarkGray }
            if ($rev.Code -ne 0) { Note "netreview exited $($rev.Code) - the verdict above stands" }
        } catch {
            Note ("contact sheet failed: " + $_.Exception.Message)
        }
    }

    Step 'Stitching the review video'
    try {
        Join-ReviewVideo -RunDir $RunDir -HostDir $hostDir -ClientDir $clientDir -Fps $RecordFps `
                         -KeepFrames:$KeepFrames
    } catch {
        Note ("review video failed: " + $_.Exception.Message)
        Note 'the verdict above stands; the PNG series (if any) is still on disk'
    }

    # ── 6b. The telemetry strip, burned into a SECOND copy of the video ─────────────────────
    # Second and not in-place: burning text requires a full re-encode, and a reviewer who wants the
    # clean video should not have to re-run the session to get it back. Written from the same
    # artifacts the verdict read (the manifest, the scenario CSV, the frame series), so the numbers
    # on the strip and the numbers in the report cannot disagree.
    #
    # Only with -Record, and only after the stitch: the .ass is generated from the capture series, so
    # a run with no capture has nothing to caption.
    if (Test-Path $reviewer) {
        Step 'Burning the telemetry strip'
        try {
            $strip = Invoke-Native $Python @($reviewer, '--run', $RunDir, '--strip', '--fps', "$RecordFps")
            $strip.Output | ForEach-Object { Write-Host "   $_" -ForegroundColor DarkGray }
            if ($strip.Code -ne 0) { Note "telemetry strip exited $($strip.Code) - the verdict above stands" }
        } catch {
            Note ("telemetry strip failed: " + $_.Exception.Message)
        }
    }
}

if ($Perf) {
    Step 'Perf summary'
    # The per-side numbers, in one place, because a perf run's answer is a table and not a verdict.
    # The checker already printed them; this says where the artifacts are and what a next run needs.
    Note "frames  : $hostDir\frames_*.csv and $clientDir\frames_*.csv"
    Note 'note    : a -Perf run is only comparable to another -Perf run with the same resolution'
    if ([string]::IsNullOrEmpty($Baseline)) {
        Note 'baseline: none. Re-run with -Perf -Baseline latest to gate the next build against this one'
    }
}

Write-Host ''
Write-Host ("artifacts: " + $RunDir) -ForegroundColor DarkGray
if ($KeepOpen) {
    Write-Host 'Press Enter to close this window...' -ForegroundColor DarkGray
    Read-Host | Out-Null
}
exit $code
