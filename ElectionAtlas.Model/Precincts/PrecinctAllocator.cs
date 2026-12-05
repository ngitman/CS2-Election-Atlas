using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    public sealed class PrecinctResult
    {
        internal PrecinctResult(int district, long eligible, long[] partyVotes)
        {
            District = district;
            PartyVotes = Array.AsReadOnly(partyVotes);
            Tally = RegionTally.From(partyVotes, eligible);
        }

        public int District { get; }
        public IReadOnlyList<long> PartyVotes { get; }
        public RegionTally Tally { get; }
    }

    public sealed class PrecinctAllocation
    {
        internal PrecinctAllocation(PrecinctResult[] returns, List<int> unallocated)
        {
            Returns = Array.AsReadOnly(returns);
            UnallocatedDistricts = unallocated.AsReadOnly();
        }

        /// <summary>Indexed by precinct. An unreconciled district has no precinct returns.</summary>
        public IReadOnlyList<PrecinctResult> Returns { get; }
        public IReadOnlyList<int> UnallocatedDistricts { get; }
    }

    public static class PrecinctAllocator
    {
        /// <summary>
        /// The census by precinct: every voter-group slot's members and happiness summed over each precinct's units, as a
        /// table whose "districts" are the plan's precincts. Homes the plan couldn't place are missing, so their district
        /// won't reconcile and keeps its district result.
        /// </summary>
        public static GroupTable CensusByPrecinct(BlockGraph graph, PrecinctPlan plan)
        {
            int precincts = plan.Precincts.Length, slots = GroupKey.SlotsPerDistrict;
            var sums = new GroupSums[Math.Max(1, precincts) * slots];
            for (int u = 0; u < graph.Units.Length; u++)
            {
                var unit = graph.Units[u];
                int q = plan.UnitPrecinct[u];
                if (unit.District < 0 || q < 0) continue;
                for (int i = 0; i < unit.SlotCount; i++)
                {
                    var sc = graph.UnitSlots[unit.FirstSlot + i];
                    sums[q * slots + sc.Slot].Count += sc.Count;
                    sums[q * slots + sc.Slot].Happiness += sc.HappinessSum;
                }
            }
            return GroupTable.FromSlots(Math.Max(1, precincts), sums);
        }

        /// <summary>Allocates <paramref name="election"/>'s district results to the precincts of <paramref name="plan"/>.</summary>
        public static PrecinctAllocation Allocate(ElectionWithRates election, BlockGraph graph, PrecinctPlan plan)
        {
            var districtOfPrecinct = new int[plan.Precincts.Length];
            for (int q = 0; q < districtOfPrecinct.Length; q++) districtOfPrecinct[q] = plan.Precincts[q].District;
            var census = plan.Precincts.Length > 0 ? CensusByPrecinct(graph, plan).Groups : (IReadOnlyList<VoterGroup>)Array.Empty<VoterGroup>();
            return Allocate(election, census, districtOfPrecinct);
        }

        /// <param name="election">The district election and its captured rates.</param>
        /// <param name="precinctGroups">The census groups indexed by precinct. Happiness comes from the captured district rates.</param>
        /// <param name="districtOfPrecinct">The parent district at each precinct index, in the same order as the census.</param>
        public static PrecinctAllocation Allocate(ElectionWithRates election, IReadOnlyList<VoterGroup> precinctGroups, IReadOnlyList<int> districtOfPrecinct)
        {
            if (election == null) throw new ArgumentNullException(nameof(election));
            if (precinctGroups == null) throw new ArgumentNullException(nameof(precinctGroups));
            if (districtOfPrecinct == null) throw new ArgumentNullException(nameof(districtOfPrecinct));

            int districtCount = election.Voters.DistrictCount;
            int partyCount = election.Result.PartyIds.Length;
            var precinctsByDistrict = new List<int>[districtCount];
            for (int q = 0; q < districtOfPrecinct.Count; q++)
            {
                int district = districtOfPrecinct[q];
                if ((uint)district >= (uint)districtCount || district == election.OutsideDistrict)
                    throw new ArgumentException($"Precinct {q} needs a named district.", nameof(districtOfPrecinct));
                var precincts = precinctsByDistrict[district] ??= new List<int>();
                precincts.Add(q);
            }

            int slotCount = checked(districtCount * GroupKey.SlotsPerDistrict);
            var slotVoters = new long[slotCount];
            var slotExpected = new double[checked(slotCount * partyCount)];
            var districtGroups = election.Voters.Groups;
            for (int i = 0; i < districtGroups.Count; i++)
            {
                var group = districtGroups[i];
                if (precinctsByDistrict[group.District] == null) continue;
                int key = Key(group.District, group);
                slotVoters[key] += group.Count;
                for (int p = 0; p < partyCount; p++)
                    slotExpected[key * partyCount + p] += election.ExpectedVotes(i, p, group.Count);
            }

            var assigned = new long[slotCount];
            var eligible = new long[districtOfPrecinct.Count];
            var expected = new double[checked(districtOfPrecinct.Count * partyCount)];
            foreach (var group in precinctGroups)
            {
                int q = group.District;
                if ((uint)q >= (uint)districtOfPrecinct.Count)
                    throw new ArgumentException($"Census group has unknown precinct {q}.", nameof(precinctGroups));
                int key = Key(districtOfPrecinct[q], group);
                assigned[key] += group.Count;
                eligible[q] += group.Count;
                if (slotVoters[key] == 0) continue;
                double share = group.Count / (double)slotVoters[key];
                for (int p = 0; p < partyCount; p++)
                    expected[q * partyCount + p] += share * slotExpected[key * partyCount + p];
            }

            var results = new PrecinctResult[districtOfPrecinct.Count];
            var unallocated = new List<int>();
            for (int d = 0; d < districtCount; d++)
            {
                if (d == election.OutsideDistrict) continue;
                var target = election.Result.Districts[d];
                var precincts = precinctsByDistrict[d];
                if (precincts == null)
                {
                    if (target.Eligible > 0) unallocated.Add(d);
                    continue;
                }

                if (!SameElectorate(d, slotVoters, assigned) ||
                    !PrecinctRounding.TryRound(target, precincts, eligible, expected, out var votes))
                {
                    unallocated.Add(d);
                    continue;
                }

                for (int i = 0; i < precincts.Count; i++)
                {
                    int q = precincts[i];
                    results[q] = new PrecinctResult(d, eligible[q], votes[i]);
                }
            }
            return new PrecinctAllocation(results, unallocated);
        }

        private static int Key(int district, VoterGroup group) =>
            GroupKey.Encode(district, group.Age, group.Education, group.WealthBand, group.Job);

        private static bool SameElectorate(int district, long[] expected, long[] assigned)
        {
            int first = district * GroupKey.SlotsPerDistrict;
            for (int s = first; s < first + GroupKey.SlotsPerDistrict; s++)
                if (expected[s] != assigned[s]) return false;
            return true;
        }
    }
}
