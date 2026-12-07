using System;
using System.Collections.Generic;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>An election's saved precinct returns (save format v5): what an election accepts, and what survives a remap.</summary>
    public class PrecinctSnapshotTests
    {
        private static readonly ModelConfig Cfg = new ModelConfig();

        // Old Town (index 0) is a seat; index 1 is the outside bucket.
        private static ElectionSnapshot Election()
        {
            var table = new GroupTable(2, new[]
            {
                new VoterGroup(0, AgeBand.Adult, 4, 3, JobSector.Office, 5000, 50f),
                new VoterGroup(1, AgeBand.Adult, 0, 0, JobSector.Unemployed, 300, 50f),
            });
            var districts = new[] { new DistrictInfo(1000, "Old Town"), DistrictInfo.Outside };
            var result = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote,
                TurnoutPreset.UsGeneral, Cfg, 3, default, DistrictInfo.IndexOfOutside(districts));
            return ElectionSnapshot.Capture(result, TestCity.TwoParties, districts, 1, 2031, 4, Cfg.Map);
        }

        private static int[][] Square(int x, int z, int size) => new[] { new[] { x, z, x + size, z, x + size, z + size, x, z + size } };

        private static PrecinctSnapshot Precinct(int district, int number, long[] votes = null) =>
            new PrecinctSnapshot(district, number, Square(number * 10_000, 0, 5_000), 1000, votes ?? new long[] { 300, 200 }, 0x336699);

        [Fact]
        public void RecordPrecincts_KeepsMatchingReturns()
        {
            var election = Election();
            Assert.Empty(election.Precincts);

            election.RecordPrecincts(new[] { Precinct(0, 1), Precinct(0, 2, new long[] { 100, 400 }) });

            Assert.Equal(2, election.Precincts.Count);
            Assert.Equal(1, election.Precincts[1].Tally.WinnerIndex);
            Assert.Equal(500, election.Precincts[1].Tally.Votes);
        }

        public static IEnumerable<object[]> Mismatched()
        {
            yield return new object[] { Precinct(5, 1) };                         // no such district
            yield return new object[] { Precinct(-1, 1) };
            yield return new object[] { Precinct(1, 1) };                         // the outside bucket isn't a seat
            yield return new object[] { Precinct(0, 0) };                         // precinct numbers start at 1
            yield return new object[] { Precinct(0, 1, new long[] { 1, 2, 3 }) }; // three parties in a two-party election
        }

        [Theory]
        [MemberData(nameof(Mismatched))]
        public void RecordPrecincts_RejectsAReturnThatDoesNotFitTheElection_AndKeepsNone(PrecinctSnapshot bad)
        {
            var election = Election();

            Assert.Throws<ArgumentException>(() => election.RecordPrecincts(new[] { Precinct(0, 1), bad }));

            Assert.Empty(election.Precincts); // the save reader drops them all and keeps the election's districts
        }

        [Fact]
        public void RecordPrecincts_OnlyOnce()
        {
            var election = Election();
            election.RecordPrecincts(new[] { Precinct(0, 1) });

            Assert.Throws<InvalidOperationException>(() => election.RecordPrecincts(new[] { Precinct(0, 2) }));
            Assert.Equal(1, election.Precincts[0].Number);
        }

        [Fact]
        public void RemapDistricts_CarriesThePrecinctsToTheRemappedElection()
        {
            var ledger = new ElectionLedger();
            var election = Election();
            election.RecordPrecincts(new[] { Precinct(0, 1), Precinct(0, 2) });
            ledger.Archive.Add(election);

            ledger.RemapDistricts(new DistrictRemap(new Dictionary<long, long> { [1000] = 7L << 32 | 3 }));

            var remapped = ledger.Archive.Latest;
            Assert.NotSame(election, remapped);
            Assert.Equal(7L << 32 | 3, remapped.Districts[0].DistrictId);
            Assert.Equal(2, remapped.Precincts.Count);
            Assert.Equal(0, remapped.Precincts[1].District); // an index into the election's own districts, unchanged
        }

        [Fact]
        public void FromReturns_TriangulatesEachSavedOutline()
        {
            var geometry = PrecinctMapGeometry.FromReturns(new[] { Precinct(0, 1), Precinct(0, 2) });

            Assert.Equal(4, geometry.Triangles.Count); // two squares, two triangles each
        }
    }
}
