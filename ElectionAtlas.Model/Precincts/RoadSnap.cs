using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>Finds the road a precinct border runs along: the nearest road corner or centreline point within a short
    /// distance. Every segment is listed in each square it could reach from, so a lookup reads one square.</summary>
    internal sealed class RoadSnap
    {
        private const int kSquareCm = 6_400;

        private readonly Dictionary<long, List<int>> m_Squares = new Dictionary<long, List<int>>(); // -> segments
        private readonly List<int> m_Segments = new List<int>(); // index of each segment's first polyline point
        private readonly List<bool> m_StartsRoad = new List<bool>(), m_EndsRoad = new List<bool>();
        private readonly BlockGraph g;
        private readonly int m_Reach;

        public RoadSnap(BlockGraph graph, int reachCm)
        {
            g = graph;
            m_Reach = reachCm;
            for (int s = 0; s < g.SubEdgeCount; s++)
            {
                int first = g.SubFirstPoint[s], last = first + g.SubPointCount[s] - 1;
                for (int p = first; p < last; p++)
                {
                    int id = m_Segments.Count;
                    m_Segments.Add(p);
                    m_StartsRoad.Add(p == first);
                    m_EndsRoad.Add(p + 1 == last);
                    long x0 = Square(Math.Min(g.PX[p], g.PX[p + 1]) - reachCm), x1 = Square(Math.Max(g.PX[p], g.PX[p + 1]) + reachCm);
                    long z0 = Square(Math.Min(g.PZ[p], g.PZ[p + 1]) - reachCm), z1 = Square(Math.Max(g.PZ[p], g.PZ[p + 1]) + reachCm);
                    for (long z = z0; z <= z1; z++)
                        for (long x = x0; x <= x1; x++)
                        {
                            long key = (x << 32) | (uint)(int)z;
                            if (!m_Squares.TryGetValue(key, out var list)) m_Squares[key] = list = new List<int>();
                            list.Add(id);
                        }
                }
            }
        }

        private static long Square(long cm) => (long)Math.Floor(cm / (double)kSquareCm);

        /// <summary>Moves (x, z) onto the road within reach: onto a road's end (a crossing, usually) when one is within
        /// reach, else onto the nearest centreline. False when no road is near.</summary>
        public bool Find(ref long x, ref long z)
        {
            if (!m_Squares.TryGetValue((Square(x) << 32) | (uint)(int)Square(z), out var list)) return false;
            double reach2 = (double)m_Reach * m_Reach, bestEnd = reach2, bestLine = reach2;
            long endX = 0, endZ = 0, lineX = 0, lineZ = 0;
            bool end = false, line = false;
            foreach (int id in list)
            {
                int p = m_Segments[id];
                long ax = g.PX[p], az = g.PZ[p], bx = g.PX[p + 1], bz = g.PZ[p + 1];
                double d = FixedGeometry.SegmentDistanceSquared(x, z, ax, az, bx, bz, out double along);
                if (d > reach2) continue;
                if (d < bestLine || !line)
                {
                    line = true;
                    bestLine = d;
                    lineX = ax + (long)Math.Round(along * (bx - ax));
                    lineZ = az + (long)Math.Round(along * (bz - az));
                }
                if (m_StartsRoad[id]) TryEnd(ax, az, x, z, reach2, ref end, ref bestEnd, ref endX, ref endZ);
                if (m_EndsRoad[id]) TryEnd(bx, bz, x, z, reach2, ref end, ref bestEnd, ref endX, ref endZ);
            }
            if (!line) return false;
            x = end ? endX : lineX;
            z = end ? endZ : lineZ;
            return true;
        }

        private static void TryEnd(long px, long pz, long x, long z, double reach2, ref bool found, ref double best, ref long bx, ref long bz)
        {
            double d = (double)(px - x) * (px - x) + (double)(pz - z) * (pz - z);
            if (d > reach2 || (found && d >= best)) return;
            found = true;
            best = d;
            bx = px;
            bz = pz;
        }
    }
}
