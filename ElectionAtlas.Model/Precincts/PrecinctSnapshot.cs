namespace ElectionAtlas.Model.Precincts
{
    /// <summary>A precinct's election-day bounds and return. The district index refers to the election's district array.</summary>
    public sealed class PrecinctSnapshot
    {
        public PrecinctSnapshot(int district, int number, int[][] rings, long eligible, long[] partyVotes, uint mapColor)
        {
            District = district;
            Number = number;
            Rings = rings;
            PartyVotes = partyVotes;
            Tally = RegionTally.From(partyVotes, eligible);
            MapColor = mapColor;
        }

        public int District { get; }
        public int Number { get; }
        public int[][] Rings { get; }
        public long[] PartyVotes { get; }
        public RegionTally Tally { get; }
        public uint MapColor { get; }
    }
}
