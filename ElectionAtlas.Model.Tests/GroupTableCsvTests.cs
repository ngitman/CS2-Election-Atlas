using System;
using System.IO;
using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class GroupTableCsvTests
    {
        /// <summary>A random city whose groups have place measurements and whose districts have profiles.</summary>
        private static GroupTable WithPlaces(GroupTable table)
        {
            var groups = table.Groups.Select(g => new VoterGroup(g.District, g.Age, g.Education, g.WealthBand, g.Job, g.Count,
                g.AvgHappiness, 0.05f + 0.7f * g.District + 0.01f * g.Education, 2000f * (g.District + 1) + 13.37f * g.WealthBand));
            var profiles = Enumerable.Range(0, table.DistrictCount).Select(d => (DistrictProfile)(d % Enum.GetValues(typeof(DistrictProfile)).Length)).ToArray(); // every profile, Town and Agricultural included
            return new GroupTable(table.DistrictCount, groups, profiles);
        }

        [Fact]
        public void RoundTrip_KeepsTheNewerProfiles()
        {
            var table = WithPlaces(TestCity.Random(districts: 2, seed: 3)).WithProfiles(new[] { DistrictProfile.Agricultural, DistrictProfile.Town });
            var sw = new StringWriter();
            GroupTableCsv.Write(sw, table, new[] { "Moshava", "Hatulya" }, "New Roxbury");
            Assert.Contains("# profile 0: Agricultural", sw.ToString());
            var back = GroupTableCsv.Read(new StringReader(sw.ToString()), out _, out _);
            Assert.Equal(table.Profiles, back.Profiles);
        }

        [Fact]
        public void RoundTrip_KeepsEveryGroupDistrictNameAndProfile()
        {
            var table = WithPlaces(TestCity.Random(districts: 4, seed: 9));
            var names = new[] { "Downtown", "Harbor, East", "Old Town", "Hills" };

            var sw = new StringWriter();
            GroupTableCsv.Write(sw, table, names, "Test City, 2026-11-21");
            var back = GroupTableCsv.Read(new StringReader(sw.ToString()), out var names2, out var source);

            Assert.Equal(table.DistrictCount, back.DistrictCount);
            Assert.Equal(table.TotalVoters, back.TotalVoters);
            Assert.Equal(table.Groups.Count, back.Groups.Count);
            Assert.Contains(back.Groups, g => g.Age == AgeBand.Adult && g.Job == JobSector.Student);
            Assert.Equal(names, names2);
            Assert.Equal("Test City, 2026-11-21", source);
            Assert.Equal(table.Profiles, back.Profiles);

            for (int i = 0; i < table.Groups.Count; i++)
            {
                var a = table.Groups[i];
                var b = back.Groups[i];
                Assert.Equal((a.District, a.Age, a.Education, a.WealthBand, a.Job, a.Count), (b.District, b.Age, b.Education, b.WealthBand, b.Job, b.Count));
                Assert.InRange(Math.Abs(a.AvgHappiness - b.AvgHappiness), 0f, 0.001f);                   // 3 decimals
                Assert.InRange(Math.Abs(a.AvgHousingDensity - b.AvgHousingDensity), 0f, 0.0001f);        // 4 decimals
                Assert.InRange(Math.Abs(a.AvgRegionalPopulation - b.AvgRegionalPopulation), 0f, 0.051f); // 1 decimal
            }
        }

        [Fact]
        public void RoundTrip_GivesTheSameElection()
        {
            var table = WithPlaces(TestCity.Random(districts: 6, seed: 4));
            var sw = new StringWriter();
            GroupTableCsv.Write(sw, table, null, null);
            var back = GroupTableCsv.Read(new StringReader(sw.ToString()), out _, out _);

            var cfg = new ModelConfig();
            cfg.Lean.HousingSocial = -0.2f;
            cfg.Lean.RegionalSocial = -0.2f;
            cfg.Lean.ProfileStrength = 1f;
            var a = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, 1);
            var b = ElectionModel.RunElection(back, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, 1);

            // Traits are written rounded, so allow a vote or two of rounding per district.
            Assert.All(a.Districts.Zip(b.Districts, (x, y) => Math.Abs(x.Votes - y.Votes)), diff => Assert.InRange(diff, 0, 2));
        }

        [Fact]
        public void Read_V1File_HasNoPlaceMeasurements_SoThePlaceTermsAreNeutral()
        {
            string csv = string.Join("\n",
                GroupTableCsv.MagicV1,
                "# source: an export from before the place columns",
                "# district 0: Downtown",
                "# district 1: Hills",
                "district,age,education,wealth,job,count,avgHappiness",
                "0,Adult,1,0,Industrial,500,55",
                "0,Adult,4,3,Office,200,61.5",
                "1,Elderly,3,3,Retired,300,48.25",
                "");
            var table = GroupTableCsv.Read(new StringReader(csv), out var names, out var source);

            Assert.Equal(new[] { "Downtown", "Hills" }, names);
            Assert.Equal(1000, table.TotalVoters);
            Assert.All(table.Groups, g => Assert.Equal((0f, 0f), (g.AvgHousingDensity, g.AvgRegionalPopulation)));
            Assert.All(table.Profiles, p => Assert.Equal(DistrictProfile.Unknown, p));

            var plain = new ModelConfig();
            var placed = new ModelConfig();
            placed.Lean.HousingSocial = placed.Lean.HousingEconomic = -0.5f;
            placed.Lean.RegionalSocial = placed.Lean.RegionalEconomic = -0.5f;
            placed.Lean.ProfileStrength = 1f;
            var a = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, plain, 3);
            var b = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, placed, 3);
            Assert.Equal(a.PartyVotes, b.PartyVotes);
            Assert.Equal(a.Districts.Select(d => d.PartyVotes), b.Districts.Select(d => d.PartyVotes));

            // Fixed centres too: an unmeasured group is not "very sparse".
            placed.Lean.HousingCenter = 0.1f;
            placed.Lean.RegionalCenter = 20000f;
            var c = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, placed, 3);
            Assert.Equal(a.Districts.Select(d => d.PartyVotes), c.Districts.Select(d => d.PartyVotes));
        }

        [Fact]
        public void Read_RejectsFilesWithoutTheHeader()
        {
            Assert.Throws<FormatException>(() => GroupTableCsv.Read(new StringReader("district,age\n0,Adult"), out _, out _));
        }

        [Fact]
        public void Read_RejectsTheWrongNumberOfFieldsForTheVersion()
        {
            string v1Row = "0,Adult,2,1,Commercial,10,50";
            var ex = Assert.Throws<FormatException>(() => GroupTableCsv.Read(new StringReader(GroupTableCsv.Magic + "\n" + v1Row), out _, out _));
            Assert.Contains("expected 9 fields", ex.Message);
        }

        [Fact]
        public void Read_ReportsTheBadLine()
        {
            string csv = GroupTableCsv.Magic + "\n0,Adult,2,1,Commercial,10,50,0.5,1000\n0,Adult,9,1,Commercial,10,50,0.5,1000\n";
            var ex = Assert.Throws<FormatException>(() => GroupTableCsv.Read(new StringReader(csv), out _, out _));
            Assert.Contains("Line 3", ex.Message);
        }

        [Fact]
        public void Read_RejectsUnknownProfiles()
        {
            string csv = GroupTableCsv.Magic + "\n# profile 0: Downtownish\n0,Adult,2,1,Commercial,10,50,0.5,1000\n";
            var ex = Assert.Throws<FormatException>(() => GroupTableCsv.Read(new StringReader(csv), out _, out _));
            Assert.Contains("Line 2", ex.Message);
        }

        [Fact]
        public void Read_RejectsUnsupportedAgeBandNumbers()
        {
            string csv = GroupTableCsv.MagicV1 + "\n0,2,2,1,Commercial,10,50\n";
            var ex = Assert.Throws<FormatException>(() => GroupTableCsv.Read(new StringReader(csv), out _, out _));
            Assert.Contains("Line 2", ex.Message);
            Assert.Contains("age", ex.Message);
        }
    }
}
