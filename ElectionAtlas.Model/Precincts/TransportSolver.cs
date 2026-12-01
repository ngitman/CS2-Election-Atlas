using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// The capacitated transport problem behind polling place catchments, solved exactly with successive shortest paths
    /// (Dijkstra on reduced costs with node potentials): move every unit's voters to the centers, each center taking its
    /// capacity, at minimum total distance. Integers only. The center potentials are the balancing weights: every unit's
    /// flow goes to centers minimizing cost(u, s) - Potential[s]. Cycles in the flow's support are cancelled afterwards
    /// (at zero cost), so at most k - 1 units are split between centers.
    /// </summary>
    public sealed class TransportSolver
    {
        public long[] Flow { get; private set; }        // n x k, flow[u * k + s]
        public long[] Potential { get; private set; }   // per center
        public long TotalCost { get; private set; }
        public int Augmentations { get; private set; }

        private int n, k;
        private long[] cost, supply, capacity, used, unitPot;
        private long sinkPot;
        private List<int>[] unitsOf;
        private bool[] listed;

        /// <summary>Costs are n x k (cost[u * k + s]); total supply must equal total capacity.</summary>
        public static TransportSolver Solve(int units, int centers, long[] supply, long[] capacity, long[] cost)
        {
            if (supply.Length != units || capacity.Length != centers || cost.Length != (long)units * centers) throw new ArgumentException("Transport sizes don't match.");
            long ts = 0, tc = 0;
            foreach (long v in supply) { if (v < 0) throw new ArgumentException("Negative supply."); ts += v; }
            foreach (long v in capacity) { if (v < 0) throw new ArgumentException("Negative capacity."); tc += v; }
            if (ts != tc) throw new ArgumentException($"Supply {ts} doesn't match capacity {tc}.");

            var t = new TransportSolver { n = units, k = centers, cost = cost, supply = supply, capacity = capacity };
            t.Run();
            t.CancelCycles();
            long total = 0;
            for (int i = 0; i < t.Flow.Length; i++) total += t.Flow[i] * cost[i];
            t.TotalCost = total;
            return t;
        }

        private void Run()
        {
            Flow = new long[n * k];
            Potential = new long[k];
            used = new long[k];
            unitPot = new long[n];
            unitsOf = new List<int>[k];
            for (int s = 0; s < k; s++) unitsOf[s] = new List<int>();
            listed = new bool[n * k];

            int nodes = n + k + 1, sink = n + k;
            var dist = new long[nodes];
            var done = new bool[nodes];
            var prev = new int[nodes];
            var heap = new MinHeap();

            for (int u0 = 0; u0 < n; u0++)
            {
                long remaining = supply[u0];
                if (remaining == 0) continue;
                long best = long.MinValue;
                for (int s = 0; s < k; s++) best = Math.Max(best, Potential[s] - cost[u0 * k + s]);
                unitPot[u0] = best;

                while (remaining > 0)
                {
                    for (int i = 0; i < nodes; i++) { dist[i] = long.MaxValue; done[i] = false; prev[i] = -1; }
                    heap.Clear();
                    dist[u0] = 0;
                    heap.Push(0, u0);
                    while (heap.Count > 0)
                    {
                        heap.Pop(out long d, out int x);
                        if (done[x] || d != dist[x]) continue;
                        done[x] = true;
                        if (x == sink) break;
                        if (x < n)
                        {
                            for (int s = 0; s < k; s++)
                                Relax(x, n + s, d + Reduced(cost[x * k + s] + unitPot[x] - Potential[s]));
                        }
                        else
                        {
                            int s = x - n;
                            if (used[s] < capacity[s]) Relax(x, sink, d + Reduced(Potential[s] - sinkPot));
                            var list = unitsOf[s];
                            for (int i = 0; i < list.Count; i++)
                            {
                                int u = list[i];
                                if (Flow[u * k + s] == 0) continue;
                                Relax(x, u, d + Reduced(-cost[u * k + s] + Potential[s] - unitPot[u]));
                            }
                        }
                    }
                    if (!done[sink]) throw new InvalidOperationException("The transport problem has no feasible path.");

                    // Augment along the path: sink <- s <- u <- s' <- u' ... <- u0.
                    long delta = remaining;
                    int last = prev[sink] - n;
                    delta = Math.Min(delta, capacity[last] - used[last]);
                    for (int x = prev[sink]; x != u0;)
                    {
                        int p = prev[x];
                        if (x < n && p >= n) delta = Math.Min(delta, Flow[x * k + (p - n)]); // a backward arc; forward ones are uncapped
                        x = p;
                    }
                    used[last] += delta;
                    for (int x = prev[sink]; x != u0;)
                    {
                        int p = prev[x];
                        if (x >= n && p < n) AddFlow(p, x - n, delta);
                        else AddFlow(x, p - n, -delta);
                        x = p;
                    }
                    remaining -= delta;
                    Augmentations++;

                    long dt = dist[sink];
                    for (int u = 0; u <= u0; u++) unitPot[u] += done[u] ? dist[u] : dt;
                    for (int s = 0; s < k; s++) Potential[s] += done[n + s] ? dist[n + s] : dt;
                    sinkPot += dt;
                }
            }

            void Relax(int from, int to, long d)
            {
                if (done[to] || d >= dist[to]) return;
                dist[to] = d;
                prev[to] = from;
                heap.Push(d, to);
            }
        }

        private static long Reduced(long rc)
        {
            if (rc < 0) throw new InvalidOperationException($"Negative reduced cost {rc} in the transport solver.");
            return rc;
        }

        private void AddFlow(int u, int s, long delta)
        {
            Flow[u * k + s] += delta;
            if (Flow[u * k + s] < 0) throw new InvalidOperationException("Negative flow in the transport solver.");
            if (Flow[u * k + s] > 0 && !listed[u * k + s])
            {
                listed[u * k + s] = true;
                unitsOf[s].Add(u);
            }
        }

        /// <summary>
        /// Every arc carrying flow has zero reduced cost, so pushing flow around a cycle of them keeps the cost. Cancel
        /// cycles until the support is a forest: then at most k - 1 units feed more than one center.
        /// </summary>
        private void CancelCycles()
        {
            int nodes = n + k;
            var parent = new int[nodes];
            var adj = new List<(int Node, int Arc)>[nodes];
            for (int guard = 0; guard < n * k + 1; guard++)
            {
                for (int i = 0; i < nodes; i++) { parent[i] = i; adj[i] = adj[i] ?? new List<(int, int)>(); adj[i].Clear(); }
                int closeU = -1, closeS = -1;
                for (int u = 0; u < n && closeU < 0; u++)
                for (int s = 0; s < k; s++)
                {
                    if (Flow[u * k + s] == 0) continue;
                    int a = Find(parent, u), b = Find(parent, n + s);
                    if (a == b) { closeU = u; closeS = s; break; }
                    parent[a] = b;
                    adj[u].Add((n + s, u * k + s));
                    adj[n + s].Add((u, u * k + s));
                }
                if (closeU < 0) return;

                // Path from s back to u through the forest, then the closing arc (u, s).
                var path = FindPath(adj, n + closeS, closeU, nodes);
                // Arcs alternate along the cycle u -> s (closing arc, +), then the path from s to u: (s, u1) -, (u1, s1) +, ...
                var arcs = new List<int> { closeU * k + closeS };
                for (int i = 0; i + 1 < path.Count; i++)
                {
                    int a = path[i], b = path[i + 1];
                    int u = a < n ? a : b, s = (a < n ? b : a) - n;
                    arcs.Add(u * k + s);
                }
                long delta = long.MaxValue;
                for (int i = 1; i < arcs.Count; i += 2) delta = Math.Min(delta, Flow[arcs[i]]);
                for (int i = 0; i < arcs.Count; i++) Flow[arcs[i]] += i % 2 == 0 ? delta : -delta;
            }
            throw new InvalidOperationException("Cycle cancelling did not finish.");
        }

        private static int Find(int[] parent, int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }

        private static List<int> FindPath(List<(int Node, int Arc)>[] adj, int from, int to, int nodes)
        {
            var prev = new int[nodes];
            for (int i = 0; i < nodes; i++) prev[i] = -2;
            var queue = new Queue<int>();
            queue.Enqueue(from);
            prev[from] = -1;
            while (queue.Count > 0)
            {
                int x = queue.Dequeue();
                if (x == to) break;
                foreach (var e in adj[x])
                    if (prev[e.Node] == -2) { prev[e.Node] = x; queue.Enqueue(e.Node); }
            }
            var path = new List<int>();
            for (int x = to; x != -1; x = prev[x]) path.Add(x);
            path.Reverse(); // from ... to
            return path;
        }

        /// <summary>The center receiving the most of unit u's voters (lower index on ties), or -1 with no flow.</summary>
        public int Preferred(int u)
        {
            int best = -1;
            long most = 0;
            for (int s = 0; s < k; s++)
                if (Flow[u * k + s] > most) { most = Flow[u * k + s]; best = s; }
            return best;
        }

        /// <summary>A binary min-heap of (key, value) with lazy deletion, ties by value: deterministic.</summary>
        internal sealed class MinHeap
        {
            private readonly List<long> m_Keys = new List<long>();
            private readonly List<int> m_Values = new List<int>();

            public int Count => m_Keys.Count;

            public void Clear() { m_Keys.Clear(); m_Values.Clear(); }

            public void Push(long key, int value)
            {
                m_Keys.Add(key);
                m_Values.Add(value);
                int i = m_Keys.Count - 1;
                while (i > 0)
                {
                    int p = (i - 1) / 2;
                    if (!Less(i, p)) break;
                    Swap(i, p);
                    i = p;
                }
            }

            public void Pop(out long key, out int value)
            {
                key = m_Keys[0];
                value = m_Values[0];
                int last = m_Keys.Count - 1;
                m_Keys[0] = m_Keys[last];
                m_Values[0] = m_Values[last];
                m_Keys.RemoveAt(last);
                m_Values.RemoveAt(last);
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, m = i;
                    if (l < m_Keys.Count && Less(l, m)) m = l;
                    if (r < m_Keys.Count && Less(r, m)) m = r;
                    if (m == i) break;
                    Swap(i, m);
                    i = m;
                }
            }

            private bool Less(int a, int b) => m_Keys[a] < m_Keys[b] || (m_Keys[a] == m_Keys[b] && m_Values[a] < m_Values[b]);

            private void Swap(int a, int b)
            {
                long k = m_Keys[a]; m_Keys[a] = m_Keys[b]; m_Keys[b] = k;
                int v = m_Values[a]; m_Values[a] = m_Values[b]; m_Values[b] = v;
            }
        }
    }
}
