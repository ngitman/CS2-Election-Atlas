using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model
{
    /// <summary>Where a voter group sits in political space, from its traits.</summary>
    public static class LeanModel
    {
        /// <summary>
        /// The group's lean: who its members are (wealth, education, age, job), where they live (housing density and
        /// regional population, measured from <paramref name="centers"/>; left out for a group without the measurement),
        /// and a small residual for the kind of place their district is (<paramref name="place"/>, scaled by
        /// <see cref="LeanWeights.ProfileStrength"/>). Deterministic and allocation-free.
        /// </summary>
        public static Position Lean(in VoterGroup g, LeanWeights w, in PlaceCenters centers, DistrictProfile place)
        {
            float wealthT = g.WealthBand / (float)(VoterGroup.WealthBands - 1);
            float eduT = g.Education / (float)(VoterGroup.EducationLevels - 1);

            float economic = Lerp(w.WealthEconomicPoorest, w.WealthEconomicRichest, wealthT)
                + Lerp(w.EducationEconomicNone, w.EducationEconomicTop, eduT);
            float social = Lerp(w.EducationSocialNone, w.EducationSocialTop, eduT)
                + (g.Age == AgeBand.Elderly ? w.ElderlySocial : w.AdultSocial);

            switch (g.Job)
            {
                case JobSector.Commercial:
                    economic += w.CommercialEconomic;
                    social += w.CommercialSocial;
                    break;
                case JobSector.Industrial:
                    economic += w.IndustrialEconomic;
                    social += w.IndustrialSocial;
                    break;
                case JobSector.Office:
                    economic += w.OfficeEconomic;
                    social += w.OfficeSocial;
                    break;
                case JobSector.Unemployed:
                    economic += w.UnemployedEconomic;
                    social += w.UnemployedSocial;
                    break;
                case JobSector.Retired:
                    economic += w.RetiredEconomic;
                    social += w.RetiredSocial;
                    break;
                case JobSector.Student:
                    economic += w.StudentEconomic;
                    social += w.StudentSocial;
                    break;
            }

            // The place terms are skipped at zero weight, so they cost nothing and change nothing until enabled.
            if ((w.HousingEconomic != 0f || w.HousingSocial != 0f) && g.HasHousingDensity)
            {
                float t = Soft((g.LogHousingDensity - centers.LogHousingDensity) / Scale(w.HousingScale));
                economic += w.HousingEconomic * t;
                social += w.HousingSocial * t;
            }

            if ((w.RegionalEconomic != 0f || w.RegionalSocial != 0f) && g.HasRegionalPopulation)
            {
                float t = Soft((g.LogRegionalPopulation - centers.LogRegionalPopulation) / Scale(w.RegionalScale));
                economic += w.RegionalEconomic * t;
                social += w.RegionalSocial * t;
            }

            if (w.ProfileStrength != 0f)
            {
                ProfileOffset(place, w, out float profileEconomic, out float profileSocial);
                economic += w.ProfileStrength * profileEconomic;
                social += w.ProfileStrength * profileSocial;
            }

            return new Position(economic, social); // clamps to -1..+1
        }

        /// <summary>
        /// The district-profile residual before <see cref="LeanWeights.ProfileStrength"/>. Agricultural takes Rural's.
        /// Suburban, Town and Unknown get none: a suburb's lean comes from its residents, and a town's remoteness is
        /// already the regional term's.
        /// </summary>
        public static void ProfileOffset(DistrictProfile place, LeanWeights w, out float economic, out float social)
        {
            switch (place)
            {
                case DistrictProfile.UrbanCore: economic = w.ProfileUrbanCoreEconomic; social = w.ProfileUrbanCoreSocial; return;
                case DistrictProfile.Urban: economic = w.ProfileUrbanEconomic; social = w.ProfileUrbanSocial; return;
                case DistrictProfile.Rural:
                case DistrictProfile.Agricultural: economic = w.ProfileRuralEconomic; social = w.ProfileRuralSocial; return;
                case DistrictProfile.Industrial: economic = w.ProfileIndustrialEconomic; social = w.ProfileIndustrialSocial; return;
                case DistrictProfile.Business: economic = w.ProfileBusinessEconomic; social = w.ProfileBusinessSocial; return;
                default: economic = 0f; social = 0f; return;
            }
        }

        /// <summary>x / sqrt(1 + x^2): linear near 0, approaching -1 and +1 at the ends. Cheaper than tanh.</summary>
        private static float Soft(float x) => x / (float)Math.Sqrt(1f + x * x);

        private static float Scale(float scale) => scale > 0.001f ? scale : 0.001f;

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    }

    /// <summary>
    /// The city's voter-weighted averages of the place traits, on the log scales <see cref="LeanModel"/> compares groups
    /// on, over the groups that have each measurement. Computed once per <see cref="GroupTable"/>. When every measured
    /// group has the same value, each sits exactly at the average.
    /// </summary>
    public readonly struct CityTraits
    {
        public readonly float LogHousingDensity;
        public readonly float LogRegionalPopulation;

        public CityTraits(float logHousingDensity, float logRegionalPopulation)
        {
            LogHousingDensity = logHousingDensity;
            LogRegionalPopulation = logRegionalPopulation;
        }

        /// <summary>Geometric means, as plain numbers (homes per lot cell, residents within about 5 km).</summary>
        public float HousingDensity => (float)Math.Exp(LogHousingDensity);
        public float RegionalPopulation => (float)Math.Exp(LogRegionalPopulation);

        public static CityTraits Of(IReadOnlyList<VoterGroup> groups)
        {
            if (groups == null) throw new ArgumentNullException(nameof(groups));
            var sums = new Sums();
            for (int i = 0; i < groups.Count; i++) sums.Add(groups[i]);
            return sums.Average();
        }

        /// <summary>The same averages over each district's own groups, by district index, in one pass (0 where a
        /// district has no measured group).</summary>
        public static CityTraits[] ByDistrict(IReadOnlyList<VoterGroup> groups, int districtCount)
        {
            if (groups == null) throw new ArgumentNullException(nameof(groups));
            if (districtCount < 0) throw new ArgumentOutOfRangeException(nameof(districtCount));
            var sums = new Sums[districtCount];
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g.District < districtCount) sums[g.District].Add(g);
            }

            var traits = new CityTraits[districtCount];
            for (int d = 0; d < districtCount; d++) traits[d] = sums[d].Average();
            return traits;
        }

        private struct Sums
        {
            private double m_HousingVoters, m_Housing, m_RegionalVoters, m_Regional;

            public void Add(in VoterGroup g)
            {
                if (g.HasHousingDensity)
                {
                    m_HousingVoters += g.Count;
                    m_Housing += g.Count * (double)g.LogHousingDensity;
                }
                if (g.HasRegionalPopulation)
                {
                    m_RegionalVoters += g.Count;
                    m_Regional += g.Count * (double)g.LogRegionalPopulation;
                }
            }

            public CityTraits Average() => new CityTraits(
                m_HousingVoters > 0 ? (float)(m_Housing / m_HousingVoters) : 0f,
                m_RegionalVoters > 0 ? (float)(m_Regional / m_RegionalVoters) : 0f);
        }
    }

    /// <summary>
    /// The log-scale values the place terms measure groups from, worked out once per poll or election. Each starts at
    /// the city's own average, so the terms draw the city's geography. The city's inferred culture then moves it part of
    /// the way toward a typical city (<see cref="LeanWeights.HousingCenter"/>, <see cref="LeanWeights.RegionalCenter"/>),
    /// by the culture share. A city denser or bigger than typical then leans left as a whole, and a sparser or smaller
    /// one right. A group at a centre gets no lean from that term. The centres depend on the city's averages only, so
    /// they're the same whether its households are grouped by district or by precinct.
    /// </summary>
    public readonly struct PlaceCenters
    {
        public readonly float LogHousingDensity;
        public readonly float LogRegionalPopulation;

        private PlaceCenters(float logHousingDensity, float logRegionalPopulation)
        {
            LogHousingDensity = logHousingDensity;
            LogRegionalPopulation = logRegionalPopulation;
        }

        public static PlaceCenters Of(LeanWeights w, in CityTraits city)
        {
            if (w == null) throw new ArgumentNullException(nameof(w));
            return new PlaceCenters(
                Center(city.LogHousingDensity, w.HousingCenter, w.HousingCulture),
                Center(city.LogRegionalPopulation, w.RegionalCenter, w.RegionalCulture));
        }

        /// <summary>
        /// How much the city as a whole is tilted by its inferred culture, as the shift on the log scale between the city's
        /// average and its centre: positive when the city is denser (or bigger) than typical. 0 without a culture.
        /// </summary>
        public float HousingCultureShift(in CityTraits city) => city.LogHousingDensity - LogHousingDensity;
        public float RegionalCultureShift(in CityTraits city) => city.LogRegionalPopulation - LogRegionalPopulation;

        private static float Center(float cityLog, float typical, float culture)
        {
            if (typical <= 0f || culture <= 0f) return cityLog;
            float typicalLog = (float)Math.Log(typical);
            return culture >= 1f ? typicalLog : cityLog + culture * (typicalLog - cityLog);
        }
    }
}
