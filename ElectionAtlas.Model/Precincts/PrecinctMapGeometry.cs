using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// One triangle of a precinct's shape, counter-clockwise, in centimetres on the ground plane. Each corner also names
    /// its neighbours along the precinct's outline (previous and next), as the game's district triangles do: the area
    /// shader draws a border only along a corner's own outline edges, so a precinct gets one outline, not one per triangle.
    /// </summary>
    public struct MapTriangle
    {
        public int AX, AZ, BX, BZ, CX, CZ;
        public int APrevX, APrevZ, ANextX, ANextZ;
        public int BPrevX, BPrevZ, BNextX, BNextZ;
        public int CPrevX, CPrevZ, CNextX, CNextZ;
        public int Precinct;
    }

    /// <summary>
    /// The precinct map's triangles (PRECINCTS.md section 9), shared by the game's overlay and the Lab: each precinct's
    /// shape from <see cref="PrecinctShapes"/> (one piece tiling its district, along the district's own outline), cut into
    /// triangles by ear clipping without extra points, so every corner lies on the precinct's outline.
    /// </summary>
    public sealed class PrecinctMapGeometry
    {
        public readonly List<MapTriangle> Triangles = new List<MapTriangle>();
        public readonly PrecinctShapes Shapes;
        public int Polygons, FailedPolygons;

        /// <summary>Twice the area the precinct shapes cover and the area their triangles do, for checks.</summary>
        public long RingArea2, TriangleArea2;

        private PrecinctMapGeometry(PrecinctShapes shapes) => Shapes = shapes;

        public static PrecinctMapGeometry Build(BlockGraph graph, PrecinctPlan plan, PrecinctMapAreas areas = null, PrecinctShapes shapes = null)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            return Triangulate(shapes ?? PrecinctShapes.Build(graph, plan, areas));
        }

        public static PrecinctMapGeometry FromReturns(IReadOnlyList<PrecinctSnapshot> precincts) =>
            Triangulate(PrecinctShapes.FromReturns(precincts));

        private static PrecinctMapGeometry Triangulate(PrecinctShapes shapes)
        {
            var map = new PrecinctMapGeometry(shapes);
            var xz = new List<int>();
            for (int q = 0; q < shapes.Rings.Length; q++)
            {
                var outers = new List<int[]>();
                var holes = new List<int[]>();
                foreach (var ring in shapes.Rings[q])
                {
                    long area = BlockGraph.RingArea2(ring);
                    if (area > 0) outers.Add(ring); else if (area < 0) holes.Add(ring);
                }
                foreach (var outer in outers)
                {
                    var mine = new List<int[]>();
                    foreach (var hole in holes) if (Contains(outer, hole[0], hole[1])) mine.Add(hole);
                    long expected = BlockGraph.RingArea2(outer);
                    foreach (var hole in mine) expected += BlockGraph.RingArea2(hole);
                    map.RingArea2 += expected;

                    // Each corner's neighbours along its own ring (the first ring that has the point wins).
                    var neighbours = new Dictionary<long, (int PX, int PZ, int NX, int NZ)>();
                    AddNeighbours(outer, neighbours);
                    foreach (var hole in mine) AddNeighbours(hole, neighbours);

                    xz.Clear();
                    if (!PolygonTriangulator.Triangulate(outer, mine, xz)) map.FailedPolygons++;
                    for (int i = 0; i + 5 < xz.Count; i += 6)
                    {
                        var t = new MapTriangle { AX = xz[i], AZ = xz[i + 1], BX = xz[i + 2], BZ = xz[i + 3], CX = xz[i + 4], CZ = xz[i + 5], Precinct = q };
                        var a = Neighbours(neighbours, t.AX, t.AZ, t.CX, t.CZ, t.BX, t.BZ);
                        var b = Neighbours(neighbours, t.BX, t.BZ, t.AX, t.AZ, t.CX, t.CZ);
                        var c = Neighbours(neighbours, t.CX, t.CZ, t.BX, t.BZ, t.AX, t.AZ);
                        t.APrevX = a.PX; t.APrevZ = a.PZ; t.ANextX = a.NX; t.ANextZ = a.NZ;
                        t.BPrevX = b.PX; t.BPrevZ = b.PZ; t.BNextX = b.NX; t.BNextZ = b.NZ;
                        t.CPrevX = c.PX; t.CPrevZ = c.PZ; t.CNextX = c.NX; t.CNextZ = c.NZ;
                        map.TriangleArea2 += Area2(t);
                        map.Triangles.Add(t);
                    }
                    map.Polygons++;
                }
            }
            return map;
        }

        private static void AddNeighbours(int[] ring, Dictionary<long, (int, int, int, int)> neighbours)
        {
            int n = ring.Length / 2;
            for (int i = 0; i < n; i++)
            {
                int p = (i + n - 1) % n, k = (i + 1) % n;
                long key = ((long)ring[2 * i] << 32) | (uint)ring[2 * i + 1];
                if (!neighbours.ContainsKey(key)) neighbours[key] = (ring[2 * p], ring[2 * p + 1], ring[2 * k], ring[2 * k + 1]);
            }
        }

        /// <summary>A corner's outline neighbours; a corner the rings don't know (none should be) uses the triangle's own.</summary>
        private static (int PX, int PZ, int NX, int NZ) Neighbours(Dictionary<long, (int, int, int, int)> neighbours, int x, int z, int px, int pz, int nx, int nz)
        {
            return neighbours.TryGetValue(((long)x << 32) | (uint)z, out var found) ? found : (px, pz, nx, nz);
        }

        public static long Area2(MapTriangle t) => FixedGeometry.Cross(t.BX - t.AX, t.BZ - t.AZ, t.CX - t.AX, t.CZ - t.AZ);

        private static bool Contains(int[] ring, long x, long z)
        {
            int n = ring.Length / 2;
            var xs = new int[n];
            var zs = new int[n];
            for (int i = 0; i < n; i++) { xs[i] = ring[2 * i]; zs[i] = ring[2 * i + 1]; }
            return FixedGeometry.InPolygon(x, z, xs, zs, 0, n);
        }
    }
}
