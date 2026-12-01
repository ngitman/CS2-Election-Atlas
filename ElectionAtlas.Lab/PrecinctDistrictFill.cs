using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>Lab-only district coverage seeded by the plan's blocks, zones and homes.</summary>
    internal sealed class PrecinctDistrictFill
    {
        private const int kOutside = -2;
        private const int kUnclaimed = -1;
        private const int kCellCm = 1_600;
        private const int kBarrierCost = 90;

        public readonly List<DistrictGrid> Districts = new List<DistrictGrid>();

        public PrecinctDistrictFill(BlockGraph graph, PrecinctPlan plan, PrecinctMapAreas areas)
        {
            int DistrictOf(int q) => q >= 0 ? plan.Precincts[q].District : -1;
            int HomePrecinct(int h) => graph.HomeUnit[h] >= 0 ? plan.UnitPrecinct[graph.HomeUnit[h]] : -1;
            var faces = Enumerable.Range(0, graph.FaceCount).ToLookup(f => DistrictOf(areas.WholeFacePrecinct[f]));
            var zones = areas.Zones.ToLookup(z => DistrictOf(z.Precinct));
            var homes = Enumerable.Range(0, graph.Input.Homes.Length).ToLookup(h => DistrictOf(HomePrecinct(h)));
            var precincts = Enumerable.Range(0, plan.Precincts.Length).ToLookup(DistrictOf);
            var barriers = new List<(int X0, int Z0, int X1, int Z1)>();
            for (int s = 0; s < graph.SubEdgeCount; s++)
            {
                if (graph.SubClass[s] != RoadClass.Highway && graph.SubClass[s] != RoadClass.Rail) continue;
                int end = graph.SubFirstPoint[s] + graph.SubPointCount[s] - 1;
                for (int p = graph.SubFirstPoint[s]; p < end; p++)
                    barriers.Add((graph.PX[p], graph.PZ[p], graph.PX[p + 1], graph.PZ[p + 1]));
            }

            for (int d = 0; d < graph.Input.Districts.Length; d++)
            {
                var district = graph.Input.Districts[d];
                if (!precincts.Contains(d) || district.RingPointCount < 3) continue;
                var ring = new int[district.RingPointCount * 2];
                for (int i = 0; i < district.RingPointCount; i++)
                {
                    var point = graph.Input.RingPoints[district.FirstRingPoint + i];
                    ring[2 * i] = point.X;
                    ring[2 * i + 1] = point.Z;
                }
                var grid = new DistrictGrid(d, ring);

                // The centroid only supplies a seed when a small precinct has no rasterized area or home point.
                foreach (int f in faces[d]) grid.FillRings(graph.Rings(f), areas.WholeFacePrecinct[f]);
                foreach (var zone in zones[d])
                {
                    var block = graph.Input.ZoneBlocks[zone.Block];
                    var a = PrecinctMapAreas.Position(block, zone.Left, zone.Top);
                    var b = PrecinctMapAreas.Position(block, zone.Right, zone.Top);
                    var c = PrecinctMapAreas.Position(block, zone.Right, zone.Bottom);
                    var e = PrecinctMapAreas.Position(block, zone.Left, zone.Bottom);
                    grid.FillRings(new[] { new[] { (int)a.X, (int)a.Z, (int)b.X, (int)b.Z, (int)c.X, (int)c.Z, (int)e.X, (int)e.Z } }, zone.Precinct);
                }
                foreach (int h in homes[d])
                {
                    var home = graph.Input.Homes[h];
                    grid.Seed(home.X, home.Z, HomePrecinct(h));
                }
                var seeded = new HashSet<int>(grid.Owner);
                foreach (int q in precincts[d])
                {
                    if (seeded.Contains(q)) continue;
                    var precinct = plan.Precincts[q];
                    grid.Seed(precinct.CentroidX, precinct.CentroidZ, q, onlyUnclaimed: true);
                }
                grid.Grow(barriers);
                Districts.Add(grid);
            }
        }

        internal sealed class DistrictGrid
        {
            public readonly int District, Width, Depth, Step;
            public readonly long X, Z;
            public readonly int[] Owner;
            public int InferredCells { get; private set; }
            public int UnclaimedCells { get; private set; }

            public DistrictGrid(int district, int[] ring)
            {
                District = district;
                int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
                for (int i = 0; i < ring.Length; i += 2)
                {
                    minX = Math.Min(minX, ring[i]); maxX = Math.Max(maxX, ring[i]);
                    minZ = Math.Min(minZ, ring[i + 1]); maxZ = Math.Max(maxZ, ring[i + 1]);
                }
                // Keep exceptionally wide districts bounded in memory.
                Step = (int)Math.Max(kCellCm, (Math.Max((long)maxX - minX, (long)maxZ - minZ) + 1023) / 1024);
                X = (long)minX - Step;
                Z = (long)minZ - Step;
                Width = (int)(((long)maxX - X) / Step) + 2;
                Depth = (int)(((long)maxZ - Z) / Step) + 2;
                Owner = new int[Width * Depth];
                Array.Fill(Owner, kOutside);
                FillRings(new[] { ring }, kUnclaimed);

                // Include fringe tiles so the SVG clip can reach the exact district boundary.
                for (int i = 0, previous = ring.Length - 2; i < ring.Length; previous = i, i += 2)
                    Trace(ring[previous], ring[previous + 1], ring[i], ring[i + 1], (col, row) =>
                    {
                        for (int z = Math.Max(0, row - 1); z <= Math.Min(Depth - 1, row + 1); z++)
                            for (int x = Math.Max(0, col - 1); x <= Math.Min(Width - 1, col + 1); x++)
                                Owner[z * Width + x] = kUnclaimed;
                    });
            }

            public void FillRings(IReadOnlyList<int[]> rings, int precinct)
            {
                if (rings.Count == 0) return;
                int minZ = int.MaxValue, maxZ = int.MinValue;
                foreach (var ring in rings)
                    for (int i = 1; i < ring.Length; i += 2)
                    {
                        minZ = Math.Min(minZ, ring[i]);
                        maxZ = Math.Max(maxZ, ring[i]);
                    }
                int first = Math.Max(0, CentreIndex(minZ, Z));
                int end = Math.Min(Depth, CentreIndex(maxZ, Z));
                var crossings = new List<double>();
                for (int row = first; row < end; row++)
                {
                    double z = Z + (row + 0.5) * Step;
                    crossings.Clear();
                    foreach (var ring in rings)
                        for (int i = 0, prev = ring.Length - 2; i < ring.Length; prev = i, i += 2)
                        {
                            int a = ring[prev + 1], b = ring[i + 1];
                            if ((a > z) == (b > z)) continue;
                            crossings.Add(ring[prev] + ((double)ring[i] - ring[prev]) * (z - a) / ((double)b - a));
                        }
                    crossings.Sort();
                    for (int i = 0; i + 1 < crossings.Count; i += 2)
                    {
                        int left = Math.Max(0, CentreIndex(crossings[i], X));
                        int right = Math.Min(Width, CentreIndex(crossings[i + 1], X));
                        int offset = row * Width;
                        for (int col = left; col < right; col++)
                            if (precinct == kUnclaimed || Owner[offset + col] != kOutside) Owner[offset + col] = precinct;
                    }
                }
            }

            public void Seed(long x, long z, int precinct, bool onlyUnclaimed = false)
            {
                if (!Cell(x, z, out int col, out int row)) return;
                int i = row * Width + col;
                if (Owner[i] != kOutside && (!onlyUnclaimed || Owner[i] == kUnclaimed)) Owner[i] = precinct;
            }

            public void Grow(List<(int X0, int Z0, int X1, int Z1)> barriers)
            {
                var barrier = new bool[Owner.Length];
                foreach (var line in barriers)
                    Trace(line.X0, line.Z0, line.X1, line.Z1, (x, z) => barrier[z * Width + x] = true);

                var distance = new int[Owner.Length];
                Array.Fill(distance, int.MaxValue);
                var queue = new PriorityQueue<int, (int Cost, int Precinct)>();
                int unclaimed = 0;
                for (int i = 0; i < Owner.Length; i++)
                {
                    if (Owner[i] == kUnclaimed) unclaimed++;
                    if (Owner[i] < 0) continue;
                    distance[i] = 0;
                    queue.Enqueue(i, (0, Owner[i]));
                }
                UnclaimedCells = unclaimed;

                // Eight neighbours approximate distance in the plane. Cost discourages crossing a highway or rail.
                while (queue.TryDequeue(out int i, out var state))
                {
                    if (distance[i] != state.Cost || Owner[i] != state.Precinct) continue;
                    int col = i % Width, row = i / Width;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if ((dx | dy) == 0 || (uint)(col + dx) >= (uint)Width || (uint)(row + dy) >= (uint)Depth) continue;
                        int next = i + dy * Width + dx;
                        if (Owner[next] == kOutside) continue;
                        bool diagonal = dx != 0 && dy != 0;
                        bool crossing = barrier[i] || barrier[next];
                        if (diagonal)
                        {
                            int a = i + dx, b = i + dy * Width;
                            if (Owner[a] == kOutside || Owner[b] == kOutside) continue;
                            crossing |= barrier[a] || barrier[b];
                        }
                        int cost = state.Cost + (diagonal ? 14 : 10) + (crossing ? kBarrierCost : 0);
                        if (cost > distance[next] || (cost == distance[next] && state.Precinct >= Owner[next])) continue;
                        if (Owner[next] == kUnclaimed) UnclaimedCells--;
                        distance[next] = cost;
                        Owner[next] = state.Precinct;
                        queue.Enqueue(next, (cost, state.Precinct));
                    }
                }
                InferredCells = unclaimed - UnclaimedCells;
            }

            private int CentreIndex(double point, long origin) => (int)Math.Ceiling((point - origin) / Step - 0.5);

            private bool Cell(double x, double z, out int col, out int row)
            {
                col = (int)Math.Floor((x - X) / Step);
                row = (int)Math.Floor((z - Z) / Step);
                return (uint)col < (uint)Width && (uint)row < (uint)Depth;
            }

            private void Trace(int x0, int z0, int x1, int z1, Action<int, int> visit)
            {
                if (Math.Max(x0, x1) < X || Math.Max(z0, z1) < Z ||
                    Math.Min(x0, x1) >= X + (long)Width * Step || Math.Min(z0, z1) >= Z + (long)Depth * Step) return;
                double dx = (double)x1 - x0, dz = (double)z1 - z0;
                int steps = (int)Math.Max(1, Math.Ceiling(3 * Math.Max(Math.Abs(dx), Math.Abs(dz)) / Step));
                for (int s = 0; s <= steps; s++)
                {
                    double t = s / (double)steps;
                    if (Cell(x0 + t * dx, z0 + t * dz, out int col, out int row)) visit(col, row);
                }
            }
        }
    }
}
