namespace ElectionAtlas.Model.Precincts
{
    /// <summary>Hashes the geometry, road properties and connectivity that the precinct builder reads.</summary>
    public static class RoadNetworkFingerprint
    {
        private const ulong kOffset = 14695981039346656037UL;
        private const ulong kPrime = 1099511628211UL;

        public static ulong Compute(RoadNode[] nodes, RoadEdge[] edges, PolylinePoint[] points)
        {
            // Edge and node contributions are summed so neither ECS chunk order nor exported array indices matter.
            var connections = new (ulong Edges, int Degree)[nodes.Length];
            ulong edgeSum = 0, junctionSum = 0;
            unchecked
            {
                foreach (var edge in edges)
                {
                    var start = nodes[edge.Start];
                    var end = nodes[edge.End];
                    ulong h = Mix(Mix(kOffset, start.X), start.Z);
                    h = Mix(Mix(h, end.X), end.Z);
                    h = Mix(Mix(h, (int)edge.Class), (int)edge.Flags);
                    h = Mix(Mix(Mix(h, edge.LengthCm), edge.WidthCm), edge.SpeedLimit);
                    h = Mix(Mix(h, edge.StartTanX), edge.StartTanZ);
                    h = Mix(Mix(h, edge.EndTanX), edge.EndTanZ);
                    h = Mix(h, edge.PointCount);
                    for (int i = edge.FirstPoint; i < edge.FirstPoint + edge.PointCount; i++)
                    {
                        var point = points[i];
                        h = Mix(Mix(Mix(h, point.X), point.Z), point.T);
                    }
                    h = Scramble(h);
                    edgeSum += h;

                    // Group incident edges at each node, even when two separate nodes share a position.
                    connections[edge.Start].Edges += h;
                    connections[edge.Start].Degree++;
                    connections[edge.End].Edges += Scramble(h);
                    connections[edge.End].Degree++;
                }

                foreach (var node in connections)
                    if (node.Degree > 0)
                        junctionSum += Scramble(Mix(node.Edges, node.Degree));

                return Scramble(Mix(edgeSum ^ Scramble(junctionSum), edges.Length));
            }
        }

        private static ulong Mix(ulong hash, int value) => unchecked((hash ^ (uint)value) * kPrime);

        private static ulong Scramble(ulong value)
        {
            unchecked
            {
                value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
                value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
                return value ^ (value >> 31);
            }
        }
    }
}
