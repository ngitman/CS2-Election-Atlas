<p align="center">
  <img src="docs/images/banner.svg" alt="Election Atlas: city elections for Cities: Skylines II" width="100%">
</p>

<p align="center">
  <a href="https://mods.paradoxplaza.com/mods/168810/Windows"><img src="https://img.shields.io/badge/Paradox_Mods-Subscribe-3355CC" alt="Subscribe on Paradox Mods"></a>
  <img src="https://img.shields.io/github/v/tag/ngitman/CS2-Election-Atlas?label=version&color=2E9E5B" alt="Latest version">
  <img src="https://img.shields.io/badge/game_version-1.7-E5A50A" alt="Game version 1.7">
  <a href="https://github.com/ngitman/CS2-Election-Atlas/actions/workflows/ci.yml"><img src="https://github.com/ngitman/CS2-Election-Atlas/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI status"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3_with_exception-CC3333" alt="License: GPLv3 with an exception"></a>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/guide.md">Player guide</a> ·
  <a href="docs/faq.md">FAQ</a> ·
  <a href="docs/how-it-works.md">How it works</a> ·
  <a href="docs/development.md">Development</a> ·
  <a href="CONTRIBUTING.md">Contributing</a>
</p>

**Election Atlas gives your Cities: Skylines II city its own elections.** Build a City Hall, and every district votes on a schedule you set. The results come from the people who actually live there: their age, education, wealth and job, and the kind of neighbourhood they call home.

## Highlights

- 🗳️ **Live Election Day.** Polls open at 07:00 and close at 19:00 on the city clock, then districts report in waves until midnight.
- 🗺️ **Results on your map.** See districts and precincts colored by winner and shaded by margin.
- 🏘️ **Voters with reasons.** Dense, suburban and remote areas lean differently, and so do the people in them.
- 📊 **Monthly polls.** Follow voting intention and approval of the government between elections.
- 🎨 **Your own parties.** Set names, colors and political positions for each city.
- 🏛️ **A City Hall that matters.** Let it fail, and the governing party pays for it at the ballot box.
- 📣 **Decisions that matter.** Cut a budget, raise a tax or close a clinic, and the people it hits remember.
- 🕰️ **Replayable history.** Past elections are saved with your city, and you can watch any of them again.

## Quick start

1. **Subscribe** to [Election Atlas on Paradox Mods](https://mods.paradoxplaza.com/mods/168810/Windows), or search for it under **Paradox Mods** in the game, and switch it on in your playset.
2. **Build a City Hall** and draw some **districts**.
3. **Open the Elections panel** with the button in the top-left toolbar, and set up your parties on the **Parties** tab.
4. **Let the city run.** The first election comes one in-game year after the City Hall goes up, with the default settings. Polls run every month until then.

The [player guide](docs/guide.md) covers the rest.

## Good to know

- **It doesn't change your city.** Elections never touch policies, budgets, services or citizens.
- **You can remove it.** Saves made with the mod are designed to load without it. Keep a copy of any city you care about.
- **It's built for big cities.** The model works on groups of voters instead of individual citizens, and has been tested on a city of about 470,000 residents.

## Documentation

| Page | What's in it |
| --- | --- |
| [Player guide](docs/guide.md) | The panel, Election Day, the map, precincts, polls and the party editor |
| [Settings](docs/settings.md) | Every option and its default |
| [FAQ](docs/faq.md) | Saves, performance, game versions and why districts vote the way they do |
| [How it works](docs/how-it-works.md) | The census, the voter model, turnout and saving |
| [Development](docs/development.md) | Setup, building, hot reload, source layout and releases |
| [Contributing](CONTRIBUTING.md) | Reporting bugs, suggesting features and sending changes |

## Build from source

You need the modding toolchain from the game's **Options → Modding**. Before you build, close the game and switch the Paradox Mods copy off in your playset, or the game will load both.

```powershell
git clone https://github.com/ngitman/CS2-Election-Atlas.git
cd CS2-Election-Atlas
dotnet test ElectionAtlas.Model.Tests   # the election model; doesn't need the game
dotnet build ElectionAtlas.sln          # builds the mod and installs it
```

The [development guide](docs/development.md) has the full setup.

## Found a bug?

[Open an issue](https://github.com/ngitman/CS2-Election-Atlas/issues) with what you did, what you saw and your logs. [Contributing](CONTRIBUTING.md#reporting-a-bug) lists what helps most.

## License

[GNU GPL version 3](LICENSE), with an additional permission under section 7: the mod may be linked with and distributed alongside Cities: Skylines II and its proprietary assemblies and libraries (including through Paradox Mods) without those becoming subject to the GPL. Versions up to 1.0.3 were released under the MIT License.

Cities: Skylines II and its assemblies belong to Colossal Order and Paradox Interactive; none of their files are in this repository.
