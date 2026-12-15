<#
.SYNOPSIS
  One-command dev loop: build and deploy Election Atlas, then start Cities: Skylines II straight into the last save.
  With the game running, -Hot rebuilds ElectionAtlas.dll and the game swaps it in.

.DESCRIPTION
  -Hot is optional and needs Cimworks (github.com/ngitman/cimworks): its HotReloadLoader in the game's Mods folder, and
  CIMWORKS_DIR set to your checkout of it. The build goes only to the folder the loader watches (%LOCALAPPDATA%\cs2dev\hot,
  or CS2_HOTRELOAD_DIR), and the game compares it with the copy it loaded from Mods. The loader says in the game when a
  change needs a restart (settings, for example). Two it can't see, so this script warns about them: ElectionAtlas.Model
  and the texts in LocaleEN.cs. For the TypeScript UI use -Watch.

  Every other build goes to Mods and removes the hot build, which would otherwise replace it at the next start.

.EXAMPLE
  .\tools\dev.ps1                # build + deploy + launch (fails if the game is running)
  .\tools\dev.ps1 -Hot           # rebuild the C# code into the running game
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
$hotDir = if ($env:CS2_HOTRELOAD_DIR) { $env:CS2_HOTRELOAD_DIR } else { Join-Path $env:LOCALAPPDATA 'cs2dev\hot' }

if ($Hot) {
    if ($Restart -or $NoBuild -or $NoLaunch -or $SkipUI -or $Watch -or $Flags) { throw '-Hot only rebuilds the C# code; it takes no other switch.' }
    if (-not $modsPath) { throw "The modding toolchain isn't set up (CSII_LOCALMODSPATH). Run tools\doctor.ps1." }
    $deploy = Join-Path $modsPath 'ElectionAtlas'
    if (-not (Test-Path -LiteralPath (Join-Path $modsPath 'HotReloadLoader\HotReload.Loader.dll'))) {
        throw "Cimworks' loader isn't in $modsPath\HotReloadLoader. Install it with the game closed (see the README of github.com/ngitman/cimworks)."
    }
    if (-not (Test-Path -LiteralPath (Join-Path $deploy 'ElectionAtlas.dll'))) { throw "No Election Atlas in $deploy. Run .\tools\dev.ps1 once first, with the game closed." }
    if (-not $env:CIMWORKS_DIR) { throw 'Set CIMWORKS_DIR to your checkout of github.com/ngitman/cimworks.' }
    # MSBuild ignores a missing file here without a word, and would then deploy to Mods as usual.
    $targets = Join-Path $env:CIMWORKS_DIR 'src\Cimworks\build\Cimworks.Hot.targets'
    if (-not (Test-Path -LiteralPath $targets)) { throw "$targets doesn't exist. Update that checkout to the Cimworks that reloads one-DLL mods (its main branch)." }

    $unseen = @(
        @{ Source = 'ElectionAtlas.Model'; Deployed = 'ElectionAtlas.Model.dll' }
        @{ Source = 'ElectionAtlas\LocaleEN.cs'; Deployed = 'ElectionAtlas.dll' }
    ) | ForEach-Object {
        $loaded = (Get-Item -LiteralPath (Join-Path $deploy $_.Deployed)).LastWriteTimeUtc
        Get-ChildItem -Path (Join-Path $repo $_.Source) -Recurse -Filter *.cs |
            Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' -and $_.LastWriteTimeUtc -gt $loaded }
    }
    if ($unseen) {
        Write-Host "These changed since the mod was deployed and need a restart (tools\dev.ps1 -Restart); the reload can't bring them in:" -ForegroundColor Yellow
        $unseen | ForEach-Object { Write-Host "  $($_.FullName.Substring($repo.Length + 1))" -ForegroundColor Yellow }
    }

    & dotnet build (Join-Path $repo 'ElectionAtlas\ElectionAtlas.csproj') -c Debug -nologo -v q "-p:CustomAfterMicrosoftCommonTargets=$targets" "-p:HotDir=$hotDir"
    if ($LASTEXITCODE -ne 0) { throw 'Build failed; the running game keeps its current version.' }
    Write-Host "Built ElectionAtlas.dll into $hotDir" -ForegroundColor Green
    if (Get-Process -Name 'Cities2' -ErrorAction SilentlyContinue) { Write-Host 'The game swaps it in after about two seconds; see Logs\HotReload.log.' -ForegroundColor DarkGray }
    else { Write-Host "The game isn't running; it swaps this build in when it starts." -ForegroundColor DarkGray }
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
    Write-Host "Building and deploying (Debug, with developer tools)..." -ForegroundColor Cyan
    $buildArgs = @('build', (Join-Path $repo 'ElectionAtlas.sln'), '-c', 'Debug', '-nologo', '-v', 'q')
    if ($SkipUI) { $buildArgs += '-p:SkipUI=true' }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
    Write-Host "Deployed to $(Join-Path $modsPath 'ElectionAtlas')" -ForegroundColor Green
    # The loader would swap an older hot build in over this one as soon as the game starts.
    'dll', 'pdb' | ForEach-Object { Join-Path $hotDir "ElectionAtlas.$_" } | Where-Object { Test-Path -LiteralPath $_ } | Remove-Item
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
    Write-Host "UI debugger (needs --uiDeveloperMode in the launch options): http://localhost:9444" -ForegroundColor DarkGray
}
