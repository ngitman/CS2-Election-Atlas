using ElectionAtlas.Systems;
using Game;
using Game.Modding;

namespace ElectionAtlas
{
    /// <summary>
    /// The hot module's entry point. In Release the game loads it from Mods\ElectionAtlas like any mod; in development
    /// the hot reloader loads it from its hot folder and loads it again on every rebuild, after tearing down the
    /// previous build's systems (each reload is a new assembly, ElectionAtlas.Hot.hotN, so statics here start fresh).
    /// Registration waits for the core (<see cref="Mod.WhenLoaded"/>): the game doesn't order the two mods.
    /// </summary>
    public sealed class HotMod : IMod
    {
        public void OnLoad(UpdateSystem updateSystem)
        {
            Mod.DevLog($"{typeof(HotMod).Assembly.GetName().Name} loading");
            Mod.WhenLoaded(Register);
        }

        private static void Register(UpdateSystem updateSystem)
        {
            // The City Hall gate runs in the UI phase so it reacts while paused; it only counts chunks every
            // 32 frames. The election calendar runs with the simulation (no month ticks while paused).
            updateSystem.UpdateAt<CityHallSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<ElectionSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<ElectionsUISystem>(SystemUpdatePhase.UIUpdate);
            // "Election" section in the game's own info panel when a district is selected in the city, and "Precinct"
            // when anything is selected while the map shows precincts.
            updateSystem.UpdateAt<DistrictElectionSection>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<PrecinctElectionSection>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<PrecinctPickSystem, Game.UI.InGame.SelectedInfoUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAfter<KeepCameraSystem, Game.UI.InGame.SelectedInfoUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<ElectionMapSystem>(SystemUpdatePhase.UIUpdate);

#if DEV_TOOLS
            updateSystem.UpdateAt<Dev.DevCommandsSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<Diagnostics.SpikeLoggerSystem>(SystemUpdatePhase.GameSimulation);
#endif

            Mod.Log.Info($"{typeof(HotMod).Assembly.GetName().Name} loaded");
        }

        public void OnDispose()
        {
            Mod.DevLog($"{typeof(HotMod).Assembly.GetName().Name} disposing");
        }
    }
}
