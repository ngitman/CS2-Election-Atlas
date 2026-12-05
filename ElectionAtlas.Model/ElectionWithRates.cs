namespace ElectionAtlas.Model
{
    /// <summary>
    /// A district election and the group turnout and party shares used to calculate its ballots. A failing government's
    /// own voters turn out differently from everyone else's (FailureWeights), so each group keeps both turnouts.
    /// </summary>
    public sealed class ElectionWithRates
    {
        private readonly int m_Incumbent;
        private readonly float[] m_Turnout;
        private readonly float[] m_GoverningTurnout;
        private readonly float[] m_Shares;

        internal ElectionWithRates(ElectionResult result, GroupTable voters, int outsideDistrict, int incumbent, float[] turnout,
            float[] governingTurnout, float[] shares)
        {
            Result = result;
            Voters = voters;
            OutsideDistrict = outsideDistrict;
            m_Incumbent = incumbent;
            m_Turnout = turnout;
            m_GoverningTurnout = governingTurnout;
            m_Shares = shares;
        }

        public ElectionResult Result { get; }
        internal GroupTable Voters { get; }
        internal int OutsideDistrict { get; }

        internal double ExpectedVotes(int group, int party, int members) =>
            members * (double)(party == m_Incumbent ? m_GoverningTurnout[group] : m_Turnout[group]) *
            m_Shares[group * Result.PartyIds.Length + party];
    }
}
