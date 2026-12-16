# Election Atlas

A Cities: Skylines II mod that holds city elections. Once your city has a City Hall, every district votes on a schedule you set. Turnout and vote choice come from the residents who live there. Results are shown as exact numbers and on a map of your city.

Version 1.0.4 for game version 1.7, published on Paradox Mods.

## What it does

- **City Hall elections.** Building a City Hall starts the city's government with a founding election. After that the city votes every 1, 2 or 4 in-game years. Each district reports its own result. Residents outside every drawn district count toward the city total but have no district seat.
- **Monthly polls.** Between elections, a poll each month shows voting intention among all voting-age residents and approval of the governing party, per district and citywide.
- **Election Day.** By default a scheduled election plays out on the city clock: polls open at 07:00 and close at 19:00, then districts report in waves until midnight. Party standings appear only once counting starts. You can skip to the count or the final result. Any past election can be replayed from History.
- **Live election button.** During Election Day a round button appears above the Chirper button, with a badge showing the polls or the count. Clicking it opens or closes the live count. Notices announce when the polls close and when the results are in.
- **Results map.** Districts and precincts are colored by the winning party and shaded by margin. Switch between the two layers after the results are posted. In archived replays, precincts reveal with their districts.
- **District info panel.** Selecting a district adds an Election section to the game's own info panel.
- **Parties per city.** Each city keeps its own party names, colors and political positions in its save. Every past election keeps the parties it was held with.
- **Where voters live.** Besides who residents are, the vote leans by where they live: dense neighbourhoods lean left, sprawling or remote ones lean right. You can turn this off.
- **City Hall matters.** If the City Hall is shut down or working poorly, the governing party loses approval and votes. Voters react unevenly: those torn between it and a rival switch, its loyal base mostly stays home instead, and its opponents turn out a little more. Its strongholds tend to hold, while swing districts move most. If the City Hall is lost, elections pause until you rebuild it (optional); past results are kept.
- **Government actions matter.** Budget cuts, tax and fee rises, and closed service buildings cost the governing party approval and votes; the reverse earns some back. Residents also hold it responsible for unemployment, lost services, rising rent, longer commutes and homelessness. Those who rely on a service, live near the building or pay the tax react most, and memories fade over a few months. A poll shows the reaction within moments of a decision. You can tone it down or turn it off.
- **Saved history.** Elections and polls are saved in the city save.

Elections don't change anything in the city: no policies, budgets or services are touched.

## How it works

- **Census.** In the last quarter of each in-game month, the mod reads households in small slices on Burst worker jobs, about 1,024 households per update. The main thread doesn't wait for it. The poll or election at the month boundary uses that census. Households that Big City Performance has put to sleep are counted too.
- **Voter groups.** Adult and senior residents are eligible, including adult students. They are counted into groups per district by age band (2), education (5), wealth band (4) and job sector (commercial, industrial, office, unemployed, retired, student). Each group also records its members' typical housing density (homes per lot cell) and regional population (residents within about 5 km). The model works on these groups, never on individual citizens, so its cost grows with the number of districts, not people.
- **Model.** Each group has a position on two axes, economy and society, from its traits. Vote choice depends on the distance to each party and a mild pull toward parties on the group's own side of the centre, plus a bonus or penalty for the governing party based on the game's happiness. Turnout per group follows a curve calibrated so the city's average lands on the chosen turnout preset. The government's recent decisions and the state of the city then add or take points of approval per group, which count in polls and elections alike. While the government is failing, its own voters turn out less and everyone else slightly more, so turnout can fall a few points below the preset.
- **Deterministic.** Results are expected values, not dice rolls: votes = voters × turnout × share, rounded once per district and party. The only randomness is a small citywide turnout shift drawn from a seed tied to the save and the election, so the same city and election always give the same result. Election Day replays are rebuilt from the saved result, so they don't run a new census.
- **Districts and outside residents.** Each drawn district is a seat. Residents outside every district form a separate bucket that counts toward the popular vote but never toward the seat count.
- **Saving.** The city's parties, elections, polls, government state and what voters remember of recent decisions are stored in the city save as a versioned block. Without the mod installed, the game skips that block and the city loads normally. Only the last 24 polls keep per-district detail.
- **Performance.** There's no per-frame work: the census runs in slices once a month (and once more when a service building closes or opens), budgets, taxes, fees and service buildings are compared with their last values every 256 simulation frames, and the map recolors only when a result or report changes. The mod reads game data only. It adds no components to citizens and doesn't modify game entities.

## Usage

Open the **Elections** panel with the button in the top-left toolbar.

### Panel tabs

| Tab | Shows |
| --- | --- |
| Districts | The selected election's result: who governs and why, then every district's winner, votes, margin, turnout and approval. Click a district for details. **View on map** and **Watch Election Day** start here. |
| History | Past elections. Open one to see its districts, or watch its Election Day again. |
| Polls | Monthly voting intention and approval of the government, and what moves approval most right now. |
| Parties | The party editor for this city. |

The strip at the top shows the governing party, the next election date, and warnings about the City Hall.

### Election Day

With **Election results** set to **Watch Election Day**, each new election opens as a replay: the clock, ballots cast and turnout while polls are open, then districts reporting with provisional standings. **Skip to count** and **Final result** jump ahead. **Show map** follows the count on the map. **Back to results** returns to the panel. To watch an older election, choose **Watch Election Day** in History or on the Districts tab.

### Map view

**View on map** collapses the panel into a small legend and colors each district by its winner, shaded by margin. Close the legend or choose **Back to results** to clear the overlay.

### Party editor

On the **Parties** tab you can rename parties, set their colors, and place them on the **Economy** (left to right) and **Society** (progressive to traditional) sliders. Add or remove parties (at least two), or start from the **Two parties** or **Four parties** preset. **Save lineup** applies to future polls and elections in this city; **Discard edits** drops the draft. **Use as default for new cities** sets the lineup that new cities and saves without their own lineup start with. Parties need some distance between them: two parties near the centre will split almost every district close to 50/50.

### Settings

In **Options → Election Atlas**:

| Setting | Options (default first) |
| --- | --- |
| **Schedule** | |
| Election cadence | Every year · Every 2 years · Every 4 years |
| Pause elections without a City Hall | On · Off |
| Election results | Watch Election Day · Show final results |
| Election Day pace | City clock · Faster (a few seconds per hour, whatever the city's speed) |
| Election notifications | On · Off. The live button and its notices. With Show final results, only the results notice appears. |
| Precinct maps | On · Off. Off skips precinct boundaries and results for new elections; ones already recorded stay. |
| **Rules** | |
| Who governs | Popular vote · Most districts (a tie goes to the popular vote) |
| Turnout preset | US general (~65%) · US municipal (~25%) · UK general (~67%) · Nordic (~80%) |
| Where voters live | Shapes the vote · Ignored (only age, education, wealth and job count) |
| Government actions affect approval | On · Off. Off: approval follows happiness and the City Hall only. |
| How strongly voters react | Normal · Mild (half) · Strong (half as much again) |
| **Saving** | |
| Save election data in the city | On · Off. Applies the next time you save. |

## FAQ

**Does it change my city?**
No. It reads the city and keeps its own records. Elections have no effect on policies, budgets, services or citizens.

**Can I remove it? Will my saves still load?**
Yes. A save written with the mod loads without it: the game skips the election data, and the game log records one `Not serializable type: ElectionAtlas.Systems.ElectionStoreSystem` line. A city saved while the mod was removed has no election history when you install the mod again. To keep saves free of election data altogether, turn off **Save election data in the city**.

**How does it perform on big cities?**
The census is spread across worker threads over the last quarter of each month, and the model runs on voter groups, not citizens. Between census reads the mod does almost nothing. It has been tested on a city of about 470,000 residents. If you notice a stutter at month boundaries, please report it with your city's size.

**Which game version does it support?**
Game version 1.7. The map overlay copies part of the game's own district rendering; if a game update changes it, the overlay turns itself off and logs `District map colors are off`, while results and the rest of the panel keep working.

**Why do districts vote the way they do?**
Each district's result comes from its residents' age, education, wealth and job, and (unless turned off) from how dense its housing is and how many people live around it. In the default weights, wealthier residents lean right on the economy; highly educated residents, office workers and students lean progressive; seniors and industrial workers lean traditional; dense urban neighbourhoods lean left. The governing party gains or loses with residents' happiness, its own recent decisions and the state of the City Hall. How far apart the parties sit matters too: with two parties close to the centre, most districts end up near 50/50.

**Is there multiplayer or other languages?**
Cities: Skylines II is single-player. The mod is in English only for now.

**What are precincts?**
Precincts are smaller voting areas within a drawn district. In the map legend, choose **Precincts** and click a precinct to see its votes, turnout and margin. Elections held with 1.0.1 or later save their precinct shapes and results. Precincts are drawn on the districts and roads as they stand just before each election. To skip precincts, turn off **Precinct maps** in Options.

## Known issues and reporting bugs

- Saves are designed to load without the mod. Keep a copy of any city you care about.
- With two parties close to the centre, results are close to 50/50 everywhere. Move the parties apart in the editor.

To report a bug, open an issue on [GitHub](https://github.com/ngitman/CS2-Election-Atlas/issues). Please include:

- what you did and what you saw (a screenshot helps), and the election number if there is one
- your game version and mod version, and other mods you use
- `ElectionAtlas.Mod.log` (in the `Logs` folder) and `Player.log`, both under `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II`
- if possible, the save, or at least the city's population and number of districts

## Source layout

```
ElectionAtlas/                 the mod (.NET Framework 4.8, references the game)
  Mod.cs, Setting.cs, LocaleEN.cs   entry point, options, English strings
  Systems/                     ECS systems: census, calendar, saving, panel bindings, map overlay
  UI/                          TypeScript/React panel, built with webpack
ElectionAtlas.Model/           the election model (.NET Standard 2.0, no game references)
ElectionAtlas.Model.Tests/     xUnit tests for the model, including replays of exported cities
ElectionAtlas.Lab/             console tool that runs the model on exported cities without the game
```

Where the main concepts live:

| Concept | Code |
| --- | --- |
| Census (Burst household read) | `ElectionAtlas/Systems/VoterReader.cs`, scheduled by `ElectionSystem.cs` |
| Voter groups | `ElectionAtlas.Model/GroupKey.cs`, `GroupTable.cs`, `VoterGroup.cs` |
| Lean, vote and turnout | `LeanModel.cs`, `VoteModel.cs`, `TurnoutModel.cs`, `ModelConfig.cs` |
| Elections and polls | `ElectionModel.cs`, results frozen in `ElectionSnapshot.cs`, kept in `ElectionLedger.cs` |
| Government actions and approval | `ElectionAtlas.Model/Approval/` (every weight is in `ApprovalWeights.cs`), noticed by `ElectionAtlas/Systems/GovernmentActionSystem.cs` |
| City Hall and government state | `GovernmentGate.cs`, `GovernmentCondition.cs`, `ElectionAtlas/Systems/CityHallSystem.cs` |
| Election Day | `ElectionDay.cs`, `ElectionNight.cs`, `ElectionNightPlayback.cs`; UI in `ElectionsUISystem.Replay.cs` |
| Saving | `ElectionAtlas/Systems/ElectionStoreSystem.cs` |
| Map overlay | `ElectionAtlas/Systems/ElectionMapSystem.cs` |
| Precinct planning and returns | `ElectionAtlas.Model/Precincts/` |

Code under `ElectionAtlas/Dev/` and `ElectionAtlas/Diagnostics/` is compiled only into Debug builds.

**Building from source:** install the modding toolchain from the game's **Options → Modding**, then run `dotnet build ElectionAtlas.sln`. The model tests (`dotnet test ElectionAtlas.Model.Tests`) don't need the game.

- **Setup on Windows:** `winget configure .config\configuration.winget` installs or updates Git, the GitHub CLI, the .NET 8 SDK and Node.js 24 (the version in `ElectionAtlas/UI/.nvmrc`, which CI uses too). `tools\doctor.ps1` checks the rest and changes nothing: the modding toolchain, the publisher, and whether the game loads your Paradox Mods subscription or a local build. `tools\dev.ps1` and `tools\release.ps1` run the checks they need and stop on anything that must be fixed.

- **CI:** every pull request and every push to `main` runs the model tests, builds the Lab, and typechecks and bundles the UI (`.github/workflows/ci.yml`). The mod itself isn't built there: it compiles against the game's own files, which never leave your machine.
- **Releases** are built locally with `tools\release.ps1`. `-Version 1.0.5` sets the version and drafts the changelog from the pull requests merged since the last release. A plain run checks everything and stages the Release build in `dist\paradox-<version>`, outside the game's Mods folder. It also writes `dist\ElectionAtlas-<version>.zip` and its SHA-256. `-Publish` uploads that build to Paradox Mods after you type the version to confirm, and `-Tag` commits and tags the release. `-DryRun` runs it all without changing or uploading anything.

## License

[GNU GPL version 3](LICENSE), with an additional permission under section 7: the mod may be linked with and distributed alongside Cities: Skylines II and its proprietary assemblies and libraries (including through Paradox Mods) without those becoming subject to the GPL. Versions up to 1.0.3 were released under the MIT License.

Cities: Skylines II and its assemblies belong to Colossal Order and Paradox Interactive; none of their files are in this repository.
