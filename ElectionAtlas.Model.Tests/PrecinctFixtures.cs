using System.Collections.Generic;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>Small hand-made road networks for the block builder and planner tests (PRECINCTS.md section 13).</summary>
    internal static class PrecinctFixtures
    {
        /// <summary>An n x m grid of nodes, <paramref name="spacing"/> metres apart, with every street between neighbours.</summary>
        public static int[,] Grid(PrecinctInputBuilder b, int n, int m, double spacing, double x0 = 0, double z0 = 0,
            System.Func<int, int, bool, RoadClass> classOf = null)
        {
            var nodes = new int[n, m];
            for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
                nodes[i, j] = b.Node(x0 + i * spacing, z0 + j * spacing);
            for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                if (i + 1 < n) b.Edge(nodes[i, j], nodes[i + 1, j], classOf?.Invoke(i, j, true) ?? RoadClass.Local);
                if (j + 1 < m) b.Edge(nodes[i, j], nodes[i, j + 1], classOf?.Invoke(i, j, false) ?? RoadClass.Local);
            }
            return nodes;
        }

        /// <summary>
        /// Homes on both sides of every edge so far: <paramref name="perSide"/> homes of <paramref name="voters"/> each,
        /// 8 m off the road, in the district containing them (or the given one).
        /// </summary>
        public static void HomesAlongEveryEdge(PrecinctInputBuilder b, PrecinctInput sofar, int perSide, int voters, System.Func<double, double, int> districtAt,
            System.Func<int, bool> skipEdge = null, int slots = 1)
        {
            for (int e = 0; e < sofar.Edges.Length; e++)
            {
                if (skipEdge != null && skipEdge(e)) continue;
                var edge = sofar.Edges[e];
                var a = sofar.Nodes[edge.Start];
                var c = sofar.Nodes[edge.End];
                double ax = a.X / 100.0, az = a.Z / 100.0, cx = c.X / 100.0, cz = c.Z / 100.0;
                double dx = cx - ax, dz = cz - az;
                double len = System.Math.Sqrt(dx * dx + dz * dz);
                if (len <= 0) continue;
                double nx = -dz / len, nz = dx / len; // left normal
                for (int k = 0; k < perSide; k++)
                {
                    double t = (k + 0.5) / perSide;
                    double px = ax + dx * t, pz = az + dz * t;
                    for (int side = 0; side < 2; side++)
                    {
                        double sgn = side == 0 ? 1 : -1;
                        double hx = px + sgn * 8 * nx, hz = pz + sgn * 8 * nz;
                        int slot = (e * 7 + k * 3 + side) % slots;
                        b.Home(e, t, hx, hz, districtAt(hx, hz), voters, slot);
                    }
                }
            }
        }

        public static PrecinctInput Snapshot(PrecinctInputBuilder b) => b.Build();

        public static int CountFaces(BlockGraph g, FaceKind kind)
        {
            int n = 0;
            for (int f = 0; f < g.FaceCount; f++) if (g.FaceKinds[f] == kind) n++;
            return n;
        }

        /// <summary>Units reachable from <paramref name="start"/> through links (within its district).</summary>
        public static HashSet<int> Reach(BlockGraph g, int start)
        {
            var seen = new HashSet<int> { start };
            var stack = new Stack<int>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                int u = stack.Pop();
                for (int i = g.AdjStart[u]; i < g.AdjStart[u + 1]; i++)
                {
                    int v = g.Links[g.AdjLinks[i]].Other(u);
                    if (seen.Add(v)) stack.Push(v);
                }
            }
            return seen;
        }
    }
}
