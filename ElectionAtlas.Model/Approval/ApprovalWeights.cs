using System;

namespace ElectionAtlas.Model.Approval
{
    /// <summary>
    /// Every number behind how government actions and city conditions move approval, in approval points per voter (0 to 100
    /// scale). Starting values for playtesting.
    /// </summary>
    public sealed class ApprovalWeights
    {
        /// <summary>The most a group's approval can lose or gain from all of this together.</summary>
        public float LossCap = 40f, GainCap = 15f;

        /// <summary>Good news moves voters less than bad news: a gain counts this much of the matching loss.</summary>
        public float GainShare = 0.6f;

        /// <summary>A decision is forgotten once it moves no voter by this many points.</summary>
        public float ForgottenBelow = 0.1f;

        // Decisions: points at once, halving over the half-life (months).
        public float BudgetPerPoint = 0.15f, BudgetHalfLife = 2f;
        public float ResidentialTaxPerPoint = 2f, TaxHalfLife = 4f;
        public float SectorTaxPerPoint = 1f, OwnerTaxPerPoint = 1f, PriceTaxPerPoint = 0.2f;
        public float FeePerPercent = 0.08f, FeeHalfLife = 3f;
        public float ClosurePoints = 8f, ReopeningPoints = 2f, OpeningPoints = 4f, BuildingHalfLife = 4f;

        // Unemployment, rates in percent.
        public float JoblessPoints = 12f, LongJoblessPoints = 20f, LongJoblessMonths = 3f;
        public float CityUnemploymentPerPoint = 1.25f, LocalUnemploymentPerPoint = 0.5f;

        /// <summary>
        /// The unemployment rate voters take as normal. The game's rate runs well above a real country's: it also counts
        /// teenagers out of school and people who work outside the city as jobless, and new residents only stay away above
        /// 15%. Voters expect somewhat better than that.
        /// </summary>
        public float NaturalUnemployment = 10f;

        // Conditions compared with what people are used to (CellReferences).
        public float CoverageLossPoints = 20f;
        public float RentPerPoint = 0.5f, RentCap = 12f;
        public float CommutePerPercent = 0.2f, CommuteCap = 6f;
        public float NormalHomelessness = 1f, HomelessnessPerPoint = 0.8f, HomelessnessCap = 8f;

        /// <summary>No group relies on a service more than this many times the city's average.</summary>
        public float RelianceCap = 2.5f;

        public static readonly int RelianceRows = Enum.GetValues(typeof(Reliance)).Length;

        private static readonly float[] s_WelfareByWealth = { 2f, 1f, 0.3f, 0.1f };
        private static readonly float[] s_TransitByWealth = { 1.5f, 1.5f, 1f, 0.5f };
        private static readonly float[] s_TaxByWealth = { 0.7f, 0.9f, 1.1f, 1.4f };
        private static readonly float[] s_FeeByWealth = { 1.5f, 1f, 1f, 0.6f };
        private const float kHouseTax = 1.2f, kTowerTax = 0.9f;

        /// <summary>How far from the city's average density (in logarithms) counts as detached houses or as towers.</summary>
        private const float kDensityStep = 0.5f;

        /// <summary>What is left of an effect <paramref name="age"/> months on.</summary>
        public static float Decay(double age, float halfLife) =>
            age <= 0 ? 1f : halfLife <= 0f ? 0f : (float)Math.Pow(0.5, age / halfLife);

        /// <summary>Good news counts less: scales a positive number of points by <see cref="GainShare"/>.</summary>
        public float Felt(float points) => points > 0f ? points * GainShare : points;

        public float HalfLife(ActionKind kind)
        {
            switch (kind)
            {
                case ActionKind.Budget: return BudgetHalfLife;
                case ActionKind.ResidentialTax:
                case ActionKind.BusinessTax: return TaxHalfLife;
                case ActionKind.Fee: return FeeHalfLife;
                default: return BuildingHalfLife;
            }
        }

        /// <summary>The points a decision is worth right away to a voter with an average stake in it.</summary>
        public float Points(in GovernmentAction action)
        {
            switch (action.Kind)
            {
                case ActionKind.Budget: return Felt(BudgetPerPoint * action.Delta);
                case ActionKind.ResidentialTax: return Felt(-ResidentialTaxPerPoint * action.Delta);
                // Plain tax points: workers, owners and customers each weigh them their own way (ApprovalModel).
                case ActionKind.BusinessTax: return Felt(-action.Delta);
                case ActionKind.Fee: return Felt(-FeePerPercent * action.Delta);
                case ActionKind.Closure: return -ClosurePoints;
                case ActionKind.Reopening: return Felt(ReopeningPoints);
                case ActionKind.Opening: return Felt(OpeningPoints);
                default: return 0f;
            }
        }

        /// <summary>The points left of a decision at <paramref name="now"/>, before any group's stake.</summary>
        public float PointsLeft(in GovernmentAction action, double now) => Points(action) * Decay(now - action.Time, HalfLife(action.Kind));

        /// <summary>The most any voter can still feel of a decision: an upper bound, for dropping old ones.</summary>
        internal float LargestEffect(in GovernmentAction action, double now)
        {
            float stake = action.Kind == ActionKind.ResidentialTax ? s_TaxByWealth[3] * kHouseTax
                : action.Kind == ActionKind.BusinessTax ? SectorTaxPerPoint + OwnerTaxPerPoint
                : action.Kind == ActionKind.Fee ? RelianceCap * s_FeeByWealth[0]
                : RelianceCap;
            return Math.Abs(PointsLeft(action, now)) * stake;
        }

        /// <summary>How much a group relies on a service, before comparing it with the city's average.</summary>
        /// <param name="withChildren">The share of the group living with children or teenagers.</param>
        public static float RawReliance(Reliance service, in VoterGroup g, float withChildren, float averageLogDensity)
        {
            bool elderly = g.Age == AgeBand.Elderly;
            switch (service)
            {
                case Reliance.Healthcare: return (elderly ? 1.6f : 1f) + (g.WealthBand == 0 ? 0.3f : 0f);
                case Reliance.Police: return (elderly ? 1.2f : 1f) * (g.WealthBand == 3 ? 1.3f : 1f);
                case Reliance.Park: return 0.6f + 0.4f * withChildren;
                case Reliance.PostService: return 0.4f;
                case Reliance.School: return 0.4f + 1.6f * withChildren;
                case Reliance.HigherEducation: return g.Job == JobSector.Student ? 2f : g.Education == 4 ? 1f : 0.4f;
                // One budget and one coverage for every school level: whichever of the two matters more to the group.
                case Reliance.Education:
                    return Math.Max(RawReliance(Reliance.School, g, withChildren, averageLogDensity),
                        RawReliance(Reliance.HigherEducation, g, withChildren, averageLogDensity));
                case Reliance.Welfare:
                    return s_WelfareByWealth[g.WealthBand] * (g.Job == JobSector.Unemployed ? 1.5f : 1f) * (elderly ? 1.2f : 1f);
                case Reliance.Transit:
                    return (g.Job == JobSector.Student ? 1.5f : s_TransitByWealth[g.WealthBand])
                        * (DensitySide(g, averageLogDensity) > 0 ? 1.3f : 1f);
                default: return 0.8f; // fire and rescue, shelters, utilities and roads: everyone alike
            }
        }

        /// <summary>How strongly a group feels its own residential tax rate: income, work and the kind of home. The game has
        /// no home ownership, so detached houses stand in for owners.</summary>
        public static float TaxSensitivity(in VoterGroup g, float averageLogDensity)
        {
            float work = g.Job == JobSector.Retired ? 0.6f : g.Job == JobSector.Student ? 0.4f : g.Job == JobSector.Unemployed ? 0.5f
                : g.Age == AgeBand.Elderly ? 0.8f : 1f;
            int density = DensitySide(g, averageLogDensity);
            return s_TaxByWealth[g.WealthBand] * work * (density < 0 ? kHouseTax : density > 0 ? kTowerTax : 1f);
        }

        public static float FeeSensitivity(in VoterGroup g) => s_FeeByWealth[g.WealthBand];

        /// <summary>-1 for homes much less dense than the city's average, +1 for much denser ones, 0 in between or unknown.</summary>
        private static int DensitySide(in VoterGroup g, float averageLogDensity)
        {
            if (!g.HasHousingDensity) return 0;
            float gap = g.LogHousingDensity - averageLogDensity;
            return gap < -kDensityStep ? -1 : gap > kDensityStep ? 1 : 0;
        }
    }
}
