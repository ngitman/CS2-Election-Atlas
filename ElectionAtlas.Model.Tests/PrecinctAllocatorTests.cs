using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model.Precincts;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class PrecinctAllocatorTests
    {
        [Theory]
        [InlineData(2)]
        [InlineData(4)]
        public void CapturedRatesKeepTheDistrictElectionAndReconcileEveryParty(int partyCount)
        {
            var city = TestCity.Random(4, seed: 17);
            var parties = SampleParties.Get(partyCount);
            var config = new ModelConfig();
            const int outside = 3;
            var ordinary = ElectionModel.RunElection(city, parties, parties[1].Id, GoverningRule.MostDistricts,
                TurnoutPreset.UsGeneral, config, 43, outsideDistrict: outside);
            var election = ElectionModel.RunElectionWithRates(city, parties, parties[1].Id, GoverningRule.MostDistricts,
                TurnoutPreset.UsGeneral, config, 43, outsideDistrict: outside);

            Assert.Equal(ordinary.PartyVotes, election.Result.PartyVotes);
            Assert.Equal(ordinary.DistrictsWon, election.Result.DistrictsWon);
            Assert.Equal(ordinary.GoverningPartyIndex, election.Result.GoverningPartyIndex);

            int[] parents = { 0, 0, 1, 1, 2, 2 };
            var precinctGroups = new List<VoterGroup>();
            foreach (var group in city.Groups.Where(g => g.District != outside))
            {
                int first = group.Count / 3;
                precinctGroups.Add(With(group, group.District * 2, first));
                precinctGroups.Add(With(group, group.District * 2 + 1, group.Count - first));
            }

            var allocation = PrecinctAllocator.Allocate(election, precinctGroups, parents);
            var repeat = PrecinctAllocator.Allocate(election, precinctGroups, parents);
            Assert.Empty(allocation.UnallocatedDistricts);
            Assert.Equal(parents.Length, allocation.Returns.Count);
            for (int d = 0; d < ordinary.Districts.Count; d++)
            {
                Assert.Equal(ordinary.Districts[d].PartyVotes, election.Result.Districts[d].PartyVotes);
                var precincts = allocation.Returns.Where(p => p.District == d).ToArray();
                if (d == outside) { Assert.Empty(precincts); continue; }
                CheckTotals(ordinary.Districts[d], precincts);
            }
            for (int q = 0; q < allocation.Returns.Count; q++)
                Assert.Equal(allocation.Returns[q].PartyVotes.ToArray(), repeat.Returns[q].PartyVotes.ToArray());
            Assert.Equal(ordinary.Votes, allocation.Returns.Sum(p => p.Tally.Votes) + ordinary.Districts[outside].Votes);
        }

        [Fact]
        public void UnderAFailingGovernment_EachPrecinctGetsItsOwnVotersBallots()
        {
            // The uneven reaction gives the government's own voters a different turnout from everyone else's, so the
            // captured rates keep both. A precinct of one voter group then gets that group's own ballots.
            var city = TestCity.Random(3, seed: 5);
            var parties = TestCity.TwoParties;
            var config = new ModelConfig();
            config.Failure.Reaction = FailureReaction.Uneven;
            var shut = new GovernmentCondition(10, 0.3f);
            var election = ElectionModel.RunElectionWithRates(city, parties, "left", GoverningRule.PopularVote,
                TurnoutPreset.UsGeneral, config, 11, shut);

            var groups = city.Groups;
            var alone = groups.Select((g, q) => With(g, q, g.Count)).ToArray();
            var own = ElectionModel.RunElection(new GroupTable(alone.Length, alone), parties, "left", GoverningRule.PopularVote,
                TurnoutPreset.UsGeneral, config, 11, shut);
            var allocation = PrecinctAllocator.Allocate(election, alone, groups.Select(g => g.District).ToArray());

            Assert.Empty(allocation.UnallocatedDistricts);
            for (int q = 0; q < alone.Length; q++)
            for (int p = 0; p < parties.Length; p++)
                Assert.InRange(allocation.Returns[q].PartyVotes[p] - own.Districts[q].PartyVotes[p], -1L, 1L);
        }

        [Fact]
        public void OneVoterPrecinctsNeverTakeTwoBallots()
        {
            var group = TestCity.Group(count: 10);
            var city = new GroupTable(1, new[] { group });
            var election = Run(city, EqualParties(4));
            var groups = Enumerable.Range(0, 10).Select(q => With(group, q, 1)).ToArray();
            var allocation = PrecinctAllocator.Allocate(election, groups, new int[10]);

            Assert.Empty(allocation.UnallocatedDistricts);
            Assert.True(election.Result.Votes > 0);
            Assert.All(allocation.Returns, p => Assert.InRange(p.Tally.Votes, 0L, 1L));
            CheckTotals(election.Result.Districts[0], allocation.Returns);
        }

        [Fact]
        public void FeasibleDistrictTotalCanExceedThePreferredPrecinctTurnout()
        {
            // Each party rounds 1.6 to two. The total exceeds the preferred rounding of 6.4
            // but fits the eight eligible voters in the precinct.
            var group = TestCity.Group(count: 8);
            var election = Run(new GroupTable(1, new[] { group }), EqualParties(4));
            var allocation = PrecinctAllocator.Allocate(election, new[] { group }, new[] { 0 });

            Assert.Equal(8L, election.Result.Votes);
            Assert.Empty(allocation.UnallocatedDistricts);
            CheckTotals(election.Result.Districts[0], allocation.Returns);
        }

        [Fact]
        public void EqualPopulationWithDifferentSlotsIsLeftAtDistrictLevel()
        {
            var city = TestCity.PoorAndRich();
            var election = Run(city, TestCity.TwoParties);
            var changed = city.Groups.ToArray();
            changed[0] = TestCity.Group(count: changed[0].Count, district: changed[0].District);

            var allocation = PrecinctAllocator.Allocate(election, changed, new[] { 0, 1 });

            Assert.Equal(new[] { 0 }, allocation.UnallocatedDistricts.ToArray());
            Assert.Null(allocation.Returns[0]);
            CheckTotals(election.Result.Districts[1], new[] { allocation.Returns[1] });
        }

        [Fact]
        public void ImpossibleLegacyTotalsStayAtDistrictLevel()
        {
            // Four equally ranked parties independently round 0.6 votes up to one for a three-voter district.
            var group = TestCity.Group(count: 3);
            var election = Run(new GroupTable(1, new[] { group }), EqualParties(4));
            var allocation = PrecinctAllocator.Allocate(election, new[] { group }, new[] { 0 });

            Assert.Equal(4L, election.Result.Districts[0].Votes);
            Assert.Equal(new[] { 0 }, allocation.UnallocatedDistricts.ToArray());
            Assert.Null(Assert.Single(allocation.Returns));
        }

        private static ElectionWithRates Run(GroupTable city, Party[] parties)
        {
            var config = new ModelConfig { TurnoutVariation = 0 };
            return ElectionModel.RunElectionWithRates(city, parties, null, GoverningRule.PopularVote,
                TurnoutPreset.Nordic, config, 7);
        }

        private static Party[] EqualParties(int count) => Enumerable.Range(0, count)
            .Select(i => new Party($"p{i}", $"Party {i}", 0, new Position(0, 0))).ToArray();

        private static VoterGroup With(VoterGroup group, int precinct, int count) =>
            new VoterGroup(precinct, group.Age, group.Education, group.WealthBand, group.Job, count, group.AvgHappiness);

        private static void CheckTotals(DistrictResult district, IReadOnlyList<PrecinctResult> precincts)
        {
            Assert.Equal(district.Eligible, precincts.Sum(p => p.Tally.Eligible));
            Assert.Equal(district.Votes, precincts.Sum(p => p.Tally.Votes));
            Assert.All(precincts, p => Assert.InRange(p.Tally.Votes, 0L, p.Tally.Eligible));
            for (int party = 0; party < district.PartyVotes.Length; party++)
                Assert.Equal(district.PartyVotes[party], precincts.Sum(p => p.PartyVotes[party]));
        }
    }
}
