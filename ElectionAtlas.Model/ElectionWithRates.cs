namespace ElectionAtlas.Model
{
    /// <summary>A district election and the group turnout and party shares used to calculate its ballots.</summary>
    public sealed class ElectionWithRates
    {
        private readonly float[] m_Turnout;
        private readonly float[] m_Shares;

        internal ElectionWithRates(ElectionResult result, GroupTable voters, int outsideDistrict, float[] turnout, float[] shares)
        {
            Result = result;
            Voters = voters;
            OutsideDistrict = outsideDistrict;
            m_Turnout = turnout;
            m_Shares = shares;
        }

        public ElectionResult Result { get; }
        internal GroupTable Voters { get; }
        internal int OutsideDistrict { get; }

        internal double ExpectedVotes(int group, int party, int members) =>
            members * (double)m_Turnout[group] * m_Shares[group * Result.PartyIds.Length + party];
    }
}
