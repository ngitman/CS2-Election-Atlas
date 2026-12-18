[← Back to the README](../README.md)

# How it works

Elections are worked out from the residents who live in your city, and the same city and election always give the same result.

```mermaid
flowchart LR
  A["Households<br>in your city"] -->|monthly census| B["Voter groups<br>per district"]
  B --> C["Election model<br>choice and turnout"]
  C --> D["Polls and results"]
  D --> E["Panel"]
  D --> F["Map"]
  D --> G["City save"]
```

- **Census.** In the last quarter of each in-game month, the mod reads households in small slices on Burst worker jobs, about 1,024 households per update. The main thread doesn't wait for it. The poll or election at the month boundary uses that census. Households that Big City Performance has put to sleep are counted too.
- **Voter groups.** Adult and senior residents are eligible, including adult students. They are counted into groups per district by age band (2), education (5), wealth band (4) and job sector (commercial, industrial, office, unemployed, retired, student). Each group also records its members' typical housing density (homes per lot cell) and regional population (residents within about 5 km). The model works on these groups, never on individual citizens, so its cost grows with the number of districts, not people.
- **Model.** Each group has a position on two axes, economy and society, from its traits. Vote choice depends on the distance to each party and a mild pull toward parties on the group's own side of the centre, plus a bonus or penalty for the governing party based on the game's happiness. Turnout per group follows a curve calibrated so the city's average lands on the chosen turnout preset. The government's recent decisions and the state of the city then add or take points of approval per group, which count in polls and elections alike. While the government is failing, its own voters turn out less and everyone else slightly more, so turnout can fall a few points below the preset.
- **Deterministic.** Results are expected values, not dice rolls: votes = voters × turnout × share, rounded once per district and party. The only randomness is a small citywide turnout shift drawn from a seed tied to the save and the election, so the same city and election always give the same result. Election Day replays are rebuilt from the saved result, so they don't run a new census.
- **Districts and outside residents.** Each drawn district is a seat. Residents outside every district form a separate bucket that counts toward the popular vote but never toward the seat count.
- **Saving.** The city's parties, elections, polls, government state and what voters remember of recent decisions are stored in the city save as a versioned block. Without the mod installed, the game skips that block and the city loads normally. Only the last 24 polls keep per-district detail.
- **Performance.** There's no per-frame work: the census runs in slices once a month (and once more when a service building closes or opens), budgets, taxes, fees and service buildings are compared with their last values every 256 simulation frames, and the map recolors only when a result or report changes. The mod reads game data only. It adds no components to citizens and doesn't modify game entities.

To find this in the code, see [Where things live](development.md#where-things-live).
