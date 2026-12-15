using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Colossal;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Game;

namespace ElectionAtlas.Systems
{
    /// <summary>How the UI announces an election result that just came in.</summary>
    public enum ResultNotice { None, Immediate, Scheduled }

    /// <summary>
    /// The loaded city's election state: its ledger (history, calendar and party lineup), the save being read, the
    /// latest poll and the work in flight. It lives in the core with <see cref="ElectionStoreSystem"/>, which owns it,
    /// so it outlives a hot reload of ElectionSystem (ElectionAtlas.Hot): the reloaded system carries on with the same
    /// city instead of starting empty, and the next save still writes its history. ElectionSystem holds the logic and
    /// everything it can rebuild (the census, the precinct plan, the model config).
    ///
    /// Only types from the core, the model and the game belong here: a hot-module type would be a different type
    /// after a reload.
    /// </summary>
    public sealed class ElectionSession
    {
        /// <summary>A ledger read from a save, waiting for the load of that save asset to complete.</summary>
        public sealed class StagedRestore
        {
            public Hash128 Source;
            public ElectionLedger Ledger;
            /// <summary>The save's format version.</summary>
            public int Format;
            /// <summary>Its district ids already mapped (format v3+), or null to match districts by name.</summary>
            public DistrictRemap Districts;
        }

        public ElectionLedger Ledger { get; set; } = new ElectionLedger();
        private StagedRestore m_Staged;
        private (Hash128 Source, NewerSaveData Data) m_StagedNewer;

        /// <summary>
        /// Election data from a newer Election Atlas in the loaded save, which this build can't read. While it's set, saves
        /// write it back unchanged instead of this build's elections, and the panel says so.
        /// </summary>
        public NewerSaveData NewerSave { get; private set; }
        public Hash128 LoadedSource { get; set; }
        /// <summary>Whether a city is open. Kept by the core, so saving works with no hot module loaded.</summary>
        public bool InGame { get; private set; }
        private bool m_LoadComplete;

        /// <summary>The ledger data <see cref="CompleteLoad"/> took from the loaded save; null when it had none.</summary>
        public StagedRestore Restored { get; private set; }

        /// <summary>
        /// Set by ElectionSystem once it has taken in the current load, cleared on preload: when a hot reload replays the
        /// load for the city that's already open, the new build carries on instead of treating it as a new city.
        /// </summary>
        public bool LoadHandled { get; set; }
        public string LoadedSaveName { get; set; }

        /// <summary>Bumped whenever something the panel shows changes, so the UI only rebuilds then.</summary>
        public int DataVersion { get; set; }

        /// <summary>The latest poll (in memory only), with district names in the same order.</summary>
        public PollResult LatestPoll { get; set; }
        public string[] LatestPollDistrictNames { get; set; }
        public DistrictInfo[] LatestPollDistricts { get; set; }

        /// <summary>Set when an election result comes in; the UI opens the panel and clears it.</summary>
        public ResultNotice PendingResultNotice { get; set; }

        /// <summary>Dev builds: months added to the game date, to test the schedule without waiting.</summary>
        public int DevMonthOffset { get; set; }

        public GovernmentState LastGateState { get; set; }

        /// <summary>A poll or election the calendar already counted and that waits for a census read.</summary>
        public bool PendingPoll { get; set; }
        public bool PendingElection { get; set; }
        public int PendingMonth { get; set; }

        /// <summary>Each district's current profile (by district id), from the latest read.</summary>
        public Dictionary<long, DistrictProfile> Profiles { get; } = new Dictionary<long, DistrictProfile>();

        /// <summary>Elections whose precinct returns are still being counted on worker threads.</summary>
        public List<(ElectionSnapshot Election, Task<PrecinctSnapshot[]> Results)> PrecinctCounts { get; } =
            new List<(ElectionSnapshot, Task<PrecinctSnapshot[]>)>();

        /// <summary>
        /// Set by ElectionSystem while it runs: brings the ledger up to date before a save (finished precinct counts,
        /// the City Hall state). Without it (no hot module loaded) the ledger is saved as it is.
        /// </summary>
        public Action PrepareForSave { get; set; }

        /// <summary>
        /// Stage a ledger for the save asset the game is reading, or clear the staged one (<paramref name="ledger"/>
        /// null, or not a city load).
        /// </summary>
        public void StageRestore(Context context, ElectionLedger ledger, int format, DistrictRemap districts)
        {
            m_Staged = ledger != null && context.purpose == Purpose.LoadGame
                ? new StagedRestore { Source = context.instigatorGuid, Ledger = ledger, Format = format, Districts = districts }
                : null;
            m_StagedNewer = default;
        }

        /// <summary>Stage election data from a newer build for the save asset being read (the city itself starts with none).</summary>
        public void StageNewer(Context context, NewerSaveData data)
        {
            m_Staged = null;
            m_StagedNewer = data != null && context.purpose == Purpose.LoadGame ? (context.instigatorGuid, data) : default;
        }

        /// <summary>
        /// The game finished loading: adopts the staged ledger if it belongs to the save that was loaded. The store system
        /// and ElectionSystem both call this, since the order they hear about a load isn't guaranteed; the first call counts.
        /// </summary>
        public void CompleteLoad(Purpose purpose, GameMode mode)
        {
            if (m_LoadComplete) return;
            m_LoadComplete = true;
            InGame = mode == GameMode.Game;
            var newer = m_StagedNewer;
            m_StagedNewer = default;
            if (newer.Data != null && InGame && purpose == Purpose.LoadGame && LoadedSource != Hash128.Empty && newer.Source == LoadedSource)
            {
                NewerSave = newer.Data;
                DataVersion++;
            }

            var staged = m_Staged;
            m_Staged = null;
            if (staged == null) return;
            if (InGame && purpose == Purpose.LoadGame && LoadedSource != Hash128.Empty && staged.Source == LoadedSource)
            {
                Restored = staged;
                Ledger = staged.Ledger;
                DataVersion++;
            }
            else
                Mod.Log.Warn($"Election data for save asset {staged.Source} was ignored while loading {LoadedSource} ({purpose})");
        }

        /// <summary>
        /// The one place the lineup is resolved: the loaded city's own, which a city without one (new, or saved before
        /// format v4) takes from the default for new cities once and keeps (<see cref="ElectionLedger.Lineup"/>).
        /// </summary>
        public Party[] CurrentParties() => Ledger.Lineup(Mod.Settings?.DefaultParties() ?? Setting.TwoPartyPreset);

        /// <summary>A new city or save is loading: forget the last one (the staged restore is set after this).</summary>
        public void ResetForPreload()
        {
            InGame = false;
            m_LoadComplete = false;
            LoadHandled = false;
            m_Staged = null;
            m_StagedNewer = default;
            NewerSave = null;
            Restored = null;
            LoadedSource = Hash128.Empty;
            LoadedSaveName = null;
            Ledger = new ElectionLedger();
            PrecinctCounts.Clear();
            Profiles.Clear();
            PendingPoll = PendingElection = false;
            DevMonthOffset = 0;
            LatestPoll = null;
            LatestPollDistrictNames = null;
            LatestPollDistricts = null;
            PendingResultNotice = ResultNotice.None;
            DataVersion++;
        }
    }
}
