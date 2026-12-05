using System;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>Random spanning trees of a small graph, for splitting a region into precincts. Nodes are 0 to m - 1, and the
    /// neighbours of v are <c>nb[nbStart[v] .. nbStart[v + 1])</c>. Node 0 is always the root.</summary>
    internal static class SpanningTree
    {
        /// <summary>Wilson's algorithm: a uniform spanning tree by loop-erased random walks, rooted at position 0.</summary>
        public static void Wilson(int m, int[] nbStart, int[] nb, ref SplitMix64 rng, int[] parent)
        {
            var inTree = new bool[m];
            inTree[0] = true;
            parent[0] = -1;
            for (int i = 1; i < m; i++)
            {
                int v = i;
                while (!inTree[v])
                {
                    int deg = nbStart[v + 1] - nbStart[v];
                    if (deg == 0) throw new InvalidOperationException("A precinct region is not connected.");
                    parent[v] = nb[nbStart[v] + (int)(rng.Next() % (ulong)deg)];
                    v = parent[v];
                }
                v = i;
                while (!inTree[v]) { inTree[v] = true; v = parent[v]; }
            }
        }

        /// <summary>The nodes in an order where every parent comes before its children and every subtree is one run:
        /// the subtree under <c>order[i]</c> is <c>order[i .. end[i])</c>.</summary>
        public static void Preorder(int m, int[] parent, int[] order, int[] end)
        {
            var firstChild = new int[m];
            var sibling = new int[m];
            for (int v = 0; v < m; v++) firstChild[v] = -1;
            for (int v = m - 1; v > 0; v--) { sibling[v] = firstChild[parent[v]]; firstChild[parent[v]] = v; }
            int count = 0, cur = 0;
            var at = new int[m];
            while (true)
            {
                at[cur] = count;
                order[count++] = cur;
                if (firstChild[cur] >= 0) { cur = firstChild[cur]; continue; }
                while (true)
                {
                    end[at[cur]] = count;
                    if (cur == 0) return;
                    if (sibling[cur] >= 0) break;
                    cur = parent[cur];
                }
                cur = sibling[cur];
            }
        }
    }
}
