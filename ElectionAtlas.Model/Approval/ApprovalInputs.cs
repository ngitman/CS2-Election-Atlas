using System;

namespace ElectionAtlas.Model.Approval
{
    /// <summary>
    /// What the census adds up per voter group for the approval terms, as a flat row of floats so a Burst job can fill it.
    /// Each entry is a sum over the group's members; <see cref="ApprovalInputs"/> holds the averages.
    /// </summary>
    public static class ApprovalRow
    {
        public const int CoverageKinds = 8;

        /// <summary>Per <see cref="CoverageKind"/>: how much of the coverage people are used to has been lost, 0 to 1.</summary>
        public const int CoverageLoss = 0;

        /// <summary>Per <see cref="CoverageKind"/>: how well the home is normally covered, 0 to 1 (1: the city's average or better).</summary>
        public const int Exposure = CoverageLoss + CoverageKinds;

        /// <summary>Per <see cref="Reliance"/> row up to HigherEducation: points left of buildings closed and opened nearby.</summary>
        public const int Buildings = Exposure + CoverageKinds;
        public const int BuildingRows = (int)Reliance.HigherEducation + 1;

        /// <summary>Points of income that rent takes beyond what's normal.</summary>
        public const int RentRise = Buildings + BuildingRows;

        /// <summary>Percent the commute is longer than people are used to.</summary>
        public const int CommuteRise = RentRise + 1;

        /// <summary>Months out of work, each member counted up to <see cref="ApprovalWeights.LongJoblessMonths"/>.</summary>
        public const int JoblessMonths = CommuteRise + 1;

        /// <summary>Members living with children or teenagers.</summary>
        public const int WithChildren = JoblessMonths + 1;

        public const int Stride = WithChildren + 1;
    }

    /// <summary>The approval inputs of every group of a <see cref="GroupTable"/>: averages per member, in the table's group order.</summary>
    public sealed class ApprovalInputs
    {
        private readonly float[] m_Rows;

        /// <param name="rows">groups x <see cref="ApprovalRow.Stride"/> averages.</param>
        /// <param name="time">When the census took them, in months; building effects have faded up to then.</param>
        public ApprovalInputs(float[] rows, double time)
        {
            m_Rows = rows ?? throw new ArgumentNullException(nameof(rows));
            if (rows.Length % ApprovalRow.Stride != 0) throw new ArgumentException("Need whole rows.", nameof(rows));
            Time = time;
        }

        public double Time { get; }
        public int GroupCount => m_Rows.Length / ApprovalRow.Stride;
        public float this[int group, int entry] => m_Rows[group * ApprovalRow.Stride + entry];
    }

    /// <summary>How far a service building reaches. On its own, with nothing static, so Burst code can call it.</summary>
    public static class ServiceReach
    {
        /// <summary>How much of a building's service is felt at a distance: the game's own coverage falloff, 1 at the door, 0 at the range.</summary>
        public static float Proximity(float dx, float dz, float range)
        {
            if (!(range > 0f)) return 0f;
            float share = 1f - (dx * dx + dz * dz) / (range * range);
            return share > 0f ? share : 0f;
        }
    }

    /// <summary>
    /// What people are used to, per map cell: slow averages the census steps once a month, so only a change for the worse is
    /// blamed and a steady city gives exactly zero. Flat floats, so a Burst job can read and step them. A negative value
    /// means not measured yet.
    /// </summary>
    public static class CellReferences
    {
        /// <summary>Perceived coverage per <see cref="CoverageKind"/>: what people have noticed so far.</summary>
        public const int Perceived = 0;

        /// <summary>Expected coverage per <see cref="CoverageKind"/>: what they count on.</summary>
        public const int Expected = Perceived + ApprovalRow.CoverageKinds;

        /// <summary>Rent as a share of income, in percent.</summary>
        public const int Rent = Expected + ApprovalRow.CoverageKinds;
        public const int Commute = Rent + 1;
        public const int Stride = Commute + 1;

        public const float PerceivedMonths = 2f, ExpectedMonths = 6f;

        /// <summary>Rent up to this share of income is normal, whatever people are used to.</summary>
        public const float NormalRent = 30f;

        private const float kNothing = 1e-4f;

        /// <summary>Moves an average toward the current value; an unmeasured one starts at it.</summary>
        public static float Step(float average, float current, float months, float timeConstant) =>
            average < 0f ? current : current + (average - current) * (float)Math.Exp(-months / timeConstant);

        /// <summary>
        /// How much of the coverage people counted on they feel the loss of. Nothing at first, most (0.38 for a total loss)
        /// about three months on, then less as they get used to it. The gap alone, as a share of what's expected, would
        /// never fade after a total loss, because what's expected runs out too. The square root puts it back on the scale of
        /// the coverage there was before: with averages of 2 and 6 months, sqrt(perceived / expected) is exactly what is
        /// left of the old expectation after a total loss, and close to 1 after a small one.
        /// </summary>
        public static float Loss(float perceived, float expected)
        {
            if (expected <= kNothing || perceived >= expected || perceived <= 0f) return 0f;
            float kept = perceived / expected;
            return (1f - kept) * (float)Math.Sqrt(kept);
        }

        /// <summary>Points of income rent takes beyond what's normal or what people are used to; 0 until that's been measured.</summary>
        public static float RentRise(float current, float reference)
        {
            if (reference < 0f) return 0f;
            float normal = reference > NormalRent ? reference : NormalRent;
            return current > normal ? current - normal : 0f;
        }

        public static float CommuteRise(float current, float reference) =>
            reference > kNothing && current > reference ? (current / reference - 1f) * 100f : 0f;
    }
}
