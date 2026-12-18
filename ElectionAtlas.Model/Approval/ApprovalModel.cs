using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Approval
{
    /// <summary>Why approval stands where it does: the points each cause adds or takes away.</summary>
    public struct TermBreakdown
    {
        public float Unemployment, Budget, Tax, Fees, Buildings, Coverage, Rent, Commute, Homelessness;

        public const int Count = 9;

        public float Total => Unemployment + Budget + Tax + Fees + Buildings + Coverage + Rent + Commute + Homelessness;

        public float this[int term]
        {
            get
            {
                switch (term)
                {
                    case 0: return Unemployment;
                    case 1: return Budget;
                    case 2: return Tax;
                    case 3: return Fees;
                    case 4: return Buildings;
                    case 5: return Coverage;
                    case 6: return Rent;
                    case 7: return Commute;
                    case 8: return Homelessness;
                    default: throw new ArgumentOutOfRangeException(nameof(term));
                }
            }
            set
            {
                switch (term)
                {
                    case 0: Unemployment = value; break;
                    case 1: Budget = value; break;
                    case 2: Tax = value; break;
                    case 3: Fees = value; break;
                    case 4: Buildings = value; break;
                    case 5: Coverage = value; break;
                    case 6: Rent = value; break;
                    case 7: Commute = value; break;
                    case 8: Homelessness = value; break;
                    default: throw new ArgumentOutOfRangeException(nameof(term));
                }
            }
        }

        public TermBreakdown Scaled(float by)
        {
            var scaled = new TermBreakdown();
            for (int t = 0; t < Count; t++) scaled[t] = this[t] * by;
            return scaled;
        }
    }

    /// <summary>The government's record for a poll or an election. Passing none leaves approval and votes to happiness and the City Hall.</summary>
    public sealed class ApprovalContext
    {
        public IReadOnlyList<GovernmentAction> Actions = Array.Empty<GovernmentAction>();

        /// <summary>The moment of the poll, in months.</summary>
        public double Now;

        /// <summary>The city's rates as the game shows them, in percent; negative when unknown.</summary>
        public float UnemploymentRate = -1f, HomelessnessRate = -1f;

        /// <summary>The player's sensitivity setting: scales every term.</summary>
        public float Sensitivity = 1f;

        /// <summary>The budget that pays for each <see cref="CoverageKind"/>, read from the city's own buildings where it has any.</summary>
        public BudgetKind[] BudgetOfCoverage = DefaultBudgets();

        public static BudgetKind[] DefaultBudgets() => new[]
        {
            BudgetKind.HealthcareAndDeathcare, BudgetKind.FireAndRescue, BudgetKind.PoliceAndAdministration,
            BudgetKind.ParksAndRecreation, BudgetKind.Communications, BudgetKind.Education, BudgetKind.FireAndRescue,
            BudgetKind.HealthcareAndDeathcare,
        };
    }

    /// <summary>
    /// How the government's decisions and the state of the city move each voter group's approval. Built once per poll or
    /// election; then one call per group.
    /// </summary>
    public sealed class ApprovalModel
    {
        private static readonly int s_Budgets = Enum.GetValues(typeof(BudgetKind)).Length;

        private readonly GroupTable m_Table;
        private readonly ApprovalWeights m_Weights;
        private readonly ApprovalContext m_Context;
        private readonly ApprovalInputs m_Inputs;

        // Points left of every decision, added up by what it was about.
        private readonly float[] m_Budget = new float[s_Budgets];
        private readonly float[] m_ResidentialTax = new float[VoterGroup.EducationLevels];
        private readonly float[] m_SectorTax = new float[3]; // Commercial, Industrial, Office
        private readonly float[] m_Fee = new float[ApprovalWeights.RelianceRows];
        private readonly float m_BuildingDecay;

        private readonly double[] m_AverageReliance = new double[ApprovalWeights.RelianceRows];
        private readonly float[] m_LocalUnemployment; // each district's rate minus the city's, in points

        public ApprovalModel(GroupTable table, ApprovalWeights weights, ApprovalContext context)
        {
            m_Table = table ?? throw new ArgumentNullException(nameof(table));
            m_Weights = weights ?? throw new ArgumentNullException(nameof(weights));
            m_Context = context ?? throw new ArgumentNullException(nameof(context));
            m_Inputs = table.Approval;

            foreach (var action in context.Actions)
            {
                float left = weights.PointsLeft(action, context.Now);
                switch (action.Kind)
                {
                    case ActionKind.Budget: Add(m_Budget, action.Key, left); break;
                    case ActionKind.ResidentialTax: Add(m_ResidentialTax, action.Key, left); break;
                    case ActionKind.BusinessTax: Add(m_SectorTax, action.Key, left); break;
                    case ActionKind.Fee: Add(m_Fee, action.Key, left); break;
                    // Buildings reach only the homes around them: the census has already added them up (ApprovalRow.Buildings).
                }
            }
            m_BuildingDecay = m_Inputs != null ? ApprovalWeights.Decay(context.Now - m_Inputs.Time, weights.BuildingHalfLife) : 0f;

            var workers = new long[table.DistrictCount];
            var jobless = new long[table.DistrictCount];
            long cityWorkers = 0, cityJobless = 0;
            for (int i = 0; i < table.Groups.Count; i++)
            {
                var g = table.Groups[i];
                for (int r = 0; r < m_AverageReliance.Length; r++)
                    m_AverageReliance[r] += g.Count * (double)Raw(i, g, (Reliance)r);

                if (g.Job == JobSector.Unemployed) { jobless[g.District] += g.Count; cityJobless += g.Count; }
                else if (g.Job != JobSector.Retired && g.Job != JobSector.Student) { workers[g.District] += g.Count; cityWorkers += g.Count; }
            }
            for (int r = 0; r < m_AverageReliance.Length && table.TotalVoters > 0; r++)
                m_AverageReliance[r] /= table.TotalVoters;

            m_LocalUnemployment = new float[table.DistrictCount];
            float city = Percent(cityJobless, cityWorkers);
            for (int d = 0; d < m_LocalUnemployment.Length; d++)
                if (jobless[d] + workers[d] > 0) m_LocalUnemployment[d] = Percent(jobless[d], workers[d]) - city;
        }

        /// <summary>How much a group relies on a service, as a multiple of the city's average.</summary>
        public float RelianceOf(int group, Reliance service)
        {
            double average = m_AverageReliance[(int)service];
            return average > 0 ? Math.Min(m_Weights.RelianceCap, (float)(Raw(group, m_Table.Groups[group], service) / average)) : 0f;
        }

        /// <summary>The points each cause moves a group's approval by, within the caps.</summary>
        public TermBreakdown ForGroup(int group)
        {
            var g = m_Table.Groups[group];
            var w = m_Weights;
            var terms = new TermBreakdown
            {
                Unemployment = Unemployment(group, g),
                Budget = Budget(group),
                Tax = Tax(g),
                Fees = Fees(group, g),
            };

            if (m_Context.HomelessnessRate > w.NormalHomelessness)
                terms.Homelessness = -Math.Min(w.HomelessnessCap, w.HomelessnessPerPoint * (m_Context.HomelessnessRate - w.NormalHomelessness));

            if (m_Inputs != null)
            {
                for (int s = 0; s < ApprovalRow.CoverageKinds; s++)
                {
                    float loss = m_Inputs[group, ApprovalRow.CoverageLoss + s];
                    if (loss > 0f) terms.Coverage -= w.CoverageLossPoints * loss * RelianceOf(group, (Reliance)s);
                }
                for (int r = 0; r < ApprovalRow.BuildingRows; r++)
                {
                    float points = m_Inputs[group, ApprovalRow.Buildings + r];
                    if (points != 0f) terms.Buildings += points * m_BuildingDecay * RelianceOf(group, (Reliance)r);
                }
                terms.Rent = -Math.Min(w.RentCap, w.RentPerPoint * m_Inputs[group, ApprovalRow.RentRise]);
                terms.Commute = -Math.Min(w.CommuteCap, w.CommutePerPercent * m_Inputs[group, ApprovalRow.CommuteRise]);
            }

            if (m_Context.Sensitivity != 1f) terms = terms.Scaled(m_Context.Sensitivity);
            float total = terms.Total;
            return total < -w.LossCap ? terms.Scaled(-w.LossCap / total)
                : total > w.GainCap ? terms.Scaled(w.GainCap / total)
                : terms;
        }

        private float Unemployment(int group, in VoterGroup g)
        {
            var w = m_Weights;
            float points = -w.LocalUnemploymentPerPoint * m_LocalUnemployment[g.District];
            if (m_Context.UnemploymentRate >= 0f)
                points += w.Felt(-w.CityUnemploymentPerPoint * (m_Context.UnemploymentRate - w.NaturalUnemployment));
            if (g.Job == JobSector.Unemployed)
            {
                float months = m_Inputs != null ? Math.Min(w.LongJoblessMonths, m_Inputs[group, ApprovalRow.JoblessMonths]) : 0f;
                points -= w.JoblessPoints + (w.LongJoblessPoints - w.JoblessPoints) * months / w.LongJoblessMonths;
            }
            return points;
        }

        private float Budget(int group)
        {
            float points = 0f;
            for (int b = 0; b < m_Budget.Length; b++)
                if (m_Budget[b] != 0f) points += m_Budget[b] * BudgetStake(group, (BudgetKind)b);
            return points;
        }

        /// <summary>A group's stake in a budget: its reliance on the services it pays for, where its homes are covered by them.</summary>
        private float BudgetStake(int group, BudgetKind budget)
        {
            float stake = 0f;
            bool covers = false;
            for (int s = 0; s < ApprovalRow.CoverageKinds; s++)
            {
                if (m_Context.BudgetOfCoverage[s] != budget) continue;
                covers = true;
                float exposure = m_Inputs != null ? m_Inputs[group, ApprovalRow.Exposure + s] : 1f;
                stake = Math.Max(stake, exposure * RelianceOf(group, (Reliance)s));
            }
            return covers ? stake : RelianceOf(group, budget == BudgetKind.Transportation ? Reliance.Transit : Reliance.Utilities);
        }

        private float Tax(in VoterGroup g)
        {
            var w = m_Weights;
            float points = m_ResidentialTax[g.Education];
            if (points != 0f) points *= ApprovalWeights.TaxSensitivity(g, m_Table.Traits.LogHousingDensity);
            for (int s = 0; s < m_SectorTax.Length; s++)
            {
                if (m_SectorTax[s] == 0f) continue;
                bool worksThere = (int)g.Job == s, ownsBusiness = g.WealthBand == VoterGroup.WealthBands - 1;
                float weight = (worksThere ? w.SectorTaxPerPoint : 0f) + (ownsBusiness ? w.OwnerTaxPerPoint : 0f);
                points += m_SectorTax[s] * (weight > 0f ? weight : w.PriceTaxPerPoint);
            }
            return points;
        }

        private float Fees(int group, in VoterGroup g)
        {
            float points = 0f;
            for (int r = 0; r < m_Fee.Length; r++)
                if (m_Fee[r] != 0f) points += m_Fee[r] * RelianceOf(group, (Reliance)r);
            return points * ApprovalWeights.FeeSensitivity(g);
        }

        private float Raw(int group, in VoterGroup g, Reliance service) =>
            ApprovalWeights.RawReliance(service, g, m_Inputs != null ? m_Inputs[group, ApprovalRow.WithChildren] : 0f, m_Table.Traits.LogHousingDensity);

        private static void Add(float[] sums, int key, float points)
        {
            if (key >= 0 && key < sums.Length) sums[key] += points;
        }

        private static float Percent(long jobless, long workers) =>
            jobless + workers > 0 ? (float)(100.0 * jobless / (jobless + workers)) : 0f;
    }
}
