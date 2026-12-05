using System;

namespace ElectionAtlas.Model
{
    /// <summary>All the voters in one district who share the same age band, education, wealth band and job.</summary>
    public readonly struct VoterGroup
    {
        public const int EducationLevels = 5;
        public const int WealthBands = 4;

        public readonly int District;
        public readonly AgeBand Age;

        /// <summary>0 (none) to 4 (university), as the game reports it.</summary>
        public readonly int Education;

        /// <summary>0 (poorest) to 3 (richest).</summary>
        public readonly int WealthBand;

        public readonly JobSector Job;

        /// <summary>Number of voting-age residents in the group.</summary>
        public readonly int Count;

        /// <summary>Mean of the game's own citizen happiness, 0 to 100.</summary>
        public readonly float AvgHappiness;

        /// <summary>
        /// Typical (geometric mean) homes per lot cell of the members' buildings: detached houses well under 1, row houses
        /// around 1, towers several. 0 when not measured.
        /// </summary>
        public readonly float AvgHousingDensity;

        /// <summary>Typical (geometric mean) number of residents, all ages, within about 5 km of the members' homes. 0 when not measured.</summary>
        public readonly float AvgRegionalPopulation;

        /// <summary>
        /// The two place traits on the log scale the lean compares them on: the mean of the members' logarithms. Kept here
        /// (a group is built once per census) so polls and elections don't take logarithms. 0 when not measured.
        /// </summary>
        public readonly float LogHousingDensity;
        public readonly float LogRegionalPopulation;

        /// <summary>False for groups without the measurement (CSVs from before it): their place terms are left out.</summary>
        public bool HasHousingDensity => AvgHousingDensity > 0f;
        public bool HasRegionalPopulation => AvgRegionalPopulation > 0f;

        /// <param name="avgHousingDensity">Typical homes per lot cell (0: not measured).</param>
        /// <param name="avgRegionalPopulation">Typical residents within about 5 km (0: not measured).</param>
        public VoterGroup(int district, AgeBand age, int education, int wealthBand, JobSector job, int count, float avgHappiness,
            float avgHousingDensity = 0f, float avgRegionalPopulation = 0f)
            : this(district, age, education, wealthBand, job, count, avgHappiness,
                NonNegative(avgHousingDensity), LogOf(NonNegative(avgHousingDensity)),
                NonNegative(avgRegionalPopulation), LogOf(NonNegative(avgRegionalPopulation)))
        {
        }

        /// <summary>A group from the census's sums: averages per member, place traits from the mean of their logarithms.</summary>
        public static VoterGroup FromSums(int district, AgeBand age, int education, int wealthBand, JobSector job, in GroupSums sums)
        {
            float happiness = sums.Count > 0 ? (float)((double)sums.Happiness / sums.Count) : 0f;
            float logHousing = sums.Housed > 0 ? (float)(sums.LogHousingDensity / sums.Housed) : 0f;
            float logRegional = sums.Located > 0 ? (float)(sums.LogRegionalPopulation / sums.Located) : 0f;
            return new VoterGroup(district, age, education, wealthBand, job, sums.Count, happiness,
                sums.Housed > 0 ? (float)Math.Exp(logHousing) : 0f, logHousing,
                sums.Located > 0 ? (float)Math.Exp(logRegional) : 0f, logRegional);
        }

        private VoterGroup(int district, AgeBand age, int education, int wealthBand, JobSector job, int count, float avgHappiness,
            float avgHousingDensity, float logHousingDensity, float avgRegionalPopulation, float logRegionalPopulation)
        {
            if (district < 0) throw new ArgumentOutOfRangeException(nameof(district));
            if (age != AgeBand.Adult && age != AgeBand.Elderly) throw new ArgumentOutOfRangeException(nameof(age));
            if (education < 0 || education >= EducationLevels) throw new ArgumentOutOfRangeException(nameof(education));
            if (wealthBand < 0 || wealthBand >= WealthBands) throw new ArgumentOutOfRangeException(nameof(wealthBand));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));

            District = district;
            Age = age;
            Education = education;
            WealthBand = wealthBand;
            Job = job;
            Count = count;
            AvgHappiness = avgHappiness < 0f ? 0f : avgHappiness > 100f ? 100f : avgHappiness;
            AvgHousingDensity = avgHousingDensity;
            AvgRegionalPopulation = avgRegionalPopulation;
            LogHousingDensity = avgHousingDensity > 0f ? logHousingDensity : 0f;
            LogRegionalPopulation = avgRegionalPopulation > 0f ? logRegionalPopulation : 0f;
        }

        private static float NonNegative(float v) => v > 0f && !float.IsInfinity(v) ? v : 0f; // NaN fails v > 0

        private static float LogOf(float v) => v > 0f ? (float)Math.Log(v) : 0f;
    }
}
