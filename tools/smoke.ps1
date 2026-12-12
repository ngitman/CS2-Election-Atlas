<#
.SYNOPSIS
  One-command smoke test: starts Cities: Skylines II on your last save, lets the Debug build test itself, and prints
  a PASS/FAIL table plus any exceptions from Player.log.

.DESCRIPTION
  Writes the flag file ModsData\ElectionAtlas\dev\autotest.json, launches the game through Steam (dev.ps1 -NoBuild),
  and waits for the mod's "[autotest] DONE" line. When the city has loaded, the Debug build runs these checks through
  the same code the Developer buttons use:

    save       the election data and the city's party lineup through the save writer and reader, in memory
    census     the voter read: consistent counts, Burst code, voters to test with
    poll       Run poll: sane approval and intentions, recorded for this month
    election   Run election: a new archive entry whose numbers and map colors hold together
    replay     Election Day replay stepped to its final frame; totals and seats equal the archive
    live       a live Election Day: the button beside Chirper comes and goes, both notices write cleanly
    map        the results map: geometry built and drawn, every district filled with its winner's color
    precincts  saved precinct returns: live results gate, replay layer, uploaded triangles and save round trip
    bindings   every panel binding keeps its fixed shape; no UI write refused during the run

  The test adds an election and a poll, then puts the city's election data back from an in-memory save it took first.
  The game quits when the test is done unless you pass -KeepOpen. Nothing is saved.

  The Paradox launcher continues the LAST SAVE, so make your test city the last thing you saved. The deployed build must
  be a Debug build with this autotest (use -Build to build and deploy one first). The game must be closed.

  What stays manual (the autotest can't see the screen):
    - the map looks right: fills sit on the districts, colors are the party colors (not all one color), outlines visible
    - the live election button is a round 32 px button beside Chirper with its badge, not an oval
    - panel layout: text fits, tables tint by winner, the replay's bars and clock read well
    - the precinct layer's outlines are visible and districts show as dark outlines over it

  Exit code: 0 all passed, 1 a check failed or ElectionAtlas threw, 2 no result (timed out, or the game closed early).

.EXAMPLE
  .\tools\smoke.ps1                          # every check, then the game quits
  .\tools\smoke.ps1 -Build                   # build and deploy Debug first
  .\tools\smoke.ps1 -Checks map,replay       # only these (the save copy and restore always run)
  .\tools\smoke.ps1 -KeepOpen                # leave the game running for the visual checks
  .\tools\smoke.ps1 -Report                  # print the last run's table again from the logs; launches nothing
#>
param(
    [string[]]$Checks = @(),
    [switch]$Build,
    [switch]$KeepOpen,
    [switch]$Restart,
    [switch]$Report,
    [int]$TimeoutMinutes = 10,
    [double]$DelaySeconds = 5,
    # The game's user data folder (logs, ModsData); defaults to CSII_USERDATAPATH.
    [string]$UserData = [Environment]::GetEnvironmentVariable('CSII_USERDATAPATH', 'User')
)

$ErrorActionPreference = 'Stop'
if (-not $UserData) { $UserData = Join-Path $env:USERPROFILE 'AppData\LocalLow\Colossal Order\Cities Skylines II' }
$modLog = Join-Path $UserData 'Logs\ElectionAtlas.Mod.log'
$playerLog = Join-Path $UserData 'Player.log'
$flagDir = Join-Path $UserData 'ModsData\ElectionAtlas\dev'
$flag = Join-Path $flagDir 'autotest.json'
$known = 'save', 'census', 'poll', 'election', 'replay', 'live', 'map', 'precincts', 'bindings', 'all'

function Read-Log([string]$path) {
    # The game keeps its logs open; read with sharing so it's never blocked.
    if (-not (Test-Path $path)) { return @() }
    $stream = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try {
        $reader = New-Object IO.StreamReader($stream)
        return @($reader.ReadToEnd() -split "`r?`n")
    } finally { $stream.Dispose() }
}

# The log lines of one run: from its "begin" line on. $run '' means the last run in the log.
function Get-RunLines([string[]]$lines, [string]$run) {
    $begin = -1
    $pattern = if ($run) { "\[autotest\] begin run=$([regex]::Escape($run))\b" } else { '\[autotest\] begin run=' }
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match $pattern) { $begin = $i } }
    if ($begin -lt 0) { return @() }
    return @($lines[$begin..($lines.Count - 1)])
}

function Get-Done([string[]]$runLines) {
    return $runLines | Where-Object { $_ -match '\[autotest\] DONE run=' } | Select-Object -First 1
}

# Prints the table, the mod's other warnings, the Player.log scan and the manual checklist; returns the exit code.
function Show-Report([string[]]$runLines, [string]$run, [bool]$timedOut) {
    $exit = 0
    $done = Get-Done $runLines
    if (-not $run -and $runLines.Count -gt 0 -and $runLines[0] -match 'begin run=([^:\s]+)') { $run = $Matches[1] }
    $rows = foreach ($l in $runLines) {
        if ($l -match '\[autotest\] (PASS|FAIL|SKIP) ([\w-]+): (.*)$') {
            [pscustomobject]@{ Result = $Matches[1]; Check = $Matches[2]; Detail = $Matches[3] }
        }
    }

    Write-Host ""
    Write-Host "Election Atlas smoke test, run $run" -ForegroundColor Cyan
    if (-not $done) {
        if ($runLines.Count -eq 0) {
            Write-Host "The autotest never started: did the game load a city? The launcher continues the last save, so make the test city your last save." -ForegroundColor Yellow
        }
        Write-Host ($(if ($timedOut) { "No DONE line within $TimeoutMinutes minutes." } else { "No DONE line: the run didn't finish." })) -ForegroundColor Red
        $exit = 2
    }
    foreach ($r in $rows) {
        $color = switch ($r.Result) { 'PASS' { 'Green' } 'FAIL' { 'Red' } default { 'Yellow' } }
        Write-Host ("{0,-5} {1,-10} {2}" -f $r.Result, $r.Check, $r.Detail) -ForegroundColor $color
    }
    if ($done) { Write-Host ($done -replace '^.*?\[autotest\] ', '') }
    if (@($rows | Where-Object { $_.Result -eq 'FAIL' }).Count -gt 0 -or ($done -and $done -notmatch 'fail=0\b')) { $exit = [Math]::Max($exit, 1) }

    # Other warnings and errors the mod logged during the run (the shape guard's refusals among them).
    $other = @($runLines | Where-Object { $_ -match '\[(WARN|ERROR)\]' -and $_ -notmatch '\[autotest\] FAIL' })
    if ($other.Count -gt 0) {
        Write-Host ""
        Write-Host "Mod warnings and errors during the run ($($other.Count)):" -ForegroundColor Yellow
        $other | Select-Object -First 15 | ForEach-Object { Write-Host "  $_" }
    }

    # Player.log: exceptions (anything Unity caught, and native crashes, land here).
    $player = Read-Log $playerLog
    $ours = New-Object System.Collections.Generic.List[string]
    $others = New-Object System.Collections.Generic.List[string]
    # Exception headers ("NullReferenceException: ...", "System.InvalidOperationException: ..."), not stack frames.
    $isHeader = { param($line) $line -match '[\w.]*Exception\b' -and $line -notmatch '^\s*at\s|LogException' }
    for ($i = 0; $i -lt $player.Count; $i++) {
        if (-not (& $isHeader $player[$i])) { continue }
        # Its stack: the next lines up to the next exception (at most 15), which name the code that threw.
        $context = $player[$i]
        for ($j = $i + 1; $j -lt [Math]::Min($player.Count, $i + 16) -and -not (& $isHeader $player[$j]); $j++) { $context += "`n" + $player[$j] }
        if ($context -match 'ElectionAtlas') { $ours.Add($player[$i].Trim()) } else { $others.Add($player[$i].Trim()) }
    }
    Write-Host ""
    if ($ours.Count -gt 0) {
        Write-Host "Player.log: $($ours.Count) exception line(s) involving ElectionAtlas:" -ForegroundColor Red
        $ours | Group-Object | Select-Object -First 10 | ForEach-Object { Write-Host ("  {0}x {1}" -f $_.Count, $_.Name) }
        $exit = [Math]::Max($exit, 1)
    } else {
        Write-Host "Player.log: no exceptions involving ElectionAtlas." -ForegroundColor Green
    }
    if ($others.Count -gt 0) {
        Write-Host "Player.log: $($others.Count) other exception line(s) (the game or other mods):" -ForegroundColor DarkYellow
        $others | Group-Object | Sort-Object Count -Descending | Select-Object -First 5 | ForEach-Object { Write-Host ("  {0}x {1}" -f $_.Count, $_.Name) }
    }

    Write-Host ""
    Write-Host "Still yours to check by eye (run with -KeepOpen to do it now):" -ForegroundColor Cyan
    Write-Host "  - the map: fills sit on the districts, colors are the party colors (not all one color), outlines visible"
    Write-Host "  - the live election button: round, 32 px, beside Chirper, badge next to it"
    Write-Host "  - the panel and replay: text fits, rows tint by winner, the bars and clock read well"
    Write-Host "  - the precinct layer: outlines visible, districts as dark outlines over it"
    return $exit
}

if ($Report) {
    exit (Show-Report (Get-RunLines (Read-Log $modLog) '') '' $false)
}

$Checks = @($Checks | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$unknown = @($Checks | Where-Object { $known -notcontains $_ })
if ($unknown.Count -gt 0) { throw "Unknown check(s): $($unknown -join ', '). Known: $($known -join ', ')." }

if ((Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue) -and -not $Restart) {
    throw "Cities: Skylines II is running. Close it (or run with -Restart, which closes it without saving)."
}

if ($Build) {
    & (Join-Path $PSScriptRoot 'dev.ps1') -NoLaunch -Restart:$Restart
}

# The autotest is in the hot module, and the build the game will load has to carry it (a Debug build), or the run would
# only time out. The module is in the mod's folder (Release, or dev.ps1 -NoHotReload), or else in the hot reloader's.
$mods = [Environment]::GetEnvironmentVariable('CSII_LOCALMODSPATH', 'User')
$deployed = Join-Path $mods 'ElectionAtlas\ElectionAtlas.Hot.dll'
if (-not (Test-Path $deployed)) {
    $hotDir = if ($env:CS2_HOTRELOAD_DIR) { $env:CS2_HOTRELOAD_DIR } else { Join-Path $env:LOCALAPPDATA 'cs2dev\hot' }
    $deployed = Join-Path $hotDir 'ElectionAtlas.Hot.dll'
    if ((Test-Path $deployed) -and -not (Test-Path (Join-Path $mods 'HotReloadLoader\HotReload.Loader.dll'))) {
        throw "$deployed needs the hot reloader, and Mods\HotReloadLoader isn't installed. Install it, or deploy with tools\dev.ps1 -NoHotReload -NoLaunch."
    }
}
if (Test-Path $deployed) {
    # .NET keeps string literals as UTF-16 at either byte alignment, so look at both.
    $bytes = [IO.File]::ReadAllBytes($deployed)
    $text = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
    if (-not $text.Contains('[autotest] begin')) {
        throw "The deployed $deployed has no autotest (a Release build, or older than the autotest). Run with -Build."
    }
} else {
    Write-Host "Couldn't find ElectionAtlas.Hot.dll in Mods\ElectionAtlas or at $deployed; launching anyway." -ForegroundColor Yellow
}

$run = Get-Date -Format 'yyyyMMdd-HHmmss'
$flagJson = @{ run = $run; checks = $Checks; quit = (-not $KeepOpen); delaySeconds = $DelaySeconds } | ConvertTo-Json -Compress
New-Item -ItemType Directory -Force $flagDir | Out-Null
[IO.File]::WriteAllText($flag, $flagJson, (New-Object Text.UTF8Encoding($false)))

$exit = 2
try {
    Write-Host "Smoke run $run. The game continues your LAST SAVE: make that your test city." -ForegroundColor Cyan
    $started = Get-Date
    if ($Restart -and -not $Build) { & (Join-Path $PSScriptRoot 'dev.ps1') -NoBuild -Restart }
    else { & (Join-Path $PSScriptRoot 'dev.ps1') -NoBuild }

    $deadline = $started.AddMinutes($TimeoutMinutes)
    $sawGame = $false
    $shown = 0
    $runLines = @()
    $timedOut = $true
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        $running = [bool](Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue)
        if ($running) { $sawGame = $true }

        if ((Test-Path $modLog) -and (Get-Item $modLog).LastWriteTime -ge $started) {
            $lines = Read-Log $modLog
            $runLines = Get-RunLines $lines $run
            if ($runLines.Count -eq 0 -and ($lines | Where-Object { $_ -match '\[autotest\] DONE run=unreadable' })) {
                $runLines = @($lines | Where-Object { $_ -match '\[autotest\]' })
                $timedOut = $false
                break
            }
            # Progress as it happens.
            $ours = @($runLines | Where-Object { $_ -match '\[autotest\]' })
            for ($i = $shown; $i -lt $ours.Count; $i++) {
                $line = $ours[$i] -replace '^.*?\[autotest\] ', ''
                $color = if ($line -like 'FAIL*') { 'Red' } elseif ($line -like 'PASS*') { 'Green' } else { 'DarkGray' }
                Write-Host "  $line" -ForegroundColor $color
            }
            $shown = $ours.Count
            if (Get-Done $runLines) { $timedOut = $false; break }
        }
        if ($sawGame -and -not $running) {
            Write-Host "The game closed before the test finished." -ForegroundColor Red
            $timedOut = $false
            break
        }
    }

    if ((Get-Done $runLines) -and -not $KeepOpen) {
        # The game quits a couple of seconds after DONE; let it finish writing Player.log.
        for ($i = 0; $i -lt 30 -and (Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 2 }
    }
    $exit = Show-Report $runLines $run $timedOut
} finally {
    if (Test-Path $flag) { Remove-Item $flag -Force }
}
exit $exit
