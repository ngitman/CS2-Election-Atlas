using System.Collections.Generic;
using ElectionAtlas.Model;
using Colossal;

namespace ElectionAtlas
{
    public sealed class LocaleEN : IDictionarySource
    {
        private readonly Setting m_Setting;

        public LocaleEN(Setting setting)
        {
            m_Setting = setting;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var entries = new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), "Election Atlas" },
                { m_Setting.GetOptionTabLocaleID(Setting.kSection), "Main" },

                { m_Setting.GetOptionGroupLocaleID(Setting.kScheduleGroup), "Schedule" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kRulesGroup), "Rules" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.Cadence)), "Election cadence" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.Cadence)), "How often the city holds an election, in in-game years." },
                { m_Setting.GetEnumValueLocaleID(ElectionCadence.EveryYear), "Every year" },
                { m_Setting.GetEnumValueLocaleID(ElectionCadence.EveryTwoYears), "Every 2 years" },
                { m_Setting.GetEnumValueLocaleID(ElectionCadence.EveryFourYears), "Every 4 years" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.PauseWithoutCityHall)), "Pause elections without a City Hall" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.PauseWithoutCityHall)), "Elections only run while the city has a City Hall. History is kept while paused." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ResultReveal)), "Election results" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ResultReveal)), "Open final results or follow scheduled elections on the city clock. Past elections can be replayed from History." },
                { m_Setting.GetEnumValueLocaleID(ResultReveal.AllAtOnce), "Show final results" },
                { m_Setting.GetEnumValueLocaleID(ResultReveal.ElectionDay), "Watch Election Day" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ElectionDayPace)), "Election Day pace" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ElectionDayPace)), "City clock: polls open at 7 AM and close at 7 PM in game time, and the count runs until midnight. Faster: each hour and each round of returns takes a few seconds, whatever the city's speed." },
                { m_Setting.GetEnumValueLocaleID(ElectionDayPace.CityClock), "City clock" },
                { m_Setting.GetEnumValueLocaleID(ElectionDayPace.Fast), "Faster" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ElectionNotifications)), "Election notifications" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ElectionNotifications)), "During Election Day, show a button next to Chirper that opens the live count, and a notice when the polls close and when the results are in. With Show final results, only the results notice appears." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.PrecinctMaps)), "Precinct maps" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.PrecinctMaps)), "New elections record each precinct's boundaries and results, so the map can switch between districts and precincts. Turn off to skip that work and keep saves smaller. Precincts already recorded stay on the map." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.GoverningRule)), "Who governs" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.GoverningRule)), "Popular vote: the largest citywide share governs. Most districts: the party that wins the most districts governs; a tie goes to the popular vote." },
                { m_Setting.GetEnumValueLocaleID(GoverningRule.PopularVote), "Popular vote" },
                { m_Setting.GetEnumValueLocaleID(GoverningRule.MostDistricts), "Most districts" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.TurnoutPreset)), "Turnout preset" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.TurnoutPreset)), "The real-world turnout pattern the simulation is calibrated to." },
                { m_Setting.GetEnumValueLocaleID(TurnoutPreset.UsMunicipal), "US municipal (~25%)" },
                { m_Setting.GetEnumValueLocaleID(TurnoutPreset.UsGeneral), "US general (~65%)" },
                { m_Setting.GetEnumValueLocaleID(TurnoutPreset.UkGeneral), "UK general (~67%)" },
                { m_Setting.GetEnumValueLocaleID(TurnoutPreset.Nordic), "Nordic (~80%)" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.PlaceEffects)), "Where voters live" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.PlaceEffects)), "On: dense neighbourhoods lean left and sprawling or remote ones lean right, and a whole city leans by how built-up and big it is, on top of who its voters are. Off: only age, education, wealth and job count." },
                { m_Setting.GetEnumValueLocaleID(PlaceEffects.On), "Shapes the vote" },
                { m_Setting.GetEnumValueLocaleID(PlaceEffects.Off), "Ignored" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.GovernmentActions)), "Government actions affect approval" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.GovernmentActions)), "On: voters react to budgets, taxes, fees and service buildings closing or opening, and to unemployment, services, rent, commutes and homelessness. Those who rely on a service or pay a tax react most, and approval carries into the next election. Off: approval follows happiness and the City Hall only." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ActionSensitivity)), "How strongly voters react" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ActionSensitivity)), "How far government actions and the state of the city move approval. Mild is half of normal, strong is half as much again." },
                { m_Setting.GetEnumValueLocaleID(ActionSensitivity.Mild), "Mild" },
                { m_Setting.GetEnumValueLocaleID(ActionSensitivity.Normal), "Normal" },
                { m_Setting.GetEnumValueLocaleID(ActionSensitivity.Strong), "Strong" },

                { m_Setting.GetOptionGroupLocaleID(Setting.kSaveGroup), "Saving" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.SaveElectionData)), "Save election data in the city" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.SaveElectionData)), "Keeps the city's parties, elections, polls and the government's state in your save. A save written without it loads with the default parties and no election history. A save written with it still loads without the mod: the game skips the election data. Applies the next time you save." },
            };

#if DEV_TOOLS
            entries[m_Setting.GetOptionGroupLocaleID(Setting.kDebugGroup)] = "Debug (development builds only)";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.SaveProbe))] = "Save probe (spike 3)";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.SaveProbe))] =
                "Tests whether the game saves data from a mod's own system. Takes effect after a restart. Use only on a copy of a city: the save may not load once the probe is gone.";
#endif
            return entries;
        }

        public void Unload()
        {
        }
    }
}
