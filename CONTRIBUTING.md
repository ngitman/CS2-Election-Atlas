# Contributing

Bug reports, ideas and pull requests are welcome.

## Reporting a bug

Check the [FAQ](docs/faq.md) first, then [open an issue](https://github.com/ngitman/CS2-Election-Atlas/issues). Please include:

- what you did and what you saw (a screenshot helps), and the election number if there is one
- your game version and mod version, and other mods you use
- `ElectionAtlas.Mod.log` (in the `Logs` folder) and `Player.log`, both under `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II`
- if possible, the save, or at least the city's population and number of districts

Issues are public, so remove anything private from logs and screenshots before you attach them.

## Suggesting a feature

[Open an issue](https://github.com/ngitman/CS2-Election-Atlas/issues) and describe what you'd like to see in your city, and why.

## Making a change

1. Set up your PC with the [development guide](docs/development.md). The election model and its tests don't need the game, so `ElectionAtlas.Model` is an easy place to start.
2. Make the change on a branch, and run `dotnet test ElectionAtlas.Model.Tests`.
3. If it touches the mod itself, try it in the game on a copy of a city.
4. Open a pull request that says what changed, why, and how you tested it. CI has to pass.

Please don't commit any of the game's own files.
