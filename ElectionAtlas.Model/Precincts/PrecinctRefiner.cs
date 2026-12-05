using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// Improves a random plan's shapes (PRECINCTS.md section 4): a random spanning tree rarely splits a region into two
    /// tidy halves, so each pair of neighbouring precincts is merged and split again along the best of several trees, and
    /// single units move across a border where that helps. A change is kept only when it lowers (voters outside the limits,
    /// then boundary cost plus how spread out the precincts are), and every precinct stays connected. Integer arithmetic
    /// and SplitMix64 only, so the same seed gives the same plan everywhere.
    /// </summary>
    internal sealed class PrecinctRefiner
    {
        private const int kMaxSweeps = 4;
        private const int kTreesPerPair = 12;

        /// <summary>Where a unit's streets lie: total length and the first and second moments of position along them, in
        /// metres. A precinct's spread is the root mean square distance of its streets from their centre.</summary>
        public struct Streets
        {
            public long Length, X, Z, Squares;

            public void Add(in Streets o) { Length += o.Length; X += o.X; Z += o.Z; Squares += o.Squares; }

            public static Streets operator -(in Streets a, in Streets b) =>
                new Streets { Length = a.Length - b.Length, X = a.X - b.X, Z = a.Z - b.Z, Squares = a.Squares - b.Squares };

            /// <summary>Root mean square radius, in centimetres.</summary>
            public long RadiusCm
            {
                get
                {
                    if (Length <= 0) return 0;
                    return FixedGeometry.ISqrt(Math.Max(0, Squares / Length - SquareOfMean(X) - SquareOfMean(Z)) * 10_000);
                }
            }

            /// <summary>(sum / Length) squared, with the remainder kept: positions are kilometres and radii a few hundred metres.</summary>
            private long SquareOfMean(long sum)
            {
                long mean = sum / Length, rest = sum % Length;
                return mean * mean + (2 * mean * rest + rest * rest / Length) / Length;
            }
        }

        private readonly int[] m_AdjStart, m_AdjNode;
        private readonly long[] m_AdjCut, m_Voters;
        private readonly Streets[] m_Streets;
        private readonly int m_Min, m_Cap, m_SpreadWeight;
        private readonly int[] m_Owner, m_Mark; // per unit: precinct; scratch
        private int m_Stamp;

        public int Resplits, Moves;

        /// <param name="adjCut">The cut weight of each adjacency entry's link.</param>
        /// <param name="spreadWeight">Tenths per metre of a circle's outline as spread out as the precinct.</param>
        public PrecinctRefiner(int[] adjStart, int[] adjNode, long[] adjCut, long[] voters, Streets[] streets, int min, int cap, int spreadWeight)
        {
            m_AdjStart = adjStart;
            m_AdjNode = adjNode;
            m_AdjCut = adjCut;
            m_Voters = voters;
            m_Streets = streets;
            m_Min = min;
            m_Cap = cap;
            m_SpreadWeight = spreadWeight;
            m_Owner = new int[voters.Length];
            m_Mark = new int[voters.Length];
        }

        public void Refine(List<List<int>> precincts, ref SplitMix64 rng)
        {
            for (int i = 0; i < m_Owner.Length; i++) m_Owner[i] = -1;
            for (int q = 0; q < precincts.Count; q++) foreach (int u in precincts[q]) m_Owner[u] = q;

            var changed = new bool[precincts.Count];
            for (int q = 0; q < changed.Length; q++) changed[q] = true;
            for (int sweep = 0; sweep < kMaxSweeps; sweep++)
            {
                // Pairs whose precincts haven't changed since they were last tried aren't tried again.
                var pairs = Pairs(precincts, changed);
                if (pairs.Count == 0) break;
                for (int i = pairs.Count - 1; i > 0; i--)
                {
                    int j = (int)(rng.Next() % (ulong)(i + 1));
                    (pairs[i], pairs[j]) = (pairs[j], pairs[i]);
                }
                var next = new bool[precincts.Count];
                foreach (var (a, b) in pairs)
                    if (Resplit(precincts, a, b, ref rng)) { Resplits++; next[a] = next[b] = true; }
                MoveUnits(precincts, next);
                changed = next;
            }
        }

        private List<(int A, int B)> Pairs(List<List<int>> precincts, bool[] changed)
        {
            var seen = new HashSet<long>();
            var pairs = new List<(int, int)>();
            for (int a = 0; a < precincts.Count; a++)
                foreach (int u in precincts[a])
                    for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                    {
                        int b = m_Owner[m_AdjNode[k]];
                        if (b > a && (changed[a] || changed[b]) && seen.Add(((long)a << 32) | (uint)b)) pairs.Add((a, b));
                    }
            return pairs;
        }

        private long Violation(long voters) => voters < m_Min ? m_Min - voters : voters > m_Cap ? voters - m_Cap : 0;

        /// <summary>The outline of a circle as spread out as these streets (2 pi x sqrt 2 x the RMS radius), priced like a
        /// border of that length; halved because a border between two precincts is counted once for both.</summary>
        private long Spread(in Streets s) => s.RadiusCm * 8886 / 2000 * m_SpreadWeight;

        // ------------------------------------------------------------ merging and splitting a pair

        private bool Resplit(List<List<int>> precincts, int a, int b, ref SplitMix64 rng)
        {
            var region = new List<int>(precincts[a].Count + precincts[b].Count);
            region.AddRange(precincts[a]);
            region.AddRange(precincts[b]);
            int m = region.Count;
            if (m < 3) return false;

            // m_Mark holds each region unit's position, offset by a stamp so it never needs clearing.
            int stamp = NextStamp(m);
            for (int i = 0; i < m; i++) m_Mark[region[i]] = stamp + i;
            int Position(int unit) { int p = m_Mark[unit] - stamp; return (uint)p < (uint)m ? p : -1; }

            var nbStart = new int[m + 1];
            var nb = new List<int>();
            var nbCut = new List<long>();
            long total = 0, currentCut = 0;
            var all = new Streets();
            var sideA = new Streets();
            long votersA = 0;
            bool touching = false;
            for (int i = 0; i < m; i++)
            {
                int u = region[i];
                bool inA = i < precincts[a].Count;
                for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                {
                    int p = Position(m_AdjNode[k]);
                    if (p < 0) continue;
                    nb.Add(p);
                    nbCut.Add(m_AdjCut[k]);
                    if (inA && p >= precincts[a].Count) { currentCut += m_AdjCut[k]; touching = true; }
                }
                nbStart[i + 1] = nb.Count;
                total += m_Voters[u];
                all.Add(m_Streets[u]);
                if (inA) { votersA += m_Voters[u]; sideA.Add(m_Streets[u]); }
            }
            if (!touching) return false; // an earlier re-split this sweep drew them apart
            var nbArray = nb.ToArray();
            var cutArray = nbCut.ToArray();

            long bestViolation = Violation(votersA) + Violation(total - votersA);
            long bestCost = currentCut + Spread(sideA) + Spread(all - sideA);
            int[] bestSide = null;

            var parent = new int[m];
            var order = new int[m];
            var end = new int[m];
            var at = new int[m];
            var voters = new long[m];
            var streets = new Streets[m];
            for (int tree = 0; tree < kTreesPerPair; tree++)
            {
                SpanningTree.Wilson(m, nbStart, nbArray, ref rng, parent);
                SpanningTree.Preorder(m, parent, order, end);
                for (int i = 0; i < m; i++)
                {
                    at[order[i]] = i;
                    voters[i] = m_Voters[region[i]];
                    streets[i] = m_Streets[region[i]];
                }
                for (int i = m - 1; i > 0; i--)
                {
                    int v = order[i], p = parent[v];
                    voters[p] += voters[v];
                    streets[p].Add(streets[v]);
                }

                // The subtree under order[i] is order[i .. end[i]); cutting the edge above it splits the region in two.
                for (int i = 1; i < m; i++)
                {
                    int v = order[i];
                    long violation = Violation(voters[v]) + Violation(total - voters[v]);
                    if (violation > bestViolation) continue;
                    long cost = Spread(streets[v]) + Spread(all - streets[v]);
                    if (violation == bestViolation && cost >= bestCost) continue;
                    for (int s = i; s < end[i]; s++)
                        for (int k = nbStart[order[s]]; k < nbStart[order[s] + 1]; k++)
                        {
                            int other = at[nbArray[k]];
                            if (other < i || other >= end[i]) cost += cutArray[k];
                        }
                    if (violation == bestViolation && cost >= bestCost) continue;
                    bestViolation = violation;
                    bestCost = cost;
                    bestSide = new int[end[i] - i];
                    Array.Copy(order, i, bestSide, 0, bestSide.Length);
                }
            }
            if (bestSide == null) return false;

            var inSide = new bool[m];
            foreach (int p in bestSide) inSide[p] = true;
            precincts[a].Clear();
            precincts[b].Clear();
            for (int i = 0; i < m; i++)
            {
                int q = inSide[i] ? a : b;
                precincts[q].Add(region[i]);
                m_Owner[region[i]] = q;
            }
            return true;
        }

        // ------------------------------------------------------------ moving single units

        private void MoveUnits(List<List<int>> precincts, bool[] changed)
        {
            var voters = new long[precincts.Count];
            var streets = new Streets[precincts.Count];
            for (int q = 0; q < precincts.Count; q++)
                foreach (int u in precincts[q]) { voters[q] += m_Voters[u]; streets[q].Add(m_Streets[u]); }

            for (int pass = 0; pass < 4; pass++)
            {
                bool any = false;
                for (int u = 0; u < m_Owner.Length; u++)
                {
                    int from = m_Owner[u];
                    if (from < 0 || precincts[from].Count < 2) continue;
                    int best = -1;
                    long bestViolation = 0, bestCost = 0; // changes against staying
                    for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                    {
                        int to = m_Owner[m_AdjNode[k]];
                        if (to < 0 || to == from || to == best) continue;
                        long violation = Violation(voters[from] - m_Voters[u]) + Violation(voters[to] + m_Voters[u])
                            - Violation(voters[from]) - Violation(voters[to]);
                        if (violation > bestViolation) continue;
                        var joined = streets[to];
                        joined.Add(m_Streets[u]);
                        long cost = Spread(streets[from] - m_Streets[u]) + Spread(joined) - Spread(streets[from]) - Spread(streets[to]);
                        for (int e = m_AdjStart[u]; e < m_AdjStart[u + 1]; e++)
                        {
                            int owner = m_Owner[m_AdjNode[e]];
                            if (owner == from) cost += m_AdjCut[e];
                            else if (owner == to) cost -= m_AdjCut[e];
                        }
                        if (violation == bestViolation && cost >= bestCost) continue;
                        best = to;
                        bestViolation = violation;
                        bestCost = cost;
                    }
                    if (best < 0 || !ConnectedWithout(precincts[from], u)) continue;
                    precincts[from].Remove(u);
                    precincts[best].Add(u);
                    m_Owner[u] = best;
                    voters[from] -= m_Voters[u];
                    voters[best] += m_Voters[u];
                    streets[from] = streets[from] - m_Streets[u];
                    streets[best].Add(m_Streets[u]);
                    changed[from] = changed[best] = true;
                    Moves++;
                    any = true;
                }
                if (!any) return;
            }
        }

        private readonly Stack<int> m_Stack = new Stack<int>();

        private bool ConnectedWithout(List<int> precinct, int unit)
        {
            int stamp = NextStamp(1), owner = m_Owner[unit], reached = 1;
            int start = precinct[0] == unit ? precinct[1] : precinct[0];
            m_Mark[unit] = m_Mark[start] = stamp;
            m_Stack.Push(start);
            while (m_Stack.Count > 0)
            {
                int u = m_Stack.Pop();
                for (int k = m_AdjStart[u]; k < m_AdjStart[u + 1]; k++)
                {
                    int v = m_AdjNode[k];
                    if (m_Owner[v] != owner || m_Mark[v] == stamp) continue;
                    m_Mark[v] = stamp;
                    reached++;
                    m_Stack.Push(v);
                }
            }
            return reached == precinct.Count - 1;
        }

        /// <summary>A range of <paramref name="count"/> marks no unit carries yet.</summary>
        private int NextStamp(int count)
        {
            if (m_Stamp > int.MaxValue - count - 1)
            {
                Array.Clear(m_Mark, 0, m_Mark.Length);
                m_Stamp = 0;
            }
            int first = m_Stamp + 1;
            m_Stamp += count;
            return first;
        }
    }
}
