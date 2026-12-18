#if DEV_TOOLS
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only. The flag file that asks for the autotest (tools/smoke.ps1 writes it):
    /// <c>ModsData/ElectionAtlas/dev/autotest.json</c>, for example
    /// <c>{"run":"20261205-2130","checks":["census","election"],"quit":true,"delaySeconds":5}</c>.
    /// No checks (or "all") runs every check. The file is deleted when a city load reads it, so it runs once.
    /// Read with a few patterns rather than a JSON library: the mod references none, and these four fields are all there is.
    /// </summary>
    internal sealed class AutoTestFlag
    {
        /// <summary>The checks, in the order they run.</summary>
        public static readonly string[] AllChecks =
            { "save", "census", "poll", "election", "approval", "replay", "live", "map", "precincts", "bindings" };

        private const float kDefaultDelaySeconds = 5f;

        private static readonly Regex s_Run = new Regex("\"run\"\\s*:\\s*\"([^\"\\\\]*)\"");
        private static readonly Regex s_Quit = new Regex("\"quit\"\\s*:\\s*(true|false)");
        private static readonly Regex s_Delay = new Regex("\"delaySeconds\"\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)");
        private static readonly Regex s_Checks = new Regex("\"checks\"\\s*:\\s*\\[([^\\]]*)\\]");
        private static readonly Regex s_String = new Regex("\"([^\"\\\\]*)\"");

        public string Run;
        public string[] Checks;
        public bool Quit;
        public float Delay = kDefaultDelaySeconds; // seconds after the city loads before the first check

        public static string FilePath =>
            Path.Combine(Application.persistentDataPath, "ModsData", Mod.Id, "dev", "autotest.json");

        public bool Wants(string check) =>
            Checks == null || Checks.Length == 0 ||
            Checks.Any(c => string.Equals(c, check, StringComparison.OrdinalIgnoreCase) || string.Equals(c, "all", StringComparison.OrdinalIgnoreCase));

        /// <summary>Unknown names in <see cref="Checks"/>, so a typo fails the run instead of silently testing less.</summary>
        public string[] UnknownChecks() => Checks == null
            ? Array.Empty<string>()
            : Checks.Where(c => !string.Equals(c, "all", StringComparison.OrdinalIgnoreCase) &&
                                !AllChecks.Contains(c, StringComparer.OrdinalIgnoreCase)).ToArray();

        /// <summary>Reads and deletes the flag file. Null when there is none (normal play); throws when it doesn't read.</summary>
        public static AutoTestFlag Take()
        {
            string path = FilePath;
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path).Trim();
            File.Delete(path); // consumed: the next city load plays normally
            return Parse(json);
        }

        public static AutoTestFlag Parse(string json)
        {
            if (!json.StartsWith("{", StringComparison.Ordinal) || !json.EndsWith("}", StringComparison.Ordinal))
                throw new InvalidDataException("the flag file isn't a JSON object");

            var flag = new AutoTestFlag();
            var run = s_Run.Match(json);
            flag.Run = run.Success && run.Groups[1].Value.Length > 0 ? run.Groups[1].Value : DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var quit = s_Quit.Match(json);
            flag.Quit = quit.Success && quit.Groups[1].Value == "true";
            var delay = s_Delay.Match(json);
            if (delay.Success) flag.Delay = float.Parse(delay.Groups[1].Value, CultureInfo.InvariantCulture);
            var checks = s_Checks.Match(json);
            if (checks.Success)
                flag.Checks = s_String.Matches(checks.Groups[1].Value).Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
            return flag;
        }
    }
}
#endif
