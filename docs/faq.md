[← Back to the README](../README.md)

# FAQ

## Does it change my city?

No. It reads the city and keeps its own records. Elections have no effect on policies, budgets, services or citizens.

## Can I remove it? Will my saves still load?

Yes. A save written with the mod loads without it: the game skips the election data, and the game log records one `Not serializable type: ElectionAtlas.Systems.ElectionStoreSystem` line. A city saved while the mod was removed has no election history when you install the mod again. To keep saves free of election data altogether, turn off **Save election data in the city**.

## How does it perform on big cities?

The census is spread across worker threads over the last quarter of each month, and the model runs on voter groups, not citizens. Between census reads the mod does almost nothing. It has been tested on a city of about 470,000 residents. If you notice a stutter at month boundaries, please [report it](../CONTRIBUTING.md#reporting-a-bug) with your city's size.

## Which game version does it support?

Game version 1.7. The map overlay copies part of the game's own district rendering; if a game update changes it, the overlay turns itself off and logs `District map colors are off`, while results and the rest of the panel keep working.

## Why do districts vote the way they do?

Each district's result comes from its residents' age, education, wealth and job, and (unless turned off) from how dense its housing is and how many people live around it. In the default weights, wealthier residents lean right on the economy; highly educated residents, office workers and students lean progressive; seniors and industrial workers lean traditional; dense urban neighbourhoods lean left. The governing party gains or loses with residents' happiness, its own recent decisions and the state of the City Hall. How far apart the parties sit matters too: with two parties close to the centre, most districts end up near 50/50.

## Is there multiplayer or other languages?

Cities: Skylines II is single-player. The mod is in English only for now.

## What are precincts?

Smaller voting areas within a drawn district. See [Precincts](guide.md#precincts) in the player guide.

## Why is almost every district 50/50?

Your parties are probably too close to the centre. Move them apart in the [party editor](guide.md#party-editor).
