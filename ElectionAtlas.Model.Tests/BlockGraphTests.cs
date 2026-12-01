using System;
using System.IO;
using System.Linq;
using ElectionAtlas.Model.Precincts;
using Xunit;
using static ElectionAtlas.Model.Tests.PrecinctFixtures;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>The block builder (PRECINCTS.md sections 3 and 13).</summary>
    public class BlockGraphTests
    {
        [Theory]
        [InlineData(2, 2)]
        [InlineData(3, 4)]
        [InlineData(6, 5)]
        public void GridGivesOneBlockPerCellAndOneOuterCycle(int n, int m)
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 1000, 1000);
            Grid(b, n, m, 100);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal((n - 1) * (m - 1), CountFaces(g, FaceKind.Block));
            Assert.Equal(1, CountFaces(g, FaceKind.Outer));
            Assert.Equal(1, g.NetworkCount);
            Assert.True(g.NetworkConsistent[0]);
            for (int f = 0; f < g.FaceCount; f++)
                if (g.FaceKinds[f] == FaceKind.Block) Assert.Equal(2L * 100 * 100 * 100 * 100, g.FaceArea2[f]);
        }

        [Fact]
        public void GridBlocksAreLinkedAcrossStreetsButNotAtCorners()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 1000, 1000);
            Grid(b, 4, 4, 100);
            var g = BlockGraph.Build(b.Build());

            int Unit(double x, double z) => g.Units.Select((u, i) => (u, i)).Single(p => p.u.Kind == UnitKind.Block
                && Math.Abs(p.u.CentroidX - x * 100) < 1000 && Math.Abs(p.u.CentroidZ - z * 100) < 1000).i;
            int centre = Unit(150, 150), east = Unit(250, 150), diagonal = Unit(250, 250);
            bool Linked(int a, int c) => g.Links.Any(l => (l.A == a && l.B == c) || (l.A == c && l.B == a));
            Assert.True(Linked(centre, east));
            Assert.False(Linked(centre, diagonal));
        }

        [Fact]
        public void TJunctionAndDeadEndStayInTheBlockForLookupsButLeaveItsRings()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200), t = b.Node(100, 200), end = b.Node(100, 120);
            b.Edge(a, c); b.Edge(c, e); b.Edge(e, t); b.Edge(t, f); b.Edge(f, a);
            int dead = b.Edge(t, end);
            b.Home(dead, 0.5, 92, 160, d, 10); // west side of the dead end
            b.Home(dead, 0.5, 108, 160, d, 10); // east side
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, CountFaces(g, FaceKind.Block));
            int block = Enumerable.Range(0, g.FaceCount).Single(x => g.FaceKinds[x] == FaceKind.Block);
            Assert.All(new[] { 0, 1 }, h => Assert.Equal(block, g.FaceOf[g.HomeHalfEdge[h]]));
            Assert.Equal(g.HomeUnit[0], g.HomeUnit[1]);

            var rings = g.Rings(block);
            Assert.Single(rings);
            Assert.True(BlockGraph.RingArea2(rings[0]) > 0);
            for (int i = 0; i < rings[0].Length; i += 2)
                Assert.False(rings[0][i] == 10_000 && rings[0][i + 1] == 12_000, "the dead end's tip must not be on the block's ring");
            Assert.Equal(5, rings[0].Length / 2); // four corners plus the T
        }

        [Fact]
        public void ZoneFrontageUsesItsOwnRoadEvenBesideAHighway()
        {
            var b = new PrecinctInputBuilder();
            int lane = b.Edge(b.Node(0, 0), b.Node(100, 0));
            int highway = b.Edge(b.Node(0, 40), b.Node(100, 40), RoadClass.Highway);
            var graph = BlockGraph.Build(b.Build());
            int closest = graph.NearestHalfEdge(5_000, 3_100);
            int frontage = graph.NearestHalfEdgeOnRoad(lane, 5_000, 3_100);

            Assert.Equal(highway, graph.SubSource[closest >> 1]);
            Assert.Equal(lane, graph.SubSource[frontage >> 1]);
            Assert.Equal(StreetSide.Left, frontage & 1);
        }

        [Fact]
        public void CurvedRoadsSortByTangentNotChord()
        {
            // At o, road A runs east. Road B leaves heading south-east and curves round below A's end, so its chord
            // points above A while its tangent points below: only the tangent order gives a planar block.
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -100, 200, 100);
            int o = b.Node(0, 0), p = b.Node(100, 0), q = b.Node(120, 10);
            b.Edge(o, p);
            b.Curve(o, q, new[] { (30.0, -20.0), (90.0, -20.0), (115.0, -5.0) }, startTangent: (1, -0.66));
            b.Edge(p, q);
            var g = BlockGraph.Build(b.Build());

            Assert.True(g.NetworkConsistent[0]);
            Assert.Equal(1, CountFaces(g, FaceKind.Block));
            Assert.Equal(1, CountFaces(g, FaceKind.Outer));
        }

        [Fact]
        public void ParallelEdgesAndALoopMakeTheirOwnBlocks()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -100, -100, 300, 300);
            int a = b.Node(0, 0), c = b.Node(100, 0);
            b.Edge(a, c);
            b.Curve(a, c, new[] { (30.0, 40.0), (70.0, 40.0) }); // a second road between the same two nodes
            b.Curve(c, c, new[] { (150.0, -30.0), (180.0, 0.0), (150.0, 30.0) }); // a loop back to c
            var g = BlockGraph.Build(b.Build());

            Assert.True(g.NetworkConsistent[0]);
            Assert.Equal(2, CountFaces(g, FaceKind.Block));
            Assert.Equal(1, CountFaces(g, FaceKind.Outer));
        }

        [Fact]
        public void NestedNetworksGoToTheSmallestContainingBlock()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -100, -100, 1100, 1100);
            // A big square, with a small looped square inside it, and a tree inside that.
            int a = b.Node(0, 0), c = b.Node(1000, 0), e = b.Node(1000, 1000), f = b.Node(0, 1000);
            b.Edge(a, c); b.Edge(c, e); b.Edge(e, f); b.Edge(f, a);
            int s0 = b.Node(300, 300), s1 = b.Node(700, 300), s2 = b.Node(700, 700), s3 = b.Node(300, 700);
            b.Edge(s0, s1); b.Edge(s1, s2); b.Edge(s2, s3); b.Edge(s3, s0);
            int t0 = b.Node(450, 500), t1 = b.Node(550, 500), t2 = b.Node(500, 560);
            int treeEdge = b.Edge(t0, t1); b.Edge(t1, t2);
            // And a tree in the big square, outside the small one.
            int r0 = b.Node(100, 100), r1 = b.Node(200, 100);
            int otherTree = b.Edge(r0, r1);
            b.Home(treeEdge, 0.5, 500, 492, d, 20);
            b.Home(otherTree, 0.5, 150, 92, d, 20);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(4, g.NetworkCount);
            int big = g.FaceNetwork[g.FaceOf[0]];
            int Block(int network) => Enumerable.Range(0, g.FaceCount).Single(x => g.FaceNetwork[x] == network && g.FaceKinds[x] == FaceKind.Block);
            int bigBlock = Block(g.FaceNetwork[g.FaceOf[0]]);
            int smallNet = g.FaceNetwork[g.FaceOf[2 * 4]];
            int smallBlock = Block(smallNet);
            int treeNet = g.FaceNetwork[g.FaceOf[2 * treeEdge]];
            int otherNet = g.FaceNetwork[g.FaceOf[2 * otherTree]];

            Assert.Equal(-1, g.NetworkContainer[big]);
            Assert.Equal(bigBlock, g.NetworkContainer[smallNet]);
            Assert.Equal(smallBlock, g.NetworkContainer[treeNet]);
            Assert.Equal(bigBlock, g.NetworkContainer[otherNet]);

            // The nested tree's homes link into the small block, so the district stays one piece.
            Assert.Equal(g.Units.Count(u => u.District == d), Reach(g, g.HomeUnit[0]).Count);
            Assert.Contains(g.Links, l => l.Kind == LinkKind.Nested);
        }

        [Fact]
        public void LoopFreeCityBecomesAConnectedRingChain()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -100, -100, 2000, 200);
            int prev = b.Node(0, 0);
            for (int i = 1; i <= 12; i++)
            {
                int next = b.Node(i * 150, i % 2 == 0 ? 0 : 30);
                b.Edge(prev, next);
                prev = next;
            }
            int branch = b.Node(600, 150);
            b.Edge(4, branch);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 4, 25, (x, z) => d); // 13 edges x 8 homes x 25 = 2,600 voters
            var g = BlockGraph.Build(b.Build(), new BlockSettings { ChunkVoters = 300 });

            Assert.Equal(0, CountFaces(g, FaceKind.Block));
            Assert.Equal(1, CountFaces(g, FaceKind.Outline));
            Assert.True(g.NetworkLoopFree[0]);
            Assert.True(g.Units.Length >= 9, $"expected the outline cut into pieces, got {g.Units.Length}");
            Assert.All(g.Units, u => Assert.Equal(UnitKind.Ring, u.Kind));
            Assert.All(g.Units, u => Assert.True(u.Voters <= 300 || u.HalfEdgeCount == 1));
            Assert.Equal(g.Units.Length, Reach(g, 0).Count);
            Assert.Equal(2600, g.Stats.VotersOnRingUnits);
            Assert.Equal(2600, g.Stats.VotersOnLoopFreeNetworks);
        }

        [Fact]
        public void DeadEndBranchesStayWholeInChunksWhenTheyFit()
        {
            // A square block with a comb of three dead ends from its bottom edge.
            var b2 = new PrecinctInputBuilder();
            int d = b2.District("All", -100, -100, 1000, 1000);
            int c0 = b2.Node(0, 0), c1 = b2.Node(800, 0), c2 = b2.Node(800, 800), c3 = b2.Node(0, 800);
            int[] bottom = { c0, b2.Node(200, 0), b2.Node(400, 0), b2.Node(600, 0), c1 };
            for (int i = 0; i + 1 < bottom.Length; i++) b2.Edge(bottom[i], bottom[i + 1]);
            b2.Edge(c1, c2); b2.Edge(c2, c3); b2.Edge(c3, c0);
            var teeth = new int[3];
            for (int i = 0; i < 3; i++) teeth[i] = b2.Edge(bottom[i + 1], b2.Node(200 * (i + 1), 300));
            for (int i = 0; i < 3; i++)
                for (int k = 0; k < 4; k++)
                {
                    b2.Home(teeth[i], (k + 0.5) / 4, 200 * (i + 1) - 8, 300 * (k + 0.5) / 4, d, 20);
                    b2.Home(teeth[i], (k + 0.5) / 4, 200 * (i + 1) + 8, 300 * (k + 0.5) / 4, d, 20);
                }
            var g = BlockGraph.Build(b2.Build(), new BlockSettings { ChunkVoters = 200 });

            // 3 teeth of 160 voters each in a block of 480: each tooth is one chunk, never split between chunks.
            for (int i = 0; i < 3; i++)
            {
                var units = Enumerable.Range(0, 8).Select(k => g.HomeUnit[i * 8 + k]).Distinct().ToList();
                Assert.Single(units);
            }
            Assert.All(g.Units.Where(u => u.Face >= 0 && g.FaceKinds[u.Face] == FaceKind.Block), u => Assert.True(u.Voters <= 200));
            Assert.Contains(g.Links, l => l.Kind == LinkKind.Chunk);
        }

        [Fact]
        public void RailBoundsABlockAndLinksCheaply()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            int rail = b.Edge(a, c, RoadClass.Rail);
            int local = b.Edge(c, e);
            b.Edge(e, f); b.Edge(f, a);
            b.Home(local, 0.5, 192, 100, d, 10); // inside
            b.Home(local, 0.5, 208, 100, d, 10); // outside
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, CountFaces(g, FaceKind.Block));
            var link = Assert.Single(g.Links);
            Assert.Equal(LinkKind.Street, link.Kind); // the rail and the local street both separate the same two units
            long expected = 10L * 20_000 * 3 + 3L * 20_000; // three local sides at 1.0, the rail side at 0.3
            Assert.Equal(expected, link.CutWeight);
        }

        [Fact]
        public void EdgesWithAnOwnerAreLeftOutUnlessAsked()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            b.Edge(a, c); b.Edge(c, e); b.Edge(e, f); b.Edge(f, a);
            b.Edge(a, e, RoadClass.Local, RoadEdgeFlags.Owned); // a lot road across the block
            var input = b.Build();

            var dropped = BlockGraph.Build(input);
            Assert.Equal(1, dropped.Stats.OwnedEdges);
            Assert.Equal(1, CountFaces(dropped, FaceKind.Block));

            var kept = BlockGraph.Build(input, new BlockSettings { IncludeOwnedEdges = true });
            Assert.Equal(2, CountFaces(kept, FaceKind.Block));
        }

        [Fact]
        public void HighwaysLinkNothing()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            int[] sides = { b.Edge(a, c, RoadClass.Highway), b.Edge(c, e, RoadClass.Highway), b.Edge(e, f, RoadClass.Highway), b.Edge(f, a, RoadClass.Highway) };
            b.Home(sides[1], 0.5, 192, 100, d, 10);
            b.Home(sides[1], 0.5, 208, 100, d, 10);
            var g = BlockGraph.Build(b.Build());
            Assert.Empty(g.Links);
        }

        [Fact]
        public void CrossingWithoutANodeIsRepairedAndLogged()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            b.Edge(a, c); b.Edge(c, e); b.Edge(e, f); b.Edge(f, a);
            b.Edge(a, e); b.Edge(c, f); // the diagonals cross in the middle without a node
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.Stats.CrossingsFound);
            Assert.Equal(1, g.Stats.CrossingsRepaired);
            Assert.Equal(4, CountFaces(g, FaceKind.Block));
            Assert.Contains(g.Log, line => line.StartsWith("[crossing]") && line.Contains("inserted a node"));
            Assert.Equal(5, g.NodeCount);
        }

        [Fact]
        public void CrossingWithARaisedEdgeDropsIt()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            b.Edge(a, c); b.Edge(c, e); b.Edge(e, f); b.Edge(f, a);
            b.Edge(a, e);
            b.Edge(c, f, RoadClass.Local, RoadEdgeFlags.Raised);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.Stats.CrossingsDropped);
            Assert.Equal(1, g.Stats.RaisedEdgesDropped);
            Assert.Equal(2, CountFaces(g, FaceKind.Block));
            Assert.Contains(g.Log, line => line.StartsWith("[crossing]") && line.Contains("dropped"));
        }

        [Fact]
        public void SliverOnTheSameNetworkKeepsTheBlocksAndTheirVoters()
        {
            var b = new PrecinctInputBuilder();
            int district = b.District("All", -50, -50, 300, 300);
            var grid = Grid(b, 2, 2, 100);
            int tip = b.Node(120, 100);
            int road = b.Edge(grid[1, 1], tip);
            b.Curve(grid[1, 1], tip, new[] { (110.0, 100.01) });
            b.Home(0, 0.5, 50, 8, district, 30);
            b.Home(road, 0.5, 110, 92, district, 15);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.NetworkCount);
            Assert.True(g.NetworkConsistent[0]);
            Assert.Equal(1, CountFaces(g, FaceKind.Outer));
            Assert.Equal(1, CountFaces(g, FaceKind.Sliver));
            Assert.Equal(1, g.Stats.Blocks);
            Assert.Equal(30, g.Units[g.HomeUnit[0]].Voters);
            Assert.Equal(FaceKind.Block, g.FaceKinds[g.Units[g.HomeUnit[0]].Face]);
            Assert.Equal(45, g.Units.Sum(u => u.Voters));
        }

        [Fact]
        public void LoopFreeOutlineHasExactlyZeroArea()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), c = b.Node(100, 37), e = b.Node(170, -12);
            b.Curve(a, c, new[] { (40.0, 30.0), (70.0, 41.0) });
            b.Edge(c, e);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.FaceCount);
            Assert.Equal(FaceKind.Outline, g.FaceKinds[0]);
            Assert.Equal(0, g.FaceArea2[0]);
            Assert.True(g.NetworkConsistent[0]);
            Assert.True(g.FaceIsRing[0]);
        }

        [Fact]
        public void EdgesUnderOneMetreAreContracted()
        {
            var b = new PrecinctInputBuilder();
            b.District("All", -50, -50, 300, 300);
            int a = b.Node(0, 0), a2 = b.Node(0.5, 0.3), c = b.Node(200, 0), e = b.Node(200, 200), f = b.Node(0, 200);
            b.Edge(a, a2); // 58 cm
            b.Edge(a2, c); b.Edge(c, e); b.Edge(e, f); b.Edge(f, a);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.Stats.ContractedEdges);
            Assert.Equal(4, g.SubEdgeCount);
            Assert.Equal(1, CountFaces(g, FaceKind.Block));
            Assert.Contains(g.Log, line => line.StartsWith("[contract]"));
        }

        [Fact]
        public void StreetSideFollowsTheTangentNotTheChord()
        {
            // Heading east, a point to the north is on the left.
            Assert.Equal(StreetSide.Left, StreetSide.Of(1f, 0f, 0f, 1f));
            Assert.Equal(StreetSide.Right, StreetSide.Of(1f, 0f, 0f, -1f));
            Assert.Equal(StreetSide.Left, StreetSide.Of(1L, 0L, 0L, 1L));

            // An arch from (-100, 0) to (100, 0) over (0, 60), closed by a straight road underneath. A home just inside the
            // arch's top sits on its right (south of the eastbound tangent) though it's north of the chord.
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -150, -50, 150, 150);
            int w = b.Node(-100, 0), e = b.Node(100, 0);
            int arch = b.Curve(w, e, new[] { (-70.0, 45.0), (0.0, 60.0), (70.0, 45.0) });
            b.Edge(e, w);
            b.Home(arch, 0.5, 0, 50, d, 10);  // inside, side worked out from the polyline
            b.Home(arch, 0.5, 0, 70, d, 10);  // outside
            b.Home(arch, 0.5, 0, 52, d, 10, side: StreetSide.Right); // side given, as the export does
            var g = BlockGraph.Build(b.Build());

            int block = Enumerable.Range(0, g.FaceCount).Single(x => g.FaceKinds[x] == FaceKind.Block);
            Assert.Equal(block, g.FaceOf[g.HomeHalfEdge[0]]);
            Assert.NotEqual(block, g.FaceOf[g.HomeHalfEdge[1]]);
            Assert.Equal(block, g.FaceOf[g.HomeHalfEdge[2]]);
            Assert.Equal(2, g.Stats.HomesSideFromPolyline);
        }

        [Fact]
        public void HomesWithoutARoadFallBackToTheNearestStreetSide()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("All", -50, -50, 300, 300);
            Grid(b, 3, 3, 100);
            b.Home(-1, 0, 150, 150, d, 10);
            var g = BlockGraph.Build(b.Build());

            Assert.Equal(1, g.Stats.HomesByFallback);
            int unit = g.HomeUnit[0];
            Assert.True(unit >= 0);
            Assert.True(Math.Abs(g.Units[unit].CentroidX - 15_000) < 100 && Math.Abs(g.Units[unit].CentroidZ - 15_000) < 100);
            Assert.Equal(FaceKind.Block, g.FaceKinds[g.Units[unit].Face]);
        }

        [Fact]
        public void BlocksSplitByADistrictLineGiveOneUnitPerDistrict()
        {
            var b = new PrecinctInputBuilder();
            int west = b.District("West", -50, -50, 100, 300);
            int east = b.District("East", 100, -50, 300, 300);
            Grid(b, 2, 2, 200);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 4, 5, (x, z) => x < 100 ? west : east);
            var g = BlockGraph.Build(b.Build());

            int block = Enumerable.Range(0, g.FaceCount).Single(x => g.FaceKinds[x] == FaceKind.Block);
            var units = g.Units.Where(u => u.Face == block).Select(u => u.District).OrderBy(x => x).ToList();
            Assert.Equal(new[] { west, east }, units);
            for (int i = 0; i < g.HomeUnit.Length; i++)
                Assert.Equal(b.Build().Homes[i].District, g.Units[g.HomeUnit[i]].District);
            Assert.All(g.Links, l => Assert.Equal(g.Units[l.A].District, g.Units[l.B].District));
        }

        [Fact]
        public void SameInputGivesTheSameGraphEveryRunAndThroughTheFile()
        {
            var input = MixedCity();
            var g1 = BlockGraph.Build(input);
            var g2 = BlockGraph.Build(input);

            var stream = new MemoryStream();
            PrecinctInputFile.Write(stream, input);
            stream.Position = 0;
            var reread = PrecinctInputFile.Read(stream);
            var g3 = BlockGraph.Build(reread);

            foreach (var other in new[] { g2, g3 })
            {
                Assert.Equal(g1.UnitOf, other.UnitOf);
                Assert.Equal(g1.Next, other.Next);
                Assert.Equal(g1.Units, other.Units);
                Assert.Equal(g1.Links, other.Links);
                Assert.Equal(g1.HomeUnit, other.HomeUnit);
                Assert.Equal(g1.UnitSlots, other.UnitSlots);
            }
        }

        /// <summary>A grid with an arterial, a rail line, a dead end, two districts and several voter slots.</summary>
        internal static PrecinctInput MixedCity()
        {
            var b = new PrecinctInputBuilder();
            int west = b.District("West", -50, -50, 350, 650);
            int east = b.District("East", 350, -50, 750, 650);
            Grid(b, 8, 7, 100, 0, 0, (i, j, horizontal) => !horizontal && i == 3 ? RoadClass.Arterial : horizontal && j == 3 ? RoadClass.Rail : RoadClass.Local);
            int tip = b.Node(150, 50);
            b.Edge(8, tip); // a dead end into a block (node 8 is (100, 100))
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 3, 12, (x, z) => x < 350 ? west : east, e => sofar.Edges[e].Class == RoadClass.Rail, slots: 5);
            return b.Build();
        }
    }
}
