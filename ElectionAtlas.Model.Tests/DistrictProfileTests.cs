using System;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class DistrictProfileTests
    {
        private static readonly ProfileConfig Cfg = new ProfileConfig();

        /// <param name="regionalShare">The district's regional population over the city's (1: in the city's main mass, 0: not measured).</param>
        private static DistrictProfile Classify(int households, float hectares, float homeDensity = 1f, int industrial = 0, int office = 0,
            int commercial = 0, float fieldHectares = 0f, float regionalShare = 1f) =>
            DistrictProfiles.Classify(new DistrictLandUse
            {
                AreaM2 = hectares * 10000f,
                Households = households,
                HomeDensitySum = homeDensity * households,
                IndustrialJobs = industrial,
                OfficeJobs = office,
                CommercialJobs = commercial,
                FieldsM2 = fieldHectares * 10000f,
                RegionalShare = regionalShare,
            }, Cfg);

        // Density over the whole district, from New Roxbury's census (2026-11-30).

        [Fact]
        public void PackedTowersAreUrbanCore()
        {
            Assert.Equal(DistrictProfile.UrbanCore, Classify(40839, 94.4f, homeDensity: 10.18f, office: 19909, commercial: 1383, regionalShare: 1.29f)); // Downtown Crossing
            Assert.Equal(DistrictProfile.UrbanCore, Classify(52282, 746.6f, homeDensity: 5.55f, office: 41628, regionalShare: 1.28f)); // Cambridge Valley, 70/ha
        }

        [Fact]
        public void TowersWithRoomAroundThemAreUrban() =>
            Assert.Equal(DistrictProfile.Urban, Classify(8194, 185f, homeDensity: 5.75f, regionalShare: 0.44f)); // Santo Durango, 44/ha

        [Fact]
        public void RowHousesAreUrban() =>
            Assert.Equal(DistrictProfile.Urban, Classify(15030, 579.9f, homeDensity: 1.59f, regionalShare: 1.26f)); // South Bay, 26/ha

        [Fact]
        public void DetachedHousesAreSuburban() =>
            Assert.Equal(DistrictProfile.Suburban, Classify(11902, 1633.9f, homeDensity: 0.12f, regionalShare: 0.59f)); // Russian Corner, 7/ha

        [Fact]
        public void AFewApartmentsAmongHousesDontMakeItUrban() =>
            Assert.Equal(DistrictProfile.Suburban, Classify(1833, 223.7f, homeDensity: 0.53f, regionalShare: 0.73f)); // Sugoiland

        [Fact]
        public void SparseHousesAreRural() => Assert.Equal(DistrictProfile.Rural, Classify(100, 200f, homeDensity: 0.2f));

        [Fact]
        public void BuildingDensityAloneNoLongerDecides() =>
            Assert.Equal(DistrictProfile.Suburban, Classify(10210, 1047.3f, homeDensity: 4.49f, industrial: 5536, office: 320, commercial: 851));

        // Fields, and places away from the city.

        [Fact]
        public void ApartmentsAmongFarmsAreAgricultural() =>
            Assert.Equal(DistrictProfile.Agricultural,
                Classify(10210, 1047.3f, homeDensity: 4.49f, industrial: 5536, office: 320, commercial: 851, fieldHectares: 600f, regionalShare: 0.19f)); // Moshava

        [Fact]
        public void AnOutlyingPlaceWithFewFieldsIsATown()
        {
            Assert.Equal(DistrictProfile.Town, Classify(10210, 1047.3f, homeDensity: 4.49f, industrial: 5536, office: 320, commercial: 851,
                fieldHectares: 300f, regionalShare: 0.19f)); // Moshava, if its fields cover under half of it
            Assert.Equal(DistrictProfile.Town, Classify(2760, 100f, homeDensity: 1.55f, regionalShare: 0.20f)); // Hatulya
        }

        [Fact]
        public void TheSameRowHousesInTheCityAreUrban() => Assert.Equal(DistrictProfile.Urban, Classify(2760, 100f, homeDensity: 1.55f));

        [Fact]
        public void ATownNeedsToBeSettled() => Assert.Equal(DistrictProfile.Rural, Classify(150, 100f, regionalShare: 0.1f));

        [Fact]
        public void TownStartsBelowAThirdOfTheCity()
        {
            Assert.Equal(DistrictProfile.Town, Classify(1000, 100f, regionalShare: 0.33f));
            Assert.Equal(DistrictProfile.Urban, Classify(2000, 100f, regionalShare: 0.34f));
        }

        [Fact]
        public void UnmeasuredRegionIsNotATown() => Assert.Equal(DistrictProfile.Urban, Classify(2760, 100f, regionalShare: 0f));

        [Fact]
        public void FarmsWithNoHomesAreAgriculturalNotIndustrial() =>
            Assert.Equal(DistrictProfile.Agricultural, Classify(0, 570.6f, industrial: 10445, fieldHectares: 400f));

        [Fact]
        public void ATownFillingItsDistrictIsJudgedByDensity() =>
            Assert.Equal(DistrictProfile.Urban, Classify(3000, 100f, fieldHectares: 60f)); // 30/ha, though fields cover 60%

        [Fact]
        public void FieldsBelowHalfDontMakeItAgricultural() => Assert.Equal(DistrictProfile.Suburban, Classify(600, 100f, fieldHectares: 49f));

        [Fact]
        public void FieldShareIsCappedAtTheWholeDistrict()
        {
            var d = new DistrictLandUse { AreaM2 = 10000f, FieldsM2 = 25000f }; // a farm's fields reach past its district
            Assert.Equal(1f, d.FieldShare);
            Assert.Equal(0f, new DistrictLandUse { FieldsM2 = 5000f }.FieldShare);
        }

        // Workplaces.

        [Fact]
        public void MostlyFactoryJobsIsIndustrial() => Assert.Equal(DistrictProfile.Industrial, Classify(50, 80f, industrial: 900, commercial: 100));

        [Fact]
        public void MostlyOfficeAndShopJobsIsBusiness() =>
            Assert.Equal(DistrictProfile.Business, Classify(100, 30f, industrial: 100, office: 500, commercial: 300));

        [Fact]
        public void AnOutlyingWorkplaceIsStillAWorkplace() =>
            Assert.Equal(DistrictProfile.Industrial, Classify(300, 100f, industrial: 900, regionalShare: 0.1f));

        [Fact]
        public void JobsBelowTheThresholdStayResidential() => Assert.Equal(DistrictProfile.Urban, Classify(1000, 30f, office: 1500));

        [Fact]
        public void JobsWithNoHomesIsAWorkplace() => Assert.Equal(DistrictProfile.Industrial, Classify(0, 50f, industrial: 40));

        [Fact]
        public void AlmostEmptyIsUnknown() => Assert.Equal(DistrictProfile.Unknown, Classify(5, 10f, commercial: 3, fieldHectares: 10f));

        [Fact]
        public void NoAreaDoesNotDivideByZero() => Assert.Equal(DistrictProfile.Rural, Classify(100, 0f, fieldHectares: 5f));

        // Regional share and labels.

        [Fact]
        public void RegionalShareIsThePlaceOverTheCity()
        {
            var city = new CityTraits(0f, (float)Math.Log(318699));
            Assert.Equal(59877f / 318699f, DistrictProfiles.RegionalShare(new CityTraits(0f, (float)Math.Log(59877)), city), 3);
            Assert.Equal(0f, DistrictProfiles.RegionalShare(new CityTraits(1f, 0f), city)); // the place wasn't measured
            Assert.Equal(0f, DistrictProfiles.RegionalShare(new CityTraits(0f, 11f), default)); // the city wasn't
        }

        [Fact]
        public void EveryProfileButUnknownHasALabel()
        {
            foreach (DistrictProfile p in Enum.GetValues(typeof(DistrictProfile)))
                Assert.Equal(p == DistrictProfile.Unknown, DistrictProfiles.Label(p).Length == 0);
            Assert.Equal("Agricultural", DistrictProfiles.Label(DistrictProfile.Agricultural));
            Assert.Equal("Town", DistrictProfiles.Label(DistrictProfile.Town));
        }

        [Fact]
        public void ExistingProfilesKeepTheirNumbers()
        {
            // Saved nowhere today, but the CSV names and any future save depend on the order staying put.
            Assert.Equal(6, (int)DistrictProfile.Business);
            Assert.Equal(7, (int)DistrictProfile.Agricultural);
            Assert.Equal(8, (int)DistrictProfile.Town);
        }
    }
}
