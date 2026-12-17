using System;
using ElectionAtlas.Model;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace ElectionAtlas
{
    // ElectionCadence, GoverningRule and TurnoutPreset live in ElectionAtlas.Model, which reads them.
    [FileLocation(Mod.Id)]
#if DEV_TOOLS
    [SettingsUIGroupOrder(kScheduleGroup, kRulesGroup, kSaveGroup, kDebugGroup)]
    [SettingsUIShowGroupName(kScheduleGroup, kRulesGroup, kSaveGroup, kDebugGroup)]
#else
    [SettingsUIGroupOrder(kScheduleGroup, kRulesGroup, kSaveGroup)]
    [SettingsUIShowGroupName(kScheduleGroup, kRulesGroup, kSaveGroup)]
#endif
    public sealed class Setting : ModSetting
    {
        public const string kSection = "Main";
        public const string kScheduleGroup = "Schedule";
        public const string kRulesGroup = "Rules";
        public const string kSaveGroup = "Saving";
        public const string kDebugGroup = "Debug";

        // The game never calls SetDefaults on its own (neither ModSetting nor Setting does in its constructor), so a
        // value missing from the settings file would otherwise stay at the C# default (false, or an enum's first value).
        public Setting(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        [SettingsUISection(kSection, kScheduleGroup)]
        public ElectionCadence Cadence { get; set; }

        [SettingsUISection(kSection, kScheduleGroup)]
        public bool PauseWithoutCityHall { get; set; }

        [SettingsUISection(kSection, kScheduleGroup)]
        public ResultReveal ResultReveal { get; set; }

        [SettingsUISection(kSection, kScheduleGroup)]
        public ElectionDayPace ElectionDayPace { get; set; }

        [SettingsUISection(kSection, kScheduleGroup)]
        public bool ElectionNotifications { get; set; }

        /// <summary>Whether new elections record precinct shapes and returns (map legend: Districts / Precincts). Defaults to on.</summary>
        [SettingsUISection(kSection, kScheduleGroup)]
        public bool PrecinctMaps { get; set; }

        [SettingsUISection(kSection, kRulesGroup)]
        public GoverningRule GoverningRule { get; set; }

        [SettingsUISection(kSection, kRulesGroup)]
        public TurnoutPreset TurnoutPreset { get; set; }

        [SettingsUISection(kSection, kRulesGroup)]
        public PlaceEffects PlaceEffects { get; set; }

        /// <summary>Whether approval (and so votes) reacts to what the government does and how the city is doing. Defaults to on.</summary>
        [SettingsUISection(kSection, kRulesGroup)]
        public bool GovernmentActions { get; set; }

        [SettingsUISection(kSection, kRulesGroup)]
        public ActionSensitivity ActionSensitivity { get; set; }

        /// <summary>
        /// The default party lineup for new cities and for saves from before per-city lineups (format v4); each city
        /// keeps its own in its save (ElectionLedger.Parties). Its name is from when this was the only lineup, so the
        /// lineup players already had becomes their default.
        /// </summary>
        [SettingsUIHidden]
        public string CustomPartyLineup { get; set; }

        internal static readonly Party[] TwoPartyPreset = SampleParties.Two();
        internal static readonly Party[] FourPartyPreset = SampleParties.Four();
        private string m_ReadPartyLineup;
        private Party[] m_DefaultParties;

        /// <summary>The default lineup for new cities: the saved one, or two parties when none is saved.</summary>
        internal Party[] DefaultParties()
        {
            if (!string.Equals(CustomPartyLineup, m_ReadPartyLineup, StringComparison.Ordinal))
            {
                m_ReadPartyLineup = CustomPartyLineup;
                m_DefaultParties = null;
                if (!string.IsNullOrEmpty(m_ReadPartyLineup))
                {
                    try { m_DefaultParties = PartyLineupSettings.ReadSaved(m_ReadPartyLineup); }
                    catch (FormatException ex) { Mod.Log.Warn($"Using two parties as the default lineup. {ex.Message}"); }
                }
            }
            return m_DefaultParties ?? TwoPartyPreset;
        }

        internal void SaveDefaultParties(Party[] parties)
        {
            string previous = CustomPartyLineup;
            CustomPartyLineup = PartyLineupSettings.Write(parties);
            try { ApplyAndSave(); }
            catch { CustomPartyLineup = previous; throw; }
        }

        /// <summary>Whether the next city save includes election history. Defaults to on.</summary>
        [SettingsUISection(kSection, kSaveGroup)]
        public bool SaveElectionData { get; set; }

#if DEV_TOOLS
        /// <summary>Spike 3. Read once at mod load, so changing it needs a game restart.</summary>
        [SettingsUISection(kSection, kDebugGroup)]
        public bool SaveProbe { get; set; }
#endif

        public override void SetDefaults()
        {
            Cadence = ElectionCadence.EveryYear;
            PauseWithoutCityHall = true;
            ResultReveal = ResultReveal.ElectionDay;
            ElectionDayPace = ElectionDayPace.CityClock;
            ElectionNotifications = true;
            PrecinctMaps = true;
            GoverningRule = GoverningRule.PopularVote;
            TurnoutPreset = TurnoutPreset.UsGeneral;
            PlaceEffects = PlaceEffects.On;
            GovernmentActions = true;
            ActionSensitivity = ActionSensitivity.Normal;
            CustomPartyLineup = null;
            SaveElectionData = true;
#if DEV_TOOLS
            SaveProbe = false;
#endif
        }
    }
}
