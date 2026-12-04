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
#   powershell -File tools/netcheck/Run-NetCheck.ps1 -KeepLogs -Verbose      # read the player logs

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
    # Run-level caps. The host's must outlive the client's, because the host stays up until its
    # peer leaves (a host that quits first tears the session down under a running client).
    [int]$ClientTotalSeconds = 150,
    [int]$HostTotalSeconds = 200,
    [int]$ClientDelaySeconds = 5,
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
if ($ClientTotalSeconds -lt $phaseBudget) {
    Fail ("-ClientTotalSeconds $ClientTotalSeconds is smaller than the phase budget ($phaseBudget s).`n`n" +
          "   connect $ConnectSeconds + baseline $BaselineSeconds + room $EnemySeconds + " +
          "enemies $EnemySeconds + hold $HoldSeconds`n" +
          "   The client would end mid-phase and report the phase it was in rather than the gate " +
          "that failed. Raise -ClientTotalSeconds, or lower the phase timeouts.")
}
# The host's budget must outlive the client's ENTIRE run, not merely the sum of the phase timeouts:
# the client may legitimately spend all of its own budget, and it starts ClientDelaySeconds late. A
# host that expires first tears the session down under a client that is still running, and that
# client then fails for a reason that has nothing to do with replication.
$hostNeeded = $ClientDelaySeconds + $ClientTotalSeconds
if ($HostTotalSeconds -lt $hostNeeded) {
    Fail ("-HostTotalSeconds $HostTotalSeconds is smaller than what the host has to outlive ($hostNeeded s).`n`n" +
          "   client delay $ClientDelaySeconds + client budget $ClientTotalSeconds`n" +
          "   The host stays up until its peer leaves, so it must outlast the client's whole run. " +
          "A host that gives up first kills the session under a client that is still running.")
}
Note "budget  : phases $phaseBudget s, client $ClientTotalSeconds s, host $HostTotalSeconds s"

if ($Frames -le 0) {
    # 60 is the harness frame cap (PfeNetCheck.HarnessFrameRate); the headroom covers a machine that
    # runs below it, where the same wall-clock budget takes fewer frames.
    $Frames = ($HostTotalSeconds * 60) + 900
}
if ($TimeoutSeconds -le 0) {
    # Enough for the client to be launched, run its whole budget, and be reaped - plus a margin for
    # process teardown and the dump flush.
    $TimeoutSeconds = $ClientDelaySeconds + $HostTotalSeconds + 30
}
Note "frames  : $Frames (CSV arrays + forensics recorder)"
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

$common = @(
    '-batchmode', '-nographics',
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
    '-pfe-net-forensics', 'host',
    '-pfe-net-forensics-frames', "$Frames",
    '-pfe-net-forensics-dir', (Quote $hostDir)
)

$clientArgs = $common + @(
    '-logFile', (Quote $clientLog),
    '-pfe-net-client', '-pfe-net-address', '127.0.0.1', '-pfe-net-port', "$Port",
    '-pfe-scenario-net-total-seconds', "$ClientTotalSeconds",
    '-pfe-scenario-dir', (Quote $clientDir),
    '-pfe-scenario-tag', 'client',
    '-pfe-net-forensics', 'client',
    '-pfe-net-forensics-frames', "$Frames",
    '-pfe-net-forensics-dir', (Quote $clientDir)
)

$hostProc = Start-Process -FilePath $PlayerExe -ArgumentList $hostArgs -PassThru -WindowStyle Hidden
Note "host    : pid $($hostProc.Id)"
Start-Sleep -Seconds $ClientDelaySeconds

$clientProc = Start-Process -FilePath $PlayerExe -ArgumentList $clientArgs -PassThru -WindowStyle Hidden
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

$verdict = Invoke-Native $Python $checkArgs
$verdict.Output | Tee-Object -FilePath $verdictFile | ForEach-Object { Write-Host $_ }
$code = $verdict.Code

Write-Host ''
Write-Host ("artifacts: " + $RunDir) -ForegroundColor DarkGray
if ($KeepOpen) {
    Write-Host 'Press Enter to close this window...' -ForegroundColor DarkGray
    Read-Host | Out-Null
}
exit $code
