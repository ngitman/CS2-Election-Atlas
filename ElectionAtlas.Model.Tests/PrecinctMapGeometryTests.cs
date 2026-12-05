using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model.Precincts;
using Xunit;
using static ElectionAtlas.Model.Tests.PrecinctFixtures;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>Map triangles for precincts (PRECINCTS.md section 13, geometry).</summary>
    public class PrecinctMapGeometryTests
    {
        private static long Area2(List<int> t)
        {
            long sum = 0;
            for (int i = 0; i + 5 < t.Count; i += 6)
            {
                long cross = FixedCross(t[i], t[i + 1], t[i + 2], t[i + 3], t[i + 4], t[i + 5]);
                Assert.True(cross > 0, "every triangle comes out counter-clockwise");
                sum += cross;
            }
            return sum;
        }

        private static long FixedCross(long ax, long az, long bx, long bz, long cx, long cz) => (bx - ax) * (cz - az) - (bz - az) * (cx - ax);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SquareInEitherOrientationGivesTwoTrianglesOfItsArea(bool clockwise)
        {
            var ring = new[] { 0, 0, 1000, 0, 1000, 1000, 0, 1000 };
            if (clockwise) ring = new[] { 0, 0, 0, 1000, 1000, 1000, 1000, 0 };
            var t = new List<int>();
            Assert.True(PolygonTriangulator.Triangulate(ring, null, t));
            Assert.Equal(12, t.Count);
            Assert.Equal(2_000_000, Area2(t));
        }

        [Fact]
        public void ConcaveCombKeepsItsAreaExactly()
        {
            // An L plus a comb of notches: many reflex vertices.
            var ring = new List<int> { 0, 0 };
            for (int i = 0; i < 6; i++) { ring.AddRange(new[] { i * 200 + 100, 0, i * 200 + 100, 300, i * 200 + 200, 300, i * 200 + 200, 0 }); }
            ring.AddRange(new[] { 1300, 0, 1300, 1000, 0, 1000 });
            var arr = ring.ToArray();
            var t = new List<int>();
            Assert.True(PolygonTriangulator.Triangulate(arr, null, t));
            Assert.Equal(BlockGraph.RingArea2(arr), Area2(t));
        }

        [Fact]
        public void HolesAreBridgedAndLeftEmpty()
        {
            var outer = new[] { 0, 0, 3000, 0, 3000, 3000, 0, 3000 };
            var hole1 = new[] { 500, 500, 500, 1000, 1000, 1000, 1000, 500 };       // clockwise
            var hole2 = new[] { 2000, 2000, 2500, 2000, 2500, 2500, 2000, 2500 };   // counter-clockwise: reversed internally
            var t = new List<int>();
            Assert.True(PolygonTriangulator.Triangulate(outer, new List<int[]> { hole1, hole2 }, t));
            Assert.Equal(2L * (3000 * 3000 - 500 * 500 - 500 * 500), Area2(t));
            for (int i = 0; i + 5 < t.Count; i += 6)
            {
                double cx = (t[i] + t[i + 2] + t[i + 4]) / 3.0, cz = (t[i + 1] + t[i + 3] + t[i + 5]) / 3.0;
                Assert.False(cx > 500 && cx < 1000 && cz > 500 && cz < 1000, "no triangle inside the first hole");
                Assert.False(cx > 2000 && cx < 2500 && cz > 2000 && cz < 2500, "no triangle inside the second hole");
            }
        }

        [Fact]
        public void HolesInAColumnAreAllBridgedFromTheRightSide()
        {
            // Holes on the map's grid line up, so several bridges meet at one corner, which then exists once per side.
            // Every set of up to four of these holes must come out exactly.
            var outer = new[] { 0, 0, 2400, 0, 2400, 800, 1600, 800, 1600, 1600, 2400, 1600, 2400, 4000, 0, 4000 };
            var all = new List<int[]>();
            foreach (int x in new[] { 400, 800 })
                for (int z = 400; z <= 3200; z += 800) all.Add(new[] { x, z, x, z + 400, x + 300, z + 400, x + 300, z });
            for (int set = 1; set < 1 << all.Count; set++)
            {
                var holes = all.Where((_, i) => (set >> i & 1) != 0).ToList();
                var t = new List<int>();
                Assert.True(PolygonTriangulator.Triangulate(outer, holes, t), $"holes {set}");
                Assert.Equal(BlockGraph.RingArea2(outer) - holes.Count * 2L * 300 * 400, Area2(t));
            }
        }

        [Fact]
        public void ARingThatCrossesItselfIsReportedButStillFilled()
        {
            // Two squares joined by a corridor whose walls cross in the middle.
            var ring = new[]
            {
                0, 0, 1000, 0, 1000, 480, 1500, 520, 2000, 480, 2000, 0, 3000, 0, 3000, 1000,
                2000, 1000, 2000, 530, 1500, 500, 1000, 530, 1000, 1000, 0, 1000,
            };
            var t = new List<int>();
            Assert.False(PolygonTriangulator.Triangulate(ring, null, t));
            long area = BlockGraph.RingArea2(ring);
            Assert.InRange(Area2(t), area * 95 / 100, area * 105 / 100);
        }

        [Fact]
        public void RepeatedAndStraightThroughPointsCostNothing()
        {
            var ring = new[] { 0, 0, 500, 0, 500, 0, 1000, 0, 1000, 500, 1000, 1000, 0, 1000, 0, 1000 };
            var t = new List<int>();
            Assert.True(PolygonTriangulator.Triangulate(ring, null, t));
            Assert.Equal(2_000_000, Area2(t));
        }

        [Fact]
        public void SimplifyDropsNearlyStraightPointsAndKeepsCorners()
        {
            var ring = new[] { 0, 0, 500, 40, 1000, 0, 1000, 1000, 500, 1060, 0, 1000 };
            var simple = PolygonTriangulator.Simplify(ring, 100);
            Assert.Equal(new[] { 0, 0, 1000, 0, 1000, 1000, 0, 1000 }, simple);
            Assert.Same(ring, PolygonTriangulator.Simplify(ring, 10)); // nothing within 10 cm: unchanged
        }

        /// <summary>Two districts side by side, each reaching well past the road grid (open land on three sides).</summary>
        private static (BlockGraph Graph, PrecinctPlan Plan, long[] DistrictArea2) TwoDistrictsWithOpenLand()
        {
            var b = new PrecinctInputBuilder();
            int west = b.District("West", (-300, -250), (450, -250), (450, 950), (-300, 950));
            int east = b.District("East", (450, -250), (1200, -250), (1150, 700), (1250, 950), (450, 950));
            Grid(b, 9, 8, 100, 0, 0, (i, j, horizontal) => (horizontal ? j : i) == 4 ? RoadClass.Arterial : RoadClass.Local);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 3, 14, (x, z) => x < 450 ? west : east);
            var input = b.Build();
            var graph = BlockGraph.Build(input, BlockSettings.ForCap(2000));
            var plan = PrecinctPlanner.Plan(graph, new PlanSettings(), 3);
            var areas = input.Districts.Select(d =>
            {
                var ring = new int[d.RingPointCount * 2];
                for (int i = 0; i < d.RingPointCount; i++) { ring[2 * i] = input.RingPoints[d.FirstRingPoint + i].X; ring[2 * i + 1] = input.RingPoints[d.FirstRingPoint + i].Z; }
                return Math.Abs(BlockGraph.RingArea2(ring));
            }).ToArray();
            return (graph, plan, areas);
        }

        [Fact]
        public void PrecinctShapesTileEachWholeDistrictInOnePieceEach()
        {
            var (graph, plan, districtArea2) = TwoDistrictsWithOpenLand();
            Assert.True(plan.Precincts.Length >= 4);
            var shapes = PrecinctShapes.Build(graph, plan);
            Assert.Equal(0, shapes.BrokenRings);

            for (int d = 0; d < districtArea2.Length; d++)
            {
                long covered = 0;
                for (int q = 0; q < plan.Precincts.Length; q++)
                {
                    if (plan.Precincts[q].District != d) continue;
                    var outers = shapes.Rings[q].Where(r => BlockGraph.RingArea2(r) > 0).ToList();
                    Assert.True(outers.Count == 1, $"precinct {q} has {outers.Count} pieces");
                    covered += shapes.Rings[q].Sum(r => BlockGraph.RingArea2(r));
                }
                // The precincts together cover the district, open land included, to its own outline.
                Assert.True(Math.Abs(covered - districtArea2[d]) <= districtArea2[d] / 200, $"district {d}: {covered} of {districtArea2[d]}");
            }
        }

        [Fact]
        public void AStrayPieceJoinsThePrecinctAroundItAndTakesItsHomesAlong()
        {
            // A plan can give a precinct a piece far from the rest (a part of the district its streets don't reach). Hand a
            // block deep inside one precinct to another: the map still draws each precinct in one piece, and the block's
            // homes go to the precinct whose land now holds them, so they vote where they're drawn.
            var (graph, plan, _) = TwoDistrictsWithOpenLand();
            int stray = -1, to = -1;
            for (int u = 0; u < graph.Units.Length && stray < 0; u++)
            {
                int q = plan.UnitPrecinct[u];
                if (q < 0 || graph.Units[u].Kind != UnitKind.Block || graph.Units[u].Voters == 0) continue;
                bool inside = true; // every neighbour in its own precinct
                for (int k = graph.AdjStart[u]; k < graph.AdjStart[u + 1]; k++) inside &= plan.UnitPrecinct[graph.Links[graph.AdjLinks[k]].Other(u)] == q;
                if (!inside) continue;
                int far = Enumerable.Range(0, plan.Precincts.Length).FirstOrDefault(p => p != q && plan.Precincts[p].District == plan.Precincts[q].District &&
                    !Enumerable.Range(0, graph.Units.Length).Any(v => plan.UnitPrecinct[v] == p && Enumerable.Range(graph.AdjStart[v], graph.AdjStart[v + 1] - graph.AdjStart[v])
                        .Any(k => plan.UnitPrecinct[graph.Links[graph.AdjLinks[k]].Other(v)] == q)), -1);
                if (far < 0) continue;
                (stray, to) = (u, far);
            }
            Assert.True(stray >= 0, "no block deep inside a precinct with a precinct elsewhere in its district");
            plan.MoveUnits(graph, new[] { new UnitMove { Unit = stray, To = to } });
            plan.Precincts[to].HasExclave = true;

            var shapes = PrecinctShapes.Build(graph, plan);
            plan.MoveUnits(graph, shapes.UnitMoves);
            for (int q = 0; q < plan.Precincts.Length; q++)
                Assert.Single(shapes.Rings[q], r => BlockGraph.RingArea2(r) > 0);
            var back = Assert.Single(shapes.UnitMoves, m => m.Unit == stray);
            Assert.NotEqual(to, back.To);
            for (int h = 0; h < graph.Input.Homes.Length; h++)
                if (graph.HomeUnit[h] == stray) Assert.Equal(back.To, shapes.PrecinctAt(graph.Input.Homes[h].X, graph.Input.Homes[h].Z));
            for (int q = 0; q < plan.Precincts.Length; q++)
            {
                var units = Enumerable.Range(0, graph.Units.Length).Where(u => plan.UnitPrecinct[u] == q).ToList();
                Assert.Equal(plan.Precincts[q].Units, units.Count);
                Assert.Equal(plan.Precincts[q].Voters, units.Sum(u => graph.Units[u].Voters));
            }
        }

        [Fact]
        public void AClickFindsThePrecinctOfTheHomeUnderIt()
        {
            var (graph, plan, _) = TwoDistrictsWithOpenLand();
            // Borders are simplified to within 6 m and homes stand 8 m off the street, so a home right at a border can fall
            // on the neighbour's side (the game looks homes up through the plan instead). Nearly all match, and every
            // home is inside some precinct of its own district.
            var shapes = PrecinctShapes.Build(graph, plan);
            int homes = 0, same = 0;
            for (int h = 0; h < graph.Input.Homes.Length; h++)
            {
                var home = graph.Input.Homes[h];
                int expected = plan.UnitPrecinct[graph.HomeUnit[h]];
                int found = shapes.PrecinctAt(home.X, home.Z);
                Assert.True(found >= 0, $"home {h} is in no precinct");
                Assert.Equal(plan.Precincts[expected].District, plan.Precincts[found].District);
                homes++;
                if (found == expected) same++;
            }
            Assert.True(same >= homes * 95 / 100, $"{same} of {homes} homes in their own precinct's shape");
            Assert.Equal(-1, shapes.PrecinctAt(-100_000, -100_000)); // outside every district
            Assert.True(shapes.PrecinctAt(-25_000, 90_000) >= 0);   // open land inside the west district, away from roads
        }

        [Fact]
        public void ABlockInOnePrecinctIsThatPrecinctsFromStreetToStreet()
        {
            var (graph, plan, _) = TwoDistrictsWithOpenLand();
            var shapes = PrecinctShapes.Build(graph, plan);
            int blocks = 0;
            for (int f = 0; f < graph.FaceCount; f++)
            {
                if (graph.FaceIsRing[f]) continue;
                var owners = new HashSet<int>();
                for (int i = graph.FaceFirst[f]; i < graph.FaceFirst[f + 1]; i++)
                    owners.Add(graph.UnitOf[graph.FaceHalfEdges[i]] is int u && u >= 0 ? plan.UnitPrecinct[u] : -1);
                if (owners.Count != 1 || owners.Contains(-1)) continue;
                blocks++;
                // 10 m inside each street side and in the middle of the 100 m block.
                var ring = graph.Rings(f).Single();
                int n = ring.Length / 2;
                long cx = 0, cz = 0;
                for (int i = 0; i < n; i++) { cx += ring[2 * i]; cz += ring[2 * i + 1]; }
                cx /= n; cz /= n;
                Assert.Equal(owners.Single(), shapes.PrecinctAt(cx, cz));
                for (int i = 0; i < n; i++)
                {
                    long x = (ring[2 * i] + ring[2 * ((i + 1) % n)]) / 2, z = (ring[2 * i + 1] + ring[2 * ((i + 1) % n) + 1]) / 2;
                    Assert.Equal(owners.Single(), shapes.PrecinctAt(x + (cx - x) / 5, z + (cz - z) / 5));
                }
            }
            Assert.True(blocks > 30, $"{blocks} blocks");
        }

        [Fact]
        public void BordersBetweenWholeBlocksRunOnTheStreets()
        {
            var (graph, plan, _) = TwoDistrictsWithOpenLand();
            var shapes = PrecinctShapes.Build(graph, plan);
            // The streets are the lines x and z = 0, 100, ... 800 m. Inside the road grid, away from the district line at
            // x = 450, every corner of every precinct lies exactly on one of them.
            int corners = 0;
            for (int q = 0; q < plan.Precincts.Length; q++)
                foreach (var ring in shapes.Rings[q])
                    for (int i = 0; i < ring.Length; i += 2)
                    {
                        int x = ring[i], z = ring[i + 1];
                        if (x < 1_000 || x > 79_000 || z < 1_000 || z > 69_000 || Math.Abs(x - 45_000) < 1_000) continue;
                        corners++;
                        Assert.True(x % 10_000 == 0 || z % 10_000 == 0, $"precinct {q} has a corner at {x}, {z}");
                    }
            Assert.True(corners > 0);
        }

        [Fact]
        public void TrianglesCoverTheShapesAndOutlineOnlyPrecinctBorders()
        {
            var (graph, plan, _) = TwoDistrictsWithOpenLand();
            var map = PrecinctMapGeometry.Build(graph, plan);
            var again = PrecinctMapGeometry.Build(graph, plan);
            Assert.Equal(map.Triangles, again.Triangles);

            Assert.Equal(0, map.FailedPolygons);
            Assert.True(Math.Abs(map.TriangleArea2 - map.RingArea2) <= map.RingArea2 / 1000, $"{map.TriangleArea2} vs {map.RingArea2}");
            Assert.All(map.Triangles, t => Assert.True(t.Precinct >= 0 && t.Precinct < plan.Precincts.Length));
            Assert.All(map.Triangles, t => Assert.True(PrecinctMapGeometry.Area2(t) > 0));

            // Every corner's neighbours are along its precinct's own outline, so the shader draws no inner edges.
            var edges = new HashSet<(int, int, int, int)>();
            for (int q = 0; q < plan.Precincts.Length; q++)
                foreach (var ring in map.Shapes.Rings[q])
                {
                    int n = ring.Length / 2;
                    for (int i = 0; i < n; i++)
                    {
                        int k = (i + 1) % n;
                        edges.Add((ring[2 * i], ring[2 * i + 1], ring[2 * k], ring[2 * k + 1]));
                    }
                }
            foreach (var t in map.Triangles)
            {
                Assert.Contains((t.APrevX, t.APrevZ, t.AX, t.AZ), edges);
                Assert.Contains((t.AX, t.AZ, t.ANextX, t.ANextZ), edges);
                Assert.Contains((t.CX, t.CZ, t.CNextX, t.CNextZ), edges);
            }
        }
    }
}
