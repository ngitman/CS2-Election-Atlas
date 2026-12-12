<#
.SYNOPSIS
  One-command dev loop: build and deploy Election Atlas, then start Cities: Skylines II straight into the last save.
  With the game running, -Hot rebuilds the systems and UI bindings (ElectionAtlas.Hot) and the game swaps them in.

.DESCRIPTION
  A Debug build puts the core (ElectionAtlas.dll and the UI) in Mods\ElectionAtlas and the hot module
  (ElectionAtlas.Hot.dll) in the hot reloader's folder: %LOCALAPPDATA%\cs2dev\hot, or CS2_HOTRELOAD_DIR. The
  HotReloadLoader mod (github.com/ngitman/cs2-hot-loader) loads it from there. Without that mod installed, or with
  -NoHotReload, both go in Mods\ElectionAtlas, as players get them, and -Hot isn't available.

  Needs a restart (a full build) instead of -Hot: ElectionAtlas\ (settings, texts, saving, the census readers,
  ElectionSession) and ElectionAtlas.Model\. For the TypeScript UI use -Watch.

.EXAMPLE
  .\tools\dev.ps1                # build + deploy + launch (fails if the game is running)
  .\tools\dev.ps1 -Hot           # rebuild ElectionAtlas.Hot into the running game
  .\tools\dev.ps1 -NoHotReload   # build + deploy + launch without the hot reloader
  .\tools\dev.ps1 -Restart       # close the running game first
  .\tools\dev.ps1 -NoLaunch      # build + deploy only
  .\tools\dev.ps1 -NoBuild       # just launch
  .\tools\dev.ps1 -Flags '-noSplash'   # pass arguments through Steam (it asks you to allow them)
  # Usual flags go in Steam's launch options: -noSplash -developerMode --uiDeveloperMode
#>
param(
    [switch]$Restart,
    [switch]$NoBuild,
    [switch]$NoLaunch,
    [switch]$SkipUI,
    [switch]$Hot,
    [switch]$NoHotReload,
    # Launch options belong in Steam (Library > Cities: Skylines II > Properties > Launch Options):
    #   -noSplash -developerMode --uiDeveloperMode
    # --uiDeveloperMode hot-reloads the UI and opens the UI debugger on http://localhost:9444; pair it with
    # `npm run dev` in ElectionAtlas\UI (or -Watch). -Flags passes extra arguments through Steam instead,
    # which makes Steam ask you to allow them.
    [string]$Flags = '',
    # Start the UI watcher (npm run dev) in a new window, so UI edits reach the running game.
    [switch]$Watch
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$steamAppId = 949230
$modsPath = [Environment]::GetEnvironmentVariable('CSII_LOCALMODSPATH', 'User')
$deploy = if ($modsPath) { Join-Path $modsPath 'ElectionAtlas' } else { $null }
$hotDir = if ($env:CS2_HOTRELOAD_DIR) { $env:CS2_HOTRELOAD_DIR } else { Join-Path $env:LOCALAPPDATA 'cs2dev\hot' }

$hasLoader = $modsPath -and (Test-Path -LiteralPath (Join-Path $modsPath 'HotReloadLoader\HotReload.Loader.dll'))
$installLoader = 'Install it with the game closed (see the README of github.com/ngitman/cs2-hot-loader).'

if ($Hot) {
    if ($Restart -or $NoBuild -or $NoHotReload -or $SkipUI -or $Watch -or $Flags) { throw '-Hot only rebuilds the hot module; it takes no other switch.' }
    if (-not $modsPath) { throw "The modding toolchain isn't set up (CSII_LOCALMODSPATH). Run tools\doctor.ps1." }
    if (-not $hasLoader) { throw "The hot reloader isn't installed in $modsPath\HotReloadLoader. $installLoader" }
    $core = Join-Path $deploy 'ElectionAtlas.dll'
    if (-not (Test-Path -LiteralPath $core)) { throw "No Election Atlas in $deploy. Run .\tools\dev.ps1 once first, with the game closed." }
    # The module is compiled against the core as last built; the running game has the core as last deployed.
    $coreBuilt = (Get-Item -LiteralPath $core).LastWriteTimeUtc
    $newer = @(Get-ChildItem -LiteralPath (Join-Path $repo 'ElectionAtlas'), (Join-Path $repo 'ElectionAtlas.Model') -Recurse -Filter *.cs |
        Where-Object { $_.FullName -notmatch '\\(obj|bin|node_modules)\\' -and $_.LastWriteTimeUtc -gt $coreBuilt })
    if ($newer) {
        Write-Host "These changed since the core was deployed and need a restart (tools\dev.ps1 -Restart); they aren't in this reload:" -ForegroundColor Yellow
        $newer | ForEach-Object { Write-Host "  $($_.FullName.Substring($repo.Length + 1))" -ForegroundColor Yellow }
    }
    $built = Join-Path $repo 'ElectionAtlas\bin\Debug\net48\ElectionAtlas.dll'
    if (-not (Test-Path -LiteralPath $built)) { throw "The core hasn't been built here. Run .\tools\dev.ps1 once first, with the game closed." }
    if ((Get-FileHash -LiteralPath $built).Hash -ne (Get-FileHash -LiteralPath $core).Hash) {
        Write-Host "The core in $deploy isn't the Debug build in this folder (a Release build, or built elsewhere). If the reload fails, run tools\dev.ps1 -Restart." -ForegroundColor Yellow
    }
    & dotnet build (Join-Path $repo 'ElectionAtlas.Hot\ElectionAtlas.Hot.csproj') -c Debug -p:HotReload=true -p:BuildProjectReferences=false -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Build failed; the running game keeps its current version.' }
    Write-Host "Built ElectionAtlas.Hot.dll into $hotDir" -ForegroundColor Green
    if (Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue) { Write-Host 'The game picks it up in about a second; see Logs\HotReload.log.' -ForegroundColor DarkGray }
    else { Write-Host "The game isn't running; it loads this build when it starts." -ForegroundColor DarkGray }
    return
}

$game = Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue
if ($game) {
    if (-not $Restart) {
        throw "Cities: Skylines II is running and holds the mod's files. Close it, or run with -Restart."
    }
    Write-Host "Closing Cities: Skylines II..." -ForegroundColor Yellow
    $game | Stop-Process
    $game | Wait-Process -Timeout 60 -ErrorAction SilentlyContinue
}

if (-not $NoBuild) {
    # Prints only problems: missing tools or toolchain, or a Paradox Mods subscription that would load as a second copy.
    & (Join-Path $PSScriptRoot 'doctor.ps1') -For Test, Build, Deploy
    if ($LASTEXITCODE -ne 0) { throw "This PC is missing something the build needs (the FIX lines above)." }
    $useHot = $hasLoader -and -not $NoHotReload
    if (-not $hasLoader -and -not $NoHotReload) {
        Write-Host "The hot reloader isn't installed, so this build can't be reloaded while the game runs. $installLoader" -ForegroundColor Yellow
    }
    Write-Host "Building and deploying (Debug, with developer tools)..." -ForegroundColor Cyan
    $buildArgs = @('build', (Join-Path $repo 'ElectionAtlas.sln'), '-c', 'Debug', '-nologo', '-v', 'q')
    if ($SkipUI) { $buildArgs += '-p:SkipUI=true' }
    $buildArgs += "-p:HotReload=$(if ($useHot) { 'true' } else { 'false' })"
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
    if (-not $useHot) {
        # A module left in the hot folder would be a second copy; the loader refuses it with an error in the game.
        'dll', 'pdb' | ForEach-Object { Join-Path $hotDir "ElectionAtlas.Hot.$_" } | Where-Object { Test-Path -LiteralPath $_ } | Remove-Item
        Write-Host "Deployed to $deploy (no hot reload)" -ForegroundColor Green
    } else {
        Write-Host "Deployed the core to $deploy and the hot module to $hotDir" -ForegroundColor Green
    }
}

if ($Watch) {
    Write-Host "Starting the UI watcher (npm run dev)..." -ForegroundColor Cyan
    Start-Process powershell -ArgumentList '-NoExit', '-Command', "Set-Location '$(Join-Path $repo 'ElectionAtlas\UI')'; npm run dev"
}

if (-not $NoLaunch) {
    # Always go through Steam. Starting Cities2.exe directly fails with "A platform service integration
    # failed to initialize", the game never gets past GameManager.Initialize, and the Paradox Launcher opens.
    if ($Flags) {
        Write-Host "Launching through Steam with: $Flags (Steam asks you to allow the arguments)" -ForegroundColor Cyan
        Start-Process "steam://run/$steamAppId//$Flags/"
    } else {
        Write-Host "Launching through Steam with the game's Steam launch options" -ForegroundColor Cyan
        Start-Process "steam://rungameid/$steamAppId"
    }
    if ($hasLoader -and -not $NoHotReload) { Write-Host "Change ElectionAtlas.Hot and run .\tools\dev.ps1 -Hot to reload it without a restart." -ForegroundColor DarkGray }
    Write-Host "UI debugger (needs --uiDeveloperMode in the launch options): http://localhost:9444" -ForegroundColor DarkGray
}
