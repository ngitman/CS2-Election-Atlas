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
| `.\tools\dev.ps1 -Hot` | Rebuilds `ElectionAtlas.dll` into the running game. See [Hot reload](#hot-reload). |
| `.\tools\dev.ps1 -Watch` | Also starts the UI watcher, for changes to the TypeScript panel. |
| `.\tools\smoke.ps1 -Build` | Builds, starts the game on your last save and runs the automatic checks. Use a spare city. |
| `dotnet build ElectionAtlas.sln` | Builds and installs the mod without starting the game. |

## Hot reload

This is optional, and players never need it. With [Cimworks](https://github.com/ngitman/cimworks), `tools\dev.ps1 -Hot` rebuilds the mod's C# code and the running game swaps it in, with the city still open.

1. Install the Cimworks loader with the game closed, as its README describes.
2. Set the environment variable `CIMWORKS_DIR` to your Cimworks checkout.
3. Run `.\tools\dev.ps1`, load a city, change some code, and run `.\tools\dev.ps1 -Hot`.

`Logs\HotReload.log` in the game's user-data folder says what happened. If a new build fails to start, the previous one comes back. The next full build removes the hot one.

| Reloads | Needs a restart |
| --- | --- |
| All systems in `Systems/`, `Dev/` and `Diagnostics/`, including the one that saves, and the classes they use | `Setting.cs`, `LocaleEN.cs`, and `Mod.cs` apart from which systems it schedules |
| The C# side of the panel (bindings) | `ElectionAtlas.Model` |
| | `Dev/ShapeGuard.cs`, and a changed shape of an object sent to the panel |

A reloaded system is a new object, so its fields start empty. Put `[KeepOnReload]` ([`KeepOnReloadAttribute.cs`](../ElectionAtlas/KeepOnReloadAttribute.cs)) on a field or property that holds something the city or the player would miss, such as the election history or the running Election Day. Leave out what a system can work out again.

## Source layout

```
ElectionAtlas/                 the mod (.NET Framework 4.8, references the game)
  Mod.cs, Setting.cs, LocaleEN.cs   entry point, options, English strings
  Systems/                     city reading, calendar, saving, panel bindings, map overlay
  UI/                          TypeScript/React panel, built with webpack
ElectionAtlas.Model/           the election model (.NET Standard 2.0, no game references)
ElectionAtlas.Model.Tests/     xUnit tests for the model, including replays of exported cities
ElectionAtlas.Lab/             console tool that runs the model on exported cities without the game
```

Code in the `Dev/` and `Diagnostics/` folders is compiled only into Debug builds.

## Where things live

| Concept | Code |
| --- | --- |
| Census (Burst household read) | `ElectionAtlas/Systems/VoterReader.cs`, scheduled by `ElectionAtlas/Systems/ElectionSystem.cs` |
| Voter groups | `ElectionAtlas.Model/GroupKey.cs`, `GroupTable.cs`, `VoterGroup.cs` |
| Lean, vote and turnout | `LeanModel.cs`, `VoteModel.cs`, `TurnoutModel.cs`, `ModelConfig.cs` |
| Elections and polls | `ElectionModel.cs`, results frozen in `ElectionSnapshot.cs`, kept in `ElectionLedger.cs` |
| Government actions and approval | `ElectionAtlas.Model/Approval/` (every weight is in `ApprovalWeights.cs`), noticed by `ElectionAtlas/Systems/GovernmentActionSystem.cs` |
| City Hall and government state | `GovernmentGate.cs`, `GovernmentCondition.cs`, `ElectionAtlas/Systems/CityHallSystem.cs` |
| Election Day | `ElectionDay.cs`, `ElectionNight.cs`, `ElectionNightPlayback.cs`; UI in `ElectionsUISystem.Replay.cs` |
| The open city's election state | `ElectionAtlas/Systems/ElectionSystem.cs` |
| Saving | `ElectionAtlas/Systems/ElectionStoreSystem.cs` |
| Map overlay | `ElectionAtlas/Systems/ElectionMapSystem.cs` |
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
