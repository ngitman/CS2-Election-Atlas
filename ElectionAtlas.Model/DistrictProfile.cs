using System;

namespace ElectionAtlas.Model
{
    /// <summary>What kind of place a district is, from what's built in it and where it sits. New values go at the end:
    /// CSV exports name them, and older builds can't read a name they don't know.</summary>
    public enum DistrictProfile
    {
        /// <summary>Too little built yet to say.</summary>
        Unknown,
        UrbanCore,
        Urban,
        Suburban,
        Rural,
        Industrial,
        Business,

        /// <summary>Mostly farm and forestry fields.</summary>
        Agricultural,

        /// <summary>A settled place well away from the rest of the city.</summary>
        Town,
    }

    /// <summary>
    /// What the census saw in one district: its homes, the jobs located there, its fields and how far it sits from the
    /// rest of the city. Gathered in the same pass that reads voters, so profiles cost no extra scan of the city.
    /// </summary>
    public struct DistrictLandUse
    {
        /// <summary>District surface area in square meters.</summary>
        public float AreaM2;

        /// <summary>Households living in the district.</summary>
        public int Households;

        /// <summary>
        /// Sum over those households of their building's homes per lot cell (residential properties / lot cells).
        /// Detached houses are well under 1, row houses around 1, mid-rise apartments 2.5 to 5, towers more. For logs:
        /// how a building is built says little about the place around it, so profiles don't use it.
        /// </summary>
        public float HomeDensitySum;

        /// <summary>Jobs located in the district (by workplace), split by sector. Farms and forestry are industrial.</summary>
        public int IndustrialJobs, OfficeJobs, CommercialJobs;

        /// <summary>Farm and forestry fields, in square meters, counted in the district their building stands in.</summary>
        public float FieldsM2;

        /// <summary>
        /// Typical residents within about 5 km of the district's voters as a share of the city's typical value: about 1 in
        /// the city's main mass, small for a place on its own. 0 when not measured.
        /// </summary>
        public float RegionalShare;

        public int Jobs => IndustrialJobs + OfficeJobs + CommercialJobs;

        /// <summary>Average homes per lot cell of the buildings people live in (0 with no households).</summary>
        public float HomeDensity => Households > 0 ? HomeDensitySum / Households : 0f;

        /// <summary>Households per hectare of district area (0 with no area).</summary>
        public float HouseholdsPerHectare => AreaM2 > 0f ? Households / (AreaM2 / 10000f) : 0f;

        /// <summary>Share of the district's area under fields, 0 to 1 (0 with no area).</summary>
        public float FieldShare => AreaM2 > 0f ? Math.Min(1f, FieldsM2 / AreaM2) : 0f;
    }

    /// <summary>Thresholds for <see cref="DistrictProfiles.Classify"/>, calibrated on New Roxbury and Test City.</summary>
    public sealed class ProfileConfig
    {
        /// <summary>Below this many households and jobs combined, a district is Unknown.</summary>
        public int MinActivity = 20;

        /// <summary>A district is a workplace (Industrial or Business) when it has this many jobs per household or more.</summary>
        public float WorkplaceJobsPerHousehold = 2f;

        /// <summary>Share of a workplace district's jobs that must be industrial for it to be Industrial (else Business).</summary>
        public float IndustrialShare = 0.5f;

        /// <summary>
        /// Households per hectare of the whole district at or above which it's Urban core, Urban, and at least Suburban
        /// (below the last, Rural). Measured over the district's whole area, so fields and parks count against density.
        /// New Roxbury: towers and packed mid-rise 70-433/ha, row houses and mid-rise among open space 26-44/ha, detached
        /// suburbs and apartments among fields 7-10/ha. Test City: cores 73-108/ha, suburbs 7-11/ha.
        /// </summary>
        public float UrbanCoreHouseholdsPerHectare = 60f;
        public float UrbanHouseholdsPerHectare = 20f;
        public float RuralHouseholdsPerHectare = 2f;

        /// <summary>A district with at least this share of its area under fields, and less than Urban density, is Agricultural.</summary>
        public float AgriculturalFieldShare = 0.5f;

        /// <summary>
        /// A settled district whose <see cref="DistrictLandUse.RegionalShare"/> is below this is a Town: a place on its
        /// own. Relative to the city, so a compact city has none. New Roxbury: its outlying places 0.19-0.26, the next
        /// most outlying district 0.44; Test City: 0.93-1.
        /// </summary>
        public float TownRegionalShare = 1f / 3f;
    }

    public static class DistrictProfiles
    {
        public static DistrictProfile Classify(in DistrictLandUse d, ProfileConfig cfg)
        {
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));
            int jobs = d.Jobs;
            if (d.Households + jobs < cfg.MinActivity) return DistrictProfile.Unknown;

            float density = d.HouseholdsPerHectare;
            if (d.FieldShare >= cfg.AgriculturalFieldShare && density < cfg.UrbanHouseholdsPerHectare) return DistrictProfile.Agricultural;

            if (jobs >= cfg.WorkplaceJobsPerHousehold * Math.Max(1, d.Households))
                return d.IndustrialJobs >= cfg.IndustrialShare * jobs ? DistrictProfile.Industrial : DistrictProfile.Business;

            if (density >= cfg.RuralHouseholdsPerHectare && d.RegionalShare > 0f && d.RegionalShare < cfg.TownRegionalShare)
                return DistrictProfile.Town;
            if (density >= cfg.UrbanCoreHouseholdsPerHectare) return DistrictProfile.UrbanCore;
            if (density >= cfg.UrbanHouseholdsPerHectare) return DistrictProfile.Urban;
            return density < cfg.RuralHouseholdsPerHectare ? DistrictProfile.Rural : DistrictProfile.Suburban;
        }

        /// <summary>
        /// A place's typical regional population as a share of the city's (<see cref="DistrictLandUse.RegionalShare"/>),
        /// from the same averages the lean uses. 0 when either wasn't measured.
        /// </summary>
        public static float RegionalShare(in CityTraits place, in CityTraits city) =>
            place.LogRegionalPopulation > 0f && city.LogRegionalPopulation > 0f
                ? (float)Math.Exp(place.LogRegionalPopulation - city.LogRegionalPopulation)
                : 0f;

        /// <summary>The label players see.</summary>
        public static string Label(DistrictProfile p)
        {
            switch (p)
            {
                case DistrictProfile.UrbanCore: return "Urban core";
                case DistrictProfile.Urban: return "Urban";
                case DistrictProfile.Suburban: return "Suburban";
                case DistrictProfile.Rural: return "Rural";
                case DistrictProfile.Industrial: return "Industrial";
                case DistrictProfile.Business: return "Business";
                case DistrictProfile.Agricultural: return "Agricultural";
                case DistrictProfile.Town: return "Town";
                default: return "";
            }
        }
    }
}
