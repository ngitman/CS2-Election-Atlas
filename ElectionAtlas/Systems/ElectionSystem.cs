using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Colossal;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using Game;
using Game.Assets;
using Game.City;
using Game.Simulation;
using Unity.Collections;
using Deleted = Game.Common.Deleted;
using District = Game.Areas.District;
using Entity = Unity.Entities.Entity;
using Temp = Game.Tools.Temp;
using TimeData = Game.Common.TimeData;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Phases 4-5: the calendar. On each new in-game month it runs a poll (while a City Hall stands) and, when
    /// due, an election. Elections and polls are frozen into the <see cref="ElectionLedger"/>, which
    /// ElectionStoreSystem saves when enabled. The ledger also holds the city's party lineup, so it is staged,
    /// matched to its save and cleared on preload with the rest. A City Hall shutdown doesn't stop anything; it
    /// becomes a penalty for the governing party.
    ///
    /// Cost: the voters are counted by a census taken in the last quarter of each month, in Burst slices of
    /// <see cref="kSliceHouseholds"/> households scheduled on worker threads behind the game's own jobs (the main
    /// thread never waits). When the month turns, the poll and election run on that census straight away (the
    /// model takes well under a millisecond). Without a fresh census (just loaded, months skipped) the same read
    /// runs on the spot. Idle updates every 512 frames only compare the month.
    ///
    /// The open city's state is marked <see cref="KeepOnReloadAttribute"/>: mark any new state too. The readers, the census
    /// and its precinct plan are made again after a reload.
    /// </summary>
    public partial class ElectionSystem : GameSystemBase
    {
        internal enum ResultNotice { None, Immediate, Scheduled }

        private const int kReadInterval = 16;      // frames between two steps of a read
        private const int kIdleInterval = 512;     // frames between two looks at the calendar while nothing is read
        private const int kSliceHouseholds = 1024;  // about 0.8 ms of worker time per slice in a large test city (~330k voters)
        private const float kCensusStart = 0.75f;  // census starts once the month is this far along

        private CityHallSystem m_CityHall;
        private CityConfigurationSystem m_CityConfiguration;
        private TimeSystem m_Time;
        private SimulationSystem m_Simulation;
        private Unity.Entities.EntityQuery m_TimeDataQuery;
        private VoterReader m_Reader;
        private readonly ModelConfig m_Config = new ModelConfig();
        private ModelConfig m_ConfigWithoutPlace;
        [KeepOnReload] private readonly Dictionary<long, DistrictProfile> m_Profiles = new Dictionary<long, DistrictProfile>();
        private Unity.Entities.EntityQuery m_DistrictQuery;

        // Format: the save's format version. Districts: its district ids already mapped (v3+), or null to match by name.
        private (Hash128 Source, ElectionLedger Ledger, int Format, DistrictRemap Districts)? m_Restore;
        private (Hash128 Source, NewerSaveData Data)? m_RestoreNewer;
        private Hash128 m_LoadedSource;
        [KeepOnReload] private bool m_InGame;
        [KeepOnReload] private GovernmentState m_LastGateState;
        [KeepOnReload] private bool m_PendingPoll;
        [KeepOnReload] private bool m_PendingElection;
        [KeepOnReload] private int m_PendingMonth;
        private int m_ReadMonth;
        private int m_ReadSlices;
        private int m_ReadHouseholds;
        private int m_IdleUpdates;

        // The latest census, waiting for next month's poll/election.
        private GroupTable m_Census;
        private DistrictInfo[] m_CensusDistricts;
        private string[] m_CensusNames;
        private int m_CensusMonth = int.MinValue;

        [KeepOnReload] public ElectionLedger Ledger { get; private set; } = new ElectionLedger();
        public bool HasLoadedCity => m_InGame;
        public string CityName => m_InGame ? m_CityConfiguration.cityName : null;
        [KeepOnReload] public string LoadedSaveName { get; private set; }

        /// <summary>
        /// Election data from a newer Election Atlas in the loaded save, which this build can't read; usually null. While it's
        /// set, saves write it back unchanged instead of this build's elections, and the panel says so.
        /// </summary>
        [KeepOnReload] public NewerSaveData NewerSave { get; private set; }

        /// <summary>Bumped whenever something the panel shows changes, so the UI only rebuilds then.</summary>
        [KeepOnReload] public int DataVersion { get; private set; }

        /// <summary>The latest poll (in memory only), with district names in the same order.</summary>
        [KeepOnReload] public PollResult LatestPoll { get; private set; }
        [KeepOnReload] public string[] LatestPollDistrictNames { get; private set; }
        [KeepOnReload] public DistrictInfo[] LatestPollDistricts { get; private set; }

        /// <summary>Set when an election result comes in; the UI opens the panel and clears it.</summary>
        [KeepOnReload] internal ResultNotice PendingResultNotice { get; set; }

        /// <summary>Dev builds: months added to the game date, to test the schedule without waiting.</summary>
        [KeepOnReload] public int DevMonthOffset { get; private set; }

        public ModelConfig Config => m_Config;

        /// <summary>The model as the player set it up: with where voters live (the default) or without it.</summary>
        public ModelConfig ActiveConfig => (Mod.Settings?.PlaceEffects ?? PlaceEffects.On) == PlaceEffects.On
            ? m_Config
            : m_ConfigWithoutPlace ?? (m_ConfigWithoutPlace = m_Config.For(PlaceEffects.Off));

        /// <summary>Each district's current profile (by district id), from the latest read.</summary>
        public IReadOnlyDictionary<long, DistrictProfile> Profiles => m_Profiles;

        public int NowMonth
        {
            get
            {
                int month = Math.Min(11, Math.Max(0, (int)Math.Floor(m_Time.normalizedDate * 12f)));
                return ElectionSchedule.MonthIndex(m_Time.year, month) + DevMonthOffset;
            }
        }

        public bool IsReading => m_Reader != null && m_Reader.InProgress;
        public bool IsCountingElection => IsReading && m_PendingElection;
        /// <summary>
        /// The city clock as the HUD shows it, in ticks from midnight of the city's first day: frames since the city
        /// began plus the time of day it began at (see <see cref="CityClock"/>).
        /// </summary>
        internal uint CityClockTicks
        {
            get
            {
                var time = m_TimeDataQuery.GetSingleton<TimeData>();
                return CityClock.Ticks(m_Simulation.frameIndex - time.m_FirstFrame, time.m_StartingHour, time.m_StartingMinutes);
            }
        }

        // The game asks this once, when the mod registers the system, so it can't depend on what the system is doing:
        // OnUpdate skips the updates it doesn't need.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => kReadInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_CityHall = World.GetOrCreateSystemManaged<CityHallSystem>();
            m_CityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            m_Time = World.GetOrCreateSystemManaged<TimeSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_TimeDataQuery = GetEntityQuery(Unity.Entities.ComponentType.ReadOnly<TimeData>());
            m_HouseholdCounts = World.GetOrCreateSystemManaged<CountHouseholdDataSystem>();
            m_Reader = new VoterReader(this);
            m_PrecinctInput = new PrecinctInputReader(this);
            m_DistrictQuery = EntityManager.CreateEntityQuery(new Unity.Entities.EntityQueryDesc
            {
                All = new[] { Unity.Entities.ComponentType.ReadOnly<District>() },
                None = new[] { Unity.Entities.ComponentType.ReadOnly<Temp>(), Unity.Entities.ComponentType.ReadOnly<Deleted>() },
            });
        }

        /// <summary>The city's districts as entities (not ones being drawn or deleted).</summary>
        public NativeArray<Entity> DistrictEntities(Allocator allocator) => m_DistrictQuery.ToEntityArray(allocator);

        protected override void OnDestroy()
        {
#if DEV_TOOLS
            // A hot reload: the next build's reader takes what people are used to from the ledger, which is carried over.
            // A build that failed to start may not have put them in its reader yet; the ledger still has them.
            if (m_InGame) Ledger.Approval.References = m_Reader.CopyReferences() ?? Ledger.Approval.References;
#endif
            m_Reader?.Dispose();
            base.OnDestroy();
        }

        /// <summary>
        /// Stage a ledger for the save asset the game is reading. <paramref name="districts"/> is the mapping already
        /// applied to its district ids (format v3+), or null when the save has none and districts are matched by name.
        /// </summary>
        public void RestoreFromSave(Context context, ElectionLedger ledger, int format, DistrictRemap districts)
        {
            m_Restore = ledger != null && context.purpose == Purpose.LoadGame ? (context.instigatorGuid, ledger, format, districts) : null;
            m_RestoreNewer = null;
        }

        /// <summary>Stage election data from a newer build for the save asset the game is reading; the city itself starts with none.</summary>
        public void KeepNewerSave(Context context, NewerSaveData data)
        {
            m_Restore = null;
            m_RestoreNewer = data != null && context.purpose == Purpose.LoadGame ? (context.instigatorGuid, data) : null;
        }

        /// <summary>Called by ElectionStoreSystem when the game saves.</summary>
        public ElectionLedger LedgerForSave()
        {
            CollectPrecinctCounts(kSaveWaitMs);
            Ledger.State = m_CityHall.State;
            Ledger.Approval.References = m_Reader.CopyReferences();
            return Ledger;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_InGame = false;
            m_Restore = null;
            m_RestoreNewer = null;
            NewerSave = null;
            m_LoadedSource = Hash128.Empty;
            LoadedSaveName = null;
            Ledger = new ElectionLedger();
            m_Reader.LoadReferences(null);
            ClearCensus();
            ForgetInterim();
            DevUnemployment = 0f;
            m_PreparedDistrictGeometry = null;
            m_PrecinctCounts.Clear();
            m_Profiles.Clear();
            m_PendingPoll = m_PendingElection = false;
            DevMonthOffset = 0;
            LatestPoll = null;
            LatestPollDistrictNames = null;
            LatestPollDistricts = null;
            PendingResultNotice = ResultNotice.None;
            DataVersion++;
        }

        protected override void OnGameLoaded(Context context)
        {
            base.OnGameLoaded(context);
            if (context.purpose == Purpose.LoadGame) m_LoadedSource = context.instigatorGuid;
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if (m_InGame && mode == GameMode.Game)
            {
                // No preload came first, so this is a hot reload replaying the load of the city that is already open.
                // The carried fields are written again after this, so a change to one here wouldn't last.
                m_Reader.LoadReferences(Ledger.Approval.References);
                Mod.Log.Info($"{GetType().Assembly.GetName().Name} carries on with city '{CityName}': {Ledger.Archive.Count} election(s), {Ledger.Polls.Count} poll(s), {Ledger.Approval.Actions.Count} remembered decision(s)" +
                    (m_PendingPoll || m_PendingElection ? "; a count was under way and starts again" : "") + (m_InterimWanted || m_InterimOnFinish ? "; an early poll is still due" : ""));
                return;
            }
            m_InGame = mode == GameMode.Game;
            bool loadedSave = m_InGame && purpose == Purpose.LoadGame && m_LoadedSource != Hash128.Empty;
            if (loadedSave && m_RestoreNewer.HasValue && m_RestoreNewer.Value.Source == m_LoadedSource) NewerSave = m_RestoreNewer.Value.Data;
            m_RestoreNewer = null;
            var restore = m_Restore;
            m_Restore = null;
            bool restored = loadedSave && restore.HasValue && restore.Value.Source == m_LoadedSource;
            if (restored)
            {
                Ledger = restore.Value.Ledger;
                m_Reader.LoadReferences(Ledger.Approval.References);
                try
                {
                    LogDistrictRemap(restore.Value.Format, restore.Value.Districts ?? MatchDistrictsByName(Ledger));
                }
                catch (Exception e)
                {
                    // RemapDistricts swaps in the copies last, so a failure leaves the ledger as it was read.
                    Mod.Log.Error(e, "District IDs couldn't be remapped; past elections may not line up with the map");
                }
            }
            else if (restore.HasValue)
                Mod.Log.Warn($"Election data for save asset {restore.Value.Source} was ignored while loading {m_LoadedSource} ({purpose})");

            if (loadedSave &&
                AssetDatabase.global.TryGetAsset(m_LoadedSource, out IAssetData asset) && asset is SaveGameMetadata save)
                LoadedSaveName = save.name;

            m_CityHall.ResetForLoad(Ledger.State);
            m_LastGateState = Ledger.State;
            DataVersion++;

            if (!m_InGame) return;
            m_Rates.Loaded(m_Simulation.frameIndex, CountedResidents, m_HouseholdCounts.UnemploymentRate, m_HouseholdCounts.HomelessnessRate);
            string world = $"city '{CityName}', loaded save '{LoadedSaveName ?? "none"}' ({m_LoadedSource})";
            if (restored)
                Mod.Log.Info($"Election data loaded: {Ledger.State}, {Ledger.Archive.Count} election(s), {Ledger.Polls.Count} poll(s), next {ElectionSchedule.Format(Ledger.NextElectionMonth)}; {world}");
            else
                Mod.Log.Info($"No election history restored for {world}");
            string lineupSource = restored && Ledger.Parties != null ? "saved with the city" : "the default for new cities";
            Mod.Log.Info($"Party lineup ({lineupSource}): {string.Join(", ", CurrentParties().Select(p => p.Name))}");
            WarmUpModel();
        }

        /// <summary>
        /// Saves before format v3 hold district ids from entities the game has since renumbered. Matches them to the
        /// loaded districts by name (names unique on both sides only) and rewrites the ledger's ids; the next save
        /// writes the v3 district table, so this only runs once per city.
        /// </summary>
        private DistrictRemap MatchDistrictsByName(ElectionLedger ledger)
        {
            DistrictInfo[] current;
            using (var entities = DistrictEntities(Allocator.Temp))
            {
                current = new DistrictInfo[entities.Length];
                for (int i = 0; i < current.Length; i++)
                    current[i] = new DistrictInfo(DistrictKey.Of(entities[i]), m_Reader.DistrictName(entities[i]));
            }

            var remap = DistrictRemap.ByUniqueName(ledger, current);
            ledger.RemapDistricts(remap);
            return remap;
        }

        private static void LogDistrictRemap(int format, DistrictRemap remap)
        {
            string how = format >= 3 ? $"v{format} table" : $"v{format} save, name match";
            string rest = remap.Unmatched > 0 ? $"; {remap.Unmatched} unmatched, kept as former districts" : "";
            Mod.Log.Info($"District IDs remapped: {remap.Matched} of {remap.Total} ({how}){rest}");
        }

        /// <summary>
        /// Runs the model once on a tiny table while the loading screen is still up, so the first real election
        /// doesn't pay for compiling it (about 40 ms the first time, under 1 ms after).
        /// </summary>
        private void WarmUpModel()
        {
            var sw = Stopwatch.StartNew();
            var table = new GroupTable(1, new[] { new VoterGroup(0, AgeBand.Adult, 2, 1, JobSector.Office, 10, 50f) });
            var parties = CurrentParties();
            ElectionModel.RunElection(table, parties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, m_Config, 1);
            ElectionModel.RunPoll(table, parties, parties[0].Id, m_Config, default, new ApprovalContext());
            Mod.DevLog($"Model warmed up in {sw.ElapsedMilliseconds} ms");
        }

        protected override void OnUpdate()
        {
            if (!m_InGame)
                return;
            if (!m_Reader.InProgress && !InterimDue && ++m_IdleUpdates < kIdleInterval / kReadInterval)
                return;
            m_IdleUpdates = 0;

            int now = NowMonth;
            SyncGate(now);

            // The calendar counted a poll or election, but its read is gone: a hot reload came in between. Read again.
            if ((m_PendingPoll || m_PendingElection) && !m_Reader.InProgress)
            {
                BeginRead(m_PendingMonth);
                return;
            }

            if (m_Reader.InProgress)
            {
                if (!m_Reader.AllScheduled)
                {
                    if (m_Reader.Approval != null) m_Reader.Approval.Time = NowInMonths;
                    Dependency = m_Reader.ScheduleStep(kSliceHouseholds, Dependency);
                    NoteInterimSeen();
                    m_ReadSlices++;
                    return;
                }

                if (!m_Reader.IsDone) return; // a worker thread is still adding up
                var table = m_Reader.Finish(out var districts, out var names);
                UpdateProfiles(table, districts);
                var precincts = PreparePrecincts(table, districts);
                if (m_PendingPoll || m_PendingElection)
                {
                    Process(table, districts, names, m_PendingMonth, m_PendingPoll, m_PendingElection, ReadNote("on the spot"), scheduled: true, precincts);
                    m_PendingPoll = m_PendingElection = false;
                    m_InterimOnFinish = false; // the month's poll has just said it
                    return;
                }
                if (!m_ReadIsInterim)
                {
                    m_Census = table;
                    m_CensusDistricts = districts;
                    m_CensusNames = names;
                    m_CensusMonth = m_ReadMonth;
                    m_CensusPrecincts = precincts;
                    m_CensusDistrictGeometry = precincts != null ? m_PreparedDistrictGeometry : null;
                }
                FinishInterim(table, districts);
                return;
            }

            var tick = Ledger.OnMonth(now, m_CityHall.IsShutDown);
            if (tick.IsNewMonth)
            {
                DataVersion++;
                LogMonth(now, "calendar");
                if (tick.RunPoll || tick.RunElection)
                {
                    if (!TryProcessCensus(now, tick.RunPoll, tick.RunElection, scheduled: true))
                    {
                        m_PendingPoll = tick.RunPoll;
                        m_PendingElection = tick.RunElection;
                        m_PendingMonth = now;
                        BeginRead(now);
                    }
                }
                return;
            }

            // Late in the month: take the census next month's poll will use, in the background.
            if (m_CensusMonth != now && m_CityHall.State != GovernmentState.NoCityHall && MonthProgress >= kCensusStart)
                BeginRead(now);
            else if (InterimDue)
            {
                m_LastInterim = NowInMonths;
                BeginRead(now, interim: true);
            }
        }

        /// <summary>
        /// One line per month the ledger counts: what the calendar saw then. Months are rare (a game day each), so this
        /// is never per-frame work, and a test can follow shutdown months and the schedule from the log.
        /// </summary>
        private void LogMonth(int now, string how)
        {
            string cityHall = m_CityHall.CityHallCount == 0 ? "none" : m_CityHall.IsShutDown ? "shut down" : "working";
            Mod.DevLog($"[calendar] {ElectionSchedule.Format(now)} counted ({how}): {Ledger.State}, City Hall {cityHall}, " +
                $"shutdown months this term {Ledger.ShutdownMonths:0}, next election {ElectionSchedule.Format(Ledger.NextElectionMonth)}");
        }

        private void BeginRead(int month, bool interim = false)
        {
            m_Reader.Begin(!interim && RecordPrecinctHomes(month), ApprovalRead(interim));
            m_ReadIsInterim = interim;
            m_InterimWanted |= m_InterimOnFinish; // the read that had seen the change never finished
            m_InterimOnFinish = false;
            m_ReadMonth = month;
            m_ReadSlices = 0;
            m_ReadHouseholds = m_Reader.HouseholdCount;
        }

        private string ReadNote(string how) =>
            $"{m_ReadHouseholds:N0} households read in {m_ReadSlices} worker slices ({how})";

        private bool TryProcessCensus(int month, bool poll, bool election, bool scheduled)
        {
            if (m_Census == null || m_CensusMonth != month - 1)
                return false;
            if (MissesBuildings(m_Census)) return false;
            // An election needs the census's precinct plan, made on today's districts. Without one, read again.
            if (election && PrecinctsEnabled && (m_CensusDistricts.Length > 1 || !m_DistrictQuery.IsEmptyIgnoreFilter) &&
                (m_CensusPrecincts == null || m_CensusDistrictGeometry != DistrictGeometryVersion()))
                return false;

            Process(m_Census, m_CensusDistricts, m_CensusNames, month, poll, election, ReadNote("census from last month"), scheduled, m_CensusPrecincts);
            ClearCensus();
            return true;
        }

        /// <summary>Refreshes district profiles (by id, for the UI) from the ones the reader classified into the table.</summary>
        private void UpdateProfiles(GroupTable table, DistrictInfo[] districts)
        {
            m_Profiles.Clear();
            for (int i = 0; i < districts.Length; i++)
                if (districts[i].IsSeat) m_Profiles[districts[i].Id] = table.Profile(i);
            DataVersion++;
        }

        private void ClearCensus()
        {
            m_Census = null;
            m_CensusDistricts = null;
            m_CensusNames = null;
            m_CensusMonth = int.MinValue;
            m_CensusPrecincts = null;
            m_CensusDistrictGeometry = null;
        }

        /// <summary>How far through the current in-game month we are, 0 to 1.</summary>
        private float MonthProgress
        {
            get
            {
                float months = m_Time.normalizedDate * 12f;
                return months - (float)Math.Floor(months);
            }
        }

        private void SyncGate(int now)
        {
            var state = m_CityHall.State;
            if (state != m_LastGateState)
            {
                Ledger.OnGovernmentChanged(m_LastGateState, state, now, Cadence);
                m_LastGateState = state;
                DataVersion++;
            }

            Ledger.State = state;
            Ledger.EnsureScheduled(now, Cadence);
        }

        /// <summary>Runs the poll and/or election on a finished read and records them.</summary>
        private void Process(GroupTable table, DistrictInfo[] districts, string[] names, int month, bool poll, bool election,
            string readNote, bool scheduled, Task<PreparedPrecincts> precincts)
        {
            if (!PrecinctsEnabled) precincts = null; // switched off after the census was taken
            if (table.TotalVoters == 0)
            {
                Mod.DevLog($"{ElectionSchedule.Format(month)}: no voting-age residents yet; poll and election skipped");
                return;
            }

            var parties = CurrentParties();
            var cfg = ActiveConfig;
            var sw = Stopwatch.StartNew();

            if (election)
            {
                var condition = CurrentCondition();
                int number = Ledger.Archive.NextNumber;
                var result = RunElectionModel(table, parties, districts, number, condition, precincts != null, out var withRates);
                var snapshot = ElectionSnapshot.Capture(result, parties, districts, number,
                    ElectionSchedule.YearOf(month), ElectionSchedule.MonthOf(month), cfg.Map);

                Ledger.RecordElection(snapshot, month, Cadence);
                QueuePrecinctCount(precincts, withRates, snapshot, cfg.Map);
                m_CityHall.ApplyFoundingElection();
                m_LastGateState = m_CityHall.State;
                PendingResultNotice = scheduled ? ResultNotice.Scheduled : ResultNotice.Immediate;

                Mod.Log.Info($"Election #{number} ({ElectionSchedule.Format(month)}): turnout {snapshot.Turnout:P1}, " +
                    string.Join(", ", snapshot.Parties.Select((p, i) => $"{p.Name} {snapshot.Share(i):P1}")) +
                    $"; governing {snapshot.GoverningParty?.Name ?? "nobody"}; next {ElectionSchedule.Format(Ledger.NextElectionMonth)}" +
                    (condition.IsNormal ? "" : $"; shutdown months {condition.ShutdownMonths}, efficiency gap {condition.EfficiencyDeficit:P0}") +
                    (ReferenceEquals(cfg, m_Config) ? "" : "; where voters live: off"));
            }

            if (poll)
            {
                var condition = Ledger.Condition(m_CityHall.CityHallCount > 0, m_CityHall.IsShutDown, m_CityHall.Efficiency);
                var result = ElectionModel.RunPoll(table, parties, Ledger.GoverningPartyId, cfg, condition, CurrentRecord());
                m_PollTable = table;
                m_PollDistricts = districts;
                Interim = null;
                Ledger.Approval.Actions.Prune(NowInMonths, m_Config.Approval);
                if (ApprovalEnabled) Mod.DevLog($"[approval] month's poll: {result.Approval:0.0} ({DescribeTerms(result.Terms)})");
                LatestPoll = result;
                LatestPollDistrictNames = names;
                LatestPollDistricts = districts;
                if (Ledger.Polls.Latest == null || Ledger.Polls.Latest.MonthIndex < month)
                    Ledger.Polls.Add(PollRecord.From(result, month, Ledger.GoverningPartyId, districts));
            }

            Mod.DevLog($"{ElectionSchedule.Format(month)}: {(election ? "election + " : "")}{(poll ? "poll" : "")} on {table.TotalVoters:N0} voters ({table.Groups.Count} groups); {readNote}; model {sw.Elapsed.TotalMilliseconds:0.00} ms");
            DataVersion++;
        }

        private ElectionCadence Cadence => Mod.Settings?.Cadence ?? ElectionCadence.EveryYear;

        /// <summary>
        /// The one place the lineup is resolved: the loaded city's own, which a city without one (new, or saved before
        /// format v4) takes from the default for new cities once and keeps (<see cref="ElectionLedger.Lineup"/>).
        /// </summary>
        public Party[] CurrentParties() => Ledger.Lineup(Mod.Settings?.DefaultParties() ?? Setting.TwoPartyPreset);

        /// <summary>The party editor's Save lineup: future polls and elections in this city use it; the next save keeps it.</summary>
        public void SetCityParties(Party[] parties)
        {
            Ledger.Parties = parties ?? throw new ArgumentNullException(nameof(parties));
            DataVersion++;
        }

        private GovernmentCondition CurrentCondition() =>
            Ledger.Condition(m_CityHall.CityHallCount > 0, m_CityHall.IsShutDown, m_CityHall.Efficiency);

        /// <summary>
        /// The election model run the way this city's election number <paramref name="number"/> is: its government, the
        /// governing rule and turnout preset from the settings, the City Hall condition and the election's seed. The one
        /// place these are chosen, for real elections and the Debug precinct preview; <paramref name="keepRates"/> keeps the
        /// group rates precinct returns are allocated from.
        /// </summary>
        private ElectionResult RunElectionModel(GroupTable table, Party[] parties, DistrictInfo[] districts, int number,
            GovernmentCondition condition, bool keepRates, out ElectionWithRates withRates)
        {
            var settings = Mod.Settings;
            var rule = settings?.GoverningRule ?? GoverningRule.PopularVote;
            var preset = settings?.TurnoutPreset ?? TurnoutPreset.UsGeneral;
            ulong seed = ElectionModel.MakeSeed(Ledger.UnlockedMonth, number);
            int outside = DistrictInfo.IndexOfOutside(districts);
            var cfg = ActiveConfig;
            if (keepRates)
            {
                withRates = ElectionModel.RunElectionWithRates(table, parties, Ledger.GoverningPartyId, rule, preset, cfg, seed, condition, outside, CurrentRecord());
                return withRates.Result;
            }
            withRates = null;
            return ElectionModel.RunElection(table, parties, Ledger.GoverningPartyId, rule, preset, cfg, seed, condition, outside, CurrentRecord());
        }

        /// <summary>The next election as today's voters would decide it, with its group rates; nothing is recorded.</summary>
        internal ElectionWithRates PreviewNextElection(GroupTable table, DistrictInfo[] districts)
        {
            RunElectionModel(table, CurrentParties(), districts, Ledger.Archive.NextNumber, CurrentCondition(), true, out var withRates);
            return withRates;
        }

        // ---------------------------------------------------------------- on demand (dev commands, UI)

        private void ReadAndProcessNow(int month, bool poll, bool election)
        {
            var sw = Stopwatch.StartNew();
            var table = m_Reader.ReadAll(out var districts, out var names, recordHomes: election && PrecinctsEnabled && !m_DistrictQuery.IsEmptyIgnoreFilter,
                approval: ApprovalRead(interim: false));
            m_InterimWanted = m_InterimOnFinish = false; // this read saw everything
            UpdateProfiles(table, districts);
            var precincts = PreparePrecincts(table, districts);
            Process(table, districts, names, month, poll, election, $"full read {sw.Elapsed.TotalMilliseconds:0.0} ms", scheduled: false, precincts);
        }

        /// <summary>Reads the whole city now and holds an election (plus a poll). Works while paused.</summary>
        public string RunElectionNow()
        {
            var sw = Stopwatch.StartNew();
            int before = Ledger.Archive.Count;
            int now = NowMonth;
            ReadAndProcessNow(now, poll: true, election: true);
            m_PendingPoll = m_PendingElection = false;
            var s = Ledger.Archive.Latest;
            if (Ledger.Archive.Count == before || s == null)
                return "No election: there are no voting-age residents yet.";
            return $"Election #{s.Number} ({ElectionSchedule.Format(now)}): turnout {s.Turnout:P1} · " +
                string.Join(" · ", s.Parties.Select((p, i) => $"{p.Name} {s.Share(i):P1}")) +
                $"\nGoverning: {s.GoverningParty?.Name ?? "nobody"} · next election {ElectionSchedule.Format(Ledger.NextElectionMonth)} · read+model {sw.ElapsedMilliseconds} ms";
        }

        /// <summary>Reads the whole city now and runs a poll (recorded if it's a new month).</summary>
        public string RunPollNow()
        {
            var sw = Stopwatch.StartNew();
            ReadAndProcessNow(NowMonth, poll: true, election: false);
            if (m_PendingElection) BeginRead(m_PendingMonth);
            else m_PendingPoll = false;
            if (LatestPoll == null)
                return "No poll: there are no voting-age residents yet.";
            var parties = CurrentParties();
            return $"Poll ({ElectionSchedule.Format(NowMonth)}): approval {LatestPoll.Approval:0.0} · " +
                string.Join(" · ", parties.Select((p, i) => $"{p.Name} {LatestPoll.Intention[i]:P1}")) + $" · {sw.ElapsedMilliseconds} ms";
        }

#if DEV_TOOLS
        public string DevAdvanceMonths(int months)
        {
            if (!m_InGame) return "Load a city first.";
            SyncGate(NowMonth);
            return AdvanceTestClock(months);
        }

        public string DevSkipToElection()
        {
            if (!m_InGame) return "Load a city first.";
            int now = NowMonth;
            SyncGate(now);
            int until = ElectionSchedule.MonthsUntil(now, Ledger.NextElectionMonth);
            if (until < 0 || !GovernmentGate.PollsRun(Ledger.State))
                return "No election is scheduled (is there a City Hall?).";
            return AdvanceTestClock(until);
        }

        /// <summary>Exercises the calendar immediately, including when the game's simulation is paused.</summary>
        private string AdvanceTestClock(int months)
        {
            DevMonthOffset += months;
            DataVersion++;
            int now = NowMonth;
            int lastSeen = Ledger.LastMonthSeen;
            var tick = Ledger.OnMonth(now, m_CityHall.IsShutDown);
            string date = $"Test date: {ElectionSchedule.Format(now)} (offset +{DevMonthOffset}).";
            if (tick.IsNewMonth)
                LogMonth(now, "+1 month");
            else
            {
                // A save written after dev jumps keeps its later calendar, so these months were already counted.
                Mod.Log.Info($"[calendar] {ElectionSchedule.Format(now)} not counted (+1 month): this city's calendar already reached {ElectionSchedule.Format(lastSeen)}");
                date += $" This city's calendar already reached {ElectionSchedule.Format(lastSeen)}, so this month isn't counted again.";
            }
            if (!GovernmentGate.PollsRun(Ledger.State)) return $"{date} Elections and polls are paused without a City Hall.";

            // A previous simulation update may already have advanced the ledger to a due election.
            bool election = tick.RunElection || m_PendingElection || ElectionSchedule.IsDue(now, Ledger.NextElectionMonth);
            bool poll = tick.RunPoll || m_PendingPoll || election;
            if (!poll) return date;

            int before = Ledger.Archive.Count;
            var previousPoll = LatestPoll;
            m_PendingPoll = poll;
            m_PendingElection = election;
            m_PendingMonth = now;
            if (TryProcessCensus(now, poll, election, scheduled: false)) m_Reader.Cancel();
            else ReadAndProcessNow(now, poll, election);
            m_PendingPoll = m_PendingElection = false;

            if (Ledger.Archive.Count > before) return $"{date} Election #{Ledger.Archive.Latest.Number} held.";
            if (!ReferenceEquals(LatestPoll, previousPoll)) return $"{date} Poll complete. Approval {LatestPoll.Approval:0.0}.";
            return $"{date} There are no voting-age residents yet.";
        }

        public string DevReset()
        {
            m_Reader.Cancel();
            ClearCensus();
            m_PendingPoll = m_PendingElection = false;
            var state = m_CityHall.State;
            Ledger = new ElectionLedger { Parties = Ledger.Parties };
            ForgetInterim();
            PendingResultNotice = ResultNotice.None;
            Ledger.OnGovernmentChanged(GovernmentState.NoCityHall, state == GovernmentState.Active || state == GovernmentState.Suspended ? GovernmentState.AwaitingFounding : state, NowMonth, Cadence);
            if (state != GovernmentState.NoCityHall) m_CityHall.DevSetState(GovernmentState.AwaitingFounding);
            m_LastGateState = m_CityHall.State;
            LatestPoll = null;
            DevMonthOffset = 0;
            DataVersion++;
            return "Election data reset: no elections, no polls, founding election rescheduled. The party lineup is kept.";
        }

        /// <summary>
        /// The autotest puts back the election data it changed: a copy read back from the in-memory save it took first
        /// (so exactly what saving and loading the city would give), and the latest in-memory poll as it was.
        /// </summary>
        internal void DevRestore(ElectionLedger ledger, PollResult latestPoll, string[] pollNames, DistrictInfo[] pollDistricts)
        {
            m_Reader.Cancel();
            ClearCensus();
            m_PendingPoll = m_PendingElection = false;
            Ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
            ForgetInterim();
            m_Reader.LoadReferences(ledger.Approval.References);
            LatestPoll = latestPoll;
            LatestPollDistrictNames = pollNames;
            LatestPollDistricts = pollDistricts;
            PendingResultNotice = ResultNotice.None;
            if (m_CityHall.State != ledger.State) m_CityHall.DevSetState(ledger.State);
            m_LastGateState = m_CityHall.State;
            DataVersion++;
        }
#endif
    }
}
