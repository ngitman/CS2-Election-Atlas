using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Colossal;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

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
        public StagedRestore Restore { get; set; }
        public Hash128 LoadedSource { get; set; }
        public bool InGame { get; set; }
        /// <summary>Set once a load has completed, cleared on preload: a hot reload's replayed load is not a new city.</summary>
        public bool LoadComplete { get; set; }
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
            Restore = ledger != null && context.purpose == Purpose.LoadGame
                ? new StagedRestore { Source = context.instigatorGuid, Ledger = ledger, Format = format, Districts = districts }
                : null;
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
            LoadComplete = false;
            Restore = null;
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
