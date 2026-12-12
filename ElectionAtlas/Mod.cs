using ElectionAtlas.Systems;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;

namespace ElectionAtlas
{
    public sealed class Mod : IMod
    {
        public const string Id = "ElectionAtlas";

        public static readonly ILog Log = LogManager.GetLogger($"{Id}.{nameof(Mod)}").SetShowsErrorsInUI(false);

        public static Setting Settings { get; private set; }

        /// <summary>
        /// A routine progress line for Debug builds only. Release builds drop the call, its message formatting included,
        /// so they log only load and save summaries, elections, government changes, warnings and errors.
        /// </summary>
        [System.Diagnostics.Conditional("DEV_TOOLS")]
        public static void DevLog(string message) => Log.Info(message);

        // The systems, UI and dev tools are in ElectionAtlas.Hot.dll, a second mod assembly with its own IMod. In Release
        // the game loads both from Mods\ElectionAtlas, one after the other in no fixed order (ModManager.InitializeMods
        // walks its mods in asset database order). In development the hot reloader loads the hot module, always after
        // this one, and again on every rebuild. Either way it registers its systems through WhenLoaded.
        private static UpdateSystem s_UpdateSystem;
        private static readonly System.Collections.Generic.List<System.Action<UpdateSystem>> s_WhenLoaded =
            new System.Collections.Generic.List<System.Action<UpdateSystem>>();

        /// <summary>
        /// Runs <paramref name="register"/> once this mod has loaded (its settings are read and its saved system is
        /// registered): at once if it has, or right after its OnLoad if not. Exceptions reach the caller when it runs
        /// at once, which is what the hot reloader's rollback needs.
        /// </summary>
        public static void WhenLoaded(System.Action<UpdateSystem> register)
        {
            if (register == null) throw new System.ArgumentNullException(nameof(register));
            if (s_UpdateSystem != null) register(s_UpdateSystem);
            else s_WhenLoaded.Add(register);
        }

        private static void RunWhenLoaded()
        {
            var waiting = s_WhenLoaded.ToArray();
            s_WhenLoaded.Clear();
            foreach (var register in waiting)
            {
                try { register(s_UpdateSystem); }
                catch (System.Exception e) { Log.Error(e, $"{register.Method.DeclaringType?.Assembly.GetName().Name} couldn't register its systems"); }
            }
        }

        public void OnLoad(UpdateSystem updateSystem)
        {
            DevLog($"{Id} loading");

            if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
                Log.Info($"Mod asset at {asset.path}");

            Settings = new Setting(this);
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));
            AssetDatabase.global.LoadSettings(Id, Settings, new Setting(this));

            // Always registered; the "Save election data" setting decides at save time whether the data is written.
            // It owns the city's ElectionSession, which the hot module's ElectionSystem runs the calendar on.
            updateSystem.UpdateAt<ElectionStoreSystem>(SystemUpdatePhase.GameSimulation);

#if DEV_TOOLS
            // Developer tools: never in Release builds (DEV_TOOLS is off there, and publishing refuses a build with it).
            Log.Info("Developer tools are compiled in (DEV_TOOLS)");
            if (Settings.SaveProbe)
            {
                updateSystem.UpdateAt<Diagnostics.SpikeSaveProbeSystem>(SystemUpdatePhase.GameSimulation);
                Log.Info("Save probe (spike 3) enabled");
            }
#endif

            s_UpdateSystem = updateSystem;
            RunWhenLoaded();
            Log.Info($"{Id} loaded");
        }

        public void OnDispose()
        {
            DevLog($"{Id} disposing");
            s_UpdateSystem = null;
            s_WhenLoaded.Clear();
            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }
    }
}
