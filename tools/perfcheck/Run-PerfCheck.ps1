# Run-PerfCheck.ps1 - one command to profile actual gameplay and catch performance regressions.
#
# What it does, in order:
#   1. Locates the Development player (Builds/PFE_Dev/PFE_Unity.exe) and refuses to run against a
#      stale build older than the profiling/perf source files (override: -SkipStaleCheck).
#   2. Runs perfcheck.py --self-test so every assertion and regression detector is proven to fail
#      on broken/regressed fixtures before trusting its verdict.
#   3. Validates the requested -Suite against the single vocabulary table (shared with
#      PfePerfScenario.cs and perfcheck.py).
#   4. Launches the player into an isolated run directory (Logs/perfcheck/<stamp>/), WINDOWED by
#      default so the real URP render pipeline and GPU FrameTimingManager run (-Headless opts into
#      -batchmode for pure sim-CPU measurements). Optionally captures a bounded Unity .raw file
#      for Editor Profiler deep dives (-CaptureRaw).
#   5. Runs perfcheck.py --run <RunDir> (plus --baseline <dir> if given), writes perfcheck.txt
#      (BOM-less UTF-8), and exits with the checker's exit code.
#
# EXAMPLES
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1 -Baseline latest
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1 -RoomX 11 -RoomY 7 -Suite idle,move,fire
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1 -RoomX 11 -RoomY 7 -Room2X 12 -Room2Y 7 -Suite all
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1 -CaptureRaw -RawFrames 120
#   powershell -File tools/perfcheck/Run-PerfCheck.ps1 -Headless
#
# TWO STANDARD RECIPES (see Docs/Perf_GameplayHarness_Guide.md)
#   Quiet steady-state A/B -- deterministic batches/GC/view/motor/perception, zero combat variance:
#     ... -ConsoleCmd "rr profile mane" -FreezeAI -Tag quiet
#   Firefight stress -- the full initial turret-vs-merc burst, measured from room entry:
#     ... -ConsoleCmd "rr profile mane" -WarmupTicks 0 -Tag firefight

param(
    [string]$PlayerExe = '',
    [string]$Python = 'python',
    # Comma list of steps from: idle, move, fire, transition, all.
    # Default runs steady-state idle + walking/fog-reveal + firing without requiring room coords.
    [string]$Suite = 'idle,move,fire',
    # Optional console command executed right after world boot (e.g. 'rr profile mane', 'rr enter mane').
    [string]$ConsoleCmd = '',
    [int]$RoomX = -99999,
    [int]$RoomY = -99999,
    [int]$Room2X = -99999,
    [int]$Room2Y = -99999,
    [ValidateSet('right', 'left', 'up', 'down')]
    [string]$MoveDir = 'right',
    [int]$BootSeconds = 90,
    [int]$WarmupFrames = 120,
    [int]$IdleFrames = 300,
    [int]$MoveFrames = 300,
    [int]$FireFrames = 180,
    [int]$TransitionFrames = 120,
    # ── Phase pacing ────────────────────────────────────────────────────────────────────────
    # 'ticks' (default) drives each phase by SIMULATION TICKS: the canonical sim rate is 30 Hz, so
    # 180 idle ticks is 6 s of game time whether the build renders 30 fps or 500. 'frames' is the
    # legacy render-frame count, kept to reproduce runs recorded before 2026-12-09.
    #
    # Why the default changed: at ~290 fps uncapped the old 780-frame window covered 3.2 s, not the
    # 13 s it covered at 60 fps. A small FPS change therefore shifted which second of the
    # turret-vs-merc shootout each phase saw, which produced false batches/setPassCalls regressions
    # (+27..+64) on an identical 2402-renderer room.
    [ValidateSet('ticks', 'frames')]
    [string]$Pacing = 'ticks',
    # 30 Hz budgets: 60 = 2 s, 180 = 6 s, 120 = 4 s. Pass -WarmupTicks 0 to measure the room-entry
    # burst from tick 0 (a firefight run), which is NOT the same as leaving it out.
    [int]$WarmupTicks = 60,
    [int]$IdleTicks = 180,
    [int]$MoveTicks = 180,
    [int]$FireTicks = 120,
    [int]$TransitionTicks = 60,
    # Quiet-population run: freeze enemy AI via the oracle's own enemyAct switch (EnemyActivity), so
    # an A/B measures traversal and rendering with zero combat RNG variance. Leave OFF for a
    # firefight run.
    [switch]$FreezeAI,
    [int]$TotalSeconds = 180,
    # Windowed by default: FrameTimingManager reports gpuFrameTime = 0 in -batchmode, and
    # -nographics skips rendering altogether. Fixed resolution keeps A/B runs comparable.
    [int]$Width = 1280,
    [int]$Height = 720,
    [switch]$Headless,
    # Unthrottled is the default and it is the only mode whose frame columns describe the build: a
    # standalone player takes its quality level from m_PerPlatformDefaultQuality.Standalone (= 5,
    # Ultra, vSyncCount 1 here), so a vsync-capped run reports the display's 16.67 ms interval and
    # charges the vblank wait to ftGpu_ms. -VSync exists only to reproduce that capped behaviour.
    [switch]$VSync,
    # Bounded Unity Profiler .raw capture (~36 KB/frame) for Editor Profiler / Profile Analyzer.
    [switch]$CaptureRaw,
    [int]$RawFrames = 120,
    # ── Review recording (opt-in) ────────────────────────────────────────────────────────────
    # Off by default: capturing adds GPU readback + PNG encode overhead, so recorded runs are
    # for visual inspection rather than A/B performance baselines.
    [switch]$Record,
    [ValidateSet('webm', 'gif', 'both')]
    [string]$RecordFormat = 'webm',
    [int]$RecordFps = 10,
    [int]$RecordWidth = 640,
    [int]$RecordHeight = 360,
    [switch]$KeepFrames,
    # Baseline run directory for A/B regression gate, or 'latest' to diff against the newest
    # previous run under Logs/perfcheck/.
    [string]$Baseline = '',
    [double]$MaxPct = 15.0,
    [double]$MaxGcPct = 20.0,
    [double]$MaxRenderPct = 15.0,
    [string]$Tag = 'perf',
    [string]$RunDir = '',
    [int]$TimeoutSeconds = 0,
    [switch]$SkipSelfTest,
    [switch]$SkipStaleCheck,
    [switch]$KeepOpen
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$checker = Join-Path $PSScriptRoot 'perfcheck.py'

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

function Quote([string]$item) {
    if ($item -match '\s') { return '"' + $item + '"' }
    return $item
}

# Tree provenance for the A/B gate. A player cannot run git and a build directory has no .git beside
# it, so the state of the tree has to be captured here and handed to the scenario. Without it a delta
# cannot be attributed to a commit — the 2026-12-08 pair spanned two district commits and a dirty tree.
$script:GitRev = ''
$script:GitDirty = 0
$revResult = Invoke-Native -Exe 'git' -Arguments @('-C', $root, 'rev-parse', '--short', 'HEAD')
if ($revResult.Code -eq 0 -and $revResult.Output.Count -ge 1) {
    $script:GitRev = ("$($revResult.Output[0])").Trim()
    $statusResult = Invoke-Native -Exe 'git' -Arguments @('-C', $root, 'status', '--porcelain')
    if ($statusResult.Code -eq 0) {
        $script:GitDirty = @($statusResult.Output | Where-Object { $_ -and "$_".Trim() -ne '' }).Count
    }
}

function Format-FileSize([long]$bytes) {
    if ($bytes -ge 1MB) { return ("{0:0.0} MB" -f ($bytes / 1MB)) }
    return ("{0:0} KB" -f ($bytes / 1KB))
}

# Encodes <RunDir>/frames/frame_%06d.png into review.webm and/or review.gif.
# Non-fatal by design: recording is a visual review aid and never flips the perfcheck exit code.
function Export-ReviewMedia {
    param(
        [string]$RunDir,
        [string]$Format,
        [int]$Fps,
        [string]$Tag,
        [switch]$KeepFrames
    )

    $framesDir = Join-Path $RunDir 'frames'
    $count = @(Get-ChildItem $framesDir -Filter 'frame_*.png' -File -ErrorAction SilentlyContinue).Count
    if ($count -eq 0) {
        Note 'no frames captured: nothing to encode (check player.log for record errors)'
        return
    }

    $ffmpeg = $null
    $cmd = Get-Command ffmpeg -CommandType Application -ErrorAction SilentlyContinue |
           Select-Object -First 1
    if ($cmd) { $ffmpeg = $cmd.Source }
    elseif (Test-Path 'C:\ffmpeg\bin\ffmpeg.exe') { $ffmpeg = 'C:\ffmpeg\bin\ffmpeg.exe' }
    if (-not $ffmpeg) {
        Note "ffmpeg not found on PATH or in C:\ffmpeg\bin: $count PNG frame(s) kept in $framesDir"
        return
    }

    $pattern = Join-Path $framesDir 'frame_%06d.png'
    $wantWebm = ($Format -eq 'webm' -or $Format -eq 'both')
    $wantGif = ($Format -eq 'gif' -or $Format -eq 'both')
    $anyEncoded = $false

    if ($wantWebm) {
        $webmPath = Join-Path $RunDir 'review.webm'
        $encoders = @(
            @('-c:v', 'libvpx-vp9', '-b:v', '0', '-crf', '34', '-deadline', 'good', '-cpu-used', '4'),
            @('-c:v', 'libvpx', '-b:v', '2M')
        )
        $webmOk = $false
        foreach ($enc in $encoders) {
            $ffArgs = @(
                '-y', '-loglevel', 'error',
                '-framerate', "$Fps", '-start_number', '0', '-i', $pattern,
                '-pix_fmt', 'yuv420p'
            ) + $enc + @($webmPath)
            $run = Invoke-Native $ffmpeg $ffArgs
            if ($run.Code -eq 0 -and (Test-Path $webmPath)) {
                $size = Format-FileSize (Get-Item $webmPath).Length
                Note ("review  : $webmPath ($size, $count frames, $Fps fps, " + $enc[1] + ")")
                $webmOk = $true
                $anyEncoded = $true
                break
            }
            Note ("ffmpeg webm (" + $enc[1] + ") failed: " + (($run.Output | Select-Object -Last 1) -join ''))
        }
        if (-not $webmOk) {
            Note "could not encode review.webm; PNGs remain in $framesDir"
        }
    }

    if ($wantGif) {
        $gifPath = Join-Path $RunDir 'review.gif'
        # 2-pass palettegen/paletteuse preserves crisp pixel-art palette instead of default 256-color dither.
        $gifFilter = 'split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3'
        $ffArgs = @(
            '-y', '-loglevel', 'error',
            '-framerate', "$Fps", '-start_number', '0', '-i', $pattern,
            '-filter_complex', $gifFilter,
            '-loop', '0',
            $gifPath
        )
        $run = Invoke-Native $ffmpeg $ffArgs
        if ($run.Code -eq 0 -and (Test-Path $gifPath)) {
            $size = Format-FileSize (Get-Item $gifPath).Length
            Note "review  : $gifPath ($size, $count frames, $Fps fps, gif)"
            $anyEncoded = $true
        } else {
            Note ("ffmpeg gif failed: " + (($run.Output | Select-Object -Last 1) -join ''))
        }
    }

    if ($anyEncoded -and -not $KeepFrames) {
        Get-ChildItem $framesDir -Filter 'frame_*.png' -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
        $manifest = Join-Path $framesDir 'frames.txt'
        if (Test-Path $manifest) { Remove-Item $manifest -Force -ErrorAction SilentlyContinue }
        if (@(Get-ChildItem $framesDir -Force -ErrorAction SilentlyContinue).Count -eq 0) {
            Remove-Item $framesDir -Force -ErrorAction SilentlyContinue
        }
    }
}

# ── 1. Player & staleness check ──────────────────────────────────────────────────────────────
Step 'Locating the Development player'

if ([string]::IsNullOrEmpty($PlayerExe)) {
    $PlayerExe = Join-Path $root 'Builds/PFE_Dev/PFE_Unity.exe'
}
if (-not (Test-Path $PlayerExe)) {
    Fail "Player not found: $PlayerExe`n   Build it with HeadlessBuilder.BuildDevelopment or Tools/PFE/Build Development Player."
}
$playerData = Join-Path (Split-Path -Parent $PlayerExe) 'PFE_Unity_Data/Managed'
$viewDll = Join-Path $playerData 'PFE.View.dll'
if (-not (Test-Path $viewDll)) {
    Fail "Player is built, but PFE.View.dll is missing under: $playerData"
}
Note "player : $PlayerExe"
Note ("built  : " + (Get-Item $viewDll).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))

if (-not $SkipStaleCheck) {
    $watch = @(
        (Join-Path $root 'Assets/_PFE/Core/Profiling/PfePerfScenario.cs'),
        (Join-Path $root 'Assets/_PFE/Core/Profiling/PfeFrameSeriesRecorder.cs'),
        (Join-Path $root 'Assets/_PFE/Core/Profiling/PfeViewMarkers.cs'),
        (Join-Path $root 'Assets/_PFE/Core/Profiling/TickableCostTable.cs')
    )
    $newest = $null
    foreach ($path in $watch) {
        if (-not (Test-Path $path)) { continue }
        $hit = Get-Item $path
        if ($hit -and (-not $newest -or $hit.LastWriteTime -gt $newest.LastWriteTime)) { $newest = $hit }
    }
    if ($newest -and $newest.LastWriteTime -gt (Get-Item $viewDll).LastWriteTime) {
        $msg = "The Development player is OLDER than the profiling harness source.`n`n" +
               "   newest source : " + $newest.FullName + "`n" +
               "                   " + $newest.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + "`n" +
               "   player        : " + (Get-Item $viewDll).LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') + "`n`n" +
               "   Rebuild Development player first, or pass -SkipStaleCheck to profile the existing build."
        Fail $msg
    }

    # ── The player can pass the check above and still be the wrong binary ────────────────────
    #
    # The four files above are the HARNESS's own source: if they are newer than the player, the
    # harness is measuring itself wrong. That says nothing about the GAME, and the difference cost
    # a run on 2026-12-06: a player built at 17:07 passed this check ("ok") while the tree already
    # carried a 17:47 scripting fix, so the run reported the OLD control gate as if it were the new
    # behaviour — and the obvious conclusion ("the fix did not work") was wrong by forty minutes.
    #
    # A warning rather than a failure, and deliberately NOT a curated file list: a hand-kept list of
    # "files the harness depends on" is exactly the kind of list that silently stops covering a file
    # added later. One recursive scan over Assets/_PFE costs ~0.4 s against 1500 files.
    $gameSource = Get-ChildItem (Join-Path $root 'Assets/_PFE') -Recurse -Filter '*.cs' -File -ErrorAction SilentlyContinue |
                  Sort-Object LastWriteTime -Descending
    $builtAt = (Get-Item $viewDll).LastWriteTime
    $newer = @($gameSource | Where-Object { $_.LastWriteTime -gt $builtAt })
    if ($newer.Count -gt 0) {
        $first = $newer[0]
        Note ("staleness : WARNING " + $newer.Count + " source file(s) are newer than the player, " +
              "newest " + $first.Name + " (" + $first.LastWriteTime.ToString('HH:mm:ss') + " vs " +
              $builtAt.ToString('HH:mm:ss') + ") - this run measures the OLD code")
        Note ("            newest source: " + $first.FullName)
    } elseif ($newest) {
        Note "staleness : ok (player is not older than $($newest.Name))"
    }
}

# ── 2. Checker self-test ─────────────────────────────────────────────────────────────────────
if (-not $SkipSelfTest) {
    Step 'Proving the checker can fail (self-test)'
    $st = Invoke-Native $Python @($checker, '--self-test')
    $st.Output | ForEach-Object { Write-Host "   $_" -ForegroundColor DarkGray }
    if ($st.Code -ne 0) {
        Fail 'perfcheck.py self-test failed - do not trust a verdict from this checker.'
    }
} else {
    Write-Host "`n== Checker self-test SKIPPED (-SkipSelfTest)" -ForegroundColor Yellow
}

# ── 3. Suite validation (matches PfePerfScenario.PerfStepTable & perfcheck.py) ───────────────
$knownSteps = @('idle', 'move', 'fire', 'transition')
$suiteSteps = @()
foreach ($token in ($Suite -split ',')) {
    $t = $token.Trim().ToLowerInvariant()
    if ([string]::IsNullOrEmpty($t)) { continue }
    if ($t -eq 'all') {
        foreach ($k in $knownSteps) { if ($suiteSteps -notcontains $k) { $suiteSteps += $k } }
    } elseif ($knownSteps -contains $t) {
        if ($suiteSteps -notcontains $t) { $suiteSteps += $t }
    } else {
        Fail ("-Suite '$Suite' names an unknown step '$t'.`n   known steps: " + ($knownSteps -join ', ') + ', all')
    }
}
if ($suiteSteps.Count -eq 0) {
    Fail "No steps resolved from -Suite '$Suite'."
}
if (($suiteSteps -contains 'transition') -and ($Room2X -eq -99999 -or $Room2Y -eq -99999)) {
    Fail "Suite includes 'transition', which requires -Room2X and -Room2Y (or use -Suite idle,move,fire)."
}
$Suite = ($suiteSteps -join ',')

# Resolve -Baseline 'latest' BEFORE creating the new run directory so it never points at itself.
$perfRoot = Join-Path $root 'Logs/perfcheck'
if ($Baseline -eq 'latest') {
    if (Test-Path $perfRoot) {
        $prev = Get-ChildItem $perfRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { Test-Path (Join-Path $_.FullName 'perf_status_*.txt') } |
                Sort-Object Name -Descending | Select-Object -First 1
        if ($prev) {
            $Baseline = $prev.FullName
        } else {
            Fail "No previous perfcheck run found under $perfRoot for -Baseline latest."
        }
    } else {
        Fail "No previous perfcheck runs exist under $perfRoot for -Baseline latest."
    }
}
if (-not [string]::IsNullOrEmpty($Baseline) -and -not (Test-Path $Baseline)) {
    Fail "Baseline directory not found: $Baseline"
}

# ── 4. Run directory & launch ────────────────────────────────────────────────────────────────
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
if ([string]::IsNullOrEmpty($RunDir)) {
    $RunDir = Join-Path $perfRoot $stamp
}
New-Item -ItemType Directory -Force $RunDir | Out-Null
$playerLog = Join-Path $RunDir 'player.log'

if ($TimeoutSeconds -le 0) {
    $TimeoutSeconds = $TotalSeconds + 60
}

Step 'Running gameplay performance scenario'
Note "run dir : $RunDir"
Note "suite   : $Suite"
Note ("mode    : " + $(if ($Headless) { 'headless (-batchmode; GPU will be 0)' } else { "windowed ${Width}x${Height}" }))
if (-not [string]::IsNullOrEmpty($Baseline)) {
    Note "baseline: $Baseline"
}

$argsList = @()
if ($Headless) {
    $argsList += '-batchmode'
} else {
    $argsList += @('-screen-width', "$Width", '-screen-height', "$Height", '-screen-fullscreen', '0')
}

$argsList += @(
    '-logFile', (Quote $playerLog),
    '-pfe-autostart',
    '-pfe-perf', "$Suite",
    '-pfe-perf-tag', "$Tag",
    '-pfe-perf-dir', (Quote $RunDir),
    '-pfe-frameseries-dir', (Quote $RunDir),
    '-pfe-perf-move', "$MoveDir",
    '-pfe-perf-boot-seconds', "$BootSeconds",
    '-pfe-perf-warmup-frames', "$WarmupFrames",
    '-pfe-perf-idle-frames', "$IdleFrames",
    '-pfe-perf-move-frames', "$MoveFrames",
    '-pfe-perf-fire-frames', "$FireFrames",
    '-pfe-perf-transition-frames', "$TransitionFrames",
    '-pfe-perf-total-seconds', "$TotalSeconds"
)

# Tick budgets are only passed in 'ticks' mode. Absent means "frame-counted" inside the scenario, so
# omitting them is what selects the legacy behaviour -- passing 0 would instead mean "zero ticks",
# which is a real request (a firefight run that starts measuring at room entry).
if ($Pacing -eq 'ticks') {
    $argsList += @(
        '-pfe-perf-warmup-ticks', "$WarmupTicks",
        '-pfe-perf-idle-ticks', "$IdleTicks",
        '-pfe-perf-move-ticks', "$MoveTicks",
        '-pfe-perf-fire-ticks', "$FireTicks",
        '-pfe-perf-transition-ticks', "$TransitionTicks"
    )
    Note ("phases  : tick-paced warmup=$WarmupTicks idle=$IdleTicks move=$MoveTicks " +
          "fire=$FireTicks transition=$TransitionTicks (30 Hz: 180 ticks = 6 s)")
} else {
    Note ("phases  : FRAME-paced (legacy) warmup=$WarmupFrames idle=$IdleFrames move=$MoveFrames " +
          "fire=$FireFrames transition=$TransitionFrames -- window length varies with FPS")
}

if ($FreezeAI) {
    $argsList += @('-pfe-perf-freeze-ai')
    Note "workload: QUIET (enemy AI frozen via enemyAct) -- no combat RNG variance"
} else {
    Note "workload: LIVE (enemy AI active)"
}

if ($VSync) {
    $argsList += @('-pfe-perf-vsync')
    Note "pacing  : VSYNC ON (-VSync) -- frame columns describe the display, not the build"
} else {
    Note "pacing  : unthrottled (vsync off, targetFrameRate -1)"
}

if ($script:GitRev) {
    $argsList += @('-pfe-perf-git-rev', $script:GitRev, '-pfe-perf-git-dirty', "$($script:GitDirty)")
    Note "git     : $($script:GitRev) (dirty=$($script:GitDirty) file(s))"
} else {
    Note "git     : (not a git checkout -- provenance will be reported as missing)"
}

if (-not [string]::IsNullOrWhiteSpace($ConsoleCmd)) {
    $argsList += @('-pfe-perf-cmd', (Quote $ConsoleCmd))
    Note "cmd     : $ConsoleCmd"
}
if ($RoomX -ne -99999 -and $RoomY -ne -99999) {
    $argsList += @('-pfe-perf-room-x', "$RoomX", '-pfe-perf-room-y', "$RoomY")
    Note "room    : ($RoomX, $RoomY)"
}
if ($Room2X -ne -99999 -and $Room2Y -ne -99999) {
    $argsList += @('-pfe-perf-room2-x', "$Room2X", '-pfe-perf-room2-y', "$Room2Y")
    Note "room2   : ($Room2X, $Room2Y)"
}
if ($CaptureRaw) {
    $rawPath = Join-Path $RunDir 'capture.raw'
    $argsList += @(
        '-profiler-enable',
        '-profiler-log-file', (Quote $rawPath),
        '-profiler-capture-frame-count', "$RawFrames",
        '-profiler-maxusedmemory', '134217728'
    )
    Note "raw     : $rawPath ($RawFrames frames)"
}
if ($Record) {
    if ($Headless) {
        Fail '-Record cannot be combined with -Headless (-batchmode renders no swapchain).'
    }
    $argsList += @(
        '-pfe-perf-record-fps', "$RecordFps",
        '-pfe-perf-record-width', "$RecordWidth",
        '-pfe-perf-record-height', "$RecordHeight"
    )
    Note "record  : ${RecordFps} fps at ${RecordWidth}x${RecordHeight} -> $RecordFormat (visual review; adds GPU readback overhead)"
}

$windowStyle = if ($Headless) { 'Hidden' } else { 'Normal' }
$proc = Start-Process -FilePath $PlayerExe -ArgumentList $argsList -PassThru -WindowStyle $windowStyle
Note "pid     : $($proc.Id) (reap timeout ${TimeoutSeconds}s)"

$exited = $proc.WaitForExit($TimeoutSeconds * 1000)
if (-not $exited) {
    Note "pid $($proc.Id) did not exit in ${TimeoutSeconds}s; killing it (any flushed dump remains on disk)"
    try { $proc.Kill() } catch { }
}
Start-Sleep -Milliseconds 500

# ── 5. Verdict ───────────────────────────────────────────────────────────────────────────────
Step 'Verdict'
$verdictFile = Join-Path $RunDir 'perfcheck.txt'
$checkArgs = @(
    $checker,
    '--run', $RunDir,
    '--suite', "$Suite",
    '--max-pct', "$MaxPct",
    '--max-gc-pct', "$MaxGcPct",
    '--max-render-pct', "$MaxRenderPct"
)
if (-not [string]::IsNullOrEmpty($Baseline)) {
    $checkArgs += @('--baseline', $Baseline)
}

$verdict = Invoke-Native $Python $checkArgs
$verdict.Output | ForEach-Object { Write-Host $_ }
[System.IO.File]::WriteAllLines($verdictFile, [string[]]$verdict.Output,
                                (New-Object System.Text.UTF8Encoding($false)))
$code = $verdict.Code

if ($Record) {
    Step 'Encoding review media'
    try {
        Export-ReviewMedia -RunDir $RunDir -Format $RecordFormat -Fps $RecordFps `
                           -Tag $Tag -KeepFrames:$KeepFrames
    } catch {
        Note ("review media failed (non-fatal): " + $_.Exception.Message)
    }
}

Write-Host ''
Write-Host ("artifacts: " + $RunDir) -ForegroundColor DarkGray
if ($KeepOpen) {
    Write-Host 'Press Enter to close this window...' -ForegroundColor DarkGray
    Read-Host | Out-Null
}
exit $code
