using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// Draws precincts on a <see cref="BlockGraph"/>, district by district (PRECINCTS.md section 4). Pure and deterministic:
    /// the only randomness is SplitMix64 seeded from (plan seed, district id, plan index), and everything after it is
    /// integer arithmetic.
    /// </summary>
    public static class PrecinctPlanner
    {
        public static PrecinctPlan Plan(BlockGraph graph, PlanSettings settings, ulong seed)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            settings = settings ?? new PlanSettings();
            var total = Stopwatch.StartNew();
            var plan = new PrecinctPlan { Settings = settings, Seed = seed, UnitPrecinct = new int[graph.Units.Length] };
            for (int i = 0; i < plan.UnitPrecinct.Length; i++) plan.UnitPrecinct[i] = -1;

            var byDistrict = new List<int>[graph.Input.Districts.Length];
            var votersByDistrict = new long[byDistrict.Length];
            for (int d = 0; d < byDistrict.Length; d++) byDistrict[d] = new List<int>();
            for (int u = 0; u < graph.Units.Length; u++)
            {
                var unit = graph.Units[u];
                if (unit.District < 0) continue;
                byDistrict[unit.District].Add(u);
                votersByDistrict[unit.District] += unit.Voters;
            }

            int cityCap = settings.CapForCity(graph.Input.TotalVoters);
            var precincts = new List<Precinct>();
            var localOf = new int[graph.Units.Length];
            for (int i = 0; i < localOf.Length; i++) localOf[i] = -1;
            for (int d = 0; d < byDistrict.Length; d++)
            {
                if (votersByDistrict[d] == 0) continue;
                var sw = Stopwatch.StartNew();
                var district = new DistrictPlanner(graph, settings, seed, d, byDistrict[d], localOf, plan.Log);
                var stats = district.Run(precincts, plan.UnitPrecinct, votersByDistrict[d], cityCap);
                stats.Ms = sw.Elapsed.TotalMilliseconds;
                plan.Districts.Add(stats);
                plan.CutWeight += stats.CutWeight;
                foreach (int u in byDistrict[d]) localOf[u] = -1;
            }
            plan.Precincts = precincts.ToArray();
            plan.Ms = total.Elapsed.TotalMilliseconds;
            return plan;
        }

        /// <summary>The summed cut weight of links between different precincts (uniform: every link 1.0 per metre).</summary>
        public static long CutWeight(BlockGraph graph, int[] unitPrecinct, bool uniform = false)
        {
            long sum = 0;
            foreach (var l in graph.Links)
            {
                int a = unitPrecinct[l.A], b = unitPrecinct[l.B];
                if (a >= 0 && b >= 0 && a != b) sum += uniform ? 10 * l.LengthCm : l.CutWeight;
            }
            return sum;
        }

        internal static ulong Mix(ulong a, ulong b)
        {
            ulong z = a ^ (b * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        private sealed class LocalPrecinct
        {
            public readonly List<int> Units = new List<int>(); // local indices
            public int CenterUnit = -1;                        // local index
            public int PollingPlace = -1;
            public bool Virtual, Exclave, Oversized;
        }

        private sealed class DistrictPlanner
        {
            private readonly BlockGraph g;
            private readonly PlanSettings ps;
            private readonly ulong m_Seed;
            private readonly int m_District;
            private readonly int[] m_Units;  // local -> global
            private readonly int[] m_LocalOf; // global -> local (shared, reset by the caller)
            private readonly List<string> m_Log;
            private readonly DistrictPlanStats m_Stats;
            private readonly int n;
            private readonly long[] m_Voters;
            private int m_Cap, m_Min;

            // Local adjacency: [AdjStart[u], AdjStart[u + 1]) of AdjNode / AdjLink.
            private readonly int[] m_AdjStart, m_AdjNode, m_AdjLink;

            public DistrictPlanner(BlockGraph graph, PlanSettings settings, ulong seed, int district, List<int> units, int[] localOf, List<string> log)
            {
                g = graph;
                ps = settings;
                m_Seed = seed;
                m_District = district;
                m_Units = units.ToArray();
                m_LocalOf = localOf;
                m_Log = log;
                n = m_Units.Length;
                for (int i = 0; i < n; i++) m_LocalOf[m_Units[i]] = i;
                m_Voters = new long[n];
                for (int i = 0; i < n; i++) m_Voters[i] = g.Units[m_Units[i]].Voters;
                m_Stats = new DistrictPlanStats { District = district, Mode = settings.Mode, Units = n };

                m_AdjStart = new int[n + 1];
                for (int i = 0; i < n; i++)
                {
                    int u = m_Units[i];
                    for (int k = g.AdjStart[u]; k < g.AdjStart[u + 1]; k++)
                        if (m_LocalOf[g.Links[g.AdjLinks[k]].Other(u)] >= 0) m_AdjStart[i + 1]++;
                }
                for (int i = 0; i < n; i++) m_AdjStart[i + 1] += m_AdjStart[i];
                m_AdjNode = new int[m_AdjStart[n]];
                m_AdjLink = new int[m_AdjStart[n]];
                var fill = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int u = m_Units[i];
                    for (int k = g.AdjStart[u]; k < g.AdjStart[u + 1]; k++)
                    {
                        int link = g.AdjLinks[k];
                        int other = m_LocalOf[g.Links[link].Other(u)];
                        if (other < 0) continue;
                        int at = m_AdjStart[i] + fill[i]++;
                        m_AdjNode[at] = other;
                        m_AdjLink[at] = link;
                    }
                }
            }

            private string Name => g.Input.Districts[m_District].Name;

            public DistrictPlanStats Run(List<Precinct> output, int[] unitPrecinct, long voters, int cityCap)
            {
                m_Stats.Voters = (int)voters;
                m_Cap = cityCap;
                m_Min = ps.MinimumForCap(cityCap);
                int targetPercent = Math.Max(1, ps.TargetPercent);
                int limit = PrecinctLimit();
                if (limit < ps.MaxPrecinctsPerDistrict)
                {
                    // Raise the cap before deciding which units are oversized. Dense districts
                    // can keep a large block with its neighbours when the new cap allows it.
                    long target = (voters + limit - 1) / limit;
                    int cap = (int)Math.Max(cityCap, (target * 100 + targetPercent - 1) / targetPercent);
                    if (cap > cityCap)
                    {
                        m_Cap = cap;
                        m_Min = ps.MinimumForCap(cap);
                        m_Log.Add($"[plan] {Name}: area target of {limit} precincts raised the cap from {cityCap} to {cap}");
                    }
                }

                // Oversized units first: each one is a precinct. Then the pieces the rest falls into. When the district would
                // need more precincts than its limit, the cap rises and both are worked out again, so no unit under the
                // final cap is left standing alone as an "oversized" precinct.
                List<int> oversized;
                List<List<int>> pieces;
                int[] pieceK;
                long[] pieceVoters;
                for (int attempt = 0; ; attempt++)
                {
                    oversized = new List<int>();
                    var excluded = new bool[n];
                    for (int i = 0; i < n; i++) if (m_Voters[i] > m_Cap) { oversized.Add(i); excluded[i] = true; }
                    pieces = Pieces(excluded);
                    pieceK = new int[pieces.Count];
                    pieceVoters = new long[pieces.Count];

                    int precinctsNeeded = oversized.Count;
                    long target = Math.Max(1, (long)m_Cap * targetPercent / 100);
                    for (int p = 0; p < pieces.Count; p++)
                    {
                        long v = 0;
                        foreach (int u in pieces[p]) v += m_Voters[u];
                        pieceVoters[p] = v;
                        pieceK[p] = v >= m_Min && v > 0 ? (int)Math.Max(1, (v + target - 1) / target) : 0;
                        precinctsNeeded += pieceK[p];
                    }
                    if (precinctsNeeded <= limit || attempt == 1) break;
                    // Too many precincts for one district: raise the cap so it fits, and log it.
                    long perPrecinct = (long)limit * targetPercent;
                    int cap = (int)Math.Max(m_Cap, (voters * 100 + perPrecinct - 1) / perPrecinct + 1);
                    m_Log.Add($"[plan] {Name}: {precinctsNeeded} precincts needed; cap raised from {m_Cap} to {cap} toward the target of {limit}");
                    m_Cap = cap;
                    m_Min = ps.MinimumForCap(cap);
                }
                m_Stats.Pieces = pieces.Count;
                m_Stats.Cap = m_Cap;
                m_Stats.Minimum = m_Min;

                // Every populated piece gets a precinct; with none big enough, the most populous (or largest) one does.
                bool any = false;
                for (int p = 0; p < pieces.Count; p++) any |= pieceK[p] > 0;
                if (!any && oversized.Count == 0 && pieces.Count > 0)
                {
                    int best = 0;
                    for (int p = 1; p < pieces.Count; p++)
                        if (pieceVoters[p] > pieceVoters[best] || (pieceVoters[p] == pieceVoters[best] && pieces[p].Count > pieces[best].Count)) best = p;
                    pieceK[best] = 1;
                }

                var precincts = new List<LocalPrecinct>();
                foreach (int u in oversized)
                {
                    var lp = new LocalPrecinct { Oversized = true };
                    lp.Units.Add(u);
                    precincts.Add(lp);
                    m_Stats.Oversized++;
                }

                int candidates = 0;
                var candidateOf = Candidates(ref candidates);
                m_Stats.Candidates = candidates;

                var drawn = ps.Mode == PrecinctMode.PollingPlaces ? DrawPolling(pieces, pieceK, candidateOf) : null;
                if (ps.Mode == PrecinctMode.PollingPlaces && drawn == null)
                {
                    m_Stats.FellBack = true;
                    m_Stats.Mode = PrecinctMode.Random;
                    m_Log.Add($"[plan] {Name}: polling place catchments broke the size limits ({m_Stats.FallbackReason}); drew it in random mode");
                }
                if (drawn == null)
                {
                    drawn = DrawRandom(pieces, pieceK);
                    // A polling place mode district drawn in random mode still names polling places: the best candidate
                    // inside each precinct, else the nearest one in the district.
                    if (ps.Mode == PrecinctMode.PollingPlaces)
                        foreach (var lp in drawn)
                        {
                            int bestUnit = -1;
                            foreach (int u in lp.Units)
                                if (candidateOf[u] >= 0 && (bestUnit < 0 || g.Input.Candidates[candidateOf[u]].Kind < g.Input.Candidates[candidateOf[bestUnit]].Kind)) bestUnit = u;
                            if (bestUnit >= 0) { lp.CenterUnit = bestUnit; lp.PollingPlace = candidateOf[bestUnit]; continue; }
                            Centroid(lp.Units, out long cx, out long cz);
                            lp.PollingPlace = NearestDistrictCandidate(cx, cz, candidateOf);
                            lp.Virtual = true;
                        }
                }
                precincts.AddRange(drawn);

                // Pieces too small for a precinct merge into the one around them (the nearest unit's), flagged as exclaves.
                var assigned = new int[n];
                for (int i = 0; i < n; i++) assigned[i] = -1;
                for (int p = 0; p < precincts.Count; p++) foreach (int u in precincts[p].Units) assigned[u] = p;
                for (int p = 0; p < pieces.Count; p++)
                {
                    if (pieceK[p] > 0) continue;
                    if (precincts.Count == 0)
                    {
                        var lp = new LocalPrecinct();
                        precincts.Add(lp);
                    }
                    Centroid(pieces[p], out long px, out long pz);
                    int best = -1;
                    long bestD = long.MaxValue;
                    for (int q = 0; q < precincts.Count; q++)
                    {
                        if (precincts[q].Units.Count == 0) { if (best < 0) best = q; continue; }
                        foreach (int u in precincts[q].Units)
                        {
                            long d = DistanceSquared(m_Units[u], px, pz);
                            if (d < bestD) { bestD = d; best = q; }
                        }
                    }
                    precincts[best].Units.AddRange(pieces[p]);
                    precincts[best].Exclave |= precincts[best].Units.Count > pieces[p].Count;
                    if (pieceVoters[p] > 0) m_Stats.ExclavePieces++;
                    else m_Stats.EmptyExclavePieces++;
                }
                for (int p = 0; p < pieces.Count; p++) if (pieceK[p] > 0) m_Stats.PopulatedPieces++;

                Emit(precincts, output, unitPrecinct);
                return m_Stats;
            }

            private int PrecinctLimit()
            {
                var district = g.Input.Districts[m_District];
                if (ps.MinimumAverageAreaM2 <= 0 || district.RingPointCount < 3)
                    return ps.MaxPrecinctsPerDistrict;

                var ring = new int[2 * district.RingPointCount];
                for (int i = 0; i < district.RingPointCount; i++)
                {
                    var p = g.Input.RingPoints[district.FirstRingPoint + i];
                    ring[2 * i] = p.X;
                    ring[2 * i + 1] = p.Z;
                }
                long area = Math.Abs(BlockGraph.RingArea2(ring)) / 20_000;
                if (area == 0) return ps.MaxPrecinctsPerDistrict;
                return (int)Math.Max(1, Math.Min(ps.MaxPrecinctsPerDistrict, area / ps.MinimumAverageAreaM2));
            }

            // -------------------------------------------------------- pieces and helpers

            private List<List<int>> Pieces(bool[] excluded)
            {
                var pieces = new List<List<int>>();
                var seen = new bool[n];
                var stack = new Stack<int>();
                for (int start = 0; start < n; start++)
                {
                    if (seen[start] || excluded[start]) continue;
                    var piece = new List<int>();
                    seen[start] = true;
                    stack.Push(start);
                    while (stack.Count > 0)
                    {
                        int u = stack.Pop();
                        piece.Add(u);
                        for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                        {
                            int v = m_AdjNode[k];
                            if (!seen[v] && !excluded[v]) { seen[v] = true; stack.Push(v); }
                        }
                    }
                    piece.Sort();
                    pieces.Add(piece);
                }
                return pieces;
            }

            private void Centroid(List<int> units, out long x, out long z)
            {
                long sx = 0, sz = 0, w = 0;
                foreach (int u in units)
                {
                    var unit = g.Units[m_Units[u]];
                    long weight = Math.Max(0, unit.Voters);
                    sx += weight * unit.CentroidX; sz += weight * unit.CentroidZ; w += weight;
                }
                if (w == 0)
                {
                    foreach (int u in units) { sx += g.Units[m_Units[u]].CentroidX; sz += g.Units[m_Units[u]].CentroidZ; }
                    w = Math.Max(1, units.Count);
                }
                x = sx / w;
                z = sz / w;
            }

            /// <summary>From a point to the nearest of the unit's street corners, or to its centre when it has no streets.</summary>
            private long DistanceSquared(int unit, long x, long z)
            {
                var u = g.Units[unit];
                long best = long.MaxValue;
                for (int i = 0; i < u.HalfEdgeCount; i++)
                {
                    int s = g.UnitHalfEdges[u.FirstHalfEdge + i] >> 1;
                    for (int p = g.SubFirstPoint[s]; p < g.SubFirstPoint[s] + g.SubPointCount[s]; p++)
                        best = Math.Min(best, (g.PX[p] - x) * (g.PX[p] - x) + (g.PZ[p] - z) * (g.PZ[p] - z));
                }
                return u.HalfEdgeCount > 0 ? best : (u.CentroidX - x) * (u.CentroidX - x) + (u.CentroidZ - z) * (u.CentroidZ - z);
            }

            private long Cut(int link) => ps.UniformWeights ? 10 * g.Links[link].LengthCm : g.Links[link].CutWeight;

            private long Step(int link, int a, int b)
            {
                var ua = g.Units[m_Units[a]];
                var ub = g.Units[m_Units[b]];
                long d = FixedGeometry.Distance(ua.CentroidX, ua.CentroidZ, ub.CentroidX, ub.CentroidZ);
                return Math.Max(1, d) * (ps.UniformWeights ? 1 : g.Links[link].StepFactor);
            }

            /// <summary>The best polling place candidate in each unit of this district (local index -> candidate), in
            /// priority order of kind, then input order: two candidates in one unit are deduped.</summary>
            private int[] Candidates(ref int count)
            {
                var best = new int[n];
                for (int i = 0; i < n; i++) best[i] = -1;
                var input = g.Input.Candidates;
                for (int c = 0; c < input.Length; c++)
                {
                    int unit = g.CandidateUnit.Length > c ? g.CandidateUnit[c] : -1;
                    if (unit < 0) unit = g.CandidateHalfEdge[c] >= 0 ? g.UnitOf[g.CandidateHalfEdge[c]] : -1;
                    if (unit < 0) continue;
                    int local = m_LocalOf[unit];
                    if (local < 0) continue;
                    if (input[c].Kind == PollingKind.PoliceStation && !ps.IncludePoliceStations) continue;
                    int current = best[local];
                    if (current < 0) count++;
                    if (current < 0 || input[c].Kind < input[current].Kind) best[local] = c;
                }
                return best;
            }

            // -------------------------------------------------------- random mode

            private List<LocalPrecinct> DrawRandom(List<List<int>> pieces, int[] pieceK)
            {
                List<LocalPrecinct> best = null;
                List<string> bestLog = null;
                long bestCut = long.MaxValue;
                int bestLast = int.MaxValue;
                var assign = new int[n];
                for (int planIndex = 0; planIndex < Math.Max(1, ps.PlansToTry); planIndex++)
                {
                    var rng = new SplitMix64(Mix(Mix(m_Seed, (ulong)g.Input.Districts[m_District].Id), (ulong)planIndex));
                    var result = new List<LocalPrecinct>();
                    m_PlanLog = new List<string>();
                    int relax = 0, last = 0, trees = 0;
                    for (int p = 0; p < pieces.Count; p++)
                    {
                        if (pieceK[p] == 0) continue;
                        long v = 0;
                        foreach (int u in pieces[p]) v += m_Voters[u];
                        m_Ideal = v / pieceK[p];
                        Split(pieces[p], pieceK[p], ref rng, result, ref relax, ref last, ref trees);
                    }

                    for (int i = 0; i < n; i++) assign[i] = -1;
                    for (int q = 0; q < result.Count; q++) foreach (int u in result[q].Units) assign[u] = q;
                    long cut = 0;
                    for (int u = 0; u < n; u++)
                        for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                        {
                            int v = m_AdjNode[k];
                            if (v > u && assign[u] >= 0 && assign[v] >= 0 && assign[u] != assign[v]) cut += Cut(m_AdjLink[k]);
                        }
                    m_Stats.TreesDrawn += trees;
                    m_Stats.RelaxationsAllPlans += relax;
                    m_Stats.LastResortsAllPlans += last;
                    // Keep the plan with the fewest closest-to-valid splits (they can break the limits), then the lowest cut.
                    if (last < bestLast || (last == bestLast && cut < bestCut))
                    {
                        bestCut = cut;
                        bestLast = last;
                        best = result;
                        bestLog = m_PlanLog;
                        m_Stats.Relaxations = relax;
                        m_Stats.LastResorts = last;
                    }
                }
                if (bestLog != null) m_Log.AddRange(bestLog);
                if (best == null) return new List<LocalPrecinct>();
                if (ps.Refine && best.Count > 1) Refine(best);
                return best;
            }

            private void Refine(List<LocalPrecinct> precincts)
            {
                var cut = new long[m_AdjLink.Length];
                for (int k = 0; k < cut.Length; k++) cut[k] = Cut(m_AdjLink[k]);
                var streets = new PrecinctRefiner.Streets[n];
                for (int i = 0; i < n; i++) streets[i] = StreetsOf(m_Units[i]);
                var refiner = new PrecinctRefiner(m_AdjStart, m_AdjNode, cut, m_Voters, streets, m_Min, m_Cap, ps.SpreadWeight);
                var units = new List<List<int>>(precincts.Count);
                foreach (var lp in precincts) units.Add(lp.Units);
                var rng = new SplitMix64(Mix(Mix(m_Seed, (ulong)g.Input.Districts[m_District].Id), (ulong)ps.PlansToTry));
                refiner.Refine(units, ref rng);
                m_Stats.Resplits = refiner.Resplits;
                m_Stats.UnitMoves = refiner.Moves;
            }

            /// <summary>The unit's street frontage in metres from the district's first corner (so the squares stay small).</summary>
            private PrecinctRefiner.Streets StreetsOf(int unit)
            {
                var u = g.Units[unit];
                var origin = g.Input.Districts[m_District].RingPointCount > 0 ? g.Input.RingPoints[g.Input.Districts[m_District].FirstRingPoint] : default;
                var sum = new PrecinctRefiner.Streets();
                void Add(long length, long xCm, long zCm)
                {
                    long x = (xCm - origin.X) / 100, z = (zCm - origin.Z) / 100;
                    sum.Add(new PrecinctRefiner.Streets { Length = length, X = length * x, Z = length * z, Squares = length * (x * x + z * z) });
                }
                for (int i = 0; i < u.HalfEdgeCount; i++)
                {
                    int s = g.UnitHalfEdges[u.FirstHalfEdge + i] >> 1;
                    int last = g.SubFirstPoint[s] + g.SubPointCount[s] - 1;
                    for (int p = g.SubFirstPoint[s]; p < last; p++)
                        Add((FixedGeometry.Distance(g.PX[p], g.PZ[p], g.PX[p + 1], g.PZ[p + 1]) + 50) / 100,
                            ((long)g.PX[p] + g.PX[p + 1]) / 2, ((long)g.PZ[p] + g.PZ[p + 1]) / 2);
                }
                if (sum.Length == 0) Add(1, u.CentroidX, u.CentroidZ);
                return sum;
            }

            /// <summary>Log lines of the random plan being drawn; only the kept plan's reach the plan log.</summary>
            private List<string> m_PlanLog = new List<string>();

            /// <summary>
            /// Splits a connected region into j precincts: a uniform spanning tree (Wilson's algorithm), then a tree edge
            /// chosen uniformly among those leaving floor(j/2) and ceil(j/2) precincts' worth of voters on its two sides,
            /// within the district-wide limits, so errors can't build up down the recursion.
            /// </summary>
            private void Split(List<int> region, int j, ref SplitMix64 rng, List<LocalPrecinct> output, ref int relax, ref int last, ref int trees)
            {
                if (j <= 1 || region.Count <= 1)
                {
                    var lp = new LocalPrecinct();
                    lp.Units.AddRange(region);
                    output.Add(lp);
                    return;
                }

                int m = region.Count;
                var pos = new Dictionary<int, int>(m);
                for (int i = 0; i < m; i++) pos[region[i]] = i;
                var nbStart = new int[m + 1];
                var nbList = new List<int>();
                for (int i = 0; i < m; i++)
                {
                    int u = region[i];
                    for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                        if (pos.TryGetValue(m_AdjNode[k], out int p)) nbList.Add(p);
                    nbStart[i + 1] = nbList.Count;
                }
                var nb = nbList.ToArray();
                long total = 0;
                foreach (int u in region) total += m_Voters[u];

                int j1 = j / 2, j2 = j - j1;
                var parent = new int[m];
                var order = new int[m];
                var end = new int[m];
                var sum = new long[m];
                var options = new List<(int Node, bool AGetsJ1)>();
                for (int phase = 0; phase < 2; phase++)
                {
                    long min = phase == 0 ? m_Min : m_Min / 2;
                    for (int attempt = 0; attempt < ps.MaxAttempts; attempt++)
                    {
                        SpanningTree.Wilson(m, nbStart, nb, ref rng, parent);
                        trees++;
                        SubtreeSums(m, parent, region, order, end, sum);
                        options.Clear();
                        for (int v = 1; v < m; v++)
                        {
                            long a = sum[v], b = total - a;
                            if (In(a, j1, min) && In(b, j2, min)) options.Add((v, true));
                            if (j1 != j2 && In(a, j2, min) && In(b, j1, min)) options.Add((v, false));
                        }
                        if (options.Count == 0) continue;
                        var pick = options[(int)(rng.Next() % (ulong)options.Count)];
                        if (phase == 1)
                        {
                            relax++;
                            m_PlanLog.Add($"[plan] {Name}: a split into {j1}+{j2} precincts needed the minimum halved");
                        }
                        Divide(region, parent, pick.Node, pick.AGetsJ1 ? j1 : j2, pick.AGetsJ1 ? j2 : j1, ref rng, output, ref relax, ref last, ref trees);
                        return;
                    }
                }

                // Last resort: the edge of the last tree closest to valid.
                last++;
                int bestNode = 1;
                bool bestA = true;
                long bestViolation = long.MaxValue;
                for (int v = 1; v < m; v++)
                {
                    long a = sum[v], b = total - a;
                    long v1 = Violation(a, j1) + Violation(b, j2), v2 = Violation(a, j2) + Violation(b, j1);
                    if (v1 < bestViolation) { bestViolation = v1; bestNode = v; bestA = true; }
                    if (v2 < bestViolation) { bestViolation = v2; bestNode = v; bestA = false; }
                }
                m_PlanLog.Add($"[plan] {Name}: no valid split into {j1}+{j2} precincts in {2 * ps.MaxAttempts} trees; took the closest edge ({bestViolation} voters off)");
                Divide(region, parent, bestNode, bestA ? j1 : j2, bestA ? j2 : j1, ref rng, output, ref relax, ref last, ref trees);
            }

            /// <summary>
            /// Whether a side holding j precincts may have this many voters: within one precinct's slack of its share,
            /// from j x ideal - (ideal - min) to j x ideal + (cap - ideal), where ideal is the piece's voters per precinct.
            /// For one precinct that is exactly [min, cap]. Plain [j x min, j x cap] limits let early splits push a region
            /// to the edge of feasibility, where its later splits have almost no valid edges; with these, the window for
            /// every later split stays at least min(cap - ideal, ideal - min) voters wide, so every final precinct can land
            /// within the limits.
            /// </summary>
            private bool In(long voters, int j, long min)
            {
                Bounds(j, min, out long lo, out long hi);
                return voters >= lo && voters <= hi;
            }

            private void Bounds(int j, long min, out long lo, out long hi)
            {
                long ideal = Math.Max(min, Math.Min(m_Cap, m_Ideal));
                lo = Math.Max((long)j * min, j * ideal - (ideal - min));
                hi = Math.Min((long)j * m_Cap, j * ideal + (m_Cap - ideal));
            }

            private long Violation(long voters, int j)
            {
                Bounds(j, m_Min, out long lo, out long hi);
                return voters < lo ? lo - voters : voters > hi ? voters - hi : 0;
            }

            private long m_Ideal;

            private void Divide(List<int> region, int[] parent, int node, int jA, int jB, ref SplitMix64 rng, List<LocalPrecinct> output,
                ref int relax, ref int last, ref int trees)
            {
                int m = region.Count;
                var children = new List<int>[m];
                for (int v = 1; v < m; v++) (children[parent[v]] ?? (children[parent[v]] = new List<int>())).Add(v);
                var inA = new bool[m];
                var stack = new Stack<int>();
                stack.Push(node);
                while (stack.Count > 0)
                {
                    int v = stack.Pop();
                    inA[v] = true;
                    if (children[v] != null) foreach (int c in children[v]) stack.Push(c);
                }
                var a = new List<int>();
                var b = new List<int>();
                for (int i = 0; i < m; i++) (inA[i] ? a : b).Add(region[i]);
                Split(a, jA, ref rng, output, ref relax, ref last, ref trees);
                Split(b, jB, ref rng, output, ref relax, ref last, ref trees);
            }

            /// <summary>The voters under every node of the tree.</summary>
            private void SubtreeSums(int m, int[] parent, List<int> region, int[] order, int[] end, long[] sum)
            {
                SpanningTree.Preorder(m, parent, order, end);
                for (int i = 0; i < m; i++) sum[i] = m_Voters[region[i]];
                for (int i = m - 1; i > 0; i--) sum[parent[order[i]]] += sum[order[i]];
            }

            // -------------------------------------------------------- polling place mode

            /// <summary>How often a piece is re-planned without a center that came out starved.</summary>
            private const int kStarvedRetries = 4;

            private List<LocalPrecinct> DrawPolling(List<List<int>> pieces, int[] pieceK, int[] candidateOf)
            {
                var result = new List<LocalPrecinct>();
                for (int p = 0; p < pieces.Count; p++)
                {
                    if (pieceK[p] == 0) continue;
                    var excluded = new HashSet<int>();
                    List<LocalPrecinct> drawn = null;
                    for (int attempt = 0; attempt <= kStarvedRetries; attempt++)
                    {
                        drawn = PollingPiece(pieces[p], pieceK[p], candidateOf, excluded, out int starved);
                        if (drawn != null || starved < 0) break;
                        // A center reached only through another center's unit (a sliver of a split block, a dead end behind
                        // a school) catches almost nobody: plan the piece again without it.
                        excluded.Add(starved);
                        m_Stats.StarvedCenters++;
                    }
                    if (drawn == null) return null;
                    result.AddRange(drawn);
                }
                return result;
            }

            /// <summary>One piece's catchments; null when a catchment breaks the limits (then <paramref name="starved"/> is the
            /// piece position of a center whose catchment is under the minimum, or -1).</summary>
            private List<LocalPrecinct> PollingPiece(List<int> piece, int k, int[] candidateOf, HashSet<int> excluded, out int starved)
            {
                starved = -1;
                int m = piece.Count;
                var pos = new Dictionary<int, int>(m);
                for (int i = 0; i < m; i++) pos[piece[i]] = i;
                var wStart = new int[m + 1];
                var wNode = new List<int>();
                var wCost = new List<long>();
                for (int i = 0; i < m; i++)
                {
                    int u = piece[i];
                    for (int e = m_AdjStart[u]; e < m_AdjStart[u + 1]; e++)
                    {
                        if (!pos.TryGetValue(m_AdjNode[e], out int other)) continue;
                        wNode.Add(other);
                        // Times 1024 plus a fixed per-link fraction under 1 cm: exact ties (street grids are full of them)
                        // become rare, so the shortest-path pass reproduces the transport assignment.
                        int link = m_AdjLink[e];
                        wCost.Add(Step(link, u, m_AdjNode[e]) * 1024 + (long)(Mix(0x5EED, (ulong)link) & 1023));
                    }
                    wStart[i + 1] = wNode.Count;
                }
                var node = wNode.ToArray();
                var cost = wCost.ToArray();
                var voters = new long[m];
                for (int i = 0; i < m; i++) voters[i] = m_Voters[piece[i]];

                // Candidates in priority order (kind, then position of the unit's representative point, then index).
                var input = g.Input.Candidates;
                var cands = new List<int>();
                for (int i = 0; i < m; i++) if (candidateOf[piece[i]] >= 0 && !excluded.Contains(i)) cands.Add(i);
                cands.Sort((a, b) =>
                {
                    var ca = input[candidateOf[piece[a]]];
                    var cb = input[candidateOf[piece[b]]];
                    if (ca.Kind != cb.Kind) return ca.Kind.CompareTo(cb.Kind);
                    var ua = g.Units[m_Units[piece[a]]];
                    var ub = g.Units[m_Units[piece[b]]];
                    if (ua.RepX != ub.RepX) return ua.RepX.CompareTo(ub.RepX);
                    if (ua.RepZ != ub.RepZ) return ua.RepZ.CompareTo(ub.RepZ);
                    return a.CompareTo(b);
                });

                var distFrom = new Dictionary<int, long[]>();
                long[] Dist(int source)
                {
                    if (!distFrom.TryGetValue(source, out var d)) distFrom[source] = d = Dijkstra(m, wStart, node, cost, source);
                    return d;
                }

                var populated = new List<int>();
                for (int i = 0; i < m; i++) if (voters[i] > 0) populated.Add(i);

                // Centers: voter-weighted k-medoids over the candidates, or every candidate plus virtual medoids.
                var centers = new List<int>();
                int realCount;
                if (cands.Count >= k)
                {
                    Greedy(cands, k, centers, Dist, voters, populated);
                    SwapPasses(cands, centers, 0, Dist, voters, populated);
                    realCount = k;
                }
                else
                {
                    centers.AddRange(cands);
                    realCount = cands.Count;
                    var pool = new List<int>();
                    for (int i = 0; i < m; i++) if (candidateOf[piece[i]] < 0 && !excluded.Contains(i)) pool.Add(i);
                    pool.Sort((a, b) => voters[a] != voters[b] ? voters[b].CompareTo(voters[a]) : a.CompareTo(b));
                    if (pool.Count > ps.MedoidPool) pool.RemoveRange(ps.MedoidPool, pool.Count - ps.MedoidPool);
                    Greedy(pool, k, centers, Dist, voters, populated);
                    SwapPasses(pool, centers, realCount, Dist, voters, populated);
                }
                k = centers.Count;
                if (k == 0) { m_Stats.FallbackReason = "no unit could hold a center"; return null; }

                // Exact balancing: transport every unit's voters to the centers, V/k each, at minimum distance.
                long total = 0;
                foreach (long v in voters) total += v;
                var capacity = new long[k];
                for (int s = 0; s < k; s++) capacity[s] = total / k + (s < total % k ? 1 : 0);
                var tcost = new long[m * k];
                for (int s = 0; s < k; s++)
                {
                    var d = Dist(centers[s]);
                    for (int i = 0; i < m; i++) tcost[i * k + s] = d[i];
                }
                var transport = TransportSolver.Solve(m, k, voters, capacity, tcost);

                // One shortest-path pass from every center at its weight: contiguous catchments, each its own center's.
                var owner = Catchments(m, wStart, node, cost, centers, transport, piece);

                var result = new List<LocalPrecinct>();
                for (int s = 0; s < k; s++)
                {
                    var lp = new LocalPrecinct { CenterUnit = piece[centers[s]], Virtual = s >= realCount };
                    result.Add(lp);
                }
                for (int i = 0; i < m; i++) result[owner[i]].Units.Add(piece[i]);
                for (int s = 0; s < k; s++)
                {
                    long v = 0;
                    foreach (int u in result[s].Units) v += m_Voters[u];
                    if (v > m_Cap || v < m_Min)
                    {
                        m_Stats.FallbackReason = $"a catchment of {v} voters, limits {m_Min} to {m_Cap}";
                        if (v < m_Min) starved = centers[s];
                        return null;
                    }
                }
                m_Stats.VirtualCenters += k - realCount;

                // Polling places: a real center's own building; a virtual one uses the nearest candidate by graph distance.
                for (int s = 0; s < k; s++)
                {
                    var lp = result[s];
                    if (s < realCount) { lp.PollingPlace = candidateOf[lp.CenterUnit]; continue; }
                    if (cands.Count > 0)
                    {
                        var d = Dist(centers[s]);
                        int best = cands[0];
                        foreach (int c in cands) if (d[c] < d[best]) best = c;
                        lp.PollingPlace = candidateOf[piece[best]];
                    }
                    else lp.PollingPlace = NearestDistrictCandidate(lp.CenterUnit, candidateOf);
                }
                return result;
            }

            private int NearestDistrictCandidate(int localUnit, int[] candidateOf)
            {
                var from = g.Units[m_Units[localUnit]];
                return NearestDistrictCandidate(from.CentroidX, from.CentroidZ, candidateOf);
            }

            /// <summary>The district's candidate nearest a point in a straight line, or -1 (a temporary polling place).</summary>
            private int NearestDistrictCandidate(long x, long z, int[] candidateOf)
            {
                int best = -1;
                long bestD = long.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    if (candidateOf[i] < 0) continue;
                    var u = g.Units[m_Units[i]];
                    long dx = u.CentroidX - x, dz = u.CentroidZ - z;
                    long d = dx * dx + dz * dz;
                    if (d < bestD) { bestD = d; best = candidateOf[i]; }
                }
                return best;
            }

            /// <summary>Adds centers from <paramref name="pool"/> until there are k, each time the one that most lowers the
            /// voter-weighted distance to the nearest center; ties go to the earlier one in the pool's order.</summary>
            private static void Greedy(List<int> pool, int k, List<int> centers, Func<int, long[]> dist, long[] voters, List<int> populated)
            {
                const long far = Far;
                var near = new long[voters.Length];
                for (int i = 0; i < near.Length; i++) near[i] = far;
                foreach (int c in centers)
                {
                    var d = dist(c);
                    foreach (int u in populated) near[u] = Math.Min(near[u], d[u]);
                }
                var chosen = new HashSet<int>(centers);
                while (centers.Count < k)
                {
                    int best = -1;
                    long bestGain = -1;
                    foreach (int c in pool)
                    {
                        if (chosen.Contains(c)) continue;
                        var d = dist(c);
                        long gain = 0;
                        foreach (int u in populated) if (d[u] < near[u]) gain += voters[u] * (near[u] - d[u]);
                        if (gain > bestGain) { bestGain = gain; best = c; }
                    }
                    if (best < 0) break;
                    centers.Add(best);
                    chosen.Add(best);
                    var bd = dist(best);
                    foreach (int u in populated) near[u] = Math.Min(near[u], bd[u]);
                }
            }

            /// <summary>Swap passes: replace a center (from index <paramref name="firstSwappable"/>) with a pool member when
            /// that lowers the voter-weighted distance; the best swap per pass, at most SwapPasses passes.</summary>
            private void SwapPasses(List<int> pool, List<int> centers, int firstSwappable, Func<int, long[]> dist, long[] voters, List<int> populated)
            {
                for (int pass = 0; pass < ps.SwapPasses; pass++)
                {
                    int k = centers.Count;
                    if (k <= firstSwappable) return;
                    var best1 = new long[voters.Length];
                    var best1Center = new int[voters.Length];
                    var best2 = new long[voters.Length];
                    long current = 0;
                    foreach (int u in populated)
                    {
                        best1[u] = best2[u] = Far;
                        best1Center[u] = -1;
                        for (int s = 0; s < k; s++)
                        {
                            long d = dist(centers[s])[u];
                            if (d < best1[u]) { best2[u] = best1[u]; best1[u] = d; best1Center[u] = s; }
                            else if (d < best2[u]) best2[u] = d;
                        }
                        current += voters[u] * best1[u];
                    }

                    var inCenters = new HashSet<int>(centers);
                    long bestCost = current;
                    int bestOut = -1, bestIn = -1;
                    for (int s = firstSwappable; s < k; s++)
                    foreach (int c in pool)
                    {
                        if (inCenters.Contains(c)) continue;
                        var dc = dist(c);
                        long cost = 0;
                        foreach (int u in populated)
                        {
                            long other = best1Center[u] == s ? best2[u] : best1[u];
                            cost += voters[u] * Math.Min(dc[u], other);
                            if (cost >= bestCost) break;
                        }
                        if (cost < bestCost) { bestCost = cost; bestOut = s; bestIn = c; }
                    }
                    if (bestOut < 0) return;
                    centers[bestOut] = bestIn;
                }
            }

            /// <summary>Farther than any real path (1,000 km), so sums of voters times it can't overflow.</summary>
            private const long Far = 100_000_000_000L;

            private static long[] Dijkstra(int m, int[] start, int[] node, long[] cost, int source)
            {
                var dist = new long[m];
                for (int i = 0; i < m; i++) dist[i] = long.MaxValue;
                var heap = new TransportSolver.MinHeap();
                dist[source] = 0;
                heap.Push(0, source);
                while (heap.Count > 0)
                {
                    heap.Pop(out long d, out int u);
                    if (d != dist[u]) continue;
                    for (int e = start[u]; e < start[u + 1]; e++)
                    {
                        long nd = d + cost[e];
                        if (nd < dist[node[e]]) { dist[node[e]] = nd; heap.Push(nd, node[e]); }
                    }
                }
                return dist;
            }

            /// <summary>
            /// Multi-source Dijkstra with each center starting at minus its transport potential (shifted to be
            /// non-negative). Each center's own unit is pinned to it. A unit takes the center of a tied shortest-path
            /// predecessor, preferring the center the transport sent most of its voters to, then the nearest center in a
            /// straight line, then the lower index, so every precinct is a tree of units rooted at its center.
            /// </summary>
            private int[] Catchments(int m, int[] start, int[] node, long[] cost, List<int> centers, TransportSolver transport, List<int> piece)
            {
                int k = centers.Count;
                long shift = long.MinValue;
                foreach (long p in transport.Potential) shift = Math.Max(shift, p);
                var label = new long[m];
                var owner = new int[m];
                var done = new bool[m];
                var pinned = new bool[m];
                for (int i = 0; i < m; i++) { label[i] = long.MaxValue; owner[i] = -1; }
                var heap = new TransportSolver.MinHeap();
                for (int s = 0; s < k; s++)
                {
                    int c = centers[s];
                    label[c] = shift - transport.Potential[s];
                    owner[c] = s;
                    pinned[c] = true;
                    heap.Push(label[c], c);
                }
                // Labels first, recording the order units settle in.
                var order = new List<int>(m);
                while (heap.Count > 0)
                {
                    heap.Pop(out long d, out int u);
                    if (done[u] || d != label[u]) continue;
                    done[u] = true;
                    order.Add(u);
                    for (int e = start[u]; e < start[u + 1]; e++)
                    {
                        int v = node[e];
                        if (done[v] || pinned[v]) continue;
                        long nd = d + cost[e];
                        if (nd < label[v]) { label[v] = nd; heap.Push(nd, v); }
                    }
                }

                // Units behind a bottleneck (a dead-end subtree, a chain of street-side pieces, a center at the end of a
                // cul-de-sac) have the same best centers as the units they're reached through, so the transport may split
                // such a region while a contiguous catchment must give it to one center. Each unit therefore weighs, per
                // center, the transport flow of itself and of everything reached through it (a unit's weight shared equally
                // among its tied shortest-path predecessors), and a region goes to the center with the larger share.
                var rank = new int[m];
                for (int i = 0; i < order.Count; i++) rank[order[i]] = i;
                var parents = new List<int>[m];
                foreach (int u in order)
                {
                    if (pinned[u]) continue;
                    var list = parents[u] = new List<int>(2);
                    for (int e = start[u]; e < start[u + 1]; e++)
                    {
                        int v = node[e];
                        if (rank[v] < rank[u] && label[v] + cost[e] == label[u] && !list.Contains(v)) list.Add(v);
                    }
                }
                var weight = new long[m * k];
                for (int i = 0; i < m; i++) for (int s = 0; s < k; s++) weight[i * k + s] = transport.Flow[i * k + s] * 1024;
                for (int i = order.Count - 1; i >= 0; i--)
                {
                    int u = order[i];
                    var list = parents[u];
                    if (list == null || list.Count == 0) continue;
                    for (int s = 0; s < k; s++)
                    {
                        long w = weight[u * k + s];
                        if (w == 0) continue;
                        long share = w / list.Count;
                        for (int j = 0; j < list.Count; j++) weight[list[j] * k + s] += j == 0 ? w - share * (list.Count - 1) : share;
                    }
                }

                var tied = new List<int>();
                foreach (int u in order)
                {
                    if (pinned[u]) continue;
                    tied.Clear();
                    for (int e = start[u]; e < start[u + 1]; e++)
                    {
                        int v = node[e];
                        if (rank[v] < rank[u] && label[v] + cost[e] == label[u] && !tied.Contains(owner[v])) tied.Add(owner[v]);
                    }
                    owner[u] = ChooseCenter(u, tied, centers, weight, k, piece);
                }
                return owner;
            }

            private int ChooseCenter(int u, List<int> tied, List<int> centers, long[] weight, int k, List<int> piece)
            {
                if (tied.Count == 1) return tied[0];
                long most = 0;
                int preferred = -1;
                foreach (int s in tied)
                    if (weight[u * k + s] > most || (weight[u * k + s] == most && most > 0 && s < preferred)) { most = weight[u * k + s]; preferred = s; }
                if (preferred >= 0) return preferred;
                var from = g.Units[m_Units[piece[u]]];
                int best = tied[0];
                long bestD = long.MaxValue;
                foreach (int s in tied)
                {
                    var c = g.Units[m_Units[piece[centers[s]]]];
                    long dx = c.CentroidX - from.CentroidX, dz = c.CentroidZ - from.CentroidZ;
                    long d = dx * dx + dz * dz;
                    if (d < bestD || (d == bestD && s < best)) { bestD = d; best = s; }
                }
                return best;
            }

            // -------------------------------------------------------- output

            private void Emit(List<LocalPrecinct> precincts, List<Precinct> output, int[] unitPrecinct)
            {
                var keyed = new List<(long Key, long X, int Index)>();
                for (int q = 0; q < precincts.Count; q++)
                {
                    Centroid(precincts[q].Units, out long x, out long z);
                    keyed.Add((x - z, x, q));
                }
                keyed.Sort();
                int first = output.Count;
                long cut = 0;
                var assign = new int[n];
                for (int i = 0; i < n; i++) assign[i] = -1;
                for (int rank = 0; rank < keyed.Count; rank++)
                {
                    var lp = precincts[keyed[rank].Index];
                    Centroid(lp.Units, out long x, out long z);
                    long voters = 0;
                    foreach (int u in lp.Units)
                    {
                        voters += m_Voters[u];
                        assign[u] = first + rank;
                        unitPrecinct[m_Units[u]] = first + rank;
                    }
                    // Flagged exclaves may push a precinct past a limit; that's counted in ExclavePieces, not here.
                    if (!lp.Oversized && !lp.Exclave && (voters > m_Cap || voters < m_Min)) m_Stats.SizeViolations++;
                    output.Add(new Precinct
                    {
                        District = m_District, Number = rank + 1, Voters = (int)voters, Units = lp.Units.Count,
                        CentroidX = (int)x, CentroidZ = (int)z,
                        CenterUnit = lp.CenterUnit >= 0 ? m_Units[lp.CenterUnit] : -1,
                        PollingPlace = lp.PollingPlace, VirtualCenter = lp.Virtual, HasExclave = lp.Exclave, Oversized = lp.Oversized,
                    });
                }
                for (int u = 0; u < n; u++)
                    for (int e = m_AdjStart[u]; e < m_AdjStart[u + 1]; e++)
                    {
                        int v = m_AdjNode[e];
                        if (v > u && assign[u] != assign[v]) cut += g.Links[m_AdjLink[e]].CutWeight;
                    }
                m_Stats.CutWeight = cut;
                m_Stats.Precincts = precincts.Count;
            }
        }
    }
}
