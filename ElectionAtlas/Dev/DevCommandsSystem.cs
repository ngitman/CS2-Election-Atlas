#if DEV_TOOLS
using System;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using ElectionAtlas.Diagnostics;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using ElectionAtlas.Systems;
using Game;
using Game.Simulation;
using Game.UI;
using UnityEngine;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only (DEV_TOOLS). Commands behind the Developer section of the Elections panel, so most
    /// testing needs no relaunch. Elections and polls go through the real ElectionSystem (same archive, same
    /// schedule); the time controls move the mod's idea of "now" forward so the calendar can be tested without
    /// waiting in game.
    /// </summary>
    public partial class DevCommandsSystem : UISystemBase
    {
        private const string kGroup = ElectionsUISystem.kGroup;

        private CityHallSystem m_CityHall;
        private ElectionSystem m_Elections;
        private ElectionsUISystem m_ElectionUI;
        private GovernmentActionSystem m_Actions;
        private TimeSystem m_TimeSystem;
        private VoterReader m_Reader; // its own instance: never the one the census is using
        private PrecinctInputReader m_PrecinctExport;

        private ValueBinding<string> m_Status;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_CityHall = World.GetOrCreateSystemManaged<CityHallSystem>();
            m_Elections = World.GetOrCreateSystemManaged<ElectionSystem>();
            m_ElectionUI = World.GetOrCreateSystemManaged<ElectionsUISystem>();
            m_Actions = World.GetOrCreateSystemManaged<GovernmentActionSystem>();
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_Reader = new VoterReader(this);
            m_PrecinctExport = new PrecinctInputReader(this);

            AddBinding(new ValueBinding<bool>(kGroup, "devTools", true));
            AddBinding(m_Status = new ValueBinding<string>(kGroup, "devStatus", "Developer tools ready."));

            AddBinding(new TriggerBinding(kGroup, "devRunElection", () => Run("run election", m_Elections.RunElectionNow)));
            AddBinding(new TriggerBinding(kGroup, "devRunPoll", () => Run("run poll", m_Elections.RunPollNow)));
            AddBinding(new TriggerBinding(kGroup, "devAdvanceMonth", () => Run("advance month", () => m_Elections.DevAdvanceMonths(1))));
            AddBinding(new TriggerBinding(kGroup, "devSkipToElection", () => Run("skip to election", m_Elections.DevSkipToElection)));
            AddBinding(new TriggerBinding(kGroup, "devReset", () => Run("reset elections", m_Elections.DevReset)));
            AddBinding(new TriggerBinding(kGroup, "devSpikeReport", () => Run("spike report", SpikeReport)));
            AddBinding(new TriggerBinding(kGroup, "devExportCity", () => Run("export city", ExportCity)));
            AddBinding(new TriggerBinding(kGroup, "devBenchmark", () => Run("benchmark readers", BenchmarkReaders)));
            AddBinding(new TriggerBinding(kGroup, "devExportPrecincts", () => Run("export precinct inputs", ExportPrecincts)));
            AddBinding(new TriggerBinding(kGroup, "devPrecinctPreview", () => Run("preview precinct map", PreviewPrecincts)));
            AddBinding(new TriggerBinding(kGroup, "devPrecinctClear", () => Run("clear precinct map", () =>
            {
                m_ElectionUI.ShowPrecinctMap(null);
                Mod.Log.Info("[precincts] preview cleared");
                return "Precinct preview cleared; the map shows districts.";
            })));
            AddBinding(new TriggerBinding(kGroup, "devRoadFingerprint", () => Run("check road fingerprint", m_PrecinctExport.CheckFingerprint)));
            AddBinding(new TriggerBinding(kGroup, "devComparePlace", () => Run("compare where voters live", ComparePlaceEffects)));
            AddBinding(new TriggerBinding(kGroup, "devApprovalBreakdown", () => Run("approval breakdown", () => m_Elections.DevApprovalBreakdown(m_Reader))));
            AddBinding(new TriggerBinding(kGroup, "devApprovalActions", () => Run("remembered decisions", m_Elections.DevActions)));
            AddBinding(new TriggerBinding(kGroup, "devApprovalInputs", () => Run("raw approval inputs", () => m_Elections.DevApprovalInputs(m_Reader))));
            AddBinding(new TriggerBinding(kGroup, "devApprovalClear", () => Run("forget decisions", m_Elections.DevClearActions)));
            // "Education:-25", "Healthcare:closed": what, then the change.
            AddBinding(new TriggerBinding<string>(kGroup, "devBudget", s => Run("change a budget", () =>
            {
                var kind = (BudgetKind)Enum.Parse(typeof(BudgetKind), s.Split(':')[0]);
                return m_Actions.DevSetBudget(kind, m_Actions.DevBudget(kind) + Whole(s.Split(':')[1]));
            })));
            AddBinding(new TriggerBinding<string>(kGroup, "devHomeTax", s => Run("change the residential tax", () =>
                m_Actions.DevSetResidentialTax(m_Actions.DevResidentialTax + Whole(s)))));
            AddBinding(new TriggerBinding<string>(kGroup, "devUnemployment", s => Run("pretend unemployment", () => m_Elections.DevSetUnemployment(Whole(s)))));
            AddBinding(new TriggerBinding<string>(kGroup, "devRumour", s => Run("pretend a building changed", () =>
                m_Actions.DevRumour((CoverageKind)Enum.Parse(typeof(CoverageKind), s.Split(':')[0]), reopen: s.EndsWith(":reopened")))));
            AddBinding(new TriggerBinding<string>(kGroup, "devSetGovernment", s => Run("set government", () => SetGovernment(s))));
            AddBinding(new TriggerBinding(kGroup, "devWatchLatest", () => Run("watch latest election", m_ElectionUI.DevWatchLatest)));
            AddBinding(new TriggerBinding(kGroup, "devWatchCityClock", () => Run("watch by city clock", m_ElectionUI.DevWatchCityClock)));
            AddBinding(new TriggerBinding(kGroup, "devNoticePollsClosed", () => Run("preview polls-closed notice", () => m_ElectionUI.DevShowElectionNotice(false))));
            AddBinding(new TriggerBinding(kGroup, "devNoticeResults", () => Run("preview results notice", () => m_ElectionUI.DevShowElectionNotice(true))));
            AddBinding(new TriggerBinding<string>(kGroup, "devWatchSample", s => Run("watch sample election", () => m_ElectionUI.DevWatchSample(s))));
            AddBinding(new TriggerBinding(kGroup, "devDayStep", () => Run("step Election Day", m_ElectionUI.DevStepReplay)));
            AddBinding(new TriggerBinding<string>(kGroup, "devDayPace", p => Run("set Election Day pace", () => m_ElectionUI.DevReplayPace(p))));
            AddBinding(new TriggerBinding(kGroup, "devDaySingle", () => Run("set wave size", () => m_ElectionUI.DevReplayWave(1))));
            AddBinding(new TriggerBinding(kGroup, "devDayWaves", () => Run("set wave size", () => m_ElectionUI.DevReplayWave(3))));
            AddBinding(new TriggerBinding(kGroup, "devDayAutoWaves", () => Run("set wave size", () => m_ElectionUI.DevReplayWave(0))));
            // The argument is minutes after midnight, for example "1135" for 18:55.
            AddBinding(new TriggerBinding<string>(kGroup, "devDayClock", m => Run("jump the Election Day clock",
                () => m_ElectionUI.DevJumpClock(Whole(m) / 60.0))));

            Mod.Log.Info("[dev] developer commands registered");
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            AbortAutoTest();
            m_PrecinctExport.ResetFingerprint();
            m_Status.Update("Developer tools ready.");
        }

        protected override void OnDestroy()
        {
            m_Reader?.Dispose();
            base.OnDestroy();
        }

        // ---------------------------------------------------------------- commands

        private static int Whole(string number) => int.Parse(number, System.Globalization.CultureInfo.InvariantCulture);

        private string SpikeReport()
        {
            var logger = World.GetExistingSystemManaged<SpikeLoggerSystem>();
            if (logger == null)
                return "Spike logger isn't running.";
            long ms = logger.RunFullReportNow("dev command");
            return $"Spike report written to ElectionAtlas.Spikes.log in {ms} ms.";
        }

        private string ExportCity()
        {
            var table = m_Reader.ReadAll(out _, out string[] names);
            string dir = Path.Combine(Application.persistentDataPath, "ModsData", Mod.Id, "dev");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"city-{DateTime.Now:yyyyMMdd-HHmmss}.csv");

            int month = Math.Min(11, Math.Max(0, (int)Math.Floor(m_TimeSystem.normalizedDate * 12f)));
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                GroupTableCsv.Write(writer, table, names,
                    $"game date {m_TimeSystem.year}-{month + 1:00}, exported {DateTime.Now:yyyy-MM-dd HH:mm}");
            }

            string places = $"typical homes/cell {table.Traits.HousingDensity:0.00}, regional population {table.Traits.RegionalPopulation:N0}";
            Mod.Log.Info($"[dev] exported {table.Groups.Count} voter groups to {path} ({places}; grid {m_Reader.RegionGridNote})");
            return $"Exported {table.TotalVoters:N0} voters in {table.Groups.Count:N0} groups ({places}) to\n{path}";
        }

        /// <summary>The precinct experiment's input file (PRECINCTS.md phase 2), for the Lab's precincts command.</summary>
        private string ExportPrecincts()
        {
            string dir = Path.Combine(Application.persistentDataPath, "ModsData", Mod.Id, "dev");
            int month = Math.Min(11, Math.Max(0, (int)Math.Floor(m_TimeSystem.normalizedDate * 12f)));
            string source = $"game date {m_TimeSystem.year}-{month + 1:00}, exported {DateTime.Now:yyyy-MM-dd HH:mm}";
            return m_PrecinctExport.Export(m_Reader, m_Elections.CityName, source, dir);
        }

        /// <summary>The first in-game precinct overlay: a plan and a preview election on today's city (see PrecinctPreviewBuilder).</summary>
        private string PreviewPrecincts()
        {
            int month = Math.Min(11, Math.Max(0, (int)Math.Floor(m_TimeSystem.normalizedDate * 12f)));
            string source = $"game date {m_TimeSystem.year}-{month + 1:00}, previewed {DateTime.Now:yyyy-MM-dd HH:mm}";
            return PrecinctPreviewBuilder.Build(m_PrecinctExport, m_Reader, m_Elections, m_ElectionUI, m_Elections.Config.Map, m_Elections.CityName, source);
        }

        /// <summary>
        /// Times the voter reader and the model on this city: a full read on the calling thread (what dev commands
        /// and fallbacks pay), the worker time of one census slice, and the model warm.
        /// </summary>
        private string BenchmarkReaders()
        {
            const int runs = 7;
            const int slice = 1024; // ElectionSystem.kSliceHouseholds
            var table = m_Reader.ReadAll(out _, out _); // warm-up
            var full = new double[runs];
            var withApproval = new double[runs];
            var sw = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < runs; i++)
            {
                sw.Restart(); m_Reader.ReadAll(out _, out _); full[i] = sw.Elapsed.TotalMilliseconds;
                sw.Restart(); m_Reader.ReadAll(out _, out _, approval: m_Elections.ApprovalRead(interim: true)); withApproval[i] = sw.Elapsed.TotalMilliseconds;
            }
            Array.Sort(full);
            Array.Sort(withApproval);
            double fullMs = full[runs / 2];
            int households = m_Reader.Stats.Households;
            int slices = Math.Max(1, (households + slice - 1) / slice);
            double sliceMs = fullMs / slices;

            var parties = m_Elections.CurrentParties();
            var cfg = new ModelConfig();
            var election = new double[runs];
            var poll = new double[runs];
            for (int i = 0; i < runs; i++)
            {
                sw.Restart(); ElectionModel.RunElection(table, parties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, (ulong)(i + 1)); election[i] = sw.Elapsed.TotalMilliseconds;
                sw.Restart(); ElectionModel.RunPoll(table, parties, null, cfg); poll[i] = sw.Elapsed.TotalMilliseconds;
            }
            Array.Sort(election);
            Array.Sort(poll);

            var lines = new[]
            {
                $"Benchmark on {households:N0} households / {table.TotalVoters:N0} voters (Burst code: {(m_Reader.LastReadUsedBurst ? "yes" : "NO, managed fallback")}).",
                $"Full read on the calling thread, median of {runs}: {fullMs:0.00} ms ({fullMs * 1000.0 / Math.Max(1, households):0.00} µs/household; min {full[0]:0.00} ms).",
                $"The same read with what approval needs: {withApproval[runs / 2]:0.00} ms{(ElectionSystem.ApprovalEnabled ? "" : " (the option is off, so it's the same read)")}.",
                $"Monthly census: {slices} slices of {slice} households, ~{sliceMs:0.000} ms each on a worker thread; main thread only schedules them.",
                $"Model on {table.Groups.Count:N0} groups, median: election {election[runs / 2]:0.00} ms, poll {poll[runs / 2]:0.00} ms.",
            };
            Mod.Log.Info("[benchmark] " + string.Join(" | ", lines));
            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>
        /// Reads the city now and runs the same election twice with the current lineup, seed and settings: where voters
        /// live on, then off. Nothing is recorded. Logs one [place] line per district and returns the citywide result
        /// and the districts that move most.
        /// </summary>
        private string ComparePlaceEffects()
        {
            var table = m_Reader.ReadAll(out var districts, out string[] names);
            if (table.TotalVoters == 0) return "There are no voting-age residents yet.";

            var parties = m_Elections.CurrentParties();
            var settings = Mod.Settings;
            var rule = settings?.GoverningRule ?? GoverningRule.PopularVote;
            var preset = settings?.TurnoutPreset ?? TurnoutPreset.UsGeneral;
            string incumbent = m_Elections.Ledger.GoverningPartyId;
            int outside = DistrictInfo.IndexOfOutside(districts);
            var on = m_Elections.Config.For(PlaceEffects.On);
            var off = m_Elections.Config.For(PlaceEffects.Off);
            var withPlace = ElectionModel.RunElection(table, parties, incumbent, rule, preset, on, 1, default, outside);
            var without = ElectionModel.RunElection(table, parties, incumbent, rule, preset, off, 1, default, outside);

            string Shares(float[] shares) => string.Join(", ", parties.Select((party, i) => $"{party.Name} {shares[i]:P1}"));
            var city = table.Traits;
            Mod.Log.Info($"[place] city: typical homes/cell {city.HousingDensity:0.00}, residents around {city.RegionalPopulation:N0}; " +
                $"on: {Shares(withPlace.Shares)}; off: {Shares(without.Shares)}");

            var moves = new System.Collections.Generic.List<(string Name, float Shift)>();
            for (int d = 0; d < table.DistrictCount; d++)
            {
                var a = withPlace.Districts[d];
                var b = without.Districts[d];
                if (a.Votes == 0 || b.Votes == 0) continue;
                int district = d;
                var place = CityTraits.Of(table.Groups.Where(g => g.District == district).ToArray());
                float first(DistrictResult r) => (float)((double)r.PartyVotes[0] / r.Votes);
                string winner(DistrictResult r) => r.WinnerIndex >= 0 ? parties[r.WinnerIndex].Name : "nobody";
                Mod.Log.Info($"[place] {names[d]} ({DistrictProfiles.Label(table.Profile(d))}, homes/cell {place.HousingDensity:0.00}, " +
                    $"around {place.RegionalPopulation:N0}): {parties[0].Name} {first(a):P1} (off {first(b):P1}), winner {winner(a)} (off {winner(b)})");
                if (d != outside) moves.Add((names[d], first(a) - first(b)));
            }

            var biggest = moves.OrderByDescending(m => Math.Abs(m.Shift)).Take(3)
                .Select(m => $"{m.Name} {m.Shift * 100f:+0.0;-0.0} pts");
            return "Where voters live, on vs off (same lineup and seed, nothing recorded):\n" +
                $"On: {Shares(withPlace.Shares)}\nOff: {Shares(without.Shares)}\n" +
                $"Most moved ({parties[0].Name}): {string.Join(", ", biggest)}. Every district is in the log under [place].";
        }

        private string SetGovernment(string state)
        {
            if (!Enum.TryParse(state, out GovernmentState parsed))
                return $"Unknown government state '{state}'.";
            m_CityHall.DevSetState(parsed);
            return $"Government state forced to {parsed}. The next City Hall check (a few seconds) re-applies the gate rules from it.";
        }

        // ---------------------------------------------------------------- helpers

        private void Run(string name, Func<string> command)
        {
            if (!m_Elections.HasLoadedCity)
            {
                m_Status.Update("Load a city first.");
                return;
            }

            try
            {
                m_Status.Update(command());
            }
            catch (Exception ex)
            {
                Mod.Log.Error($"[dev] {name} failed: {ex}");
                m_Status.Update($"{name} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
#endif
