using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// The non-empty voter groups of a whole city, with each district's profile and the city's average place traits.
    /// Built once per read, then only read.
    /// </summary>
    public sealed class GroupTable
    {
        private readonly VoterGroup[] m_Groups;
        private readonly DistrictProfile[] m_Profiles;

        /// <param name="profiles">Each district's profile by index (null: all Unknown). The outside bucket is Unknown.</param>
        public GroupTable(int districtCount, IEnumerable<VoterGroup> groups, IReadOnlyList<DistrictProfile> profiles = null)
        {
            if (districtCount < 1) throw new ArgumentOutOfRangeException(nameof(districtCount));
            if (groups == null) throw new ArgumentNullException(nameof(groups));

            var list = new List<VoterGroup>();
            long total = 0;
            foreach (var g in groups)
            {
                if (g.District >= districtCount)
                    throw new ArgumentException($"Group district {g.District} is outside 0..{districtCount - 1}.", nameof(groups));
                if (g.Count == 0)
                    continue;
                list.Add(g);
                total += g.Count;
            }

            DistrictCount = districtCount;
            m_Groups = list.ToArray();
            TotalVoters = total;
            Traits = CityTraits.Of(m_Groups);
            m_Profiles = CopyProfiles(districtCount, profiles);
        }

        private GroupTable(GroupTable source, IReadOnlyList<DistrictProfile> profiles)
        {
            DistrictCount = source.DistrictCount;
            m_Groups = source.m_Groups;
            TotalVoters = source.TotalVoters;
            Traits = source.Traits;
            m_Profiles = CopyProfiles(DistrictCount, profiles);
        }

        /// <summary>The same groups with these district profiles: they share the groups and averages, nothing is recounted.</summary>
        public GroupTable WithProfiles(IReadOnlyList<DistrictProfile> profiles) => new GroupTable(this, profiles);

        private static DistrictProfile[] CopyProfiles(int districtCount, IReadOnlyList<DistrictProfile> profiles)
        {
            if (profiles != null && profiles.Count != districtCount)
                throw new ArgumentException($"Need one profile per district ({districtCount}), got {profiles.Count}.", nameof(profiles));
            var copy = new DistrictProfile[districtCount];
            if (profiles != null)
                for (int d = 0; d < districtCount; d++) copy[d] = profiles[d];
            return copy;
        }

        public int DistrictCount { get; }

        public IReadOnlyList<VoterGroup> Groups => m_Groups;

        /// <summary>Voting-age residents across all groups.</summary>
        public long TotalVoters { get; }

        /// <summary>The city's average housing density and regional population, which the place terms are measured from.</summary>
        public CityTraits Traits { get; }

        /// <summary>Each district's profile by index (Unknown when not classified).</summary>
        public IReadOnlyList<DistrictProfile> Profiles => m_Profiles;

        public DistrictProfile Profile(int district) =>
            district >= 0 && district < m_Profiles.Length ? m_Profiles[district] : DistrictProfile.Unknown;

        /// <summary>
        /// Builds a table from the sums the in-game reader fills, one per <see cref="GroupKey"/> slot. The array must be
        /// districtCount x <see cref="GroupKey.SlotsPerDistrict"/> long.
        /// </summary>
        public static GroupTable FromSlots(int districtCount, GroupSums[] slots, IReadOnlyList<DistrictProfile> profiles = null)
        {
            if (slots == null) throw new ArgumentNullException(nameof(slots));
            int length = districtCount * GroupKey.SlotsPerDistrict;
            if (slots.Length < length)
                throw new ArgumentException($"The slot array must hold at least {length} entries.", nameof(slots));

            var groups = new List<VoterGroup>();
            for (int key = 0; key < length; key++)
            {
                if (slots[key].Count <= 0)
                    continue;

                GroupKey.Decode(key, out int district, out AgeBand age, out int education, out int wealth, out JobSector job);
                groups.Add(VoterGroup.FromSums(district, age, education, wealth, job, slots[key]));
            }

            return new GroupTable(districtCount, groups, profiles);
        }
    }

    /// <summary>
    /// What the census adds up for one voter group: its members and the sums its averages come from. The place traits
    /// are summed as logarithms per resident, over the residents whose home has the measurement. So a group's value is
    /// its members' typical (geometric mean) value on the scale the lean uses, and the city's average comes out the same
    /// whether households are grouped by district (now) or by precinct (later).
    /// </summary>
    public struct GroupSums
    {
        public int Count;
        public long Happiness;                 // sum of 0-100
        public double LogHousingDensity;       // sum of ln(homes per lot cell)
        public int Housed;                     // members it was measured for
        public double LogRegionalPopulation;   // sum of ln(residents within about 5 km)
        public int Located;                    // members it was measured for

        /// <summary>Adds one member. <paramref name="housed"/> and <paramref name="located"/> say whether their home has each measurement.</summary>
        public void Add(int happiness, float logHousingDensity, bool housed, float logRegionalPopulation, bool located)
        {
            Count++;
            Happiness += happiness;
            if (housed)
            {
                LogHousingDensity += logHousingDensity;
                Housed++;
            }
            if (located)
            {
                LogRegionalPopulation += logRegionalPopulation;
                Located++;
            }
        }
    }
}
