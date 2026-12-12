[← Back to the README](../README.md)

# Development

## Set up your PC

You need Windows with Cities: Skylines II installed, and the modding toolchain from the game's **Options → Modding**.

```powershell
winget configure .config\configuration.winget   # Git, GitHub CLI, .NET 8 SDK, Node.js 24
.\tools\doctor.ps1                             # checks the rest; changes nothing
```

`doctor.ps1` looks at the modding toolchain, the publisher, and whether the game loads your Paradox Mods subscription or a local build. Switch the subscription off in your playset before you install a local build, or the game will load two copies.

## Build and run

| Command | What it does |
| --- | --- |
| `dotnet test ElectionAtlas.Model.Tests` | Runs the model tests. Doesn't need the game. |
| `.\tools\dev.ps1` | Makes a Debug build, installs it and starts the game through Steam. The game must be closed. |
| `.\tools\dev.ps1 -Hot` | Rebuilds `ElectionAtlas.Hot` into the running game. See [Hot reload](#hot-reload). |
| `.\tools\dev.ps1 -Watch` | Also starts the UI watcher, for changes to the TypeScript panel. |
| `.\tools\smoke.ps1 -Build` | Builds, starts the game on your last save and runs the automatic checks. Use a spare city. |
| `dotnet build ElectionAtlas.sln` | Builds and installs the mod without starting the game. |

## Hot reload

This is optional. With [cs2-hot-loader](https://github.com/ngitman/cs2-hot-loader) installed, `tools\dev.ps1 -Hot` rebuilds `ElectionAtlas.Hot` and the running game swaps it in. Changes to `ElectionAtlas` or `ElectionAtlas.Model` still need a restart. Without the loader, Debug builds work as usual, and players never need it.

## Source layout

```
ElectionAtlas/                 the mod's core (.NET Framework 4.8, references the game)
  Mod.cs, Setting.cs, LocaleEN.cs   entry point, options, English strings
  Systems/                     the Burst census readers, saving, and the open city's election state
  UI/                          TypeScript/React panel, built with webpack
ElectionAtlas.Hot/             the mod's systems: calendar, panel bindings, map overlay (reloadable in game)
ElectionAtlas.Model/           the election model (.NET Standard 2.0, no game references)
ElectionAtlas.Model.Tests/     xUnit tests for the model, including replays of exported cities
ElectionAtlas.Lab/             console tool that runs the model on exported cities without the game
```

Code in the `Dev/` and `Diagnostics/` folders is compiled only into Debug builds.

## Where things live

| Concept | Code |
| --- | --- |
| Census (Burst household read) | `ElectionAtlas/Systems/VoterReader.cs`, scheduled by `ElectionAtlas.Hot/Systems/ElectionSystem.cs` |
| Voter groups | `ElectionAtlas.Model/GroupKey.cs`, `GroupTable.cs`, `VoterGroup.cs` |
| Lean, vote and turnout | `LeanModel.cs`, `VoteModel.cs`, `TurnoutModel.cs`, `ModelConfig.cs` |
| Elections and polls | `ElectionModel.cs`, results frozen in `ElectionSnapshot.cs`, kept in `ElectionLedger.cs` |
| City Hall and government state | `GovernmentGate.cs`, `GovernmentCondition.cs`, `ElectionAtlas.Hot/Systems/CityHallSystem.cs` |
| Election Day | `ElectionDay.cs`, `ElectionNight.cs`, `ElectionNightPlayback.cs`; UI in `ElectionsUISystem.Replay.cs` |
| Saving and the open city's state | `ElectionAtlas/Systems/ElectionStoreSystem.cs`, `ElectionSession.cs` |
| Map overlay | `ElectionAtlas.Hot/Systems/ElectionMapSystem.cs` |
| Precinct planning and returns | `ElectionAtlas.Model/Precincts/` |

## Continuous integration

Every pull request and every push to `main` runs the model tests, builds the Lab, and typechecks and bundles the UI ([`ci.yml`](../.github/workflows/ci.yml)). The mod itself isn't built there: it compiles against the game's own files, which never leave your machine.

## Releases

Releases are built locally with `tools\release.ps1`:

| Switch | What it does |
| --- | --- |
| *(none)* | Checks everything and stages the Release build in `dist\paradox-<version>`, outside the game's Mods folder. Also writes `dist\ElectionAtlas-<version>.zip` and its SHA-256. |
| `-Version 1.0.5` | Sets the version and drafts the changelog from the pull requests merged since the last release. |
| `-Publish` | Uploads the staged build to Paradox Mods after you type the version to confirm. |
| `-Tag` | Commits and tags the release. |
| `-DryRun` | Runs it all without changing or uploading anything. |
