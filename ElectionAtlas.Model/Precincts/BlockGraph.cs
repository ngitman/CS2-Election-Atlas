using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// City blocks from the road graph (PRECINCTS.md section 3): a pure, deterministic function of a
    /// <see cref="PrecinctInput"/>. Surface roads and ground-level rail become a half-edge structure (DCEL); its faces are
    /// blocks and each network's outer cycle; faces split by district and cut into chunks become units; units are linked
    /// across streets, between consecutive chunks, over bridges and into containing blocks, with a cut weight (how
    /// undesirable a precinct line along the link is) and a step-cost factor (polling place catchments).
    ///
    /// Half-edge h belongs to sub-edge h / 2; even h runs start to end, odd h end to start, and twin(h) = h ^ 1. Every
    /// face lies on the left of its half-edges, so a home on the left of edge e (side 0) sits on half-edge 2e's face.
    /// </summary>
    public sealed partial class BlockGraph
    {
        public BlockSettings Settings { get; private set; }
        public PrecinctInput Input { get; private set; }

        // Nodes: the input's, then virtual nodes inserted at crossings. Positions in cm.
        public int NodeCount { get; private set; }
        public int[] NodeX, NodeZ;

        // Sub-edges: surface edges after crossing splits and contraction.
        public int SubEdgeCount { get; private set; }
        public int[] SubStart, SubEnd, SubSource, SubLength, SubFirstPoint, SubPointCount;
        public RoadClass[] SubClass;
        public ushort[] SubT0, SubT1;

        // Polyline points of the sub-edges.
        public int[] PX, PZ;
        public ushort[] PT;

        // Half-edges (2 per sub-edge).
        public int[] Next, FaceOf, UnitOf, DistrictOf;

        // Faces, with their half-edges in cycle order: [FaceFirst[f], FaceFirst[f + 1]) of FaceHalfEdges.
        public int FaceCount { get; private set; }
        public FaceKind[] FaceKinds;
        public long[] FaceArea2; // twice the signed area, cm²
        public int[] FaceNetwork, FaceFirst, FaceHalfEdges;

        /// <summary>The face uses street-side pieces: an outer cycle, an outline, a sliver or an extra clockwise face.</summary>
        public bool[] FaceIsRing;

        // Networks (connected pieces of the surface graph).
        public int NetworkCount { get; private set; }
        public bool[] NetworkConsistent, NetworkLoopFree;

        /// <summary>The smallest block of another network that contains the network, or -1.</summary>
        public int[] NetworkContainer;

        public BlockUnit[] Units;
        public int[] UnitHalfEdges;
        public SlotCount[] UnitSlots;
        public BlockLink[] Links;

        /// <summary>Links of unit u: [AdjStart[u], AdjStart[u + 1]) of AdjLinks (link indices).</summary>
        public int[] AdjStart, AdjLinks;

        /// <summary>Per input home: its half-edge and unit (-1 when it couldn't be placed).</summary>
        public int[] HomeHalfEdge, HomeUnit;

        /// <summary>Per input polling candidate: its half-edge and unit (-1 when it couldn't be placed).</summary>
        public int[] CandidateHalfEdge, CandidateUnit;

        public BlockGraphStats Stats { get; private set; }
        public List<string> Log { get; private set; }

        public int Origin(int h) => (h & 1) == 0 ? SubStart[h >> 1] : SubEnd[h >> 1];
        public int Dest(int h) => (h & 1) == 0 ? SubEnd[h >> 1] : SubStart[h >> 1];

        public static BlockGraph Build(PrecinctInput input, BlockSettings settings = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var g = new BlockGraph
            {
                Input = input,
                Settings = settings ?? new BlockSettings(),
                Stats = new BlockGraphStats(),
                Log = new List<string>(),
            };
            new Builder(g).Run();
            return g;
        }

        /// <summary>The points of half-edge h in its direction, interleaved x, z.</summary>
        public void HalfEdgePoints(int h, List<int> xz)
        {
            int s = h >> 1, first = SubFirstPoint[s], n = SubPointCount[s];
            if ((h & 1) == 0) for (int i = 0; i < n; i++) { xz.Add(PX[first + i]); xz.Add(PZ[first + i]); }
            else for (int i = n - 1; i >= 0; i--) { xz.Add(PX[first + i]); xz.Add(PZ[first + i]); }
        }

        /// <summary>The midpoint of half-edge h's polyline by length, and the direction of the segment there.</summary>
        public void HalfEdgeMidpoint(int h, out long x, out long z, out long dx, out long dz)
        {
            int s = h >> 1, first = SubFirstPoint[s], n = SubPointCount[s];
            long total = 0;
            for (int i = 1; i < n; i++) total += FixedGeometry.Distance(PX[first + i - 1], PZ[first + i - 1], PX[first + i], PZ[first + i]);
            long half = total / 2, run = 0;
            x = PX[first]; z = PZ[first]; dx = 1; dz = 0;
            for (int i = 1; i < n; i++)
            {
                long ax = PX[first + i - 1], az = PZ[first + i - 1], bx = PX[first + i], bz = PZ[first + i];
                long len = FixedGeometry.Distance(ax, az, bx, bz);
                if (len == 0) continue;
                dx = bx - ax; dz = bz - az;
                if (run + len >= half || i == n - 1)
                {
                    long into = Math.Min(len, Math.Max(0, half - run));
                    x = ax + (bx - ax) * into / len;
                    z = az + (bz - az) * into / len;
                    break;
                }
                run += len;
            }
            if ((h & 1) == 1) { dx = -dx; dz = -dz; }
        }

        /// <summary>
        /// The rings of a block for drawing: bridges (edges with the block on both sides, such as dead ends) removed and
        /// the cycles rebuilt, so one block can give an outer ring plus holes. Counter-clockwise rings are outer, clockwise
        /// ones holes. Interleaved x, z, without repeating the first point.
        /// </summary>
        public List<int[]> Rings(int face)
        {
            var rings = new List<int[]>();
            var inFace = new HashSet<int>();
            for (int i = FaceFirst[face]; i < FaceFirst[face + 1]; i++) inFace.Add(FaceHalfEdges[i]);
            var seen = new HashSet<int>();
            var xz = new List<int>();
            for (int i = FaceFirst[face]; i < FaceFirst[face + 1]; i++)
            {
                int start = FaceHalfEdges[i];
                if (IsBridgeOf(start, face) || seen.Contains(start)) continue;
                xz.Clear();
                int h = start, guard = 0;
                do
                {
                    seen.Add(h);
                    HalfEdgePoints(h, xz);
                    xz.RemoveRange(xz.Count - 2, 2); // the next half-edge starts there
                    h = NextSkippingBridges(h, face);
                    if (++guard > FaceHalfEdges.Length) throw new InvalidOperationException("Ring trace did not close.");
                } while (h != start);
                if (xz.Count >= 6) rings.Add(xz.ToArray());
            }
            return rings;
        }

        private bool IsBridgeOf(int h, int face) => FaceOf[h] == face && FaceOf[h ^ 1] == face;

        /// <summary>The half-edge after h in its face once the face's bridges are removed: the next one clockwise at h's
        /// end node that isn't a bridge of the face.</summary>
        private int NextSkippingBridges(int h, int face)
        {
            int g = Next[h];
            int guard = 0;
            while (IsBridgeOf(g, face))
            {
                // Skip the whole bridge: rotate clockwise at the node past it.
                g = Next[g ^ 1];
                if (++guard > FaceHalfEdges.Length) throw new InvalidOperationException("Bridge skip did not end.");
            }
            return g;
        }

        /// <summary>Twice the signed area of a ring (interleaved x, z).</summary>
        public static long RingArea2(int[] xz)
        {
            int n = xz.Length / 2;
            if (n < 3) return 0;
            long rx = xz[0], rz = xz[1], sum = 0;
            for (int i = 0; i < n; i++)
            {
                int j = i + 1 == n ? 0 : i + 1;
                sum += (xz[2 * i] - rx) * (xz[2 * j + 1] - rz) - (xz[2 * j] - rx) * (xz[2 * i + 1] - rz);
            }
            return sum;
        }

        /// <summary>The nearest street side to a point: a half-edge whose left side holds the point, or -1 when no road is
        /// within <paramref name="maxCm"/>. The lookup homes without a usable road and saved representative points use.</summary>
        public int NearestHalfEdge(long x, long z, long maxCm = 100_000)
        {
            if (m_SegCells == null) BuildSegmentGrid();
            long cx = FloorDiv(x, kCell), cz = FloorDiv(z, kCell);
            int rings = (int)Math.Min(64, maxCm / kCell + 1);
            double best = double.MaxValue;
            int bestSeg = -1;
            double bestAlong = 0;
            for (int r = 0; r <= rings; r++)
            {
                for (long gx = cx - r; gx <= cx + r; gx++)
                for (long gz = cz - r; gz <= cz + r; gz++)
                {
                    if (Math.Max(Math.Abs(gx - cx), Math.Abs(gz - cz)) != r) continue;
                    if (!m_SegCells.TryGetValue(CellKey(gx, gz), out var list)) continue;
                    foreach (int seg in list)
                    {
                        int p = m_SegPoint[seg];
                        double d = FixedGeometry.SegmentDistanceSquared(x, z, PX[p], PZ[p], PX[p + 1], PZ[p + 1], out double along);
                        if (d < best || (d == best && seg < bestSeg)) { best = d; bestSeg = seg; bestAlong = along; }
                    }
                }
                double reach = (double)r * kCell;
                if (bestSeg >= 0 && best <= reach * reach) break;
            }
            if (bestSeg < 0 || best > (double)maxCm * maxCm) return -1;
            return HalfEdgeAtSegment(m_SegSub[bestSeg], m_SegPoint[bestSeg], bestAlong, x, z);
        }

        /// <summary>The nearest street side on one original road, including its surviving split edges.</summary>
        public int NearestHalfEdgeOnRoad(int road, long x, long z)
        {
            if ((uint)road >= (uint)m_SourceCount.Length || m_SourceCount[road] == 0) return -1;
            int first = m_SourceFirst[road];
            int bestSub = -1, bestPoint = -1;
            double best = double.MaxValue, bestAlong = 0;
            for (int sub = first; sub < first + m_SourceCount[road]; sub++)
            {
                int end = SubFirstPoint[sub] + SubPointCount[sub] - 1;
                for (int point = SubFirstPoint[sub]; point < end; point++)
                {
                    double distance = FixedGeometry.SegmentDistanceSquared(x, z, PX[point], PZ[point], PX[point + 1], PZ[point + 1], out double along);
                    if (distance >= best) continue;
                    best = distance;
                    bestSub = sub;
                    bestPoint = point;
                    bestAlong = along;
                }
            }
            return bestSub < 0 ? -1 : HalfEdgeAtSegment(bestSub, bestPoint, bestAlong, x, z);
        }

        private int HalfEdgeAtSegment(int sub, int sp, double along, long x, long z)
        {
            long tx = PX[sp + 1] - PX[sp], tz = PZ[sp + 1] - PZ[sp];
            long px = PX[sp] + (long)Math.Round(along * tx), pz = PZ[sp] + (long)Math.Round(along * tz);
            int side = StreetSide.Of(tx, tz, x - px, z - pz);
            return 2 * sub + side;
        }

        private const long kCell = 6_400;
        private int[] m_SourceFirst, m_SourceCount;
        private Dictionary<long, List<int>> m_SegCells;
        private int[] m_SegSub, m_SegPoint;

        private void BuildSegmentGrid()
        {
            var cells = new Dictionary<long, List<int>>();
            var segSub = new List<int>();
            var segPoint = new List<int>();
            for (int s = 0; s < SubEdgeCount; s++)
            {
                int first = SubFirstPoint[s];
                for (int i = 0; i + 1 < SubPointCount[s]; i++)
                {
                    int seg = segSub.Count;
                    segSub.Add(s);
                    segPoint.Add(first + i);
                    int a = first + i, b = a + 1;
                    long x0 = FloorDiv(Math.Min(PX[a], PX[b]), kCell), x1 = FloorDiv(Math.Max(PX[a], PX[b]), kCell);
                    long z0 = FloorDiv(Math.Min(PZ[a], PZ[b]), kCell), z1 = FloorDiv(Math.Max(PZ[a], PZ[b]), kCell);
                    for (long gx = x0; gx <= x1; gx++)
                    for (long gz = z0; gz <= z1; gz++)
                    {
                        long key = CellKey(gx, gz);
                        if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<int>();
                        list.Add(seg);
                    }
                }
            }
            m_SegSub = segSub.ToArray();
            m_SegPoint = segPoint.ToArray();
            m_SegCells = cells;
        }

        internal static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);
        internal static long CellKey(long gx, long gz) => ((gx + (1L << 30)) << 32) | (uint)(gz + (1L << 30));

        /// <summary>Union-find over indices; the representative of a set is its smallest member, so results never depend
        /// on the order of unions.</summary>
        internal sealed class MinUnionFind
        {
            private readonly int[] m_Parent;

            public MinUnionFind(int n)
            {
                m_Parent = new int[n];
                for (int i = 0; i < n; i++) m_Parent[i] = i;
            }

            public int Find(int x)
            {
                while (m_Parent[x] != x)
                {
                    m_Parent[x] = m_Parent[m_Parent[x]];
                    x = m_Parent[x];
                }
                return x;
            }

            public void Union(int a, int b)
            {
                a = Find(a); b = Find(b);
                if (a == b) return;
                if (a < b) m_Parent[b] = a; else m_Parent[a] = b;
            }
        }
    }
}
