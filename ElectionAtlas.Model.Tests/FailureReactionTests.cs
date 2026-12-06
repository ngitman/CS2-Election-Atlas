using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>The uneven reaction to a failing government (FailureReaction.Uneven).</summary>
    public class FailureReactionTests
    {
        private static readonly Position LeftBase = new Position(-0.6f, -0.4f);
        private static readonly Position Torn = new Position(0f, 0f);
        private const float Shock = 1.2f;

        private static ModelConfig Config(FailureReaction reaction)
        {
            var cfg = new ModelConfig();
            cfg.Failure.Reaction = reaction;
            return cfg;
        }

        private static readonly ModelConfig Uniform = Config(FailureReaction.Uniform);
        private static readonly ModelConfig Uneven = Config(FailureReaction.Uneven);

        private static float LeftShare(Position voter, ModelConfig cfg, float penalty, float happiness = 50f)
        {
            return LeftShare(voter, cfg, penalty, happiness, out _);
        }

        private static float LeftShare(Position voter, ModelConfig cfg, float penalty, float happiness, out FailureTurnout turnout)
        {
            var shares = new float[2];
            VoteModel.Shares(voter, happiness, TestCity.TwoParties, 0, cfg, shares, penalty, out turnout);
            return shares[0];
        }

        /// <summary>A random city with every group at 50 happiness or more: a working government by the happiness measure.</summary>
        private static GroupTable ContentCity(int seed)
        {
            var random = TestCity.Random(12, seed);
            return new GroupTable(random.DistrictCount, random.Groups.Select(g =>
                new VoterGroup(g.District, g.Age, g.Education, g.WealthBand, g.Job, g.Count, 50f + g.AvgHappiness / 2f)));
        }

        [Fact]
        public void Defaults_AreTheSignedOffReaction()
        {
            // Owner sign-off, 2026-12-05: the uneven reaction is on by default, with the calibrated coefficients.
            var failure = new ModelConfig().Failure;
            Assert.Equal(FailureReaction.Uneven, failure.Reaction);
            Assert.Equal(0.5f, failure.LoyaltyScale);
            Assert.Equal(0.3f, failure.StayHome);
            Assert.Equal(0.1f, failure.Mobilization);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void WorkingGovernment_GivesExactlyTheUniformResult(int seed)
        {
            var table = ContentCity(seed);
            var a = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uniform, 3);
            var b = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uneven, 3);

            Assert.Equal(a.PartyVotes, b.PartyVotes);
            for (int d = 0; d < a.Districts.Count; d++)
                Assert.Equal(a.Districts[d].PartyVotes, b.Districts[d].PartyVotes);

            var pollA = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Uniform);
            var pollB = ElectionModel.RunPoll(table, TestCity.TwoParties, "left", Uneven);
            Assert.Equal(pollA.Intention, pollB.Intention);
            Assert.Equal(pollA.Approval, pollB.Approval);
        }

        [Fact]
        public void NobodyGoverning_GivesExactlyTheUniformResult()
        {
            var table = TestCity.Random(8, 3);
            var shut = new GovernmentCondition(10, 0.5f);
            var a = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uniform, 4, shut);
            var b = ElectionModel.RunElection(table, TestCity.TwoParties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uneven, 4, shut);
            Assert.Equal(a.PartyVotes, b.PartyVotes);
        }

        [Fact]
        public void Base_LosesLessThanTornVoters_AndLessThanUnderUniform()
        {
            float baseDrop = LeftShare(LeftBase, Uneven, 0f) - LeftShare(LeftBase, Uneven, Shock);
            float tornDrop = LeftShare(Torn, Uneven, 0f) - LeftShare(Torn, Uneven, Shock);
            float baseUniformDrop = LeftShare(LeftBase, Uniform, 0f) - LeftShare(LeftBase, Uniform, Shock);

            Assert.True(baseDrop > 0f);
            Assert.True(baseDrop < tornDrop / 4f, $"base {baseDrop}, torn {tornDrop}");
            Assert.True(baseDrop < baseUniformDrop / 4f, $"base {baseDrop}, uniform {baseUniformDrop}");
        }

        [Fact]
        public void TornGroup_SwitchesOnHalfTheShock()
        {
            float torn = LeftShare(Torn, Uneven, Shock);
            float halfShock = LeftShare(Torn, Uniform, Shock / 2f);
            Assert.Equal(halfShock, torn, 5);
        }

        [Fact]
        public void Base_StaysHome_WhileOpponentsTurnOutMore()
        {
            LeftShare(LeftBase, Uneven, Shock, 50f, out var baseTurnout);
            LeftShare(Torn, Uneven, Shock, 50f, out var tornTurnout);

            Assert.True(baseTurnout.Governing < tornTurnout.Governing);
            Assert.True(tornTurnout.Governing < 0f);
            Assert.Equal(Uneven.Failure.Mobilization * Shock, baseTurnout.Others, 5);
        }

        [Fact]
        public void Uniform_LeavesTurnoutAlone()
        {
            LeftShare(LeftBase, Uniform, Shock, 20f, out var turnout);
            Assert.True(turnout.IsNone);
        }

        [Fact]
        public void Unhappiness_IsPartOfTheShock()
        {
            float uniformDrop = LeftShare(LeftBase, Uniform, 0f, 50f) - LeftShare(LeftBase, Uniform, 0f, 10f);
            float unevenDrop = LeftShare(LeftBase, Uneven, 0f, 50f) - LeftShare(LeftBase, Uneven, 0f, 10f, out var turnout);

            Assert.True(unevenDrop > 0f && unevenDrop < uniformDrop);
            Assert.True(turnout.Governing < 0f);
        }

        [Fact]
        public void LoyaltyNeverReversesTheOrder()
        {
            // Along the line from the Left's base to the Right's, the Left's share under a shock keeps falling.
            float previous = float.MaxValue;
            for (int i = 0; i <= 100; i++)
            {
                float t = -1f + i / 50f;
                float share = LeftShare(new Position(0.6f * t, 0.4f * t), Uneven, 1.5f);
                Assert.True(share <= previous, $"at {t}");
                previous = share;
            }
        }

        [Fact]
        public void LargerShock_CostsMore()
        {
            foreach (var voter in new[] { LeftBase, Torn, new Position(0.5f, 0.3f) })
                Assert.True(LeftShare(voter, Uneven, 1.2f) < LeftShare(voter, Uneven, 0.4f));
        }

        [Fact]
        public void Defectors_GoToTheNearestAlternative()
        {
            var parties = SampleParties.Four(); // Greens, Labour (governing), Liberals, Conservatives
            var voter = new Position(-0.5f, -0.3f);
            var before = new float[4];
            var after = new float[4];
            VoteModel.Shares(voter, 50f, parties, 1, Uneven, before);
            VoteModel.Shares(voter, 50f, parties, 1, Uneven, after, Shock);

            float greens = after[0] - before[0], liberals = after[2] - before[2], conservatives = after[3] - before[3];
            Assert.True(after[1] < before[1]);
            Assert.True(greens > liberals && liberals > conservatives, $"{greens} {liberals} {conservatives}");
        }

        [Fact]
        public void Shutdown_TheGovernmentsStrongholdHoldsMostlyThroughTurnout()
        {
            var table = TestCity.PoorAndRich(happiness: 60f);
            var shut = new GovernmentCondition(12, 0.2f);
            var normal = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uneven, 5);
            var uniform = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uniform, 5, shut);
            var uneven = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UsGeneral, Uneven, 5, shut);

            int stronghold = normal.Districts.OrderByDescending(d => LeftShareOf(d)).First().District;
            var before = normal.Districts[stronghold];
            var after = uneven.Districts[stronghold];

            Assert.True(uneven.Shares[0] < normal.Shares[0] - 0.03f, "the government still loses ground citywide");
            Assert.True(LeftShareOf(before) - LeftShareOf(after) < LeftShareOf(before) - LeftShareOf(uniform.Districts[stronghold]));
            Assert.True(after.Turnout < before.Turnout);

            long leftLost = before.PartyVotes[0] - after.PartyVotes[0];
            long rightGained = after.PartyVotes[1] - before.PartyVotes[1];
            Assert.True(leftLost > 2 * rightGained, $"lost {leftLost}, rival gained {rightGained}");
        }

        [Fact]
        public void Uneven_IsDeterministic()
        {
            var table = TestCity.Random(6, 9);
            var shut = new GovernmentCondition(5, 0.3f);
            var a = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UkGeneral, Uneven, 11, shut);
            var b = ElectionModel.RunElection(table, TestCity.TwoParties, "left", GoverningRule.PopularVote, TurnoutPreset.UkGeneral, Uneven, 11, shut);
            Assert.Equal(a.PartyVotes, b.PartyVotes);
            Assert.Equal(a.Votes, b.Votes);
        }

        private static float LeftShareOf(DistrictResult d) => d.Votes > 0 ? (float)d.PartyVotes[0] / d.Votes : 0f;
    }
}
