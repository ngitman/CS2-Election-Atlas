using System;

namespace ElectionAtlas.Model.Approval
{
    /// <summary>
    /// The numbers a player sets that voters react to, as one flat list: every budget, the residential tax per education
    /// level, the three business taxes and every fee. The game side reads the list; this says what a change in it means.
    /// </summary>
    public static class GovernmentLevers
    {
        /// <summary>Per <see cref="BudgetKind"/>, in percent.</summary>
        public const int Budgets = 0, BudgetCount = (int)BudgetKind.Zones + 1;

        /// <summary>Per education level, in tax points.</summary>
        public const int ResidentialTax = Budgets + BudgetCount;

        /// <summary>Commercial, industrial and office (the first three <see cref="JobSector"/>s), in tax points.</summary>
        public const int BusinessTax = ResidentialTax + VoterGroup.EducationLevels, BusinessTaxCount = 3;

        /// <summary>Per fee, in the order of the game's own Game.City.PlayerResource: percent of the game's default fee.</summary>
        public const int Fees = BusinessTax + BusinessTaxCount;

        // Electricity, healthcare, three school levels, garbage, water, mail, transit, fire, police, sewage, parking, leisure.
        // -1: not a fee voters are asked about.
        private static readonly int[] s_FeeReliance =
        {
            (int)Reliance.Utilities, (int)Reliance.Healthcare, (int)Reliance.School, (int)Reliance.School,
            (int)Reliance.HigherEducation, (int)Reliance.Utilities, (int)Reliance.Utilities, (int)Reliance.PostService,
            (int)Reliance.Transit, (int)Reliance.FireRescue, (int)Reliance.Police, (int)Reliance.Utilities, -1, -1,
        };

        public const int FeeCount = 14;
        public const int Count = Fees + FeeCount;

        /// <summary>What a settled change of one number means. False when it's nothing voters react to.</summary>
        public static bool TryAction(int lever, float before, float after, double time, out GovernmentAction action)
        {
            float delta = after - before;
            action = default;
            if (lever < 0 || lever >= Count || delta == 0f) return false;

            if (lever < ResidentialTax) action = new GovernmentAction(ActionKind.Budget, lever - Budgets, delta, time);
            else if (lever < BusinessTax) action = new GovernmentAction(ActionKind.ResidentialTax, lever - ResidentialTax, delta, time);
            else if (lever < Fees) action = new GovernmentAction(ActionKind.BusinessTax, lever - BusinessTax, delta, time);
            else
            {
                int reliance = s_FeeReliance[lever - Fees];
                if (reliance < 0) return false;
                action = new GovernmentAction(ActionKind.Fee, reliance, delta, time);
            }
            return true;
        }
    }

    /// <summary>What a city remembers of its government between polls, saved with the elections.</summary>
    public sealed class ApprovalRecord
    {
        /// <summary>The decisions voters still hold against the government, or thank it for.</summary>
        public readonly ActionLedger Actions = new ActionLedger();

        /// <summary>The <see cref="GovernmentLevers"/> as the last decisions left them.</summary>
        public readonly SettledValues Levers = new SettledValues();

        /// <summary>What people are used to in each map cell (<see cref="CellReferences"/>); null before the first census.</summary>
        public CellReferenceGrid References;
    }

    /// <summary>A copy of the per-cell averages, for saving: width x height cells of <see cref="CellReferences.Stride"/> numbers.</summary>
    public sealed class CellReferenceGrid
    {
        public CellReferenceGrid(int width, int height, float[] values, double time)
        {
            if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
            if (values == null || values.Length != (long)width * height * CellReferences.Stride)
                throw new ArgumentException("Need one row of averages per cell.", nameof(values));
            Width = width;
            Height = height;
            Values = values;
            Time = time;
        }

        public int Width { get; }
        public int Height { get; }
        public float[] Values { get; }

        /// <summary>When the averages were last brought up to date, in months.</summary>
        public double Time { get; }

        /// <summary>Whether a census has found homes in a cell; the rest of the map has nothing to save.</summary>
        public bool IsMeasured(int cell) => Values[cell * CellReferences.Stride + CellReferences.Rent] >= 0f;
    }
}
