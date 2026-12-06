using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>The place terms (housing density, regional population) and the district-profile residual.</summary>
    public class PlaceLeanTests
    {
        /// <summary>No place effects, with the original scales and no culture, so each test turns on only what it names.</summary>
        private static LeanWeights Bare()
        {
            var w = new LeanWeights().WithoutPlaceEffects();
            w.HousingScale = w.RegionalScale = 1.386f;
            w.HousingCenter = w.RegionalCenter = 0f;
            w.HousingCulture = w.RegionalCulture = 1f; // a centre a test sets is then fixed
            return w;
        }

        private static LeanWeights With(System.Action<LeanWeights> set)
        {
            var w = Bare();
            set(w);
            return w;
        }

        private static readonly LeanWeights Plain = Bare();

        /// <summary>The city average sits at 1 home per cell and 50,000 residents around.</summary>
        private static readonly CityTraits City = new CityTraits((float)Math.Log(1.0), (float)Math.Log(50000.0));

        private static VoterGroup At(float housing, float regional) =>
            TestCity.Group(housingDensity: housing, regionalPopulation: regional);

        private static Position Lean(in VoterGroup g, LeanWeights w, DistrictProfile place = DistrictProfile.Unknown) =>
            LeanIn(g, w, City, place);

        private static Position LeanIn(in VoterGroup g, LeanWeights w, in CityTraits city, DistrictProfile place) =>
            LeanModel.Lean(g, w, PlaceCenters.Of(w, city), place);

        [Fact]
        public void Defaults_AreTheSignedOffWeights()
        {
            // Owner sign-off, 2026-11-24: careers, housing, regional population and the inferred culture; no residual.
            var w = new LeanWeights();
            Assert.Equal((-0.2f, 0.2f), (w.OfficeSocial, w.IndustrialSocial));
            Assert.Equal((-0.35f, -0.28f, 6.9f), (w.HousingEconomic, w.HousingSocial, w.HousingScale));
            Assert.Equal((-0.08f, -0.13f, 2.77f), (w.RegionalEconomic, w.RegionalSocial, w.RegionalScale));
            Assert.Equal((1f, 0.3f, 100000f, 0.3f), (w.HousingCenter, w.HousingCulture, w.RegionalCenter, w.RegionalCulture));
            Assert.Equal(0f, w.ProfileStrength);
            Assert.Equal(1f, new ModelConfig().DirectionWeight); // mild directional voting, signed off the same day
        }

        [Fact]
        public void PlaceEffectsOff_ZeroesEveryPlaceTerm_AndOnKeepsTheModel()
        {
            var cfg = new ModelConfig();
            cfg.Lean.ProfileStrength = 1f;
            var off = cfg.For(PlaceEffects.Off);

            Assert.Same(cfg, cfg.For(PlaceEffects.On));
            Assert.Equal((0f, 0f, 0f, 0f, 0f), (off.Lean.HousingEconomic, off.Lean.HousingSocial, off.Lean.RegionalEconomic,
                off.Lean.RegionalSocial, off.Lean.ProfileStrength));
            Assert.Equal(cfg.Lean.OfficeSocial, off.Lean.OfficeSocial);  // who voters are still counts
            Assert.Equal(1f, cfg.Lean.ProfileStrength);                   // the original is untouched
            Assert.Equal(-0.35f, cfg.Lean.HousingEconomic);
        }

        [Fact]
        public void Housing_DenserHomesLeanLeftAndProgressive_SparserHomesTheOtherWay()
        {
            var w = With(w => { w.HousingEconomic = -0.2f; w.HousingSocial = -0.3f; });
            var baseline = Lean(At(1f, 50000f), Plain);
            var towers = Lean(At(5f, 50000f), w);
            var houses = Lean(At(0.08f, 50000f), w);

            Assert.True(towers.Economic < baseline.Economic && towers.Social < baseline.Social);
            Assert.True(houses.Economic > baseline.Economic && houses.Social > baseline.Social);
        }

        [Fact]
        public void Regional_FewerPeopleAroundLeansRightAndTraditional()
        {
            var w = With(w => { w.RegionalEconomic = -0.2f; w.RegionalSocial = -0.3f; });
            var baseline = Lean(At(1f, 50000f), Plain);
            var remote = Lean(At(1f, 3000f), w);
            var metro = Lean(At(1f, 400000f), w);

            Assert.True(remote.Economic > baseline.Economic && remote.Social > baseline.Social);
            Assert.True(metro.Economic < baseline.Economic && metro.Social < baseline.Social);
        }

        [Fact]
        public void AGroupAtTheCityAverage_GetsNoPlaceLean()
        {
            // Towers (4) and houses (0.25) in equal numbers: the city average is 1 home per cell, exactly on the log scale.
            var average = TestCity.Group(count: 50, education: 1, housingDensity: 1f, regionalPopulation: 50000f);
            var table = new GroupTable(1, new[]
            {
                TestCity.Group(count: 100, housingDensity: 4f, regionalPopulation: 50000f),
                TestCity.Group(count: 100, education: 3, housingDensity: 0.25f, regionalPopulation: 50000f),
                average,
            });
            var w = With(w => { w.HousingEconomic = -0.4f; w.HousingSocial = -0.4f; w.RegionalEconomic = -0.4f; w.RegionalSocial = -0.4f; });

            Assert.Equal(1f, table.Traits.HousingDensity);
            Assert.Equal(LeanIn(average, Plain, table.Traits, DistrictProfile.Unknown),
                LeanIn(average, w, table.Traits, DistrictProfile.Unknown));
            Assert.NotEqual(LeanIn(table.Groups[0], Plain, table.Traits, DistrictProfile.Unknown),
                LeanIn(table.Groups[0], w, table.Traits, DistrictProfile.Unknown));
        }

        [Fact]
        public void AGroupAtTheTableAverage_GetsNoPlaceLean()
        {
            // One group per city: it is the average, whatever its numbers.
            var g = At(3.7f, 123456f);
            var table = new GroupTable(1, new[] { g });
            var w = With(w => { w.HousingSocial = -0.4f; w.RegionalSocial = -0.4f; });
            Assert.Equal(LeanIn(g, Plain, table.Traits, DistrictProfile.Unknown), LeanIn(g, w, table.Traits, DistrictProfile.Unknown));
        }

        [Fact]
        public void FixedCenters_ReplaceTheCityAverage()
        {
            var w = With(w => { w.HousingSocial = -0.3f; w.HousingCenter = 0.1f; w.RegionalSocial = -0.3f; w.RegionalCenter = 20000f; });
            var atCenters = At(0.1f, 20000f);
            var towers = At(2f, 20000f);

            // The city average (1 home per cell, 50,000 people) no longer matters: houses at the centre get nothing,
            // while towers lean left even though the city is denser than they are in other tests.
            Assert.Equal(Lean(atCenters, Plain), Lean(atCenters, w));
            Assert.True(Lean(towers, w).Social < Lean(towers, Plain).Social);
            var denseCity = new CityTraits((float)Math.Log(8.0), (float)Math.Log(500000.0));
            Assert.Equal(Lean(atCenters, Plain), LeanIn(atCenters, w, denseCity, DistrictProfile.Unknown));
        }

        [Fact]
        public void Culture_MovesTheCentrePartWayFromTheCityTowardATypicalCity()
        {
            var city = new CityTraits((float)Math.Log(4.0), (float)Math.Log(200000.0));
            var none = PlaceCenters.Of(With(w => { w.HousingCenter = 0.5f; w.HousingCulture = 0f; w.RegionalCenter = 50000f; w.RegionalCulture = 0f; }), city);
            var some = PlaceCenters.Of(With(w => { w.HousingCenter = 0.5f; w.HousingCulture = 0.25f; w.RegionalCenter = 50000f; w.RegionalCulture = 0.5f; }), city);
            var all = PlaceCenters.Of(With(w => { w.HousingCenter = 0.5f; w.HousingCulture = 1f; w.RegionalCenter = 50000f; w.RegionalCulture = 1f; }), city);

            Assert.Equal(city.LogHousingDensity, none.LogHousingDensity);
            Assert.Equal(city.LogRegionalPopulation, none.LogRegionalPopulation);
            Assert.Equal((float)Math.Log(0.5), all.LogHousingDensity);
            Assert.Equal((float)(0.75 * Math.Log(4.0) + 0.25 * Math.Log(0.5)), some.LogHousingDensity, 5);
            Assert.Equal((float)(0.5 * Math.Log(200000.0) + 0.5 * Math.Log(50000.0)), some.LogRegionalPopulation, 4);

            // The shift is how far the city as a whole sits from its centre: positive for a denser, bigger city.
            Assert.Equal((float)(0.25 * (Math.Log(4.0) - Math.Log(0.5))), some.HousingCultureShift(city), 5);
            Assert.True(some.RegionalCultureShift(city) > 0f);
            Assert.Equal(0f, none.HousingCultureShift(city));
        }

        [Fact]
        public void Culture_ADenseMetroLeansLeftAsAWhole_ASmallSprawlingTownRight()
        {
            // The same residents, built two ways. Every group has the same place values within its city, so the
            // city's own geography adds nothing: any difference is the inferred culture.
            var residents = TestCity.Random(districts: 2, seed: 5).Groups;
            GroupTable Built(float density, float regional) => new GroupTable(2, residents.Select(g => new VoterGroup(g.District, g.Age,
                g.Education, g.WealthBand, g.Job, g.Count, g.AvgHappiness, density, regional)));
            var metro = Built(5f, 400000f);
            var town = Built(0.08f, 8000f);

            ModelConfig Config(float culture)
            {
                var cfg = new ModelConfig();
                cfg.Lean.HousingEconomic = -0.35f; cfg.Lean.HousingSocial = -0.28f; cfg.Lean.HousingScale = 6.9f;
                cfg.Lean.HousingCenter = 0.3f; cfg.Lean.HousingCulture = culture;
                cfg.Lean.RegionalEconomic = -0.08f; cfg.Lean.RegionalSocial = -0.13f; cfg.Lean.RegionalScale = 2.77f;
                cfg.Lean.RegionalCenter = 60000f; cfg.Lean.RegionalCulture = culture;
                return cfg;
            }
            float Left(GroupTable t, float culture) => Run(t, Config(culture)).Shares[0];

            Assert.Equal(Left(metro, 0f), Left(town, 0f));          // no culture: the build doesn't tilt the city
            Assert.True(Left(metro, 0.4f) > Left(metro, 0f) + 0.03f);
            Assert.True(Left(town, 0.4f) < Left(town, 0f) - 0.03f);
            Assert.True(Left(metro, 1f) > Left(metro, 0.4f));      // more culture, more tilt
        }

        [Fact]
        public void PlaceTerms_Saturate_NeverExceedingTheirWeight()
        {
            var w = With(w => { w.HousingSocial = -0.25f; w.RegionalSocial = -0.25f; });
            var baseline = Lean(At(1f, 50000f), Plain).Social;
            var extreme = Lean(At(1000f, 1e9f), w).Social;      // absurdly dense and crowded
            var sparse = Lean(At(0.0001f, 2f), w).Social;        // almost nothing around

            Assert.InRange(baseline - extreme, 0.4f, 0.5f);      // close to, but under, 0.25 + 0.25
            Assert.InRange(sparse - baseline, 0.4f, 0.5f);
        }

        [Fact]
        public void AGroupWithoutMeasurements_GetsNoPlaceLean_EvenWithFixedCenters()
        {
            var w = With(w => { w.HousingSocial = -0.3f; w.HousingEconomic = -0.3f; w.HousingCenter = 0.1f; w.RegionalSocial = -0.3f; w.RegionalEconomic = -0.3f; w.RegionalCenter = 20000f; });
            var unmeasured = At(0f, 0f);

            Assert.False(unmeasured.HasHousingDensity || unmeasured.HasRegionalPopulation);
            Assert.Equal(Lean(unmeasured, Plain), Lean(unmeasured, w));
        }

        [Fact]
        public void TheCityAverage_CountsOnlyMeasuredGroups()
        {
            var table = new GroupTable(1, new[]
            {
                TestCity.Group(count: 100, housingDensity: 2f, regionalPopulation: 30000f),
                TestCity.Group(count: 900, education: 3), // no measurements
            });

            Assert.Equal(2f, table.Traits.HousingDensity, 4);
            Assert.Equal(30000f, table.Traits.RegionalPopulation, 0);
        }

        [Fact]
        public void PlaceTerms_GrowSmoothlyWithTheRatio()
        {
            var w = With(w => { w.HousingSocial = -0.3f; });
            float Shift(float density) => Lean(At(1f, 50000f), Plain).Social - Lean(At(density, 50000f), w).Social;

            Assert.True(Shift(1.5f) > 0f);
            Assert.True(Shift(4f) > Shift(1.5f));
            Assert.True(Shift(16f) > Shift(4f));
            Assert.Equal(0.3f / (float)Math.Sqrt(2), Shift(4f), 2); // the scale (ln 4) gives 71% of the weight
            Assert.Equal(-Shift(4f), Shift(0.25f), 4);               // symmetric on the log scale
        }

        [Fact]
        public void Profile_UrbanCoreLeansLeft_RuralRight_SuburbsGetNothing()
        {
            var w = With(w => { w.ProfileStrength = 1f; });
            var g = At(1f, 50000f);
            var none = Lean(g, Plain, DistrictProfile.UrbanCore);
            var core = Lean(g, w, DistrictProfile.UrbanCore);
            var rural = Lean(g, w, DistrictProfile.Rural);

            Assert.Equal(none.Economic + w.ProfileUrbanCoreEconomic, core.Economic, 5);
            Assert.Equal(none.Social + w.ProfileUrbanCoreSocial, core.Social, 5);
            Assert.True(rural.Economic > none.Economic && rural.Social > none.Social);
            Assert.Equal(none, Lean(g, w, DistrictProfile.Suburban));
            Assert.Equal(none, Lean(g, w, DistrictProfile.Unknown));
        }

        [Fact]
        public void Profile_AgriculturalTakesRurals_TownsGetNothing()
        {
            var w = With(w => { w.ProfileStrength = 1f; });
            var g = At(1f, 50000f);
            Assert.Equal(Lean(g, w, DistrictProfile.Rural), Lean(g, w, DistrictProfile.Agricultural));
            Assert.Equal(Lean(g, Plain, DistrictProfile.Town), Lean(g, w, DistrictProfile.Town));
        }

        [Fact]
        public void Profile_StrengthScalesTheOffsets_AndZeroTurnsThemOff()
        {
            var g = At(1f, 50000f);
            var none = Lean(g, Plain, DistrictProfile.Rural);
            var half = Lean(g, With(w => { w.ProfileStrength = 0.5f; }), DistrictProfile.Rural);

            Assert.Equal(none.Social + 0.5f * Plain.ProfileRuralSocial, half.Social, 5);
            Assert.Equal(0f, Plain.ProfileStrength);
        }

        // ------------------------------------------------------------ whole elections

        /// <summary>A city with towers in district 0, houses in 1 and a remote town in 2, with profiles to match.</summary>
        private static GroupTable PlacedCity()
        {
            var random = TestCity.Random(districts: 3, seed: 21);
            float[] housing = { 4.5f, 0.09f, 0.3f };
            float[] regional = { 250000f, 180000f, 6000f };
            var groups = random.Groups.Select(g => new VoterGroup(g.District, g.Age, g.Education, g.WealthBand, g.Job, g.Count,
                g.AvgHappiness, housing[g.District] * (1f + 0.05f * g.WealthBand), regional[g.District]));
            return new GroupTable(3, groups, new[] { DistrictProfile.UrbanCore, DistrictProfile.Suburban, DistrictProfile.Rural });
        }

        /// <summary>The model's defaults (where voters live on), plus the profile residual.</summary>
        private static ModelConfig Polarized()
        {
            var cfg = new ModelConfig();
            cfg.Lean.ProfileStrength = 1f;
            return cfg;
        }

        /// <summary>The same model with where voters live off: demographics only.</summary>
        private static ModelConfig DemographicsOnly() => new ModelConfig().For(PlaceEffects.Off);

        private static ElectionResult Run(GroupTable table, ModelConfig cfg, ulong seed = 7) =>
            ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, seed);

        private static float LeftShare(DistrictResult d) => (float)d.PartyVotes[0] / d.Votes;

        [Fact]
        public void Election_TowersVoteFurtherLeft_AndTheRemoteTownFurtherRight()
        {
            var table = PlacedCity();
            var before = Run(table, DemographicsOnly());
            var after = Run(table, Polarized());

            Assert.True(LeftShare(after.Districts[0]) > LeftShare(before.Districts[0]) + 0.05f);
            Assert.True(LeftShare(after.Districts[2]) < LeftShare(before.Districts[2]) - 0.05f);
        }

        [Fact]
        public void Election_WithPlaceEffectsOff_IsExactlyTheDemographicModel()
        {
            var placed = PlacedCity();
            var bare = new GroupTable(3, placed.Groups.Select(g =>
                new VoterGroup(g.District, g.Age, g.Education, g.WealthBand, g.Job, g.Count, g.AvgHappiness)));

            var a = Run(placed, DemographicsOnly());
            var b = Run(bare, DemographicsOnly());
            Assert.Equal(b.PartyVotes, a.PartyVotes);
            Assert.Equal(b.Districts.Select(d => d.PartyVotes), a.Districts.Select(d => d.PartyVotes));
            Assert.Equal(b.Turnout, a.Turnout);

            var pa = ElectionModel.RunPoll(placed, TestCity.TwoParties, "left", DemographicsOnly());
            var pb = ElectionModel.RunPoll(bare, TestCity.TwoParties, "left", DemographicsOnly());
            Assert.Equal(pb.Intention, pa.Intention);
            Assert.Equal(pb.Approval, pa.Approval);
        }

        [Fact]
        public void Election_IsDeterministic_WithEveryTermOn()
        {
            var first = Run(PlacedCity(), Polarized(), seed: 11);
            var second = Run(PlacedCity(), Polarized(), seed: 11);

            Assert.Equal(first.PartyVotes, second.PartyVotes);
            Assert.Equal(first.Districts.Select(d => d.PartyVotes), second.Districts.Select(d => d.PartyVotes));
            Assert.Equal(first.GoverningPartyIndex, second.GoverningPartyIndex);
        }

        [Fact]
        public void Election_DistrictsStillAddUp_AndTurnoutDoesNotMove()
        {
            var table = PlacedCity();
            var before = Run(table, DemographicsOnly());
            var after = Run(table, Polarized());

            Assert.Equal(after.Votes, after.Districts.Sum(d => d.Votes));
            for (int p = 0; p < 2; p++)
                Assert.Equal(after.PartyVotes[p], after.Districts.Sum(d => d.PartyVotes[p]));
            Assert.Equal(before.Eligible, after.Eligible);

            // The place terms change who people vote for, not whether they vote (up to a vote of rounding per party).
            for (int d = 0; d < table.DistrictCount; d++)
                Assert.InRange(Math.Abs(after.Districts[d].Votes - before.Districts[d].Votes), 0, 2);
        }

        [Fact]
        public void Poll_UsesTheSamePlaceTerms()
        {
            var table = PlacedCity();
            var before = ElectionModel.RunPoll(table, TestCity.TwoParties, null, DemographicsOnly());
            var after = ElectionModel.RunPoll(table, TestCity.TwoParties, null, Polarized());

            Assert.True(after.Districts[0].Intention[0] > before.Districts[0].Intention[0]);
            Assert.True(after.Districts[2].Intention[0] < before.Districts[2].Intention[0]);
        }
    }
}
