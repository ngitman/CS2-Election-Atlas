using System;
using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>
    /// Each city keeps its own party lineup (save format v4). The save stores the lineup as the text
    /// <see cref="PartyLineupSettings.Write"/> produces and reads it back with <see cref="PartyLineupSettings.ReadSaved"/>;
    /// a load starts from a fresh <see cref="ElectionLedger"/> (or the one read from the save), and
    /// <see cref="ElectionLedger.Lineup"/> resolves what the city uses.
    /// </summary>
    public class CityLineupTests
    {
        private static readonly Party[] CityA =
        {
            new Party("left", "Civic Alliance", 0x9988AA, new Position(-0.35f, 0.15f)),
            new Party("right", "Harbour Party", 0x3355CC, new Position(0.72f, 0.4f)),
            new Party("0f8fad5bd9cb469fa16570867728950e", "Parti des Érables", 0x2E9E5B, new Position(-0.05f, -0.9f)),
        };

        private static readonly Party[] CityB = SampleParties.Four();

        /// <summary>What ElectionStoreSystem writes for a city: its lineup's text.</summary>
        private static string Save(ElectionLedger city) => PartyLineupSettings.Write(city.Parties);

        /// <summary>
        /// What a load gives ElectionSystem: preload's fresh ledger, or the one read from the save, whose lineup is
        /// null for a save without one (v1–v3, or a new city).
        /// </summary>
        private static ElectionLedger Load(string savedLineup) =>
            new ElectionLedger { Parties = savedLineup == null ? null : PartyLineupSettings.ReadSaved(savedLineup) };

        [Fact]
        public void LineupSurvivesTheSaveTextExactly()
        {
            var city = new ElectionLedger { Parties = CityA };
            var loaded = Load(Save(city));
            AssertLineup(CityA, loaded.Lineup(SampleParties.Two()));
        }

        [Fact]
        public void OldSaveAdoptsTheDefaultAndItsNextSaveKeepsIt()
        {
            var defaults = SampleParties.Four();
            var oldSave = Load(null);
            Assert.Null(oldSave.Parties);

            AssertLineup(defaults, oldSave.Lineup(defaults));
            Assert.Same(oldSave.Parties, oldSave.Lineup(defaults));

            var reloaded = Load(Save(oldSave));
            AssertLineup(defaults, reloaded.Lineup(SampleParties.Two()));
        }

        [Fact]
        public void TwoCitiesSwitchedBothWaysKeepTheirOwnLineups()
        {
            var defaults = SampleParties.Two();
            string saveA = Save(new ElectionLedger { Parties = CityA });
            string saveB = Save(new ElectionLedger { Parties = CityB });

            var a = Load(saveA);
            AssertLineup(CityA, a.Lineup(defaults));

            // Rename a party in city A: its id stays, so incumbency carries over. Then save and switch to B.
            a.GoverningPartyId = "left";
            var renamed = CityA.Select(p => p.Id == "left" ? new Party(p.Id, "Civic Union", p.Color, p.Position) : p).ToArray();
            a.Parties = PartyLineupSettings.ReadDraft(PartyLineupSettings.Write(renamed), a.Lineup(defaults));
            Assert.Equal("Civic Union", a.Lineup(defaults).Single(p => p.Id == a.GoverningPartyId).Name);
            saveA = Save(a);

            AssertLineup(CityB, Load(saveB).Lineup(defaults));
            AssertLineup(renamed, Load(saveA).Lineup(defaults));
            AssertLineup(CityB, Load(saveB).Lineup(defaults));

            // A city without a lineup, loaded after both, gets the default rather than either city's parties.
            AssertLineup(defaults, Load(null).Lineup(defaults));
        }

        [Fact]
        public void ChangingTheDefaultLeavesExistingCitiesAlone()
        {
            var oldDefault = SampleParties.Two();
            var newDefault = SampleParties.Four();

            var ownLineup = Load(Save(new ElectionLedger { Parties = CityA }));
            var adoptedOld = Load(null);
            adoptedOld.Lineup(oldDefault);

            AssertLineup(CityA, ownLineup.Lineup(newDefault));
            AssertLineup(oldDefault, adoptedOld.Lineup(newDefault));
            AssertLineup(oldDefault, Load(Save(adoptedOld)).Lineup(newDefault));
            AssertLineup(newDefault, Load(null).Lineup(newDefault));
        }

        [Fact]
        public void LineupNeedsADefault()
        {
            Assert.Throws<ArgumentNullException>(() => new ElectionLedger().Lineup(null));
        }

        private static void AssertLineup(Party[] expected, Party[] actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].Id, actual[i].Id);
                Assert.Equal(expected[i].Name, actual[i].Name);
                Assert.Equal(expected[i].Color, actual[i].Color);
                Assert.Equal(expected[i].Position, actual[i].Position);
            }
        }
    }
}
