using System;
using System.Collections.Generic;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using Game.Buildings;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using ServiceCoverage = Game.Net.ServiceCoverage;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The census's part in approval: what each home and voter sees of the government's work, added up per voter group
    /// (<see cref="ApprovalRow"/>). The slices note each home's service coverage, rent and children and each voter's commute
    /// and months out of work; one more job after the aggregate compares them with what people in that map cell are used to
    /// (<see cref="CellReferences"/>) and adds them to the groups. Only a read given an <see cref="ApprovalRead"/> does any
    /// of it.
    /// </summary>
    public sealed partial class VoterReader
    {
        /// <summary>What a read needs to measure approval inputs.</summary>
        public sealed class ApprovalRead
        {
            /// <summary>The government's decisions; looked at when the aggregate is scheduled, so one made during the read counts.</summary>
            public IReadOnlyList<GovernmentAction> Actions;
            public ApprovalWeights Weights;

            /// <summary>Now, in months. The owner keeps it current until the aggregate is scheduled.</summary>
            public double Time;

            /// <summary>Whether this read brings what people are used to up to date: the month's census does, an interim one doesn't.</summary>
            public bool StepReferences;
        }

        /// <summary>A home's approval details, in household order beside <see cref="Home"/>.</summary>
        private struct HomeDetail
        {
            public float2 Position;
            public float RentShare; // percent of income
            public bool Children;
            public float4x2 Coverage; // per CoverageKind, on the game's own scale

            public float CoverageOf(int kind) => kind < 4 ? Coverage.c0[kind] : Coverage.c1[kind - 4];
        }

        /// <summary>A building closed or opened: where, how far it reaches and the points left of it.</summary>
        private struct LocalAction
        {
            public float2 Position;
            public float Range;
            public float Points;
            public int Row; // Reliance
        }

        [BurstCompile]
        private struct ApprovalJob : IJob
        {
            [ReadOnly] public NativeList<Home> Homes;
            [ReadOnly] public NativeList<HomeDetail> Details;
            [ReadOnly] public NativeList<Member> Voters;
            [ReadOnly] public NativeList<float2> VoterDetails; // x: commute (0: none on record), y: months out of work
            [ReadOnly] public NativeList<int> VoterKey;
            [ReadOnly] public NativeArray<LocalAction> Actions;
            public float LongJoblessMonths;

            /// <summary>Months since the references were last stepped; negative for a read that only compares with them.</summary>
            public float StepMonths;
            public NativeArray<float> References;
            public NativeArray<float> Sums;

            private const int kMeans = ApprovalRow.CoverageKinds + 2; // coverage, rent, commute
            private const int kRent = ApprovalRow.CoverageKinds, kCommute = kRent + 1;

            public void Execute()
            {
                for (int i = 0; i < Sums.Length; i++) Sums[i] = 0f;

                int cells = References.Length / CellReferences.Stride;
                var homes = new NativeArray<int>(cells, Allocator.Temp);
                var commuters = new NativeArray<int>(cells, Allocator.Temp);
                var means = new NativeArray<float>(cells * kMeans, Allocator.Temp);
                Average(cells, homes, commuters, means);
                if (StepMonths >= 0f) Step(cells, homes, commuters, means);

                // How well the city's homes are normally covered, per service.
                var cityCoverage = new NativeArray<float>(ApprovalRow.CoverageKinds, Allocator.Temp);
                int placed = 0;
                for (int c = 0; c < cells; c++) placed += homes[c];
                for (int c = 0; c < cells && placed > 0; c++)
                    for (int s = 0; homes[c] > 0 && s < ApprovalRow.CoverageKinds; s++)
                        cityCoverage[s] += Normal(c, s, means) * homes[c] / placed;

                var nearby = new NativeArray<float>(ApprovalRow.BuildingRows, Allocator.Temp);
                int household = -1;
                for (int i = 0; i < Voters.Length; i++)
                {
                    var voter = Voters[i];
                    var detail = Details[voter.Household];
                    int cell = Homes[voter.Household].Cell;
                    int row = VoterKey[i] * ApprovalRow.Stride;
                    Sums[row + ApprovalRow.WithChildren] += detail.Children ? 1f : 0f;
                    Sums[row + ApprovalRow.JoblessMonths] += math.min(VoterDetails[i].y, LongJoblessMonths);
                    if (cell < 0) continue; // nowhere on the map

                    // Voters come household by household, so the buildings around a home are added up once.
                    if (voter.Household != household)
                    {
                        household = voter.Household;
                        AddNearby(detail.Position, nearby);
                    }
                    for (int b = 0; Actions.Length > 0 && b < ApprovalRow.BuildingRows; b++) Sums[row + ApprovalRow.Buildings + b] += nearby[b];

                    int reference = cell * CellReferences.Stride;
                    for (int s = 0; s < ApprovalRow.CoverageKinds; s++)
                    {
                        Sums[row + ApprovalRow.CoverageLoss + s] += CellReferences.Loss(
                            References[reference + CellReferences.Perceived + s], References[reference + CellReferences.Expected + s]);
                        if (cityCoverage[s] > 0f) Sums[row + ApprovalRow.Exposure + s] += math.min(1f, Normal(cell, s, means) / cityCoverage[s]);
                    }
                    Sums[row + ApprovalRow.RentRise] += CellReferences.RentRise(means[cell * kMeans + kRent], References[reference + CellReferences.Rent]);
                    if (commuters[cell] > 0)
                        Sums[row + ApprovalRow.CommuteRise] += CellReferences.CommuteRise(means[cell * kMeans + kCommute], References[reference + CellReferences.Commute]);
                }
            }

            /// <summary>Each cell's average home: its coverage and rent, and the commute of the workers who have one on record.</summary>
            private void Average(int cells, NativeArray<int> homes, NativeArray<int> commuters, NativeArray<float> means)
            {
                for (int h = 0; h < Homes.Length; h++)
                {
                    int cell = Homes[h].Cell;
                    if (cell < 0) continue;
                    var detail = Details[h];
                    homes[cell]++;
                    for (int s = 0; s < ApprovalRow.CoverageKinds; s++) means[cell * kMeans + s] += detail.CoverageOf(s);
                    means[cell * kMeans + kRent] += detail.RentShare;
                }
                for (int i = 0; i < Voters.Length; i++)
                {
                    int cell = Homes[Voters[i].Household].Cell;
                    if (cell < 0 || !(VoterDetails[i].x > 0f)) continue;
                    commuters[cell]++;
                    means[cell * kMeans + kCommute] += VoterDetails[i].x;
                }
                for (int c = 0; c < cells; c++)
                {
                    for (int m = 0; homes[c] > 0 && m <= kRent; m++) means[c * kMeans + m] /= homes[c];
                    if (commuters[c] > 0) means[c * kMeans + kCommute] /= commuters[c];
                }
            }

            private void Step(int cells, NativeArray<int> homes, NativeArray<int> commuters, NativeArray<float> means)
            {
                for (int c = 0; c < cells; c++)
                {
                    if (homes[c] == 0) continue;
                    int reference = c * CellReferences.Stride;
                    for (int s = 0; s < ApprovalRow.CoverageKinds; s++)
                    {
                        Step(reference + CellReferences.Perceived + s, means[c * kMeans + s], CellReferences.PerceivedMonths);
                        Step(reference + CellReferences.Expected + s, means[c * kMeans + s], CellReferences.ExpectedMonths);
                    }
                    Step(reference + CellReferences.Rent, means[c * kMeans + kRent], CellReferences.ExpectedMonths);
                    if (commuters[c] > 0) Step(reference + CellReferences.Commute, means[c * kMeans + kCommute], CellReferences.ExpectedMonths);
                }
            }

            private void Step(int entry, float current, float timeConstant) =>
                References[entry] = CellReferences.Step(References[entry], current, StepMonths, timeConstant);

            /// <summary>The coverage a cell is used to, or today's where that hasn't been measured yet.</summary>
            private float Normal(int cell, int kind, NativeArray<float> means)
            {
                float expected = References[cell * CellReferences.Stride + CellReferences.Expected + kind];
                return expected >= 0f ? expected : means[cell * kMeans + kind];
            }

            private void AddNearby(float2 home, NativeArray<float> nearby)
            {
                for (int b = 0; b < nearby.Length; b++) nearby[b] = 0f;
                for (int a = 0; a < Actions.Length; a++)
                {
                    var action = Actions[a];
                    float2 away = home - action.Position;
                    nearby[action.Row] += action.Points * ServiceReach.Proximity(away.x, away.y, action.Range);
                }
            }
        }

        // Filled only by a read with an ApprovalRead, and reused across reads.
        private NativeList<HomeDetail> m_HomeDetails;
        private NativeList<float2> m_VoterDetails;
        private NativeArray<float> m_ApprovalSums;
        private float[] m_ApprovalSumsCopy = Array.Empty<float>(); // for the table, which only reads it while it's built
        private NativeArray<LocalAction> m_LocalActions;

        // What people are used to per cell of the regional grid; kept between reads and saved with the city.
        private NativeArray<float> m_References;
        private int m_ReferenceWidth, m_ReferenceHeight;
        private double m_ReferenceTime = -1;

        /// <summary>What the current or last read measures for approval; null when it doesn't.</summary>
        public ApprovalRead Approval { get; private set; }

        private void CreateApproval()
        {
            m_HomeDetails = new NativeList<HomeDetail>(0, Allocator.Persistent);
            m_VoterDetails = new NativeList<float2>(0, Allocator.Persistent);
            // Asked for once here so the owner already waits for the jobs writing these when it schedules its first slice.
            m_Owner.GetComponentLookup<Building>(true);
            m_Owner.GetBufferLookup<ServiceCoverage>(true);
        }

        private void BeginApproval(ApprovalRead approval)
        {
            Approval = approval;
            m_HomeDetails.Clear();
            m_VoterDetails.Clear();
            if (approval == null) return;

            int sums = m_Districts.Length * GroupKey.SlotsPerDistrict * ApprovalRow.Stride; // the job clears them
            if (m_ApprovalSums.IsCreated && m_ApprovalSums.Length != sums) m_ApprovalSums.Dispose();
            if (!m_ApprovalSums.IsCreated)
                m_ApprovalSums = new NativeArray<float>(sums, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            if (!m_References.IsCreated || m_ReferenceWidth != m_GridWidth || m_ReferenceHeight != m_GridHeight)
                CreateReferences(m_GridWidth, m_GridHeight);
        }

        private void CreateReferences(int width, int height)
        {
            if (m_References.IsCreated) m_References.Dispose();
            m_ReferenceWidth = width;
            m_ReferenceHeight = height;
            m_ReferenceTime = -1;
            m_References = new NativeArray<float>(width * height * CellReferences.Stride, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < m_References.Length; i++) m_References[i] = -1f; // not measured yet
        }

        private JobHandle ScheduleApproval(JobHandle aggregate)
        {
            if (Approval == null) return aggregate;

            var local = new List<LocalAction>();
            foreach (var action in Approval.Actions)
                if (action.IsLocal && action.Key < ApprovalRow.BuildingRows)
                    local.Add(new LocalAction
                    {
                        Position = new float2(action.X, action.Z),
                        Range = action.Range,
                        Points = Approval.Weights.PointsLeft(action, Approval.Time),
                        Row = action.Key,
                    });
            m_LocalActions = new NativeArray<LocalAction>(local.ToArray(), Allocator.Persistent);

            float months = -1f;
            if (Approval.StepReferences)
            {
                months = m_ReferenceTime < 0 ? 0f : (float)Math.Max(0, Approval.Time - m_ReferenceTime);
                m_ReferenceTime = Approval.Time;
            }
            return new ApprovalJob
            {
                Homes = m_Homes,
                Details = m_HomeDetails,
                Voters = m_Voters,
                VoterDetails = m_VoterDetails,
                VoterKey = m_VoterKey,
                Actions = m_LocalActions,
                LongJoblessMonths = Approval.Weights.LongJoblessMonths,
                StepMonths = months,
                References = m_References,
                Sums = m_ApprovalSums,
            }.Schedule(aggregate);
        }

        private float[] CopyApprovalSums()
        {
            if (Approval == null) return null;
            if (m_ApprovalSumsCopy.Length != m_ApprovalSums.Length) m_ApprovalSumsCopy = new float[m_ApprovalSums.Length];
            m_ApprovalSums.CopyTo(m_ApprovalSumsCopy);
            return m_ApprovalSumsCopy;
        }

        /// <summary>A copy of what people are used to, for saving; null before the first census. Waits for a read that is updating it.</summary>
        public CellReferenceGrid CopyReferences()
        {
            m_Pending.Complete();
            return m_References.IsCreated && m_ReferenceTime >= 0
                ? new CellReferenceGrid(m_ReferenceWidth, m_ReferenceHeight, m_References.ToArray(), m_ReferenceTime)
                : null;
        }

        /// <summary>Puts back a saved city's averages, or (null) forgets the last city's. Ones for another map size are dropped at the next read.</summary>
        public void LoadReferences(CellReferenceGrid grid)
        {
            Cancel();
            if (m_References.IsCreated) m_References.Dispose();
            m_ReferenceTime = -1;
            if (grid == null) return;
            m_ReferenceWidth = grid.Width;
            m_ReferenceHeight = grid.Height;
            m_ReferenceTime = grid.Time;
            m_References = new NativeArray<float>(grid.Values, Allocator.Persistent);
        }

        private void DisposeLocalActions()
        {
            if (m_LocalActions.IsCreated) m_LocalActions.Dispose();
        }

        private void DisposeApproval()
        {
            m_HomeDetails.Dispose();
            m_VoterDetails.Dispose();
            if (m_ApprovalSums.IsCreated) m_ApprovalSums.Dispose();
            if (m_References.IsCreated) m_References.Dispose();
        }

#if DEV_TOOLS
        /// <summary>Dev builds: the raw numbers behind the approval inputs of the last read, to calibrate the weights against.</summary>
        public string DevApprovalInputs()
        {
            if (Approval == null || m_HomeDetails.Length == 0) return "No approval inputs: the last read didn't take them.";
            string Spread(string name, List<float> values)
            {
                if (values.Count == 0) return $"{name}: none";
                values.Sort();
                return $"{name}: min {values[0]:0.##}, median {values[values.Count / 2]:0.##}, 90% {values[values.Count * 9 / 10]:0.##}, max {values[values.Count - 1]:0.##} ({values.Count:N0})";
            }

            var lines = new List<string>();
            for (int s = 0; s < ApprovalRow.CoverageKinds; s++)
            {
                var coverage = new List<float>(m_HomeDetails.Length);
                for (int h = 0; h < m_HomeDetails.Length; h++) coverage.Add(m_HomeDetails[h].CoverageOf(s));
                lines.Add(Spread($"coverage {(CoverageKind)s}", coverage));
            }
            var rent = new List<float>(m_HomeDetails.Length);
            for (int h = 0; h < m_HomeDetails.Length; h++) rent.Add(m_HomeDetails[h].RentShare);
            lines.Add(Spread("rent, % of income", rent));
            var commute = new List<float>();
            var jobless = new List<float>();
            for (int i = 0; i < m_VoterDetails.Length; i++)
            {
                if (m_VoterDetails[i].x > 0f) commute.Add(m_VoterDetails[i].x);
                if (m_Voters[i].Job == (byte)JobSector.Unemployed) jobless.Add(m_VoterDetails[i].y);
            }
            lines.Add(Spread("last commute", commute));
            lines.Add(Spread("months out of work", jobless));
            return string.Join("\n", lines);
        }
#endif
    }
}
