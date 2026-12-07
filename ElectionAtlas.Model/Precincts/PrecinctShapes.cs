using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// One shape per precinct that tiles its whole district, the way districts tile the city: the precinct map's areas
    /// (PRECINCTS.md section 9). Boxes first, the rest filled after. Each district is laid on a grid, and every block of
    /// the road network is a box: one whose street sides are all in one precinct belongs to it, edge to edge; one shared
    /// by several is divided inside its own lines, growing from its zone lots, homes and street fronts. Open land outside
    /// the blocks is filled the same way from the street fronts facing it, out to the district's edge. The divided parts
    /// are then smoothed a little, and stray pieces join the neighbour they share most border with, so each precinct is
    /// one piece (a flagged exclave may keep a piece of its own). The borders are traced into polygons: each border between
    /// two precincts is simplified once, so neighbours meet exactly, and runs on the road where there is one close by;
    /// where a precinct reaches the district's edge it follows the district's own outline, not the grid. Rings are
    /// interleaved x, z in centimetres: outer rings counter-clockwise, holes clockwise.
    /// </summary>
    public sealed class PrecinctShapes
    {
        public const int DefaultCellCm = 800;
        private const int kMaxCellsPerSide = 1024;
        private const int kBarrierCost = 90; // per step touching a highway or railway; a plain step costs 10
        private const int kRoadCost = 30;
        private const int kSmoothingPasses = 6, kSmoothingRadius = 3;
        private const int kFrontDepthCm = 1_000; // street fronts claim the land this far off the road's centre
        private const int kOutside = -2;
        private const int kUnclaimed = -1;
        private const int kShared = -1, kOpen = -1; // a box several precincts share; the box of open land

        /// <summary>Per precinct of the plan: its rings (empty for a precinct whose district has no outline).</summary>
        public readonly List<int[]>[] Rings;

        public int Districts, Cells, SeedCells, GrownCells, IsolatedCells, SmoothedCells, PiecesJoined, OutlineFallbacks, PlainBorders, BrokenRings;

        /// <summary>Units whose homes went with a stray piece to another precinct: apply them with
        /// <see cref="PrecinctPlan.MoveUnits"/> before allocating votes, so every home votes in the precinct it's drawn in.</summary>
        public readonly List<UnitMove> UnitMoves = new List<UnitMove>();

        private PrecinctShapes(int precincts)
        {
            Rings = new List<int[]>[precincts];
            for (int i = 0; i < precincts; i++) Rings[i] = new List<int[]>();
        }

        internal static PrecinctShapes FromReturns(IReadOnlyList<PrecinctSnapshot> precincts)
        {
            var shapes = new PrecinctShapes(precincts.Count);
            for (int q = 0; q < precincts.Count; q++) shapes.Rings[q].AddRange(precincts[q].Rings);
            return shapes;
        }

        public static PrecinctShapes Build(BlockGraph graph, PrecinctPlan plan, PrecinctMapAreas areas = null, int cellCm = DefaultCellCm)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            areas = areas ?? new PrecinctMapAreas(graph, plan);
            var shapes = new PrecinctShapes(plan.Precincts.Length);
            var input = graph.Input;

            var precinctsOf = new List<int>[input.Districts.Length];
            for (int q = 0; q < plan.Precincts.Length; q++)
                (precinctsOf[plan.Precincts[q].District] ?? (precinctsOf[plan.Precincts[q].District] = new List<int>())).Add(q);
            // Street fronts by district: the half-edges that are part of a precinct there.
            var frontsOf = new List<int>[input.Districts.Length];
            for (int h = 0; h < graph.UnitOf.Length; h++)
            {
                int u = graph.UnitOf[h];
                int q = u >= 0 ? plan.UnitPrecinct[u] : -1;
                if (q >= 0) (frontsOf[plan.Precincts[q].District] ?? (frontsOf[plan.Precincts[q].District] = new List<int>())).Add(h);
            }
            var zonesOf = new List<int>[input.Districts.Length];
            for (int z = 0; z < areas.Zones.Count; z++)
            {
                int d = plan.Precincts[areas.Zones[z].Precinct].District;
                (zonesOf[d] ?? (zonesOf[d] = new List<int>())).Add(z);
            }
            var homesOf = new List<int>[input.Districts.Length];
            for (int h = 0; h < input.Homes.Length; h++)
            {
                int u = graph.HomeUnit[h];
                int q = u >= 0 ? plan.UnitPrecinct[u] : -1;
                if (q >= 0) (homesOf[plan.Precincts[q].District] ?? (homesOf[plan.Precincts[q].District] = new List<int>())).Add(h);
            }
            var snap = new RoadSnap(graph, cellCm * 5 / 4);
            var scratch = new GridScratch(); // one set of grid arrays for every district, sized to the largest

            for (int d = 0; d < input.Districts.Length; d++)
            {
                if (precinctsOf[d] == null || input.Districts[d].RingPointCount < 3) continue;
                var district = input.Districts[d];
                var outline = new int[district.RingPointCount * 2];
                for (int i = 0; i < district.RingPointCount; i++)
                {
                    outline[2 * i] = input.RingPoints[district.FirstRingPoint + i].X;
                    outline[2 * i + 1] = input.RingPoints[district.FirstRingPoint + i].Z;
                }
                if (BlockGraph.RingArea2(outline) < 0) outline = Reverse(outline);
                if (BlockGraph.RingArea2(outline) == 0) continue;

                var grid = new Grid(outline, cellCm, scratch);
                // Each block with street fronts in this district, smallest first (a block can lie inside another).
                var boxes = new Dictionary<int, int>(); // face -> its one precinct, or kShared
                if (frontsOf[d] != null)
                    foreach (int h in frontsOf[d])
                    {
                        int f = graph.FaceOf[h], q = plan.UnitPrecinct[graph.UnitOf[h]];
                        if (!graph.FaceIsRing[f]) boxes[f] = boxes.TryGetValue(f, out int known) && known != q ? kShared : q;
                    }
                var order = new List<int>(boxes.Keys);
                order.Sort((a, b) => graph.FaceArea2[a] != graph.FaceArea2[b] ? graph.FaceArea2[a].CompareTo(graph.FaceArea2[b]) : a.CompareTo(b));
                foreach (int f in order) grid.Box(graph.Rings(f), f, boxes[f]);
                if (zonesOf[d] != null)
                    foreach (int z in zonesOf[d])
                    {
                        var zone = areas.Zones[z];
                        var block = input.ZoneBlocks[zone.Block];
                        PrecinctMapAreas.Position(block, zone.Left, zone.Top, out long ax, out long az);
                        PrecinctMapAreas.Position(block, zone.Right, zone.Top, out long bx, out long bz);
                        PrecinctMapAreas.Position(block, zone.Right, zone.Bottom, out long cx, out long cz);
                        PrecinctMapAreas.Position(block, zone.Left, zone.Bottom, out long ex, out long ez);
                        grid.Lot(new[] { new[] { (int)ax, (int)az, (int)bx, (int)bz, (int)cx, (int)cz, (int)ex, (int)ez } }, zone.Precinct);
                    }
                if (homesOf[d] != null)
                    foreach (int h in homesOf[d])
                        grid.SeedHome(input.Homes[h].X, input.Homes[h].Z, plan.UnitPrecinct[graph.HomeUnit[h]]);
                if (frontsOf[d] != null)
                    foreach (int h in frontsOf[d])
                    {
                        int f = graph.FaceOf[h];
                        if (graph.FaceIsRing[f] || boxes[f] == kShared)
                            grid.SeedFront(graph, h, graph.FaceIsRing[f] ? kOpen : f, plan.UnitPrecinct[graph.UnitOf[h]]);
                    }
                foreach (int q in precinctsOf[d])
                    if (!grid.HasSeed(q)) grid.Seed(plan.Precincts[q].CentroidX, plan.Precincts[q].CentroidZ, q);

                grid.Grow(graph);
                grid.Smooth();
                grid.KeepOnePiece();
                if (grid.AnyMoved && homesOf[d] != null) shapes.FollowHomes(graph, plan, d, homesOf[d], grid);
                grid.Trace(shapes, snap);

                shapes.Districts++;
                shapes.Cells += grid.InsideCells;
                shapes.SeedCells += grid.SeedCount;
                shapes.GrownCells += grid.Grown;
                shapes.IsolatedCells += grid.Isolated;
                shapes.SmoothedCells += grid.Smoothed;
                shapes.PiecesJoined += grid.Joined;
            }
            shapes.UnitMoves.Sort((a, b) => a.Unit.CompareTo(b.Unit));
            return shapes;
        }

        /// <summary>
        /// A unit goes with its homes: when most of them lie in a stray piece that joined another precinct, it belongs to
        /// that precinct now, as long as both precincts stay within the district's size limits. Otherwise those homes
        /// keep their precinct and are drawn in the neighbour's land (a few homes on a piece's edge never move a unit).
        /// </summary>
        private void FollowHomes(BlockGraph graph, PrecinctPlan plan, int district, List<int> homes, Grid grid)
        {
            var total = new Dictionary<int, int>();  // unit -> its homes in this district
            var moved = new SortedDictionary<long, int>(); // (unit, precinct) -> its homes now in that precinct's land
            foreach (int h in homes)
            {
                int u = graph.HomeUnit[h];
                total.TryGetValue(u, out int t);
                total[u] = t + 1;
                if (!grid.MovedTo(graph.Input.Homes[h].X, graph.Input.Homes[h].Z, out int owner) || owner < 0) continue;
                long key = ((long)u << 20) | (uint)owner;
                moved.TryGetValue(key, out int k);
                moved[key] = k + 1;
            }
            var limits = plan.Districts.Find(x => x.District == district);
            var gained = new Dictionary<int, int>(); // precinct -> voters the moves so far add (or take away)
            foreach (var kv in moved)
            {
                int u = (int)(kv.Key >> 20), to = (int)(kv.Key & 0xFFFFF), from = plan.UnitPrecinct[u];
                if (2 * kv.Value <= total[u] || to == from || plan.Precincts[from].Oversized || plan.Precincts[to].Oversized) continue;
                int voters = graph.Units[u].Voters;
                gained.TryGetValue(to, out int toGained);
                gained.TryGetValue(from, out int fromGained);
                if (limits != null && (plan.Precincts[to].Voters + toGained + voters > limits.Cap ||
                    plan.Precincts[from].Voters + fromGained - voters < limits.Minimum)) continue;
                gained[to] = toGained + voters;
                gained[from] = fromGained - voters;
                UnitMoves.Add(new UnitMove { Unit = u, To = to });
            }
        }

        private long[] m_Bounds; // per precinct: minX, minZ, maxX, maxZ

        /// <summary>The precinct whose shape holds the point (x, z in centimetres), or -1. What a click on the map finds.</summary>
        public int PrecinctAt(long x, long z)
        {
            if (m_Bounds == null)
            {
                var bounds = new long[Rings.Length * 4];
                for (int q = 0; q < Rings.Length; q++)
                {
                    long x0 = long.MaxValue, z0 = long.MaxValue, x1 = long.MinValue, z1 = long.MinValue;
                    foreach (var ring in Rings[q])
                        for (int i = 0; i < ring.Length; i += 2)
                        {
                            x0 = Math.Min(x0, ring[i]); x1 = Math.Max(x1, ring[i]);
                            z0 = Math.Min(z0, ring[i + 1]); z1 = Math.Max(z1, ring[i + 1]);
                        }
                    bounds[4 * q] = x0; bounds[4 * q + 1] = z0; bounds[4 * q + 2] = x1; bounds[4 * q + 3] = z1;
                }
                m_Bounds = bounds;
            }
            for (int q = 0; q < Rings.Length; q++)
            {
                if (x < m_Bounds[4 * q] || x > m_Bounds[4 * q + 2] || z < m_Bounds[4 * q + 1] || z > m_Bounds[4 * q + 3]) continue;
                // Even-odd over the precinct's rings: inside an outer ring and not inside one of its holes.
                bool inside = false;
                foreach (var ring in Rings[q])
                {
                    int n = ring.Length / 2;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                    {
                        long zi = ring[2 * i + 1], zj = ring[2 * j + 1];
                        if ((zi > z) == (zj > z)) continue;
                        double xc = ring[2 * j] + (double)(ring[2 * i] - ring[2 * j]) * (z - zj) / (zi - zj);
                        if (x < xc) inside = !inside;
                    }
                }
                if (inside) return q;
            }
            return -1;
        }

        private static int[] Reverse(int[] ring)
        {
            int n = ring.Length / 2;
            var r = new int[ring.Length];
            for (int i = 0; i < n; i++) { r[2 * i] = ring[2 * (n - 1 - i)]; r[2 * i + 1] = ring[2 * (n - 1 - i) + 1]; }
            return r;
        }

        /// <summary>
        /// The arrays a district's grid works in, kept across the districts of one build so a city allocates them once at
        /// its largest district's size instead of once per district and pass. Each array can be longer than a grid's
        /// cells: a grid reads only its first <see cref="Grid.Cells"/> entries.
        /// </summary>
        private sealed class GridScratch
        {
            public int[] Owner, Box, Distance, Piece;
            public bool[] Seed, Home, Fixed, Moved, Listed, Visited;
            public byte[] Roads;
            public readonly List<int>[] Buckets = NewBuckets();

            /// <summary>The array in <paramref name="slot"/>, grown to at least <paramref name="length"/>; its first
            /// <paramref name="length"/> entries cleared when <paramref name="clear"/>.</summary>
            public static T[] Take<T>(ref T[] slot, int length, bool clear)
            {
                if (slot == null || slot.Length < length) slot = new T[length];
                else if (clear) Array.Clear(slot, 0, length);
                return slot;
            }

            private static List<int>[] NewBuckets()
            {
                var buckets = new List<int>[14 + kBarrierCost + 1];
                for (int b = 0; b < buckets.Length; b++) buckets[b] = new List<int>();
                return buckets;
            }
        }

        /// <summary>One district on a square grid; cell (x, y) covers [X + x*Step, +Step) by [Z + y*Step, +Step).</summary>
        private sealed class Grid
        {
            private readonly int[] m_Outline;
            private readonly GridScratch m_Scratch;
            public readonly long X, Z;
            public readonly int Step, Width, Height;
            public readonly int Cells; // Width * Height; the arrays below may be longer (GridScratch)
            public readonly int[] Owner;
            private readonly int[] m_Box;           // per cell: the block (face) it lies in, or kOpen
            private readonly bool[] m_Seed, m_Home, m_Fixed; // fixed: a home or a whole block, which smoothing leaves alone
            private bool[] m_Moved; // cells KeepOnePiece gave to another precinct; null until it gives one
            private readonly HashSet<int> m_Seeded = new HashSet<int>();
            public int InsideCells, SeedCount, Grown, Isolated, Smoothed, Joined;

            public Grid(int[] outline, int cellCm, GridScratch scratch)
            {
                m_Outline = outline;
                m_Scratch = scratch;
                int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
                for (int i = 0; i < outline.Length; i += 2)
                {
                    minX = Math.Min(minX, outline[i]); maxX = Math.Max(maxX, outline[i]);
                    minZ = Math.Min(minZ, outline[i + 1]); maxZ = Math.Max(maxZ, outline[i + 1]);
                }
                Step = (int)Math.Max(cellCm, (Math.Max((long)maxX - minX, (long)maxZ - minZ) + kMaxCellsPerSide - 1) / kMaxCellsPerSide);
                X = minX - Step;
                Z = minZ - Step;
                Width = (int)(((long)maxX - X) / Step) + 2;
                Height = (int)(((long)maxZ - Z) / Step) + 2;
                Cells = Width * Height;
                Owner = GridScratch.Take(ref scratch.Owner, Cells, false);
                m_Seed = GridScratch.Take(ref scratch.Seed, Cells, true);
                m_Home = GridScratch.Take(ref scratch.Home, Cells, true);
                m_Fixed = GridScratch.Take(ref scratch.Fixed, Cells, true);
                m_Box = GridScratch.Take(ref scratch.Box, Cells, false);
                for (int i = 0; i < Cells; i++) { Owner[i] = kOutside; m_Box[i] = kOpen; }
                foreach (int c in Inside(new[] { outline })) Owner[c] = kUnclaimed;
                for (int i = 0; i < Cells; i++) if (Owner[i] != kOutside) InsideCells++;
            }

            public bool HasSeed(int precinct) => m_Seeded.Contains(precinct);

            /// <summary>Lays a block down: its free cells belong to its one precinct, or wait to be divided (kShared).</summary>
            public void Box(List<int[]> rings, int face, int owner)
            {
                foreach (int c in Inside(rings))
                {
                    if (Owner[c] != kUnclaimed || m_Box[c] != kOpen) continue;
                    m_Box[c] = face;
                    if (owner == kShared) continue;
                    Claim(c, owner);
                    m_Fixed[c] = true;
                }
            }

            /// <summary>A zone lot's free cells, in a shared block or on open land.</summary>
            public void Lot(IReadOnlyList<int[]> rings, int owner)
            {
                foreach (int c in Inside(rings)) if (Owner[c] == kUnclaimed) Claim(c, owner);
            }

            /// <summary>A home's own cell. A whole block stays whole, whatever a home standing in it belongs to.</summary>
            public void SeedHome(long x, long z, int owner)
            {
                int c = CellAt(x, z);
                if (c < 0 || Owner[c] == kOutside || (m_Fixed[c] && Owner[c] != owner)) return;
                Claim(c, owner);
                m_Home[c] = m_Fixed[c] = true;
            }

            /// <summary>The land along one side of a street, in the given box.</summary>
            public void SeedFront(BlockGraph g, int halfEdge, int box, int owner)
            {
                int s = halfEdge >> 1, side = (halfEdge & 1) == 0 ? 1 : -1;
                for (int p = g.SubFirstPoint[s]; p < g.SubFirstPoint[s] + g.SubPointCount[s] - 1; p++)
                {
                    double dx = (double)g.PX[p + 1] - g.PX[p], dz = (double)g.PZ[p + 1] - g.PZ[p], length = Math.Sqrt(dx * dx + dz * dz);
                    if (length < 1) continue;
                    int steps = (int)Math.Ceiling(2 * length / Step);
                    for (int i = 0; i < steps; i++)
                    {
                        double t = (i + 0.5) / steps;
                        int c = CellAt((long)(g.PX[p] + t * dx - side * dz / length * kFrontDepthCm), (long)(g.PZ[p] + t * dz + side * dx / length * kFrontDepthCm));
                        if (c >= 0 && Owner[c] == kUnclaimed && m_Box[c] == box) Claim(c, owner);
                    }
                }
            }

            /// <summary>One cell for a precinct that has none, wherever it falls in the district.</summary>
            public void Seed(long x, long z, int owner)
            {
                int c = CellAt(x, z);
                if (c >= 0 && Owner[c] != kOutside) Claim(c, owner);
            }

            private void Claim(int cell, int owner)
            {
                if (Owner[cell] == kUnclaimed) SeedCount++;
                Owner[cell] = owner;
                m_Seed[cell] = true;
                m_Seeded.Add(owner);
            }

            private int CellAt(long x, long z)
            {
                int col = (int)Math.Floor((double)(x - X) / Step), row = (int)Math.Floor((double)(z - Z) / Step);
                return (uint)col < (uint)Width && (uint)row < (uint)Height ? row * Width + col : -1;
            }

            /// <summary>The cells whose centres lie inside the rings (even-odd).</summary>
            private IEnumerable<int> Inside(IReadOnlyList<int[]> rings)
            {
                int minZ = int.MaxValue, maxZ = int.MinValue;
                foreach (var ring in rings)
                    for (int i = 1; i < ring.Length; i += 2) { minZ = Math.Min(minZ, ring[i]); maxZ = Math.Max(maxZ, ring[i]); }
                int first = Math.Max(0, CentreIndex(minZ, Z)), end = Math.Min(Height, CentreIndex(maxZ, Z) + 1);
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
                        int left = Math.Max(0, CentreIndex(crossings[i], X)), right = Math.Min(Width, CentreIndex(crossings[i + 1], X));
                        for (int col = left; col < right; col++) yield return row * Width + col;
                    }
                }
            }

            /// <summary>The first cell whose centre is at or after <paramref name="point"/> along an axis starting at <paramref name="origin"/>.</summary>
            private int CentreIndex(double point, long origin) => (int)Math.Ceiling((point - origin) / Step - 0.5);

            /// <summary>Divides the shared blocks, each inside its own lines, and the open land; then what no seed of its own box
            /// reaches (land whose streets are all in another district) goes to the nearest precinct.</summary>
            public void Grow(BlockGraph graph)
            {
                var roads = GridScratch.Take(ref m_Scratch.Roads, Cells, true);
                for (int s = 0; s < graph.SubEdgeCount; s++)
                {
                    byte cost = graph.SubClass[s] == RoadClass.Highway || graph.SubClass[s] == RoadClass.Rail ? (byte)kBarrierCost : (byte)kRoadCost;
                    int end = graph.SubFirstPoint[s] + graph.SubPointCount[s] - 1;
                    for (int p = graph.SubFirstPoint[s]; p < end; p++) Mark(graph.PX[p], graph.PZ[p], graph.PX[p + 1], graph.PZ[p + 1], cost, roads);
                }

                Spread(roads, true);
                Spread(roads, false);
                // Cells no claimed cell can reach (grid slivers of a thin district) are left to the outline.
                for (int i = 0; i < Cells; i++)
                    if (Owner[i] == kUnclaimed) { Owner[i] = kOutside; Isolated++; }
            }

            /// <summary>Distance on the grid from every claimed cell (eight neighbours, 10 and 14 per step, plus a cost for
            /// touching a road), ties to the lower precinct index. Steps have few different costs, so a ring of buckets orders
            /// the cells; a cell's owner is final before its own bucket is read, whatever the order inside a bucket.</summary>
            private void Spread(byte[] roads, bool insideBoxes)
            {
                var distance = GridScratch.Take(ref m_Scratch.Distance, Cells, false);
                var buckets = m_Scratch.Buckets;
                foreach (var bucket in buckets) bucket.Clear();
                for (int i = 0; i < Cells; i++)
                {
                    distance[i] = Owner[i] >= 0 ? 0 : int.MaxValue;
                    if (Owner[i] >= 0 && BesideUnclaimed(i)) buckets[0].Add(i);
                }
                for (int cost = 0, empty = 0; empty < buckets.Length; cost++)
                {
                    var bucket = buckets[cost % buckets.Length];
                    empty = bucket.Count == 0 ? empty + 1 : 0;
                    foreach (int i in bucket)
                    {
                        if (distance[i] != cost) continue;
                        int owner = Owner[i], col = i % Width, row = i / Width;
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if ((dx | dy) == 0 || (uint)(col + dx) >= (uint)Width || (uint)(row + dy) >= (uint)Height) continue;
                                int next = i + dy * Width + dx;
                                if (Owner[next] == kOutside || distance[next] <= cost) continue;
                                if (insideBoxes && m_Box[next] != m_Box[i]) continue;
                                bool diagonal = dx != 0 && dy != 0;
                                int road = Math.Max(roads[i], roads[next]);
                                if (diagonal)
                                {
                                    int a = i + dx, b = i + dy * Width;
                                    if (Owner[a] == kOutside || Owner[b] == kOutside) continue;
                                    road = Math.Max(road, Math.Max(roads[a], roads[b]));
                                }
                                int nc = cost + (diagonal ? 14 : 10) + road;
                                if (nc > distance[next] || (nc == distance[next] && owner >= Owner[next])) continue;
                                if (Owner[next] == kUnclaimed) Grown++;
                                if (nc < distance[next]) buckets[nc % buckets.Length].Add(next);
                                distance[next] = nc;
                                Owner[next] = owner;
                            }
                    }
                    bucket.Clear();
                }
            }

            private bool BesideUnclaimed(int i)
            {
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int next = i + dy * Width + dx; // the outermost cells are always outside the district
                        if (next >= 0 && next < Cells && Owner[next] == kUnclaimed) return true;
                    }
                return false;
            }

            /// <summary>Each divided cell takes the owner most cells of its own box within 28 m have (its own on a tie), a few
            /// times over: fingers, notches and thin strips go, straight borders stay, and nothing crosses into another block.</summary>
            public void Smooth()
            {
                const int radius = kSmoothingRadius;
                var disc = new List<int>();
                for (int dy = -radius; dy <= radius; dy++)
                    for (int dx = -radius; dx <= radius; dx++)
                        if (dx * dx + dy * dy <= radius * radius + radius) disc.Add(dy * Width + dx);

                int highest = -1;
                for (int i = 0; i < Cells; i++) highest = Math.Max(highest, Owner[i]);
                var count = new int[highest + 1];
                var changes = new List<(int Cell, int Owner)>();
                var near = new List<int>();   // cells to look at: every cell within reach of a border
                var listed = GridScratch.Take(ref m_Scratch.Listed, Cells, true);
                void AddAround(int cell)
                {
                    int col = cell % Width, row = cell / Width;
                    for (int dy = -radius; dy <= radius; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            if ((uint)(col + dx) >= (uint)Width || (uint)(row + dy) >= (uint)Height) continue;
                            int c = cell + dy * Width + dx;
                            if (Owner[c] < 0 || m_Fixed[c] || listed[c]) continue;
                            listed[c] = true;
                            near.Add(c);
                        }
                }
                for (int i = 0; i + Width < Cells; i++)
                    if (Owner[i] >= 0 && (Owner[i + 1] >= 0 && Owner[i + 1] != Owner[i] || Owner[i + Width] >= 0 && Owner[i + Width] != Owner[i])) AddAround(i);

                for (int pass = 0; pass < kSmoothingPasses && near.Count > 0; pass++)
                {
                    changes.Clear();
                    foreach (int c in near)
                    {
                        listed[c] = false;
                        int col = c % Width, row = c / Width, best = Owner[c];
                        bool edge = col < radius || col >= Width - radius || row < radius || row >= Height - radius;
                        foreach (int o in disc)
                        {
                            int n = c + o;
                            if (edge && ((uint)n >= (uint)Cells || Math.Abs(n % Width - col) > radius)) continue;
                            if (Owner[n] >= 0 && m_Box[n] == m_Box[c]) count[Owner[n]]++;
                        }
                        int most = count[best];
                        foreach (int o in disc)
                        {
                            int n = c + o;
                            if (edge && ((uint)n >= (uint)Cells || Math.Abs(n % Width - col) > radius)) continue;
                            int owner = Owner[n];
                            if (owner < 0 || count[owner] == 0) continue;
                            if (count[owner] > most || (count[owner] == most && best != Owner[c] && owner < best)) { most = count[owner]; best = owner; }
                            count[owner] = 0;
                        }
                        if (best != Owner[c]) changes.Add((c, best));
                    }
                    near.Clear();
                    foreach (var (cell, owner) in changes) Owner[cell] = owner;
                    Smoothed += changes.Count;
                    foreach (var (cell, _) in changes) AddAround(cell);
                }
            }

            private void Mark(int x0, int z0, int x1, int z1, byte cost, byte[] mark)
            {
                if (Math.Max(x0, x1) < X || Math.Max(z0, z1) < Z || Math.Min(x0, x1) > X + (long)Width * Step || Math.Min(z0, z1) > Z + (long)Height * Step) return;
                double dx = (double)x1 - x0, dz = (double)z1 - z0;
                int steps = (int)Math.Max(1, Math.Ceiling(3 * Math.Max(Math.Abs(dx), Math.Abs(dz)) / Step));
                for (int s = 0; s <= steps; s++)
                {
                    double t = s / (double)steps;
                    int col = (int)Math.Floor((x0 + t * dx - X) / Step), row = (int)Math.Floor((z0 + t * dz - Z) / Step);
                    if ((uint)col < (uint)Width && (uint)row < (uint)Height) mark[row * Width + col] = Math.Max(mark[row * Width + col], cost);
                }
            }

            /// <summary>
            /// Each precinct keeps one 4-connected piece: the one with the most homes, then seed cells. Every other piece
            /// joins the neighbouring precinct it shares the most cell edges with (<see cref="MovedTo"/> tells which cells
            /// did), so no precinct is drawn in several pieces, not even one whose plan has an exclave.
            /// </summary>
            public void KeepOnePiece()
            {
                for (int pass = 0; pass < 4; pass++)
                {
                    var piece = GridScratch.Take(ref m_Scratch.Piece, Cells, false);
                    for (int i = 0; i < Cells; i++) piece[i] = -1;
                    var pieces = new List<(int Owner, int First, int Cells, int Seeds, int Homes)>();
                    var stack = new Stack<int>();
                    for (int start = 0; start < Cells; start++)
                    {
                        if (Owner[start] < 0 || piece[start] >= 0) continue;
                        int id = pieces.Count, owner = Owner[start], cells = 0, seeds = 0, homes = 0;
                        piece[start] = id;
                        stack.Push(start);
                        while (stack.Count > 0)
                        {
                            int c = stack.Pop();
                            cells++;
                            if (m_Seed[c]) seeds++;
                            if (m_Home[c]) homes++;
                            for (int k = 0; k < 4; k++)
                            {
                                int n = Neighbour4(c, k);
                                if (n >= 0 && piece[n] < 0 && Owner[n] == owner) { piece[n] = id; stack.Push(n); }
                            }
                        }
                        pieces.Add((owner, start, cells, seeds, homes));
                    }

                    var main = new Dictionary<int, int>();
                    for (int p = 0; p < pieces.Count; p++)
                    {
                        if (!main.TryGetValue(pieces[p].Owner, out int best)) { main[pieces[p].Owner] = p; continue; }
                        var a = pieces[p];
                        var b = pieces[best];
                        if (a.Homes != b.Homes ? a.Homes > b.Homes : a.Seeds != b.Seeds ? a.Seeds > b.Seeds : a.Cells > b.Cells) main[a.Owner] = p;
                    }

                    // Pieces that move: everything but each precinct's main piece.
                    var moves = new bool[pieces.Count];
                    bool any = false;
                    for (int p = 0; p < pieces.Count; p++)
                    {
                        moves[p] = main[pieces[p].Owner] != p;
                        any |= moves[p];
                    }
                    if (!any) return;

                    // One pass over the grid counts the cell edges each moving piece shares with each other precinct.
                    var shared = new Dictionary<long, int>();
                    for (int c = 0; c < Cells; c++)
                    {
                        int p = piece[c];
                        if (p < 0 || !moves[p]) continue;
                        for (int k = 0; k < 4; k++)
                        {
                            int n = Neighbour4(c, k);
                            if (n < 0 || Owner[n] < 0 || Owner[n] == Owner[c]) continue;
                            long key = ((long)p << 20) | (uint)Owner[n];
                            shared.TryGetValue(key, out int edges);
                            shared[key] = edges + 1;
                        }
                    }
                    var target = new int[pieces.Count];
                    var bestShared = new int[pieces.Count];
                    for (int p = 0; p < pieces.Count; p++) target[p] = pieces[p].Owner;
                    foreach (var kv in shared)
                    {
                        int p = (int)(kv.Key >> 20), owner = (int)(kv.Key & 0xFFFFF);
                        if (kv.Value > bestShared[p] || (kv.Value == bestShared[p] && owner < target[p])) { bestShared[p] = kv.Value; target[p] = owner; }
                    }
                    bool changed = false;
                    for (int p = 0; p < pieces.Count; p++)
                        if (moves[p] && target[p] != pieces[p].Owner) { changed = true; Joined++; }
                    if (!changed) return;
                    for (int c = 0; c < Cells; c++)
                    {
                        if (piece[c] < 0 || target[piece[c]] == Owner[c]) continue;
                        Owner[c] = target[piece[c]];
                        (m_Moved ?? (m_Moved = GridScratch.Take(ref m_Scratch.Moved, Cells, true)))[c] = true;
                    }
                }
            }

            /// <summary>Whether <see cref="KeepOnePiece"/> gave the cell at this point to another precinct, and whose it is.</summary>
            public bool MovedTo(long x, long z, out int owner)
            {
                int c = CellAt(x, z);
                owner = c >= 0 ? Owner[c] : kOutside;
                return m_Moved != null && c >= 0 && m_Moved[c];
            }

            public bool AnyMoved => m_Moved != null;

            /// <summary>The cell's k-th edge neighbour (k = 0..3: east, west, north, south), or -1 off the grid. A plain
            /// method rather than an iterator: it runs for every cell of every piece, and an iterator allocates per cell.</summary>
            private int Neighbour4(int c, int k)
            {
                int col = c % Width, row = c / Width;
                switch (k)
                {
                    case 0: return col + 1 < Width ? c + 1 : -1;
                    case 1: return col > 0 ? c - 1 : -1;
                    case 2: return row + 1 < Height ? c + Width : -1;
                    default: return row > 0 ? c - Width : -1;
                }
            }

            // ------------------------------------------------------------ tracing

            private const int E = 0, N = 1, W = 2, S = 3;

            private int L(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? Owner[y * Width + x] : kOutside;

            private bool HasEdge(int vx, int vy, int dir)
            {
                switch (dir)
                {
                    case E: return vx < Width && L(vx, vy - 1) != L(vx, vy);
                    case W: return vx > 0 && L(vx - 1, vy - 1) != L(vx - 1, vy);
                    case N: return vy < Height && L(vx - 1, vy) != L(vx, vy);
                    default: return vy > 0 && L(vx - 1, vy - 1) != L(vx, vy - 1);
                }
            }

            /// <summary>The cell on the left of the edge leaving vertex (vx, vy) in direction dir (and on its right).</summary>
            private int LeftOf(int vx, int vy, int dir) =>
                dir == E ? L(vx, vy) : dir == W ? L(vx - 1, vy - 1) : dir == N ? L(vx - 1, vy) : L(vx, vy - 1);

            private int RightOf(int vx, int vy, int dir) =>
                dir == E ? L(vx, vy - 1) : dir == W ? L(vx - 1, vy) : dir == N ? L(vx, vy) : L(vx - 1, vy - 1);

            private int EdgeId(int vx, int vy, int dir)
            {
                // Horizontal edges first, then vertical ones; each named from its west or south end.
                switch (dir)
                {
                    case E: return vy * Width + vx;
                    case W: return vy * Width + vx - 1;
                    case N: return (Height + 1) * Width + vy * (Width + 1) + vx;
                    default: return (Height + 1) * Width + (vy - 1) * (Width + 1) + vx;
                }
            }

            private static void Move(ref int vx, ref int vy, int dir)
            {
                if (dir == E) vx++; else if (dir == W) vx--; else if (dir == N) vy++; else vy--;
            }

            private int Degree(int vx, int vy)
            {
                int d = 0;
                for (int dir = 0; dir < 4; dir++) if (HasEdge(vx, vy, dir)) d++;
                return d;
            }

            private bool TouchesOutside(int vx, int vy) =>
                L(vx - 1, vy - 1) == kOutside || L(vx, vy - 1) == kOutside || L(vx - 1, vy) == kOutside || L(vx, vy) == kOutside;

            private struct Chain
            {
                public List<int> Vertices; // vertex ids (vy * (Width + 1) + vx)
                public int Left, Right, StartDir, EndDir;
                public bool Closed;
            }

            private struct Side
            {
                public int Start, End, StartDir, EndDir;
                public List<long> Points; // packed (x << 32 | (uint)z), cm
                public bool Closed;
            }

            public void Trace(PrecinctShapes shapes, RoadSnap snap)
            {
                var visited = GridScratch.Take(ref m_Scratch.Visited, (Height + 1) * Width + (Height + 1) * (Width + 1), true);
                var chains = new List<Chain>();

                // Chains between junctions (three or more labels meet), then closed loops with no junction.
                for (int vy = 0; vy <= Height; vy++)
                    for (int vx = 0; vx <= Width; vx++)
                    {
                        if (Degree(vx, vy) < 3) continue;
                        for (int dir = 0; dir < 4; dir++)
                            if (HasEdge(vx, vy, dir) && !visited[EdgeId(vx, vy, dir)]) chains.Add(Walk(vx, vy, dir, visited, false));
                    }
                for (int vy = 0; vy <= Height; vy++)
                    for (int vx = 0; vx <= Width; vx++)
                        for (int dir = 0; dir < 4; dir += 1)
                            if ((dir == E || dir == N) && HasEdge(vx, vy, dir) && !visited[EdgeId(vx, vy, dir)])
                                chains.Add(Walk(vx, vy, dir, visited, true));

                var cells = new Dictionary<int, int>();
                for (int i = 0; i < Cells; i++) if (Owner[i] >= 0) { cells.TryGetValue(Owner[i], out int k); cells[Owner[i]] = k + 1; }

                // Straightening a border or moving it onto a road can make it cross another, or flatten a precinct a few cells
                // wide. The borders that do are redrawn on the grid itself, then with their corners there too.
                var plain = new HashSet<int>();      // chains
                var plainCorners = new HashSet<int>(); // grid corners
                for (int round = 0; ; round++)
                {
                    int fallbacks = 0, broken = 0;
                    var lines = new List<long>[chains.Count];
                    var rings = Draw(chains, lines, plain, plainCorners, snap, ref fallbacks, ref broken);
                    var bad = round < 3 ? Misdrawn(chains, lines, rings, cells) : new HashSet<int>();
                    bool again = false;
                    foreach (int c in bad)
                    {
                        if (plain.Add(c)) { again = true; continue; }
                        again |= plainCorners.Add(chains[c].Vertices[0]);
                        again |= plainCorners.Add(chains[c].Vertices[chains[c].Vertices.Count - 1]);
                    }
                    if (again) continue;
                    shapes.PlainBorders += plain.Count;
                    shapes.OutlineFallbacks += fallbacks;
                    shapes.BrokenRings += broken;
                    foreach (var kv in rings) shapes.Rings[kv.Key].AddRange(kv.Value);
                    return;
                }
            }

            /// <summary>The borders to redraw: those that cross another line of the district, and all those of a precinct that
            /// lost more than half its area.</summary>
            private HashSet<int> Misdrawn(List<Chain> chains, List<long>[] lines, Dictionary<int, List<int[]>> rings, Dictionary<int, int> cells)
            {
                var bad = new HashSet<int>();
                bool Inner(int c) => chains[c].Left >= 0 && chains[c].Right >= 0;

                var segments = new List<(long X0, long X1, int Chain, int Index)>();
                for (int c = 0; c < lines.Length; c++)
                    for (int i = 0; i + 1 < lines[c].Count; i++)
                    {
                        long a = UnpackX(lines[c][i]), b = UnpackX(lines[c][i + 1]);
                        segments.Add((Math.Min(a, b), Math.Max(a, b), c, i));
                    }
                segments.Sort();
                for (int i = 0; i < segments.Count; i++)
                {
                    var s = segments[i];
                    long p = lines[s.Chain][s.Index], q = lines[s.Chain][s.Index + 1];
                    long z0 = Math.Min(UnpackZ(p), UnpackZ(q)), z1 = Math.Max(UnpackZ(p), UnpackZ(q));
                    for (int j = i + 1; j < segments.Count && segments[j].X0 <= s.X1; j++)
                    {
                        var t = segments[j];
                        if (!Inner(s.Chain) && !Inner(t.Chain)) continue;
                        long u = lines[t.Chain][t.Index], v = lines[t.Chain][t.Index + 1];
                        if (Math.Min(UnpackZ(u), UnpackZ(v)) > z1 || Math.Max(UnpackZ(u), UnpackZ(v)) < z0) continue;
                        if (!FixedGeometry.ProperCross(UnpackX(p), UnpackZ(p), UnpackX(q), UnpackZ(q), UnpackX(u), UnpackZ(u), UnpackX(v), UnpackZ(v))) continue;
                        if (Inner(s.Chain)) bad.Add(s.Chain);
                        if (Inner(t.Chain)) bad.Add(t.Chain);
                    }
                }

                foreach (var kv in cells)
                {
                    long area2 = 0;
                    if (rings.TryGetValue(kv.Key, out var list)) foreach (var ring in list) area2 += BlockGraph.RingArea2(ring);
                    if (area2 >= kv.Value * (long)Step * Step) continue; // half of twice the cells' area
                    for (int c = 0; c < chains.Count; c++) if (Inner(c) && (chains[c].Left == kv.Key || chains[c].Right == kv.Key)) bad.Add(c);
                }
                return bad;
            }

            /// <summary>Draws every chain as a line and joins them into each precinct's rings.</summary>
            private Dictionary<int, List<int[]>> Draw(List<Chain> chains, List<long>[] lines, HashSet<int> plain, HashSet<int> plainCorners, RoadSnap snap,
                ref int fallbacks, ref int broken)
            {
                // Shared corners: chain ends on the district's edge sit on its outline, the others on a road close by.
                int vw = Width + 1;
                var projected = new Dictionary<int, long>();
                long Corner(int vid)
                {
                    int vx = vid % vw, vy = vid / vw;
                    long x = X + (long)vx * Step, z = Z + (long)vy * Step;
                    if (!TouchesOutside(vx, vy))
                    {
                        if (!plainCorners.Contains(vid)) snap.Find(ref x, ref z);
                        return Pack(x, z);
                    }
                    if (!projected.TryGetValue(vid, out long p)) projected[vid] = p = Project(x, z, out _, out _);
                    return p;
                }

                var sides = new SortedDictionary<int, List<Side>>();
                void AddSide(int owner, Side side)
                {
                    if (owner < 0) return;
                    if (!sides.TryGetValue(owner, out var list)) sides[owner] = list = new List<Side>();
                    list.Add(side);
                }

                for (int i = 0; i < chains.Count; i++)
                {
                    var c = chains[i];
                    if (c.Left == kOutside || c.Right == kOutside)
                    {
                        if (c.Left == kOutside) c = Reversed(c);
                        var side = OutlineSide(c, Corner, ref fallbacks);
                        lines[i] = side.Points;
                        AddSide(c.Left, side);
                        continue;
                    }
                    var line = lines[i] = plain.Contains(i) ? GridLine(c, Corner) : Border(c, Corner, snap);
                    AddSide(c.Left, new Side { Start = c.Vertices[0], End = c.Vertices[c.Vertices.Count - 1], StartDir = c.StartDir, EndDir = c.EndDir, Points = line, Closed = c.Closed });
                    var back = new List<long>(line);
                    back.Reverse();
                    AddSide(c.Right, new Side { Start = c.Vertices[c.Vertices.Count - 1], End = c.Vertices[0], StartDir = (c.EndDir + 2) % 4, EndDir = (c.StartDir + 2) % 4, Points = back, Closed = c.Closed });
                }

                var rings = new Dictionary<int, List<int[]>>();
                foreach (var kv in sides) rings[kv.Key] = Assemble(kv.Value, ref broken);
                return rings;
            }

            private List<long> GridLine(Chain c, Func<int, long> corner)
            {
                int vw = Width + 1;
                var points = new List<long>(c.Vertices.Count);
                foreach (int vid in c.Vertices) points.Add(Pack(X + (long)(vid % vw) * Step, Z + (long)(vid / vw) * Step));
                if (!c.Closed)
                {
                    points[0] = corner(c.Vertices[0]);
                    points[points.Count - 1] = corner(c.Vertices[c.Vertices.Count - 1]);
                }
                return SimplifyChain(points, c.Closed, 1);
            }

            /// <summary>
            /// The line between two precincts. It goes through the middles of the grid's edges (a diagonal is then straight, not
            /// a staircase) and is simplified closely along a road and more freely elsewhere; its corners near a road then
            /// move onto it.
            /// </summary>
            private List<long> Border(Chain c, Func<int, long> corner, RoadSnap snap)
            {
                int vw = Width + 1, count = c.Vertices.Count;
                var points = new List<long>(count + 1);
                if (!c.Closed) points.Add(corner(c.Vertices[0]));
                for (int i = 0; i + 1 < count; i++)
                {
                    int a = c.Vertices[i], b = c.Vertices[i + 1];
                    points.Add(Pack(X + ((long)(a % vw) + b % vw) * Step / 2, Z + ((long)(a / vw) + b / vw) * Step / 2));
                }
                points.Add(c.Closed ? points[0] : corner(c.Vertices[count - 1]));

                long road = Step / 2, open = Step * 5L / 4;
                var tolerance = new long[points.Count];
                for (int i = 0; i < points.Count; i++)
                {
                    long x = UnpackX(points[i]), z = UnpackZ(points[i]);
                    tolerance[i] = snap.Find(ref x, ref z) ? road : open;
                }
                var kept = SimplifyChain(points, c.Closed, tolerance);
                for (int i = 0; i < kept.Count; i++)
                {
                    if (!c.Closed && (i == 0 || i == kept.Count - 1)) continue; // corners are placed already
                    long x = UnpackX(kept[i]), z = UnpackZ(kept[i]);
                    if (snap.Find(ref x, ref z)) kept[i] = Pack(x, z);
                }
                return SimplifyChain(kept, c.Closed, 100); // what snapping left on one straight road
            }

            private Chain Walk(int vx, int vy, int dir, bool[] visited, bool closedLoop)
            {
                int vw = Width + 1;
                var chain = new Chain { Vertices = new List<int> { vy * vw + vx }, Left = LeftOf(vx, vy, dir), Right = RightOf(vx, vy, dir), StartDir = dir };
                int sx = vx, sy = vy;
                while (true)
                {
                    visited[EdgeId(vx, vy, dir)] = true;
                    Move(ref vx, ref vy, dir);
                    chain.Vertices.Add(vy * vw + vx);
                    chain.EndDir = dir;
                    if (closedLoop ? (vx == sx && vy == sy) : Degree(vx, vy) >= 3) break;
                    int back = (dir + 2) % 4, next = -1;
                    for (int d = 0; d < 4; d++) if (d != back && HasEdge(vx, vy, d)) { next = d; break; }
                    if (next < 0) break; // can't happen on a closed grid: every corner has an even number of edges
                    dir = next;
                }
                chain.Closed = closedLoop;
                return chain;
            }

            private static Chain Reversed(Chain c)
            {
                var v = new List<int>(c.Vertices);
                v.Reverse();
                return new Chain { Vertices = v, Left = c.Right, Right = c.Left, StartDir = (c.EndDir + 2) % 4, EndDir = (c.StartDir + 2) % 4, Closed = c.Closed };
            }

            /// <summary>A precinct's side along the district's edge: the outline itself between the chain's two ends (counter-
            /// clockwise, the precinct on the left), or the whole outline for a closed loop. Keeps the grid's line when the
            /// outline path would be far longer than the grid's (a projection that slipped round a corner).</summary>
            private Side OutlineSide(Chain c, Func<int, long> corner, ref int fallbacks)
            {
                int vw = Width + 1;
                var grid = new List<long>(c.Vertices.Count);
                foreach (int vid in c.Vertices) grid.Add(Pack(X + (long)(vid % vw) * Step, Z + (long)(vid / vw) * Step));
                var side = new Side { Start = c.Vertices[0], End = c.Vertices[c.Vertices.Count - 1], StartDir = c.StartDir, EndDir = c.EndDir, Closed = c.Closed };
                int n = m_Outline.Length / 2;
                if (c.Closed && LoopArea2(grid) < 0)
                {
                    // Outside cells enclosed by the precinct (a grid sliver): a hole, kept on the grid.
                    side.Points = SimplifyChain(grid, true, Step * 3L / 4);
                    return side;
                }
                if (c.Closed)
                {
                    side.Points = new List<long>(n + 1);
                    for (int i = 0; i < n; i++) side.Points.Add(Pack(m_Outline[2 * i], m_Outline[2 * i + 1]));
                    side.Points.Add(side.Points[0]);
                    return side;
                }

                long a = corner(c.Vertices[0]), b = corner(c.Vertices[c.Vertices.Count - 1]);
                Project(UnpackX(a), UnpackZ(a), out int ea, out double ta);
                Project(UnpackX(b), UnpackZ(b), out int eb, out double tb);
                var path = new List<long> { a };
                double length = 0;
                long px = UnpackX(a), pz = UnpackZ(a);
                if (!(ea == eb && tb >= ta))
                {
                    for (int k = 1; k <= n; k++)
                    {
                        int i = (ea + k) % n; // vertex i starts edge i; edge ea ends at vertex ea + 1
                        long vx = m_Outline[2 * i], vz = m_Outline[2 * i + 1];
                        length += Math.Sqrt((double)(vx - px) * (vx - px) + (double)(vz - pz) * (vz - pz));
                        path.Add(Pack(vx, vz));
                        px = vx; pz = vz;
                        if (i == eb) break;
                    }
                }
                length += Math.Sqrt((double)(UnpackX(b) - px) * (UnpackX(b) - px) + (double)(UnpackZ(b) - pz) * (UnpackZ(b) - pz));
                path.Add(b);

                double gridLength = (c.Vertices.Count - 1) * (double)Step;
                if (length > 2 * gridLength + 4.0 * Step)
                {
                    fallbacks++;
                    grid[0] = a;
                    grid[grid.Count - 1] = b;
                    side.Points = SimplifyChain(grid, false, Step * 3L / 4);
                    return side;
                }
                side.Points = path;
                return side;
            }

            private static long LoopArea2(List<long> pts)
            {
                long sum = 0, rx = UnpackX(pts[0]), rz = UnpackZ(pts[0]);
                for (int i = 0; i + 1 < pts.Count; i++)
                    sum += (UnpackX(pts[i]) - rx) * (UnpackZ(pts[i + 1]) - rz) - (UnpackX(pts[i + 1]) - rx) * (UnpackZ(pts[i]) - rz);
                return sum;
            }

            /// <summary>The nearest point of the district outline to (x, z): the edge it lies on and how far along it.</summary>
            private long Project(long x, long z, out int edge, out double along)
            {
                int n = m_Outline.Length / 2;
                double best = double.MaxValue;
                edge = 0;
                along = 0;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    double d = FixedGeometry.SegmentDistanceSquared(x, z, m_Outline[2 * i], m_Outline[2 * i + 1], m_Outline[2 * j], m_Outline[2 * j + 1], out double t);
                    if (d < best) { best = d; edge = i; along = t; }
                }
                int e2 = (edge + 1) % n;
                long px = m_Outline[2 * edge] + (long)Math.Round(along * (m_Outline[2 * e2] - m_Outline[2 * edge]));
                long pz = m_Outline[2 * edge + 1] + (long)Math.Round(along * (m_Outline[2 * e2 + 1] - m_Outline[2 * edge + 1]));
                return Pack(px, pz);
            }

            /// <summary>Joins a precinct's sides into rings: at a corner shared with the precinct's other sides (a saddle of
            /// the grid), take the sharpest left turn, which keeps diagonal cells apart.</summary>
            private static List<int[]> Assemble(List<Side> list, ref int broken)
            {
                var rings = new List<int[]>();
                var used = new bool[list.Count];
                var byStart = new Dictionary<int, List<int>>();
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Closed) continue;
                    if (!byStart.TryGetValue(list[i].Start, out var l)) byStart[list[i].Start] = l = new List<int>();
                    l.Add(i);
                }
                for (int s0 = 0; s0 < list.Count; s0++)
                {
                    if (used[s0]) continue;
                    used[s0] = true;
                    var ring = new List<long>(list[s0].Points);
                    if (!list[s0].Closed)
                    {
                        int cur = s0, guard = 0;
                        bool closed = false;
                        while (guard++ <= list.Count)
                        {
                            int v = list[cur].End, best = -1, bestRank = 9;
                            if (byStart.TryGetValue(v, out var next))
                                foreach (int cand in next)
                                {
                                    if (used[cand] && cand != s0) continue;
                                    int turn = (list[cand].StartDir - list[cur].EndDir + 4) % 4;
                                    int rank = turn == 1 ? 0 : turn == 0 ? 1 : turn == 3 ? 2 : 3;
                                    if (rank < bestRank) { bestRank = rank; best = cand; }
                                }
                            if (best < 0) break;
                            if (best == s0) { closed = true; break; }
                            used[best] = true;
                            var pts = list[best].Points;
                            for (int k = 1; k < pts.Count; k++) ring.Add(pts[k]);
                            cur = best;
                        }
                        if (!closed) { broken++; continue; }
                    }
                    var xz = Clean(ring);
                    if (xz != null) rings.Add(xz);
                }
                return rings;
            }

            private static int[] Clean(List<long> ring)
            {
                var pts = new List<long>(ring.Count);
                foreach (long p in ring) if (pts.Count == 0 || pts[pts.Count - 1] != p) pts.Add(p);
                if (pts.Count > 1 && pts[0] == pts[pts.Count - 1]) pts.RemoveAt(pts.Count - 1);
                // Two borders that meet after running on the same road leave a spike: out along it and straight back.
                for (int i = 0, straight = 0; pts.Count >= 3 && straight < pts.Count;)
                {
                    int n = pts.Count;
                    i %= n;
                    long a = pts[(i + n - 1) % n], b = pts[i], c = pts[(i + 1) % n];
                    long ux = UnpackX(b) - UnpackX(a), uz = UnpackZ(b) - UnpackZ(a), vx = UnpackX(c) - UnpackX(b), vz = UnpackZ(c) - UnpackZ(b);
                    if (b != c && (FixedGeometry.Cross(ux, uz, vx, vz) != 0 || ux * vx + uz * vz > 0)) { i++; straight++; continue; }
                    pts.RemoveAt(i);
                    i += n - 2; // look at the point before again
                    straight = 0;
                }
                if (pts.Count < 3) return null;
                var xz = new int[pts.Count * 2];
                for (int i = 0; i < pts.Count; i++) { xz[2 * i] = (int)UnpackX(pts[i]); xz[2 * i + 1] = (int)UnpackZ(pts[i]); }
                return BlockGraph.RingArea2(xz) == 0 ? null : xz;
            }

            /// <summary>Douglas-Peucker with both ends fixed (a closed loop also keeps its farthest point).</summary>
            private static List<long> SimplifyChain(List<long> pts, bool closed, long tolerance)
            {
                var each = new long[pts.Count];
                for (int i = 0; i < each.Length; i++) each[i] = tolerance;
                return SimplifyChain(pts, closed, each);
            }

            /// <summary>The same with a tolerance per point: the point farthest off relative to its own is kept first.</summary>
            private static List<long> SimplifyChain(List<long> pts, bool closed, long[] tolerance)
            {
                int n = pts.Count;
                if (n <= 2) return new List<long>(pts);
                var keep = new bool[n];
                keep[0] = keep[n - 1] = true;
                if (closed)
                {
                    int far = 0;
                    double best = -1;
                    for (int i = 1; i < n - 1; i++)
                    {
                        double dx = UnpackX(pts[i]) - UnpackX(pts[0]), dz = UnpackZ(pts[i]) - UnpackZ(pts[0]);
                        if (dx * dx + dz * dz > best) { best = dx * dx + dz * dz; far = i; }
                    }
                    keep[far] = true;
                    Dp(pts, 0, far, tolerance, keep);
                    Dp(pts, far, n - 1, tolerance, keep);
                }
                else Dp(pts, 0, n - 1, tolerance, keep);
                var result = new List<long>();
                for (int i = 0; i < n; i++) if (keep[i]) result.Add(pts[i]);
                return result;
            }

            private static void Dp(List<long> pts, int a, int b, long[] tolerance, bool[] keep)
            {
                if (b - a < 2) return;
                long ax = UnpackX(pts[a]), az = UnpackZ(pts[a]), bx = UnpackX(pts[b]), bz = UnpackZ(pts[b]);
                double best = -1;
                int index = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double d = FixedGeometry.SegmentDistanceSquared(UnpackX(pts[i]), UnpackZ(pts[i]), ax, az, bx, bz, out _) / ((double)tolerance[i] * tolerance[i]);
                    if (d > best) { best = d; index = i; }
                }
                if (best <= 1) return;
                keep[index] = true;
                Dp(pts, a, index, tolerance, keep);
                Dp(pts, index, b, tolerance, keep);
            }

            private static long Pack(long x, long z) => (x << 32) | (uint)(int)z;
            private static long UnpackX(long p) => p >> 32;
            private static long UnpackZ(long p) => (int)(uint)p;
        }
    }
}
