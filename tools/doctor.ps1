<#
.SYNOPSIS
  Checks that this PC has what Election Atlas needs, and says how to fix what's missing. Changes nothing.

.DESCRIPTION
  The tools winget can install come from .config\configuration.winget:
    winget configure .config\configuration.winget
  The rest is set up by hand: the modding toolchain (the game's Options > Modding), the Paradox login the publisher
  uses, and whether the game loads Election Atlas from your Paradox Mods subscription or from a local build.

  FIX lines must be fixed first; WARN lines don't stop anything. tools\dev.ps1 and tools\release.ps1 run the checks
  they need (with -For) and stop on a FIX line.

.PARAMETER For
  Only the checks for these jobs, printing only problems; exits with 1 when something must be fixed.
    Test     model tests, Lab, UI typecheck and bundle (what CI runs)
    Build    the mod itself, with the toolchain
    Deploy   a local build in the game's Mods folder (tools\dev.ps1)
    Publish  uploading to Paradox Mods
    Tag      the release commit, which goes public
  Without -For, every check is listed.

.EXAMPLE
  .\tools\doctor.ps1
  .\tools\doctor.ps1 -For Test, Build
#>
param(
    [ValidateSet('Test', 'Build', 'Deploy', 'Publish', 'Tag')]
    [string[]]$For
)

$ErrorActionPreference = 'Continue'
$repo = Split-Path $PSScriptRoot -Parent
$everything = -not $For
$setup = 'winget configure .config\configuration.winget'
$listingId = '168810'
$results = New-Object System.Collections.Generic.List[object]

function Add-Result([string]$status, [string]$text) { $results.Add([pscustomobject]@{ Status = $status; Text = $text }) }
function Test-Job([string[]]$jobs) { $everything -or @($jobs | Where-Object { $For -contains $_ }).Count -gt 0 }
function Get-UserEnv([string]$name) { [Environment]::GetEnvironmentVariable($name, 'User') }
function Test-Tool([string]$name) { [bool](Get-Command $name -ErrorAction SilentlyContinue) }
function Get-Version([string]$text) {
    $match = [regex]::Match("$text", '\d+(\.\d+){1,3}')
    if ($match.Success) { [version]$match.Value }
}

# ---- Installed by .config\configuration.winget
if (Test-Tool 'git') {
    $gitVersion = Get-Version (& git --version)
    if ($gitVersion -lt [version]'2.31') { Add-Result FIX "Git $gitVersion is older than 2.31, which tools\release.ps1 needs. Run: $setup" }
    else { Add-Result OK "Git $gitVersion" }
} else { Add-Result FIX "Git isn't installed. Run: $setup" }

if (Test-Job 'Test', 'Build') {
    if (Test-Tool 'dotnet') {
        $sdk = @(& dotnet --list-sdks) | Where-Object { $_ -match '^8\.' } | Select-Object -Last 1
        if ($sdk) { Add-Result OK ".NET SDK $(($sdk -split ' ')[0])" }
        else { Add-Result FIX "No .NET 8 SDK (the model tests and the Lab target net8.0). Run: $setup" }
    } else { Add-Result FIX ".NET isn't installed. Run: $setup" }

    $nodeWanted = [int](Get-Content -LiteralPath (Join-Path $repo 'ElectionAtlas\UI\.nvmrc') -TotalCount 1).Trim()
    if (Test-Tool 'node') {
        $nodeVersion = Get-Version (& node --version)
        if ($nodeVersion.Major -ne $nodeWanted) {
            Add-Result WARN "Node $nodeVersion; the project and CI use Node $nodeWanted (ElectionAtlas\UI\.nvmrc). Run: $setup"
        } else { Add-Result OK "Node $nodeVersion" }
    } else { Add-Result FIX "Node.js isn't installed. Run: $setup" }

    if (Test-Path -LiteralPath (Join-Path $repo 'ElectionAtlas\UI\node_modules\.package-lock.json')) { Add-Result OK 'UI dependencies installed' }
    else { Add-Result WARN 'UI dependencies aren''t installed. Run: npm ci (in ElectionAtlas\UI)' }
}

if ($everything) {
    if (Test-Tool 'gh') {
        & gh auth status *> $null
        if ($LASTEXITCODE -eq 0) { Add-Result OK 'GitHub CLI signed in' }
        else { Add-Result WARN 'GitHub CLI isn''t signed in. Run: gh auth login' }
    } else { Add-Result WARN "GitHub CLI isn't installed (only needed for pull requests). Run: $setup" }
}

# ---- Set up by the modding toolchain (the game's Options > Modding)
$toolchainFix = 'In the game: Options > Modding, then install (or reinstall) the toolchain.'
if (Test-Job 'Build', 'Deploy', 'Publish') {
    $toolPath = Get-UserEnv 'CSII_TOOLPATH'
    if ($toolPath -and (Test-Path -LiteralPath (Join-Path $toolPath 'Mod.props'))) { Add-Result OK 'Modding toolchain' }
    else { Add-Result FIX "The modding toolchain isn't installed. $toolchainFix" }

    $managed = Get-UserEnv 'CSII_MANAGEDPATH'
    if ($managed -and (Test-Path -LiteralPath (Join-Path $managed 'Game.dll'))) { Add-Result OK 'Game files for the build' }
    else { Add-Result FIX "The toolchain doesn't point at the game's files (CSII_MANAGEDPATH). $toolchainFix" }

    $userData = Get-UserEnv 'CSII_USERDATAPATH'
    if ($userData -and (Test-Path -LiteralPath $userData)) { Add-Result OK 'Game data folder' }
    else { Add-Result FIX "The toolchain doesn't point at the game's data folder (CSII_USERDATAPATH). $toolchainFix" }
}

if (Test-Job 'Publish') {
    $publisher = Get-UserEnv 'CSII_MODPUBLISHERPATH'
    if ($publisher -and (Test-Path -LiteralPath $publisher)) { Add-Result OK 'Mod publisher (it signs in with your Paradox account)' }
    else { Add-Result FIX "The toolchain's ModPublisher wasn't found (CSII_MODPUBLISHERPATH). $toolchainFix" }
}

# ---- Which copy the game loads: the Paradox Mods subscription or a local build in Mods\ElectionAtlas
if (Test-Job 'Deploy') {
    $modsPath = Get-UserEnv 'CSII_LOCALMODSPATH'
    $local = if ($modsPath) { Test-Path -LiteralPath (Join-Path $modsPath 'ElectionAtlas\ElectionAtlas.dll') } else { $false }
    $subscribed = $false
    $playsets = Join-Path "$(Get-UserEnv 'CSII_USERDATAPATH')" '.cache\Mods\playset_config.json'
    if (Test-Path -LiteralPath $playsets) {
        try {
            $config = Get-Content -LiteralPath $playsets -Raw | ConvertFrom-Json
            $active = $config.playsets | Where-Object { $_.id -eq $config.activePlaysetId }
            $subscribed = [bool]($active.mods | Where-Object { $_.sourceId -eq $listingId -and $_.isEnabled })
        } catch { Add-Result WARN "Couldn't read the game's playset ($playsets)." }
    }
    $turnOff = 'In the game: Paradox Mods > the active playset, switch Election Atlas off.'
    if (-not $modsPath) { Add-Result FIX "The toolchain doesn't point at the game's Mods folder (CSII_LOCALMODSPATH). $toolchainFix" }
    elseif ($subscribed -and $local) { Add-Result FIX "The game loads two copies: your Paradox Mods subscription and the local build in Mods\ElectionAtlas. $turnOff Or delete Mods\ElectionAtlas." }
    elseif ($subscribed -and -not $everything) { Add-Result FIX "Your Paradox Mods subscription is on, so a local build would load as a second copy. $turnOff" }
    elseif ($subscribed) { Add-Result OK 'The game loads Election Atlas from your Paradox Mods subscription' }
    elseif ($local) { Add-Result OK 'The game loads the local build in Mods\ElectionAtlas (the subscription is off)' }
    elseif ($everything) { Add-Result WARN 'The game loads no Election Atlas: the subscription is off and Mods\ElectionAtlas is empty' }
    else { Add-Result OK 'The Paradox Mods subscription is off' }
}

# ---- Hot reload (optional, tools\dev.ps1 -Hot)
if ($everything -and $modsPath -and (Test-Path -LiteralPath (Join-Path $modsPath 'HotReloadLoader\HotReload.Loader.dll'))) {
    if ($env:CIMWORKS_DIR -and (Test-Path -LiteralPath (Join-Path $env:CIMWORKS_DIR 'src\Cimworks\build\Cimworks.Hot.targets'))) { Add-Result OK 'Hot reload (Cimworks)' }
    else { Add-Result WARN "Cimworks' loader is installed, but CIMWORKS_DIR doesn't point at a checkout that reloads one-DLL mods, so tools\dev.ps1 -Hot won't work." }
    $hotDir = if ($env:CS2_HOTRELOAD_DIR) { $env:CS2_HOTRELOAD_DIR } else { Join-Path $env:LOCALAPPDATA 'cs2dev\hot' }
    $hotBuilds = @(Get-ChildItem -Path (Join-Path $hotDir 'ElectionAtlas*.dll') -ErrorAction SilentlyContinue)
    if ($hotBuilds) { Add-Result WARN "The game swaps in $(($hotBuilds | ForEach-Object { $_.Name }) -join ', ') from $hotDir at every start. Delete what you don't want there." }
}

# ---- Commits go public
if (Test-Job 'Tag') {
    $email = if (Test-Tool 'git') { & git -C $repo config user.email } else { '' }
    if ($email -match '@users\.noreply\.github\.com$') { Add-Result OK 'Git commits use your GitHub no-reply address' }
    else { Add-Result FIX "Git's user.email is '$email', and commits go public. In this repository, run: git config user.email <your GitHub no-reply address>" }
}

$colors = @{ OK = 'Green'; WARN = 'Yellow'; FIX = 'Red' }
$shown = if ($everything) { $results } else { @($results | Where-Object { $_.Status -ne 'OK' }) }
foreach ($result in $shown) { Write-Host ('  {0,-5} {1}' -f $result.Status, $result.Text) -ForegroundColor $colors[$result.Status] }
$mustFix = @($results | Where-Object { $_.Status -eq 'FIX' }).Count
if ($everything) {
    if ($mustFix) { Write-Host "`n$mustFix to fix (FIX). WARN lines don't stop a build." -ForegroundColor Red }
    else { Write-Host "`nReady to build, test and release." -ForegroundColor Green }
}
exit ([int]($mustFix -gt 0))
