<#
.SYNOPSIS
  A release in two commands: draft the version and changelog, then check, build and package it. Uploading to Paradox
  Mods and tagging happen only when asked, and the upload only after you confirm it.

.DESCRIPTION
  1. .\tools\release.ps1 -Version 1.0.5
     Sets ModVersion in ElectionAtlas\Properties\PublishConfiguration.xml and drafts its ChangeLog from the pull requests
     merged since the last release (the newest v* tag, or else the last ModVersion change on main). Then it stops so you
     can rewrite the ChangeLog for players and delete its "DRAFT:" prefix. Builds refuse a ChangeLog that starts with DRAFT.

  2. .\tools\release.ps1
     Preflight: on main, up to date with origin, nothing changed except PublishConfiguration.xml, the game closed.
     Checks: model tests, UI typecheck, Debug and Release compile-only builds. Then the Release build with the toolchain,
     staged in dist\paradox-<version> (never the game's Mods folder, so a subscribed copy or a local test build stays as
     it is), the payload check, a DEV_TOOLS check on both built DLLs, and dist\ElectionAtlas-<version>.zip with its .sha256.

     -Publish  uploads the staged folder as a new version of the Paradox Mods listing, under your Paradox account. It shows
               what will go up and uploads only after you type the version number. When dist\paradox-<version> already holds
               an intact build of this commit (the candidate you tested), that build is uploaded without rebuilding.
     -Tag      after the build (and the upload, with -Publish): commits the version bump as "Release <version>", tags it
               v<version>, and asks before pushing both.

  -DryRun changes nothing: PublishConfiguration.xml stays as it is, the build goes to dist\release-dryrun, -Publish runs a
  stand-in publisher that prints its command line instead of uploading, and -Tag only says what it would do. A wrong
  branch, local changes, a running game and a draft ChangeLog are warnings, so a dry run works from any branch.

.EXAMPLE
  .\tools\release.ps1 -Version 1.0.5            # draft 1.0.5, then edit the ChangeLog
  .\tools\release.ps1                           # checks, build, zip: a release candidate to test
  .\tools\release.ps1 -Publish -Tag             # upload the tested candidate (asks first), then commit and tag it
  .\tools\release.ps1 -DryRun -Publish -Tag     # the whole path without changing or uploading anything
#>
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [switch]$Publish,
    [switch]$Tag,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'ElectionAtlas\ElectionAtlas.csproj'
# Builds the core above first, then adds ElectionAtlas.Hot.dll to the same mod folder.
$hotProject = Join-Path $repo 'ElectionAtlas.Hot\ElectionAtlas.Hot.csproj'
$configRel = 'ElectionAtlas/Properties/PublishConfiguration.xml'
$configPath = Join-Path $repo $configRel
$uiDir = Join-Path $repo 'ElectionAtlas\UI'
$distRoot = if ($DryRun) { Join-Path $repo 'dist\release-dryrun' } else { Join-Path $repo 'dist' }
$clock = [Diagnostics.Stopwatch]::StartNew()

function Write-Step([string]$text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }
function Write-Note([string]$text) { Write-Host "   $text" -ForegroundColor DarkGray }

# A problem that stops a real release; a dry run reports it and carries on.
function Stop-OrWarn([string]$text) {
    if ($DryRun) { Write-Host "   [dry run] a release would stop here: $text" -ForegroundColor Yellow }
    else { throw $text }
}

# tools\doctor.ps1 prints only problems for these jobs; a FIX line stops a release.
function Assert-Ready([string[]]$jobs) {
    & (Join-Path $PSScriptRoot 'doctor.ps1') -For $jobs
    if ($LASTEXITCODE -ne 0) { Stop-OrWarn 'This PC is missing something it needs (the FIX lines above).' }
}

function Invoke-Native([string]$what, [scriptblock]$run) {
    & $run
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)." }
}

function Invoke-Git {
    $out = & git -C $repo @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed." }
    $out
}

function Get-Sha256([string]$path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant() }

function Get-ConfigValue([string]$text, [string]$element) {
    $match = [regex]::Match($text, "<$element Value=""([^""]*)""")
    if (-not $match.Success) { throw "$element not found in $configRel." }
    [Net.WebUtility]::HtmlDecode($match.Groups[1].Value)
}

function Set-ConfigValue([string]$text, [string]$element, [string]$value) {
    $escaped = $value.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;')
    $pattern = [regex]"(<$element Value="")[^""]*("")"
    if (-not $pattern.IsMatch($text)) { throw "$element not found in $configRel." }
    $pattern.Replace($text, [Text.RegularExpressions.MatchEvaluator]{ param($m) $m.Groups[1].Value + $escaped + $m.Groups[2].Value }, 1)
}

function Write-Config([string]$text) {
    $bytes = [IO.File]::ReadAllBytes($configPath)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    [IO.File]::WriteAllText($configPath, $text, (New-Object Text.UTF8Encoding($bom)))
}

# On main, nothing changed but $allowed, and the same commit as origin/main.
function Test-GitState([string[]]$allowed) {
    $branch = Invoke-Git rev-parse --abbrev-ref HEAD
    if ($branch -ne 'main') { Stop-OrWarn "Releases are built from main; this checkout is on '$branch'." }
    $changes = @(Invoke-Git status --porcelain --untracked-files=all) | Where-Object { $_ -and ($allowed -notcontains $_.Substring(3)) }
    if ($changes) { Stop-OrWarn ("Commit or remove these first:`n" + (($changes | ForEach-Object { "     $_" }) -join "`n")) }
    try { Invoke-Git fetch -q origin main } catch { Stop-OrWarn "Couldn't fetch origin/main." ; return }
    if ((Invoke-Git rev-parse HEAD) -ne (Invoke-Git rev-parse origin/main)) {
        Stop-OrWarn "This checkout isn't at origin/main. Pull (or push) first."
    }
}

function Test-GameClosed {
    if (Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue) { Stop-OrWarn 'Cities: Skylines II is running. Close it first.' }
}

# The newest v* tag, or else the last commit on main's first-parent line that changed ModVersion.
function Get-LastRelease {
    $latest = @(Invoke-Git tag --list 'v*' --merged HEAD --sort=-v:refname) | Select-Object -First 1
    if ($latest) { return $latest, "tag $latest" }
    $commit = Invoke-Git log -1 --first-parent --diff-merges=first-parent -s --format=%H -G '<ModVersion ' -- $configRel
    if (-not $commit) { throw "No v* tag and no ModVersion change in the history, so there's no last release to start from." }
    return $commit, "the last ModVersion change ($($commit.Substring(0, 7)))"
}

# Pull request titles on main's first-parent line since $base. git writes the log to a file, so titles keep their UTF-8.
function Get-MergedSince([string]$base) {
    $file = [IO.Path]::GetTempFileName()
    try {
        Invoke-Git log "$base..HEAD" --first-parent --reverse "--format=%s%x1f%b%x1e" "--output=$file" | Out-Null
        $log = [IO.File]::ReadAllText($file, [Text.Encoding]::UTF8)
    } finally { Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue }
    foreach ($entry in $log.Split([char]0x1e)) {
        $entry = $entry.Trim()
        if (-not $entry) { continue }
        $parts = $entry.Split([char]0x1f)
        $subject = $parts[0].Trim()
        $body = if ($parts.Length -gt 1) { $parts[1] } else { '' }
        if ($subject -match '^Merge pull request #(\d+) from ') {
            $number = $Matches[1]
            $title = @($body -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ }) | Select-Object -First 1
            if (-not $title) { $title = $subject }
            [pscustomobject]@{ Number = $number; Title = $title }
        } elseif ($subject -notmatch '^Merge (remote-tracking )?branch ') {
            $number = if ($subject -match '\(#(\d+)\)$') { $Matches[1] } else { '' }
            [pscustomobject]@{ Number = $number; Title = ($subject -replace '\s*\(#\d+\)$', '') }
        }
    }
}

# ---------------------------------------------------------------------------------------------------------------------
# 1. -Version: draft the version and changelog, then stop.
# ---------------------------------------------------------------------------------------------------------------------
if ($Version) {
    if ($Publish -or $Tag) { throw '-Version only drafts the version and changelog. Edit the ChangeLog, then run again without -Version.' }

    Write-Step 'Preflight'
    Assert-Ready 'Test'
    Test-GitState @()
    $text = [IO.File]::ReadAllText($configPath)
    $current = Get-ConfigValue $text 'ModVersion'
    if ([version]$Version -le [version]$current) { throw "$Version isn't newer than the current ModVersion $current." }
    if (Invoke-Git tag --list "v$Version") { throw "Tag v$Version already exists." }

    $base, $baseLabel = Get-LastRelease
    $merged = @(Get-MergedSince $base)
    $draft = if ($merged) { 'DRAFT: ' + (($merged | ForEach-Object { $_.Title }) -join '; ') } else { 'DRAFT: (no merged pull requests found)' }
    $text = Set-ConfigValue $text 'ModVersion' $Version
    $text = Set-ConfigValue $text 'ChangeLog' $draft

    Write-Step "Merged since $baseLabel"
    if ($merged) { $merged | ForEach-Object { Write-Host ("   {0,-6} {1}" -f $(if ($_.Number) { "#$($_.Number)" } else { '' }), $_.Title) } }
    else { Write-Note 'nothing' }

    Write-Step "Draft for $Version"
    Write-Host "   ModVersion  $current -> $Version"
    Write-Host "   ChangeLog   $draft"
    if ($DryRun) {
        Write-Host "`n[dry run] $configRel is unchanged." -ForegroundColor Yellow
    } else {
        Write-Config $text
        Write-Host "`nWritten to $configRel." -ForegroundColor Green
        Write-Host 'Next: rewrite the ChangeLog for players and delete "DRAFT: ", then run .\tools\release.ps1 to build the candidate.'
        Write-Note "To start over: git checkout -- $configRel"
    }
    return
}

# ---------------------------------------------------------------------------------------------------------------------
# 2. Build the candidate (or reuse an intact one of this commit), then optionally upload and tag it.
# ---------------------------------------------------------------------------------------------------------------------
$text = [IO.File]::ReadAllText($configPath)
$releaseVersion = Get-ConfigValue $text 'ModVersion'
$changeLog = Get-ConfigValue $text 'ChangeLog'
$modId = Get-ConfigValue $text 'ModId'
$stage = Join-Path $distRoot "paradox-$releaseVersion"
$content = Join-Path $stage 'Mods\ElectionAtlas'
$stageProps = @("-p:LocalModsPath=$stage\Mods", "-p:UserDataPath=$stage")
$zip = Join-Path $distRoot "ElectionAtlas-$releaseVersion.zip"
$zipName = Split-Path $zip -Leaf

Write-Step "Preflight for $releaseVersion$(if ($DryRun) { ' (dry run)' })"
Test-GitState @($configRel)
Test-GameClosed
if (Invoke-Git tag --list "v$releaseVersion") { Stop-OrWarn "v$releaseVersion is already tagged. Start the next release with -Version." }
if (Test-Path -LiteralPath (Join-Path $stage 'publish.log')) {
    Stop-OrWarn "$releaseVersion was already uploaded (see $stage\publish.log). Start the next release with -Version."
}
if ($changeLog -match '^\s*DRAFT') { Stop-OrWarn 'The ChangeLog is still the draft. Rewrite it for players and delete "DRAFT: ".' }
if (-not $changeLog.Trim()) { Stop-OrWarn 'The ChangeLog is empty.' }
$jobs = @('Test', 'Build')
if ($Publish) { $jobs += 'Publish' }
if ($Tag) { $jobs += 'Tag' }
Assert-Ready $jobs
$head = Invoke-Git rev-parse HEAD
$sourceStamp = "commit $head`nconfig $(Get-Sha256 $configPath)`n"
Write-Note "commit $($head.Substring(0, 7)), listing $modId"

# The build in $stage is reusable when it came from this commit and config and no file changed since.
function Test-StagedBuild {
    $sums = Join-Path $stage 'SHA256SUMS'
    $source = Join-Path $stage 'source.txt'
    foreach ($path in $sums, $source, $zip, "$zip.sha256") { if (-not (Test-Path -LiteralPath $path)) { return $false } }
    if ([IO.File]::ReadAllText($source) -ne $sourceStamp) { return $false }
    if ([IO.File]::ReadAllText("$zip.sha256").Trim() -ne "$(Get-Sha256 $zip) *$zipName") { return $false }
    foreach ($line in [IO.File]::ReadAllLines($sums)) {
        if ($line -notmatch '^([0-9a-f]{64}) \*(.+)$') { return $false }
        $expected = $Matches[1]
        $file = Join-Path $stage $Matches[2]
        if (-not (Test-Path -LiteralPath $file) -or (Get-Sha256 $file) -ne $expected) { return $false }
    }
    $true
}

$reuse = ($Publish -or $Tag) -and (Test-StagedBuild)
if ($reuse) {
    Write-Note "Using the candidate already in $stage (built from this commit; its files match SHA256SUMS)."
} else {
    Write-Step 'Checks'
    $installed = Join-Path $uiDir 'node_modules\.package-lock.json'
    if (-not (Test-Path $installed) -or (Get-Item (Join-Path $uiDir 'package-lock.json')).LastWriteTimeUtc -gt (Get-Item $installed).LastWriteTimeUtc) {
        Write-Note 'UI dependencies (npm ci)'
        Push-Location $uiDir
        try { Invoke-Native 'npm ci' { npm ci --no-audit --no-fund } } finally { Pop-Location }
    }
    Write-Note 'Model tests'
    Invoke-Native 'Model tests' { dotnet test (Join-Path $repo 'ElectionAtlas.Model.Tests') --nologo -v q }
    Write-Note 'UI typecheck'
    Push-Location $uiDir
    try { Invoke-Native 'UI typecheck' { npm run typecheck --silent } } finally { Pop-Location }
    $compileArgs = @('-p:HasModToolchain=false', '-nologo', '-v', 'q')
    $managedPath = [Environment]::GetEnvironmentVariable('CSII_MANAGEDPATH', 'User')
    if ($managedPath) { $compileArgs += "-p:GameManagedPath=$managedPath" }
    foreach ($configuration in 'Debug', 'Release') {
        Write-Note "$configuration compile-only build"
        Invoke-Native "$configuration compile-only build" { dotnet build $hotProject -c $configuration @compileArgs }
    }

    Write-Step "Release build into $stage"
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Invoke-Native 'Release build' { dotnet build $hotProject -c Release -nologo -v m "-flp:LogFile=$stage\build.log;Verbosity=normal" @stageProps }
    Invoke-Native 'Payload check' { dotnet msbuild $project -t:ValidateStagedRelease -p:Configuration=Release -nologo -v:m @stageProps }

    foreach ($name in 'ElectionAtlas.dll', 'ElectionAtlas.Hot.dll') {
        $dll = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $content $name)))
        $devTypes = @('DevCommandsSystem', 'SpikeLoggerSystem', 'SpikeSaveProbeSystem', 'ElectionAtlas.Diagnostics') | Where-Object { $dll.Contains($_) }
        if ($devTypes) { throw "DEV_TOOLS is compiled into the Release $name ($($devTypes -join ', ')). Build without -p:DevTools=true." }
    }
    if (-not (Select-String -LiteralPath (Join-Path $content 'ElectionAtlas.mjs') -SimpleMatch "Version: $releaseVersion" -Quiet)) {
        throw "The UI bundle's header doesn't say version $releaseVersion."
    }
    Write-Note 'No developer tools in ElectionAtlas.dll or ElectionAtlas.Hot.dll; the UI bundle carries the version.'

    # A record of what was built and uploaded, as for earlier releases.
    $propsDir = Join-Path $stage 'Properties'
    New-Item -ItemType Directory -Force -Path $propsDir | Out-Null
    Copy-Item -LiteralPath $configPath, (Join-Path $repo 'ElectionAtlas\Properties\Thumbnail.png') -Destination $propsDir
    $files = @(Get-ChildItem -LiteralPath $content, $propsDir -Recurse -File | ForEach-Object {
        [pscustomobject]@{ Path = $_.FullName; Rel = $_.FullName.Substring($stage.Length + 1).Replace('\', '/') }
    })
    $rels = [string[]]($files | ForEach-Object { $_.Rel })
    [Array]::Sort($rels, [StringComparer]::Ordinal)
    $sums = $rels | ForEach-Object { "$(Get-Sha256 (Join-Path $stage $_)) *$_" }
    [IO.File]::WriteAllText((Join-Path $stage 'SHA256SUMS'), (($sums -join "`n") + "`n"))
    [IO.File]::WriteAllText((Join-Path $stage 'source.txt'), $sourceStamp)

    # The zip unpacks to ElectionAtlas\. Sorted entries and a fixed timestamp make it reproducible.
    Write-Step "Package $zipName"
    Add-Type -AssemblyName System.IO.Compression
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    $entries = [string[]](Get-ChildItem -LiteralPath $content -Recurse -File | ForEach-Object { $_.FullName.Substring($content.Length + 1).Replace('\', '/') })
    [Array]::Sort($entries, [StringComparer]::Ordinal)
    $stream = [IO.File]::Open($zip, [IO.FileMode]::CreateNew)
    try {
        $archive = New-Object IO.Compression.ZipArchive($stream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($entryName in $entries) {
                $entry = $archive.CreateEntry("ElectionAtlas/$entryName", [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = New-Object DateTimeOffset(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $out = $entry.Open()
                try {
                    $in = [IO.File]::OpenRead((Join-Path $content $entryName))
                    try { $in.CopyTo($out) } finally { $in.Dispose() }
                } finally { $out.Dispose() }
            }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
    [IO.File]::WriteAllText("$zip.sha256", "$(Get-Sha256 $zip) *$zipName`n")
}
$zipHash = Get-Sha256 $zip

if ($Publish) {
    Write-Step 'Upload to Paradox Mods'
    Write-Host "   Listing    $modId (new version)"
    Write-Host "   Version    $releaseVersion"
    Write-Host "   ChangeLog  $changeLog"
    Write-Host "   Content    $content"
    Get-ChildItem -LiteralPath $content -File | ForEach-Object { Write-Note ("{0,-36} {1,10:N0} bytes" -f $_.Name, $_.Length) }
    Write-Host "   Zip SHA-256 $zipHash"
    $publisherArgs = @()
    if ($DryRun) {
        $fake = Join-Path $stage 'dryrun-modpublisher.cmd'
        [IO.File]::WriteAllText($fake, "@echo [dry run] ModPublisher %*`r`n")
        $publisherArgs = @("-p:ModPublisherPath=$fake")
        Write-Host '   [dry run] Not asking: a stand-in publisher prints the command line instead of uploading.' -ForegroundColor Yellow
        $confirmed = $true
    } else {
        $answer = Read-Host "Upload Election Atlas $releaseVersion to Paradox Mods under your Paradox account? Type $releaseVersion to upload; anything else stops"
        $confirmed = ($answer.Trim() -eq $releaseVersion)
    }
    if (-not $confirmed) {
        Write-Host "Not uploaded. The candidate stays in $stage; run with -Publish again when you're ready." -ForegroundColor Yellow
        return
    }
    $attempt = Join-Path $stage 'publish-attempt.log'
    Invoke-Native 'Upload' { dotnet msbuild $project -t:PublishStagedRelease -p:Configuration=Release -p:PublishProfile=PublishNewVersion -nologo -v:m "-flp:LogFile=$attempt;Verbosity=normal" @stageProps @publisherArgs }
    Move-Item -LiteralPath $attempt -Destination (Join-Path $stage 'publish.log') -Force
    if ($DryRun) { Write-Host "   [dry run] Nothing was uploaded. Log: $stage\publish.log" -ForegroundColor Yellow }
    else { Write-Host "Uploaded. Receipt: $stage\publish.log" -ForegroundColor Green }
}

if ($Tag) {
    Write-Step "Commit and tag v$releaseVersion"
    $bumped = @(Invoke-Git status --porcelain -- $configRel) | Where-Object { $_ }
    if ($DryRun) {
        if ($bumped) { Write-Host "   [dry run] would run: git commit -m 'Release $releaseVersion' -- $configRel" -ForegroundColor Yellow }
        Write-Host "   [dry run] would run: git tag -a v$releaseVersion -m 'Election Atlas $releaseVersion', then ask before pushing" -ForegroundColor Yellow
    } else {
        if ($bumped) { Invoke-Git commit -q -m "Release $releaseVersion" -- $configRel | Out-Null }
        Invoke-Git tag -a "v$releaseVersion" -m "Election Atlas $releaseVersion" | Out-Null
        Write-Host "   Tagged v$releaseVersion at $((Invoke-Git rev-parse --short HEAD))." -ForegroundColor Green
        $answer = Read-Host "Push main and v$releaseVersion to origin now? [y/N]"
        if ($answer.Trim() -match '^(y|yes)$') { Invoke-Git push -q origin main "v$releaseVersion" | Out-Null; Write-Host '   Pushed.' -ForegroundColor Green }
        else { Write-Note "Push later with: git push origin main v$releaseVersion" }
    }
}

Write-Step "Election Atlas $releaseVersion$(if ($DryRun) { ' (dry run)' })"
Write-Host "   Zip      $zip"
Write-Host "   SHA-256  $zipHash"
Write-Host "   Staged   $content"
Write-Note ("Took {0:mm\:ss}." -f $clock.Elapsed)
if (-not $Publish -and -not $DryRun) {
    Write-Host "Next: test this candidate in game, then run .\tools\release.ps1 -Publish -Tag to upload it as is."
}
