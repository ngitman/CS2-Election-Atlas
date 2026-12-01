using System;
using ElectionAtlas.Model.Precincts;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    public class RoadNetworkFingerprintTests
    {
        [Fact]
        public void HashIgnoresCollectionOrderAndSourceIds()
        {
            var b = new PrecinctInputBuilder();
            PrecinctFixtures.Grid(b, 3, 2, 100);
            var input = b.Build();
            ulong expected = Hash(input);

            Array.Reverse(input.Nodes);
            Array.Reverse(input.Edges);
            for (int n = 0; n < input.Nodes.Length; n++) input.Nodes[n].SourceId += 100;
            var points = new PolylinePoint[input.Points.Length];
            int next = 0;
            for (int i = 0; i < input.Edges.Length; i++)
            {
                ref var edge = ref input.Edges[i];
                Array.Copy(input.Points, edge.FirstPoint, points, next, edge.PointCount);
                edge.FirstPoint = next;
                next += edge.PointCount;
                edge.Start = input.Nodes.Length - 1 - edge.Start;
                edge.End = input.Nodes.Length - 1 - edge.End;
                edge.SourceId += 100;
            }
            input.Points = points;

            Assert.Equal(expected, Hash(input));
        }

        [Fact]
        public void HashTracksGeometryRoadPropertiesAndConnectivity()
        {
            var b = new PrecinctInputBuilder();
            int west = b.Node(0, 0), junction = b.Node(100, 0), east = b.Node(200, 0);
            b.Edge(west, junction);
            b.Curve(junction, east, new[] { (150.0, 3.0) });
            var input = b.Build();
            ulong expected = Hash(input);

            input.Edges[0].WidthCm++;
            Assert.NotEqual(expected, Hash(input));
            input.Edges[0].WidthCm--;

            int middle = input.Edges[1].FirstPoint + 1;
            input.Points[middle].Z++;
            Assert.NotEqual(expected, Hash(input));
            input.Points[middle].Z--;
            Assert.Equal(expected, Hash(input));

            // The exported road curves stay identical, but the edges can no longer meet at the junction.
            var nodes = input.Nodes;
            Array.Resize(ref nodes, nodes.Length + 1);
            nodes[nodes.Length - 1] = nodes[junction];
            input.Nodes = nodes;
            input.Edges[1].Start = nodes.Length - 1;
            Assert.NotEqual(expected, Hash(input));
        }

        private static ulong Hash(PrecinctInput input) =>
            RoadNetworkFingerprint.Compute(input.Nodes, input.Edges, input.Points);
    }
}
