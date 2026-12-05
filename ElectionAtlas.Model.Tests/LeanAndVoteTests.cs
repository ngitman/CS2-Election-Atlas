using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class LeanAndVoteTests
    {
        private static readonly ModelConfig Cfg = new ModelConfig();

        /// <summary>Demographics only: no place measurements, so the city average is irrelevant, and no profile.</summary>
        private static Position Lean(VoterGroup g, LeanWeights w) => LeanModel.Lean(g, w, PlaceCenters.Of(w, default), DistrictProfile.Unknown);

        [Fact]
        public void Lean_RicherGroupsSitFurtherRight()
        {
            var poor = Lean(TestCity.Group(wealth: 0), Cfg.Lean);
            var rich = Lean(TestCity.Group(wealth: 3), Cfg.Lean);
            Assert.True(rich.Economic > poor.Economic);
        }

        [Fact]
        public void Lean_MoreEducatedGroupsAreMoreProgressive()
        {
            var none = Lean(TestCity.Group(education: 0), Cfg.Lean);
            var uni = Lean(TestCity.Group(education: 4), Cfg.Lean);
            Assert.True(uni.Social < none.Social);
        }

        [Fact]
        public void Lean_ElderlyGroupsAreMoreTraditional()
        {
            var adult = Lean(TestCity.Group(age: AgeBand.Adult, job: JobSector.Retired), Cfg.Lean);
            var elderly = Lean(TestCity.Group(age: AgeBand.Elderly, job: JobSector.Retired), Cfg.Lean);
            Assert.True(elderly.Social > adult.Social);
        }

        [Fact]
        public void Lean_AppliesStudentWeights()
        {
            var weights = new LeanWeights { StudentEconomic = -0.1f, StudentSocial = -0.2f };
            var student = Lean(TestCity.Group(job: JobSector.Student), weights);
            var commercial = Lean(TestCity.Group(job: JobSector.Commercial), weights);

            Assert.Equal(weights.StudentEconomic - weights.CommercialEconomic, student.Economic - commercial.Economic, 4);
            Assert.Equal(weights.StudentSocial - weights.CommercialSocial, student.Social - commercial.Social, 4);
        }

        [Fact]
        public void Lean_StaysInsideTheAxes_EvenWithExtremeWeights()
        {
            var w = new LeanWeights { WealthEconomicRichest = 5f, EducationSocialNone = 5f };
            var p = Lean(TestCity.Group(wealth: 3, education: 0), w);
            Assert.InRange(p.Economic, -1f, 1f);
            Assert.InRange(p.Social, -1f, 1f);
        }

        private static readonly Party[] FarLeftAndCentre =
        {
            new Party("ds", "Democratic Socialist", 0, new Position(-0.8f, -0.6f)),
            new Party("c", "Centrist", 0, new Position(0f, 0f)),
        };

        private static float[] SharesWith(float direction, Position voter, Party[] parties)
        {
            var cfg = new ModelConfig { DirectionWeight = direction };
            var shares = new float[parties.Length];
            VoteModel.Shares(voter, 50f, parties, -1, cfg, shares);
            return shares;
        }

        [Fact]
        public void Direction_DrawsVotersToAFarPartyOnTheirSide_ThatTheCentristWouldOtherwiseWin()
        {
            var clearlyLeft = new Position(-0.35f, -0.3f);
            Assert.True(SharesWith(0f, clearlyLeft, FarLeftAndCentre)[1] > 0.5f);   // nearest party: the centrist
            Assert.True(SharesWith(1.5f, clearlyLeft, FarLeftAndCentre)[0] > 0.5f); // with direction: the far left
            Assert.Equal(1f, SharesWith(1.5f, clearlyLeft, FarLeftAndCentre).Sum(), 4);
        }

        [Fact]
        public void Direction_LeavesAVoterAtTheCentre_AndTheCentristsPull_Unchanged()
        {
            Assert.Equal(SharesWith(0f, new Position(0f, 0f), FarLeftAndCentre), SharesWith(2f, new Position(0f, 0f), FarLeftAndCentre));

            // A voter on the other side is pushed further from the far left; the centrist gains nothing for itself.
            var right = new Position(0.3f, 0.2f);
            Assert.True(SharesWith(1.5f, right, FarLeftAndCentre)[1] > SharesWith(0f, right, FarLeftAndCentre)[1]);
        }

        [Fact]
        public void Direction_IsSymmetric_AcrossTheCentre()
        {
            var mirrored = FarLeftAndCentre.Select(p => new Party(p.Id, p.Name, 0, new Position(-p.Position.Economic, -p.Position.Social))).ToArray();
            var left = SharesWith(1.2f, new Position(-0.3f, -0.2f), FarLeftAndCentre);
            var right = SharesWith(1.2f, new Position(0.3f, 0.2f), mirrored);
            Assert.Equal(left[0], right[0], 5);
        }

        [Fact]
        public void Shares_SumToOne_AndFavorTheNearestParty()
        {
            var parties = new[]
            {
                new Party("a", "A", 0, new Position(-0.8f, 0f)),
                new Party("b", "B", 0, new Position(0f, 0f)),
                new Party("c", "C", 0, new Position(0.8f, 0.8f)),
            };
            var shares = new float[3];

            VoteModel.Shares(new Position(-0.7f, 0.1f), 50f, parties, -1, Cfg, shares);

            Assert.Equal(1f, shares.Sum(), 4);
            Assert.True(shares[0] > shares[1] && shares[1] > shares[2]);
        }

        [Fact]
        public void Shares_HappyVotersRewardTheIncumbent_UnhappyVotersPunishIt()
        {
            var midpoint = new Position(0f, 0f); // equally far from both parties
            var happy = new float[2];
            var neutral = new float[2];
            var unhappy = new float[2];

            VoteModel.Shares(midpoint, 90f, TestCity.TwoParties, 0, Cfg, happy);
            VoteModel.Shares(midpoint, 50f, TestCity.TwoParties, 0, Cfg, neutral);
            VoteModel.Shares(midpoint, 10f, TestCity.TwoParties, 0, Cfg, unhappy);

            Assert.Equal(0.5f, neutral[0], 4);
            Assert.True(happy[0] > 0.5f);
            Assert.True(unhappy[0] < 0.5f);
        }

        [Fact]
        public void Shares_SurviveLargeDistanceWeights()
        {
            var cfg = new ModelConfig { DistanceWeight = 1000f };
            var shares = new float[2];
            VoteModel.Shares(new Position(-1f, -1f), 50f, TestCity.TwoParties, -1, cfg, shares);
            Assert.All(shares, s => Assert.False(float.IsNaN(s)));
            Assert.Equal(1f, shares[0], 4);
        }
    }
}
