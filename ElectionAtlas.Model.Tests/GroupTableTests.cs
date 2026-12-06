using System;
using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class GroupTableTests
    {
        [Fact]
        public void GroupKey_RoundTripsEverySlot()
        {
            const int districts = 3;
            var seen = new bool[districts * GroupKey.SlotsPerDistrict];

            for (int d = 0; d < districts; d++)
            for (int a = 0; a < GroupKey.AgeBands; a++)
            for (int e = 0; e < GroupKey.EducationLevels; e++)
            for (int w = 0; w < GroupKey.WealthBands; w++)
            for (int j = 0; j < GroupKey.JobSectors; j++)
            {
                int key = GroupKey.Encode(d, (AgeBand)a, e, w, (JobSector)j);
                Assert.InRange(key, 0, seen.Length - 1);
                Assert.False(seen[key], $"key {key} produced twice");
                seen[key] = true;

                GroupKey.Decode(key, out int d2, out AgeBand a2, out int e2, out int w2, out JobSector j2);
                Assert.Equal((d, a, e, w, j), (d2, (int)a2, e2, w2, (int)j2));
            }

            Assert.Equal(GroupKey.JobSectors, Enum.GetValues<JobSector>().Length);
            Assert.Equal(240, GroupKey.SlotsPerDistrict);
        }

        /// <summary>Adds members as the census does: one per (happiness, homes per cell, residents around); 0 = not measured.</summary>
        private static void AddMembers(ref GroupSums sums, int happiness, float density, float regional, int members)
        {
            for (int i = 0; i < members; i++)
                sums.Add(happiness, density > 0f ? (float)Math.Log(density) : 0f, density > 0f,
                    regional > 0f ? (float)Math.Log(regional) : 0f, regional > 0f);
        }

        [Fact]
        public void FromSlots_KeepsOnlyFilledSlots_AndAveragesEachTrait()
        {
            var slots = new GroupSums[2 * GroupKey.SlotsPerDistrict];
            int a = GroupKey.Encode(0, AgeBand.Adult, 2, 1, JobSector.Office);
            int b = GroupKey.Encode(1, AgeBand.Elderly, 0, 3, JobSector.Retired);
            AddMembers(ref slots[a], 70, 4f, 160000f, 2);    // towers
            AddMembers(ref slots[a], 71, 1f, 90000f, 2);     // row houses: happiness 70.5, homes/cell 2 (geometric)
            AddMembers(ref slots[b], 40, 0.08f, 9000f, 9);   // detached houses
            AddMembers(ref slots[b], 40, 0f, 0f, 1);         // a home without measurements: left out of the place averages

            var profiles = new[] { DistrictProfile.UrbanCore, DistrictProfile.Rural };
            var table = GroupTable.FromSlots(2, slots, profiles);

            Assert.Equal(2, table.Groups.Count);
            Assert.Equal(14, table.TotalVoters);
            Assert.Equal(DistrictProfile.Rural, table.Profile(1));
            Assert.Equal(DistrictProfile.Unknown, table.Profile(2)); // out of range

            var ga = table.Groups[0];
            Assert.Equal((0, AgeBand.Adult, 2, 1, JobSector.Office, 4), (ga.District, ga.Age, ga.Education, ga.WealthBand, ga.Job, ga.Count));
            Assert.Equal(70.5f, ga.AvgHappiness, 3);
            Assert.Equal(2f, ga.AvgHousingDensity, 4);         // sqrt(4 x 1), not the plain mean 2.5
            Assert.Equal(120000f, ga.AvgRegionalPopulation, 0); // sqrt(160,000 x 90,000)

            var gb = table.Groups[1];
            Assert.Equal((1, AgeBand.Elderly, JobSector.Retired, 10), (gb.District, gb.Age, gb.Job, gb.Count));
            Assert.Equal(40f, gb.AvgHappiness, 3);
            Assert.Equal(0.08f, gb.AvgHousingDensity, 4);
            Assert.Equal(9000f, gb.AvgRegionalPopulation, 0);
        }

        [Fact]
        public void PlaceAverages_AreTheSame_WhetherGroupedByDistrictOrByPrecinct()
        {
            // One district: the same office workers, half in towers and half in houses. Grouped by district they are one
            // group; grouped by precinct (towers, houses) they are two. Precincts will recompute group averages this way.
            int slot = GroupKey.Encode(0, AgeBand.Adult, 3, 2, JobSector.Office);
            var district = new GroupSums[GroupKey.SlotsPerDistrict];
            var precincts = new GroupSums[2 * GroupKey.SlotsPerDistrict];
            AddMembers(ref district[slot], 60, 6f, 300000f, 30);
            AddMembers(ref district[slot], 60, 0.09f, 40000f, 70);
            AddMembers(ref precincts[slot], 60, 6f, 300000f, 30);
            AddMembers(ref precincts[GroupKey.SlotsPerDistrict + slot], 60, 0.09f, 40000f, 70);

            var byDistrict = GroupTable.FromSlots(1, district);
            var byPrecinct = GroupTable.FromSlots(2, precincts);

            // The city's average, which the place terms are measured from, doesn't depend on the grouping, and nor do the
            // centres the inferred culture moves it to.
            Assert.Equal(byDistrict.Traits.LogHousingDensity, byPrecinct.Traits.LogHousingDensity, 5);
            Assert.Equal(byDistrict.Traits.LogRegionalPopulation, byPrecinct.Traits.LogRegionalPopulation, 5);
            var culture = new LeanWeights { HousingCenter = 0.3f, HousingCulture = 0.4f, RegionalCenter = 60000f, RegionalCulture = 0.4f };
            Assert.Equal(PlaceCenters.Of(culture, byDistrict.Traits).LogHousingDensity, PlaceCenters.Of(culture, byPrecinct.Traits).LogHousingDensity, 5);
            Assert.Equal(PlaceCenters.Of(culture, byDistrict.Traits).LogRegionalPopulation, PlaceCenters.Of(culture, byPrecinct.Traits).LogRegionalPopulation, 5);

            // The district group sits exactly at its members' mean on the log scale, between the two precincts.
            var g = byDistrict.Groups[0];
            Assert.Equal((float)(0.3 * Math.Log(6) + 0.7 * Math.Log(0.09)), g.LogHousingDensity, 5);
            Assert.Equal(6f, byPrecinct.Groups[0].AvgHousingDensity, 3);
            Assert.Equal(0.09f, byPrecinct.Groups[1].AvgHousingDensity, 4);
        }

        [Fact]
        public void Traits_AreTheVoterWeightedAverageOnTheLogScale()
        {
            var table = new GroupTable(1, new[]
            {
                TestCity.Group(count: 300, housingDensity: 4f, regionalPopulation: 100000f),
                TestCity.Group(count: 100, housingDensity: 0.25f, regionalPopulation: 10000f, education: 3),
            });

            // ln: (300 x ln 4 + 100 x ln 0.25) / 400 = 0.5 ln 4, so the geometric mean is 2.
            Assert.Equal(2f, table.Traits.HousingDensity, 3);
            Assert.Equal((float)Math.Exp((3 * Math.Log(100000) + Math.Log(10000)) / 4), table.Traits.RegionalPopulation, 0);
        }

        [Fact]
        public void TraitsByDistrict_AreEachDistrictsOwnAverage_InOnePass()
        {
            var groups = new[]
            {
                TestCity.Group(count: 300, housingDensity: 4f, regionalPopulation: 100000f),
                TestCity.Group(count: 100, housingDensity: 0.25f, regionalPopulation: 10000f, education: 3),
                TestCity.Group(count: 50, housingDensity: 0.1f, regionalPopulation: 5000f, district: 2),
                TestCity.Group(count: 20, district: 2, education: 4), // unmeasured: left out of district 2's averages
            };
            var byDistrict = CityTraits.ByDistrict(groups, 3);

            Assert.Equal(3, byDistrict.Length);
            Assert.Equal(CityTraits.Of(groups.Take(2).ToArray()), byDistrict[0]);
            Assert.Equal(default(CityTraits), byDistrict[1]); // no groups
            Assert.Equal(0.1f, byDistrict[2].HousingDensity, 4);
            Assert.Equal(5000f, byDistrict[2].RegionalPopulation, 0);
        }

        [Fact]
        public void WithProfiles_KeepsTheGroupsAndAverages()
        {
            var table = new GroupTable(2, new[] { TestCity.Group(housingDensity: 2f, regionalPopulation: 9000f), TestCity.Group(district: 1) });
            var profiled = table.WithProfiles(new[] { DistrictProfile.Town, DistrictProfile.Agricultural });

            Assert.Same(table.Groups, profiled.Groups);
            Assert.Equal(table.Traits, profiled.Traits);
            Assert.Equal(table.TotalVoters, profiled.TotalVoters);
            Assert.Equal(new[] { DistrictProfile.Town, DistrictProfile.Agricultural }, profiled.Profiles);
            Assert.All(table.Profiles, p => Assert.Equal(DistrictProfile.Unknown, p)); // the original is unchanged
            Assert.Throws<ArgumentException>(() => table.WithProfiles(new[] { DistrictProfile.Urban }));
        }

        [Fact]
        public void Constructor_NeedsOneProfilePerDistrict()
        {
            Assert.Throws<ArgumentException>(() => new GroupTable(2, new[] { TestCity.Group() }, new[] { DistrictProfile.Urban }));
        }

        [Fact]
        public void Constructor_RejectsGroupsOutsideTheDistrictRange()
        {
            Assert.Throws<ArgumentException>(() => new GroupTable(1, new[] { TestCity.Group(district: 1) }));
        }

        [Fact]
        public void VoterGroup_ClampsHappiness()
        {
            Assert.Equal(100f, TestCity.Group(happiness: 140f).AvgHappiness);
            Assert.Equal(0f, TestCity.Group(happiness: -5f).AvgHappiness);
        }
    }
}
