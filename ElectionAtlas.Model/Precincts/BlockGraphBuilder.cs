using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace ElectionAtlas.Model.Precincts
{
    public sealed partial class BlockGraph
    {
        private sealed class Builder
        {
            private const int kMaxLoggedCases = 40;
            private const long kCrossCell = 6_400; // 64 m grid for the crossing check

            private readonly BlockGraph g;
            private readonly PrecinctInput input;
            private readonly BlockSettings s;
            private readonly BlockGraphStats stats;

            // Nodes: input nodes, then virtual crossing nodes.
            private readonly List<int> m_NodeX = new List<int>();
            private readonly List<int> m_NodeZ = new List<int>();

            // Surface edges before splitting ("wedges"), with their own copy of the polyline.
            private struct Wedge
            {
                public int Source, Start, End, First, Count;
                public RoadClass Class;
                public bool Raised;
            }

            private readonly List<Wedge> m_Wedges = new List<Wedge>();
            private readonly List<int> m_WX = new List<int>(), m_WZ = new List<int>();
            private readonly List<ushort> m_WT = new List<ushort>();
            private bool[] m_Dropped;

            private struct Split
            {
                public int Point;  // index of the segment's first point
                public long Frac;  // 1/65536ths along the segment
                public int Node;
                public int X, Z;
            }

            private List<Split>[] m_Splits;
            private readonly List<int> m_Excluded = new List<int>(); // input edges off the surface: bridges and tunnels

            // Sub-edge tangents (forward direction) for the angular sort.
            private int[] m_TanSX, m_TanSZ, m_TanEX, m_TanEZ;

            // Face bounding boxes, for nesting.
            private int[] m_FaceMinX, m_FaceMinZ, m_FaceMaxX, m_FaceMaxZ;

            // Sub-edges per input edge, in curve order.

            private int[] m_HomeVoters;
            private int[] m_HeHomeStart, m_HeHomes; // homes by half-edge (CSR)
            private int[] m_FaceUnitStart, m_FaceUnits;

            // Links found while building units (consecutive chunks, orphans).
            private readonly List<(int A, int B, LinkKind Kind)> m_PendingLinks = new List<(int, int, LinkKind)>();

            public Builder(BlockGraph graph)
            {
                g = graph;
                input = graph.Input;
                s = graph.Settings;
                stats = graph.Stats;
            }

            public void Run()
            {
                input.Validate();
                Stage("surface", ExtractSurface);
                Stage("crossings", FindCrossings);
                Stage("split and contract", SplitAndContract);
                Stage("half-edges", BuildHalfEdges);
                Stage("faces", TraceFaces);
                Stage("networks", ClassifyNetworks);
                Stage("nesting", NestNetworks);
                Stage("homes", PlaceHomes);
                Stage("districts", HalfEdgeDistricts);
                Stage("units", BuildUnits);
                Stage("links", BuildLinks);
            }

            private void Stage(string name, Action step)
            {
                var sw = Stopwatch.StartNew();
                step();
                stats.Timings.Add((name, sw.Elapsed.TotalMilliseconds));
            }

            private void Note(ref int counter, string message)
            {
                if (counter++ < kMaxLoggedCases) g.Log.Add(message);
                else if (counter == kMaxLoggedCases + 1) g.Log.Add("... (more cases not logged)");
            }

            // ------------------------------------------------------------ surface

            private void ExtractSurface()
            {
                stats.InputNodes = input.Nodes.Length;
                stats.InputEdges = input.Edges.Length;
                foreach (var n in input.Nodes) { m_NodeX.Add(n.X); m_NodeZ.Add(n.Z); }

                for (int e = 0; e < input.Edges.Length; e++)
                {
                    var edge = input.Edges[e];
                    if ((edge.Flags & RoadEdgeFlags.Owned) != 0 && !s.IncludeOwnedEdges)
                    {
                        stats.OwnedEdges++;
                        continue;
                    }
                    if (!edge.IsSurface)
                    {
                        m_Excluded.Add(e);
                        stats.ExcludedEdges++;
                        continue;
                    }

                    int first = m_WX.Count;
                    for (int i = 0; i < edge.PointCount; i++)
                    {
                        var p = input.Points[edge.FirstPoint + i];
                        int x = i == 0 ? m_NodeX[edge.Start] : i == edge.PointCount - 1 ? m_NodeX[edge.End] : p.X;
                        int z = i == 0 ? m_NodeZ[edge.Start] : i == edge.PointCount - 1 ? m_NodeZ[edge.End] : p.Z;
                        int last = m_WX.Count - 1;
                        bool duplicate = m_WX.Count > first && m_WX[last] == x && m_WZ[last] == z;
                        if (duplicate && i < edge.PointCount - 1) continue;
                        if (duplicate) { m_WT[last] = p.T; continue; } // the end point replaces an equal sample before it
                        m_WX.Add(x); m_WZ.Add(z); m_WT.Add(p.T);
                    }
                    if (m_WX.Count - first < 2) { m_WX.Add(m_WX[first]); m_WZ.Add(m_WZ[first]); m_WT.Add(65535); }

                    m_Wedges.Add(new Wedge
                    {
                        Source = e, Start = edge.Start, End = edge.End, First = first, Count = m_WX.Count - first,
                        Class = Classify(edge), Raised = (edge.Flags & RoadEdgeFlags.Raised) != 0,
                    });
                    stats.SurfaceEdges++;
                }
            }

            private RoadClass Classify(RoadEdge e)
            {
                if (e.Class != RoadClass.Local) return e.Class;
                if (s.ArterialMinWidthCm > 0 && e.WidthCm >= s.ArterialMinWidthCm) return RoadClass.Arterial;
                if (s.ArterialMinSpeed > 0 && e.SpeedLimit >= s.ArterialMinSpeed) return RoadClass.Arterial;
                return RoadClass.Local;
            }

            // ------------------------------------------------------------ crossings

            private struct CellEntry : IComparable<CellEntry>
            {
                public long Key;
                public int Seg;

                public int CompareTo(CellEntry other)
                {
                    int c = Key.CompareTo(other.Key);
                    return c != 0 ? c : Seg.CompareTo(other.Seg);
                }
            }

            private struct Crossing
            {
                public int W1, P1, W2, P2, X, Z;
                public long F1, F2;
            }

            /// <summary>
            /// Don't trust the flags alone: a grid-hashed pass over the sampled polylines finds surface edges that cross
            /// without sharing a node. A raised edge in such a crossing is dropped; otherwise a virtual node goes on both.
            /// </summary>
            private void FindCrossings()
            {
                int segCount = m_WX.Count - m_Wedges.Count;
                var segWedge = new int[segCount];
                var segPoint = new int[segCount];
                var entries = new List<CellEntry>(segCount * 2);
                int k = 0;
                for (int w = 0; w < m_Wedges.Count; w++)
                {
                    var we = m_Wedges[w];
                    for (int i = 0; i + 1 < we.Count; i++, k++)
                    {
                        segWedge[k] = w;
                        int a = we.First + i;
                        segPoint[k] = a;
                        long x0 = FloorDiv(Math.Min(m_WX[a], m_WX[a + 1]), kCrossCell), x1 = FloorDiv(Math.Max(m_WX[a], m_WX[a + 1]), kCrossCell);
                        long z0 = FloorDiv(Math.Min(m_WZ[a], m_WZ[a + 1]), kCrossCell), z1 = FloorDiv(Math.Max(m_WZ[a], m_WZ[a + 1]), kCrossCell);
                        for (long gx = x0; gx <= x1; gx++)
                        for (long gz = z0; gz <= z1; gz++)
                            entries.Add(new CellEntry { Key = CellKey(gx, gz), Seg = k });
                    }
                }
                entries.Sort();

                var crossings = new List<Crossing>();
                int touchLog = 0;
                for (int r = 0; r < entries.Count;)
                {
                    int end = r;
                    while (end < entries.Count && entries[end].Key == entries[r].Key) end++;
                    long key = entries[r].Key;
                    for (int i = r; i < end; i++)
                    for (int j = i + 1; j < end; j++)
                    {
                        int s1 = entries[i].Seg, s2 = entries[j].Seg;
                        int w1 = segWedge[s1], w2 = segWedge[s2];
                        if (w1 == w2) continue;
                        int a = segPoint[s1], b = segPoint[s2];
                        long ax0 = m_WX[a], az0 = m_WZ[a], ax1 = m_WX[a + 1], az1 = m_WZ[a + 1];
                        long bx0 = m_WX[b], bz0 = m_WZ[b], bx1 = m_WX[b + 1], bz1 = m_WZ[b + 1];
                        if (Math.Max(ax0, ax1) < Math.Min(bx0, bx1) || Math.Max(bx0, bx1) < Math.Min(ax0, ax1)
                            || Math.Max(az0, az1) < Math.Min(bz0, bz1) || Math.Max(bz0, bz1) < Math.Min(az0, az1))
                            continue;

                        if (FixedGeometry.ProperCross(ax0, az0, ax1, az1, bx0, bz0, bx1, bz1))
                        {
                            FixedGeometry.Intersect(ax0, az0, ax1, az1, bx0, bz0, bx1, bz1, out long f1, out long f2, out int x, out int z);
                            if (CellKey(FloorDiv(x, kCrossCell), FloorDiv(z, kCrossCell)) != key) continue; // counted in its own cell
                            crossings.Add(new Crossing { W1 = w1, P1 = a, F1 = Clamp(f1), W2 = w2, P2 = b, F2 = Clamp(f2), X = x, Z = z });
                        }
                        else
                        {
                            CountTouch(w1, a, w2, b, key, ref touchLog);
                            CountTouch(w2, b, w1, a, key, ref touchLog);
                        }
                    }
                    r = end;
                }

                // Raised edges in a crossing are dropped; crossings between two surface edges get a virtual node.
                m_Dropped = new bool[m_Wedges.Count];
                foreach (var c in crossings)
                {
                    if (m_Wedges[c.W1].Raised) m_Dropped[c.W1] = true;
                    if (m_Wedges[c.W2].Raised) m_Dropped[c.W2] = true;
                }

                m_Splits = new List<Split>[m_Wedges.Count];
                var virtualNodes = new Dictionary<long, int>();
                int crossLog = 0;
                foreach (var c in crossings)
                {
                    stats.CrossingsFound++;
                    var e1 = input.Edges[m_Wedges[c.W1].Source];
                    var e2 = input.Edges[m_Wedges[c.W2].Source];
                    bool raised = m_Wedges[c.W1].Raised || m_Wedges[c.W2].Raised;
                    if (raised)
                    {
                        stats.CrossingsDropped++;
                        Note(ref crossLog, $"[crossing] edges {e1.SourceId} and {e2.SourceId} cross without a node at ({c.X / 100.0:0.0}, {c.Z / 100.0:0.0}): dropped the raised one");
                        continue;
                    }
                    if (m_Dropped[c.W1] || m_Dropped[c.W2]) continue;

                    long posKey = ((long)c.X << 32) | (uint)c.Z;
                    if (!virtualNodes.TryGetValue(posKey, out int node))
                    {
                        node = m_NodeX.Count;
                        m_NodeX.Add(c.X); m_NodeZ.Add(c.Z);
                        virtualNodes[posKey] = node;
                    }
                    AddSplit(c.W1, new Split { Point = c.P1, Frac = c.F1, Node = node, X = c.X, Z = c.Z });
                    AddSplit(c.W2, new Split { Point = c.P2, Frac = c.F2, Node = node, X = c.X, Z = c.Z });
                    stats.CrossingsRepaired++;
                    Note(ref crossLog, $"[crossing] edges {e1.SourceId} and {e2.SourceId} cross without a node at ({c.X / 100.0:0.0}, {c.Z / 100.0:0.0}): inserted a node");
                }
                for (int w = 0; w < m_Dropped.Length; w++) if (m_Dropped[w]) stats.RaisedEdgesDropped++;
            }

            private static long Clamp(long frac) => frac < 1 ? 1 : frac > 65535 ? 65535 : frac;

            private void AddSplit(int w, Split split)
            {
                var list = m_Splits[w] ?? (m_Splits[w] = new List<Split>());
                foreach (var existing in list) if (existing.Node == split.Node) return;
                list.Add(split);
            }

            /// <summary>Counts an end of edge w1 lying inside a segment of w2 without a shared node (a T without a node).</summary>
            private void CountTouch(int w1, int a, int w2, int b, long key, ref int log)
            {
                var we = m_Wedges[w1];
                var other = m_Wedges[w2];
                for (int end = 0; end < 2; end++)
                {
                    int p = a + end;
                    int node = p == we.First ? we.Start : p == we.First + we.Count - 1 ? we.End : -1;
                    if (node < 0 || node == other.Start || node == other.End) continue;
                    long px = m_WX[p], pz = m_WZ[p];
                    long bx0 = m_WX[b], bz0 = m_WZ[b], bx1 = m_WX[b + 1], bz1 = m_WZ[b + 1];
                    if (FixedGeometry.Orient(bx0, bz0, bx1, bz1, px, pz) != 0) continue;
                    long dot0 = (px - bx0) * (bx1 - bx0) + (pz - bz0) * (bz1 - bz0);
                    long len2 = (bx1 - bx0) * (bx1 - bx0) + (bz1 - bz0) * (bz1 - bz0);
                    if (dot0 <= 0 || dot0 >= len2) continue;
                    if (CellKey(FloorDiv(px, kCrossCell), FloorDiv(pz, kCrossCell)) != key) continue;
                    stats.TouchesWithoutNode++;
                    Note(ref log, $"[crossing] edge {input.Edges[we.Source].SourceId} ends on edge {input.Edges[other.Source].SourceId} without a node at ({px / 100.0:0.0}, {pz / 100.0:0.0}) (not repaired)");
                }
            }

            // ------------------------------------------------------------ split and contract

            private void SplitAndContract()
            {
                var sStart = new List<int>(); var sEnd = new List<int>(); var sSource = new List<int>();
                var sClass = new List<RoadClass>(); var sFirst = new List<int>(); var sCount = new List<int>();
                var sT0 = new List<ushort>(); var sT1 = new List<ushort>(); var sLength = new List<int>();
                var tanSX = new List<int>(); var tanSZ = new List<int>(); var tanEX = new List<int>(); var tanEZ = new List<int>();
                var px = new List<int>(); var pz = new List<int>(); var pt = new List<ushort>();
                var cur = new List<(int x, int z, ushort t)>();

                for (int w = 0; w < m_Wedges.Count; w++)
                {
                    if (m_Dropped[w]) continue;
                    var we = m_Wedges[w];
                    var edge = input.Edges[we.Source];
                    var splits = m_Splits[w];
                    if (splits != null)
                        splits.Sort((a, b) => a.Point != b.Point ? a.Point.CompareTo(b.Point) : a.Frac != b.Frac ? a.Frac.CompareTo(b.Frac) : a.Node.CompareTo(b.Node));

                    int pieceStart = we.Start;
                    bool firstPiece = true;
                    int splitIndex = 0;
                    cur.Clear();
                    cur.Add((m_WX[we.First], m_WZ[we.First], m_WT[we.First]));
                    for (int i = 0; i + 1 < we.Count; i++)
                    {
                        int a = we.First + i;
                        while (splits != null && splitIndex < splits.Count && splits[splitIndex].Point == a)
                        {
                            var sp = splits[splitIndex++];
                            ushort t = (ushort)(m_WT[a] + (m_WT[a + 1] - m_WT[a]) * sp.Frac / 65536);
                            cur.Add((sp.X, sp.Z, t));
                            Emit(pieceStart, sp.Node, firstPiece, false);
                            pieceStart = sp.Node;
                            firstPiece = false;
                            cur.Clear();
                            cur.Add((sp.X, sp.Z, t));
                        }
                        cur.Add((m_WX[a + 1], m_WZ[a + 1], m_WT[a + 1]));
                    }
                    Emit(pieceStart, we.End, firstPiece, true);

                    void Emit(int from, int to, bool isFirst, bool isLast)
                    {
                        int first = px.Count;
                        long length = 0;
                        for (int i = 0; i < cur.Count; i++)
                        {
                            if (px.Count > first && px[px.Count - 1] == cur[i].x && pz[pz.Count - 1] == cur[i].z)
                            {
                                if (i == cur.Count - 1) pt[pt.Count - 1] = cur[i].t; // the end point keeps its own curve position
                                continue;
                            }
                            if (px.Count > first) length += FixedGeometry.Distance(px[px.Count - 1], pz[pz.Count - 1], cur[i].x, cur[i].z);
                            px.Add(cur[i].x); pz.Add(cur[i].z); pt.Add(cur[i].t);
                        }
                        if (px.Count - first < 2) { px.Add(px[first]); pz.Add(pz[first]); pt.Add(cur[cur.Count - 1].t); }
                        int n = px.Count - first;

                        sStart.Add(from); sEnd.Add(to); sSource.Add(we.Source); sClass.Add(we.Class);
                        sFirst.Add(first); sCount.Add(n);
                        sT0.Add(pt[first]); sT1.Add(pt[first + n - 1]);
                        sLength.Add(isFirst && isLast ? edge.LengthCm : (int)Math.Min(int.MaxValue, length));

                        bool useStart = isFirst && (edge.StartTanX != 0 || edge.StartTanZ != 0);
                        bool useEnd = isLast && (edge.EndTanX != 0 || edge.EndTanZ != 0);
                        tanSX.Add(useStart ? edge.StartTanX : px[first + 1] - px[first]);
                        tanSZ.Add(useStart ? edge.StartTanZ : pz[first + 1] - pz[first]);
                        tanEX.Add(useEnd ? edge.EndTanX : px[first + n - 1] - px[first + n - 2]);
                        tanEZ.Add(useEnd ? edge.EndTanZ : pz[first + n - 1] - pz[first + n - 2]);
                    }
                }

                // Contract edges shorter than the threshold, merging their nodes (the smallest index represents them).
                int nodeCount = m_NodeX.Count;
                var uf = new MinUnionFind(nodeCount);
                var keep = new bool[sStart.Count];
                int contractLog = 0;
                for (int e = 0; e < sStart.Count; e++)
                {
                    if (sLength[e] < s.ContractBelowCm)
                    {
                        uf.Union(sStart[e], sEnd[e]);
                        stats.ContractedEdges++;
                        Note(ref contractLog, $"[contract] edge {input.Edges[sSource[e]].SourceId} is {sLength[e]} cm long: merged its nodes");
                    }
                    else keep[e] = true;
                }

                m_NodeRep = new int[nodeCount];
                for (int v = 0; v < nodeCount; v++) m_NodeRep[v] = uf.Find(v);
                g.NodeCount = nodeCount;
                g.NodeX = m_NodeX.ToArray();
                g.NodeZ = m_NodeZ.ToArray();

                var map = new int[sStart.Count];
                int count = 0;
                for (int e = 0; e < sStart.Count; e++) map[e] = keep[e] ? count++ : -1;
                g.SubEdgeCount = count;
                g.SubStart = new int[count]; g.SubEnd = new int[count]; g.SubSource = new int[count]; g.SubClass = new RoadClass[count];
                g.SubFirstPoint = new int[count]; g.SubPointCount = new int[count]; g.SubT0 = new ushort[count]; g.SubT1 = new ushort[count];
                g.SubLength = new int[count];
                m_TanSX = new int[count]; m_TanSZ = new int[count]; m_TanEX = new int[count]; m_TanEZ = new int[count];
                g.PX = px.ToArray(); g.PZ = pz.ToArray(); g.PT = pt.ToArray();
                for (int e = 0; e < sStart.Count; e++)
                {
                    int i = map[e];
                    if (i < 0) continue;
                    int a = uf.Find(sStart[e]), b = uf.Find(sEnd[e]);
                    g.SubStart[i] = a; g.SubEnd[i] = b; g.SubSource[i] = sSource[e]; g.SubClass[i] = sClass[e];
                    g.SubFirstPoint[i] = sFirst[e]; g.SubPointCount[i] = sCount[e]; g.SubT0[i] = sT0[e]; g.SubT1[i] = sT1[e];
                    g.SubLength[i] = sLength[e];
                    m_TanSX[i] = tanSX[e]; m_TanSZ[i] = tanSZ[e]; m_TanEX[i] = tanEX[e]; m_TanEZ[i] = tanEZ[e];
                    // Snap the ends onto the (possibly merged) nodes, so faces close exactly.
                    int f = sFirst[e], last = f + sCount[e] - 1;
                    g.PX[f] = g.NodeX[a]; g.PZ[f] = g.NodeZ[a];
                    g.PX[last] = g.NodeX[b]; g.PZ[last] = g.NodeZ[b];
                }
                stats.SubEdges = count;

                // Sub-edges per input edge (they were emitted in curve order).
                g.m_SourceFirst = new int[input.Edges.Length];
                g.m_SourceCount = new int[input.Edges.Length];
                for (int i = 0; i < g.m_SourceFirst.Length; i++) g.m_SourceFirst[i] = -1;
                for (int i = 0; i < count; i++)
                {
                    int src = g.SubSource[i];
                    if (g.m_SourceFirst[src] < 0) g.m_SourceFirst[src] = i;
                    g.m_SourceCount[src]++;
                }
            }

            // ------------------------------------------------------------ half-edges

            /// <summary>
            /// At each node, outgoing half-edges sorted counter-clockwise by curve tangent (integer cross products), ties by
            /// the next polyline sample, then by index. next(h) is the outgoing half-edge immediately clockwise from twin(h)
            /// at h's end node, so every face lies on the left of its half-edges.
            /// </summary>
            private void BuildHalfEdges()
            {
                int e = g.SubEdgeCount, h = 2 * e;
                var tx = new long[h]; var tz = new long[h]; var sx = new long[h]; var sz = new long[h];
                for (int i = 0; i < e; i++)
                {
                    int f = g.SubFirstPoint[i], n = g.SubPointCount[i];
                    tx[2 * i] = m_TanSX[i]; tz[2 * i] = m_TanSZ[i];
                    tx[2 * i + 1] = -m_TanEX[i]; tz[2 * i + 1] = -m_TanEZ[i];
                    Sample(f, n, true, out sx[2 * i], out sz[2 * i]);
                    Sample(f, n, false, out sx[2 * i + 1], out sz[2 * i + 1]);
                    if (tx[2 * i] == 0 && tz[2 * i] == 0) { tx[2 * i] = sx[2 * i]; tz[2 * i] = sz[2 * i]; }
                    if (tx[2 * i + 1] == 0 && tz[2 * i + 1] == 0) { tx[2 * i + 1] = sx[2 * i + 1]; tz[2 * i + 1] = sz[2 * i + 1]; }
                }

                var degree = new int[g.NodeCount + 1];
                for (int i = 0; i < h; i++) degree[g.Origin(i) + 1]++;
                for (int v = 0; v < g.NodeCount; v++) degree[v + 1] += degree[v];
                var outStart = degree;
                var outList = new int[h];
                var fill = new int[g.NodeCount];
                for (int i = 0; i < h; i++)
                {
                    int v = g.Origin(i);
                    outList[outStart[v] + fill[v]++] = i;
                }

                Comparison<int> byAngle = (a, b) =>
                {
                    int c = FixedGeometry.CompareAngle(tx[a], tz[a], tx[b], tz[b]);
                    if (c != 0) return c;
                    c = FixedGeometry.CompareAngle(sx[a], sz[a], sx[b], sz[b]);
                    return c != 0 ? c : a.CompareTo(b);
                };
                var pos = new int[h];
                var scratch = new List<int>();
                for (int v = 0; v < g.NodeCount; v++)
                {
                    int from = outStart[v], to = outStart[v + 1];
                    if (to - from > 1)
                    {
                        scratch.Clear();
                        for (int i = from; i < to; i++) scratch.Add(outList[i]);
                        scratch.Sort(byAngle);
                        for (int i = from; i < to; i++) outList[i] = scratch[i - from];
                    }
                    for (int i = from; i < to; i++) pos[outList[i]] = i - from;
                }

                g.Next = new int[h];
                for (int i = 0; i < h; i++)
                {
                    int twin = i ^ 1;
                    int v = g.Origin(twin);
                    int deg = outStart[v + 1] - outStart[v];
                    g.Next[i] = outList[outStart[v] + (pos[twin] - 1 + deg) % deg];
                }
                m_OutStart = outStart;
                m_OutList = outList;
            }

            private int[] m_OutStart, m_OutList, m_NodeRep;

            /// <summary>The direction from a half-edge's start to the first polyline sample that differs from it.</summary>
            private void Sample(int first, int count, bool forward, out long dx, out long dz)
            {
                int origin = forward ? first : first + count - 1;
                for (int k = 1; k < count; k++)
                {
                    int p = forward ? first + k : first + count - 1 - k;
                    dx = g.PX[p] - g.PX[origin];
                    dz = g.PZ[p] - g.PZ[origin];
                    if (dx != 0 || dz != 0) return;
                }
                dx = 1; dz = 0;
            }

            // ------------------------------------------------------------ faces

            private void TraceFaces()
            {
                int h = 2 * g.SubEdgeCount;
                g.FaceOf = new int[h];
                for (int i = 0; i < h; i++) g.FaceOf[i] = -1;
                var faceFirst = new List<int>();
                var faceHalfEdges = new List<int>(h);
                var area = new List<long>();
                var minX = new List<int>(); var minZ = new List<int>(); var maxX = new List<int>(); var maxZ = new List<int>();

                for (int start = 0; start < h; start++)
                {
                    if (g.FaceOf[start] >= 0) continue;
                    int f = faceFirst.Count;
                    faceFirst.Add(faceHalfEdges.Count);
                    long rx = g.NodeX[g.Origin(start)], rz = g.NodeZ[g.Origin(start)];
                    long sum = 0;
                    int bx0 = int.MaxValue, bz0 = int.MaxValue, bx1 = int.MinValue, bz1 = int.MinValue;
                    int cur = start, guard = 0;
                    do
                    {
                        g.FaceOf[cur] = f;
                        faceHalfEdges.Add(cur);
                        int s0 = cur >> 1, first = g.SubFirstPoint[s0], n = g.SubPointCount[s0];
                        bool fwd = (cur & 1) == 0;
                        for (int k = 0; k + 1 < n; k++)
                        {
                            int p = fwd ? first + k : first + n - 1 - k;
                            int q = fwd ? p + 1 : p - 1;
                            sum += (g.PX[p] - rx) * (g.PZ[q] - rz) - (g.PX[q] - rx) * (g.PZ[p] - rz);
                            if (g.PX[p] < bx0) bx0 = g.PX[p];
                            if (g.PX[p] > bx1) bx1 = g.PX[p];
                            if (g.PZ[p] < bz0) bz0 = g.PZ[p];
                            if (g.PZ[p] > bz1) bz1 = g.PZ[p];
                        }
                        cur = g.Next[cur];
                        if (++guard > h) throw new InvalidOperationException("A face cycle did not close.");
                    } while (cur != start);
                    area.Add(sum);
                    minX.Add(bx0); minZ.Add(bz0); maxX.Add(bx1); maxZ.Add(bz1);
                }
                faceFirst.Add(faceHalfEdges.Count);

                g.FaceCount = area.Count;
                g.FaceFirst = faceFirst.ToArray();
                g.FaceHalfEdges = faceHalfEdges.ToArray();
                g.FaceArea2 = area.ToArray();
                m_FaceMinX = minX.ToArray(); m_FaceMinZ = minZ.ToArray(); m_FaceMaxX = maxX.ToArray(); m_FaceMaxZ = maxZ.ToArray();
                stats.Faces = g.FaceCount;
            }

            // ------------------------------------------------------------ networks

            // Signed twice-area is stored in squared centimetres. A face under one square metre cannot be
            // a city block, and the sign of that little area can flip when shared samples are snapped.
            private const long kMinFaceArea2 = 20_000;

            private void ClassifyNetworks()
            {
                var uf = new MinUnionFind(g.NodeCount);
                for (int e = 0; e < g.SubEdgeCount; e++) uf.Union(g.SubStart[e], g.SubEnd[e]);
                var netOfRoot = new Dictionary<int, int>();
                var nodeNet = new int[g.NodeCount];
                var hasEdge = new bool[g.NodeCount];
                for (int e = 0; e < g.SubEdgeCount; e++) { hasEdge[g.SubStart[e]] = true; hasEdge[g.SubEnd[e]] = true; }
                for (int v = 0; v < g.NodeCount; v++)
                {
                    nodeNet[v] = -1;
                    if (!hasEdge[v]) continue;
                    int root = uf.Find(v);
                    if (!netOfRoot.TryGetValue(root, out int net)) netOfRoot[root] = net = netOfRoot.Count;
                    nodeNet[v] = net;
                }
                m_NodeNetwork = nodeNet;
                g.NetworkCount = netOfRoot.Count;
                stats.Networks = g.NetworkCount;

                g.FaceNetwork = new int[g.FaceCount];
                var outer = new int[g.NetworkCount];
                var faces = new int[g.NetworkCount];
                for (int n = 0; n < outer.Length; n++) outer[n] = -1;
                for (int f = 0; f < g.FaceCount; f++)
                {
                    int net = nodeNet[g.Origin(g.FaceHalfEdges[g.FaceFirst[f]])];
                    g.FaceNetwork[f] = net;
                    faces[net]++;
                    long area = g.FaceArea2[f];
                    if (area <= -kMinFaceArea2 && (outer[net] < 0 || area < g.FaceArea2[outer[net]]))
                        outer[net] = f;
                }

                // Keep ordinary blocks when an extra clockwise face appears. Only that face degrades to
                // street-side pieces, so its homes and connections stay available without drawing a polygon.
                var anomalous = new int[g.NetworkCount];
                g.FaceKinds = new FaceKind[g.FaceCount];
                g.FaceIsRing = new bool[g.FaceCount];
                for (int f = 0; f < g.FaceCount; f++)
                {
                    int net = g.FaceNetwork[f];
                    long area = g.FaceArea2[f];
                    FaceKind kind;
                    if (f == outer[net]) { kind = FaceKind.Outer; stats.OuterCycles++; }
                    else if (area >= kMinFaceArea2) { kind = FaceKind.Block; stats.Blocks++; }
                    else if (area <= -kMinFaceArea2) { kind = FaceKind.Anomalous; anomalous[net]++; stats.AnomalousFaces++; }
                    else if (faces[net] == 1) { kind = FaceKind.Outline; stats.Outlines++; }
                    else { kind = FaceKind.Sliver; stats.Slivers++; }
                    g.FaceKinds[f] = kind;
                    g.FaceIsRing[f] = kind != FaceKind.Block;
                }

                g.NetworkConsistent = new bool[g.NetworkCount];
                g.NetworkLoopFree = new bool[g.NetworkCount];
                g.NetworkContainer = new int[g.NetworkCount];
                int log = 0;
                for (int n = 0; n < g.NetworkCount; n++)
                {
                    g.NetworkContainer[n] = -1;
                    g.NetworkLoopFree[n] = faces[n] == 1 && outer[n] < 0;
                    g.NetworkConsistent[n] = g.NetworkLoopFree[n] || (outer[n] >= 0 && anomalous[n] == 0);
                    if (!g.NetworkConsistent[n])
                    {
                        stats.InconsistentNetworks++;
                        Note(ref log, $"[network] network {n}: outer face {outer[n]}, {anomalous[n]} extra clockwise faces handled as street-side pieces");
                    }
                    if (g.NetworkLoopFree[n]) stats.LoopFreeNetworks++;
                }

            }

            private int[] m_NodeNetwork;

            /// <summary>A network inside another network's block goes to the smallest block that contains it.</summary>
            private void NestNetworks()
            {
                var firstNode = new int[g.NetworkCount];
                for (int n = 0; n < g.NetworkCount; n++) firstNode[n] = -1;
                for (int v = 0; v < g.NodeCount; v++)
                {
                    int net = m_NodeNetwork[v];
                    if (net >= 0 && firstNode[net] < 0) firstNode[net] = v;
                }

                var blockFaces = new List<int>();
                for (int f = 0; f < g.FaceCount; f++) if (!g.FaceIsRing[f]) blockFaces.Add(f);
                var ringX = new List<int>();
                for (int n = 0; n < g.NetworkCount; n++)
                {
                    long px = g.NodeX[firstNode[n]], pz = g.NodeZ[firstNode[n]];
                    int best = -1;
                    foreach (int f in blockFaces)
                    {
                        if (g.FaceNetwork[f] == n) continue;
                        if (px < m_FaceMinX[f] || px > m_FaceMaxX[f] || pz < m_FaceMinZ[f] || pz > m_FaceMaxZ[f]) continue;
                        if (best >= 0 && g.FaceArea2[f] >= g.FaceArea2[best]) continue;
                        if (FacePolygonContains(f, px, pz, ringX)) best = f;
                    }
                    g.NetworkContainer[n] = best;
                    if (best >= 0) stats.NestedNetworks++;
                }
            }

            private bool FacePolygonContains(int f, long px, long pz, List<int> xz)
            {
                xz.Clear();
                for (int i = g.FaceFirst[f]; i < g.FaceFirst[f + 1]; i++)
                {
                    g.HalfEdgePoints(g.FaceHalfEdges[i], xz);
                    xz.RemoveRange(xz.Count - 2, 2);
                }
                int n = xz.Count / 2;
                var xs = new int[n]; var zs = new int[n];
                for (int i = 0; i < n; i++) { xs[i] = xz[2 * i]; zs[i] = xz[2 * i + 1]; }
                return FixedGeometry.InPolygon(px, pz, xs, zs, 0, n);
            }

            // ------------------------------------------------------------ homes

            private void PlaceHomes()
            {
                int homes = input.Homes.Length;
                g.HomeHalfEdge = new int[homes];
                g.HomeUnit = new int[homes];
                m_HomeVoters = new int[homes];
                stats.Homes = homes;
                int log = 0;
                for (int i = 0; i < homes; i++)
                {
                    var home = input.Homes[i];
                    int voters = 0;
                    for (int k = 0; k < home.SlotCount; k++) voters += input.Slots[home.FirstSlot + k].Count;
                    m_HomeVoters[i] = voters;
                    stats.Voters += voters;
                    if (home.District < 0) stats.VotersOutside += voters;

                    bool fromPolyline = false;
                    int h = home.Edge >= 0 ? HalfEdgeAt(home.Edge, home.T, home.Side, home.X, home.Z, out fromPolyline) : -1;
                    if (h >= 0)
                    {
                        stats.HomesOnEdge++;
                        if (fromPolyline) stats.HomesSideFromPolyline++;
                    }
                    else
                    {
                        h = g.NearestHalfEdge(home.X, home.Z);
                        if (h >= 0) stats.HomesByFallback++;
                        else
                        {
                            stats.HomesUnplaced++;
                            stats.VotersUnplaced += voters;
                            Note(ref log, $"[home] building {home.SourceId} at ({home.X / 100.0:0}, {home.Z / 100.0:0}) has no road within 1 km: left out");
                        }
                    }
                    g.HomeHalfEdge[i] = h;
                    g.HomeUnit[i] = -1;
                }

                g.CandidateHalfEdge = new int[input.Candidates.Length];
                g.CandidateUnit = new int[input.Candidates.Length];
                stats.Candidates = input.Candidates.Length;
                for (int i = 0; i < input.Candidates.Length; i++)
                {
                    var c = input.Candidates[i];
                    int h = c.Edge >= 0 ? HalfEdgeAt(c.Edge, c.T, c.Side, c.X, c.Z, out _) : -1;
                    if (h < 0) h = g.NearestHalfEdge(c.X, c.Z);
                    g.CandidateHalfEdge[i] = h;
                    g.CandidateUnit[i] = -1;
                }

                // Homes by half-edge.
                int hCount = 2 * g.SubEdgeCount;
                m_HeHomeStart = new int[hCount + 1];
                for (int i = 0; i < homes; i++) if (g.HomeHalfEdge[i] >= 0) m_HeHomeStart[g.HomeHalfEdge[i] + 1]++;
                for (int i = 0; i < hCount; i++) m_HeHomeStart[i + 1] += m_HeHomeStart[i];
                m_HeHomes = new int[m_HeHomeStart[hCount]];
                var fill = new int[hCount];
                for (int i = 0; i < homes; i++)
                {
                    int h = g.HomeHalfEdge[i];
                    if (h >= 0) m_HeHomes[m_HeHomeStart[h] + fill[h]++] = i;
                }
            }

            /// <summary>The half-edge a building on input edge e at curve parameter t faces, or -1 when that edge isn't on the
            /// surface any more (off the ground, dropped, or contracted).</summary>
            private int HalfEdgeAt(int e, ushort t, sbyte side, int x, int z, out bool sideFromPolyline)
            {
                sideFromPolyline = false;
                int first = g.m_SourceFirst[e], count = g.m_SourceCount[e];
                if (first < 0 || count == 0) return -1;
                int sub = first;
                int bestGap = int.MaxValue;
                for (int i = first; i < first + count; i++)
                {
                    int gap = t < g.SubT0[i] ? g.SubT0[i] - t : t > g.SubT1[i] ? t - g.SubT1[i] : 0;
                    if (gap < bestGap) { bestGap = gap; sub = i; }
                    if (gap == 0) break;
                }

                int resolved = side;
                if (resolved < 0)
                {
                    sideFromPolyline = true;
                    int f = g.SubFirstPoint[sub], n = g.SubPointCount[sub];
                    int k = 0;
                    while (k + 2 < n && g.PT[f + k + 1] < t) k++;
                    long ax = g.PX[f + k], az = g.PZ[f + k], bx = g.PX[f + k + 1], bz = g.PZ[f + k + 1];
                    long span = g.PT[f + k + 1] - g.PT[f + k];
                    long into = span > 0 ? Math.Max(0, Math.Min(span, t - g.PT[f + k])) : 0;
                    long cx = span > 0 ? ax + (bx - ax) * into / span : ax, cz = span > 0 ? az + (bz - az) * into / span : az;
                    resolved = StreetSide.Of(bx - ax, bz - az, x - cx, z - cz);
                }
                return 2 * sub + (resolved == StreetSide.Left ? 0 : 1);
            }

            // ------------------------------------------------------------ districts

            private int[] m_DistrictXs, m_DistrictZs;

            /// <summary>Each half-edge's district: the one most of its homes' voters live in, else the district containing a
            /// point 1 m to its left (inside its block), else -1.</summary>
            private void HalfEdgeDistricts()
            {
                int nd = input.Districts.Length;
                m_DistrictXs = new int[input.RingPoints.Length];
                m_DistrictZs = new int[input.RingPoints.Length];
                for (int i = 0; i < input.RingPoints.Length; i++) { m_DistrictXs[i] = input.RingPoints[i].X; m_DistrictZs[i] = input.RingPoints[i].Z; }
                var bx0 = new int[nd]; var bz0 = new int[nd]; var bx1 = new int[nd]; var bz1 = new int[nd];
                for (int d = 0; d < nd; d++)
                {
                    var di = input.Districts[d];
                    bx0[d] = bz0[d] = int.MaxValue; bx1[d] = bz1[d] = int.MinValue;
                    for (int i = 0; i < di.RingPointCount; i++)
                    {
                        var p = input.RingPoints[di.FirstRingPoint + i];
                        bx0[d] = Math.Min(bx0[d], p.X); bx1[d] = Math.Max(bx1[d], p.X);
                        bz0[d] = Math.Min(bz0[d], p.Z); bz1[d] = Math.Max(bz1[d], p.Z);
                    }
                }

                int hCount = 2 * g.SubEdgeCount;
                g.DistrictOf = new int[hCount];
                var weight = new Dictionary<int, long>();
                for (int h = 0; h < hCount; h++)
                {
                    int from = m_HeHomeStart[h], to = m_HeHomeStart[h + 1];
                    if (to > from)
                    {
                        weight.Clear();
                        long total = 0;
                        for (int i = from; i < to; i++)
                        {
                            int home = m_HeHomes[i];
                            total += m_HomeVoters[home];
                        }
                        for (int i = from; i < to; i++)
                        {
                            int home = m_HeHomes[i];
                            int d = input.Homes[home].District;
                            weight.TryGetValue(d, out long w);
                            weight[d] = w + (total > 0 ? m_HomeVoters[home] : 1);
                        }
                        int best = int.MinValue;
                        long bestW = -1;
                        foreach (var kv in weight)
                            if (kv.Value > bestW || (kv.Value == bestW && kv.Key < best)) { best = kv.Key; bestW = kv.Value; }
                        g.DistrictOf[h] = best;
                        continue;
                    }

                    g.HalfEdgeMidpoint(h, out long mx, out long mz, out long dx, out long dz);
                    long len = FixedGeometry.ISqrt(dx * dx + dz * dz);
                    long px = len > 0 ? mx - dz * 100 / len : mx, pz = len > 0 ? mz + dx * 100 / len : mz;
                    g.DistrictOf[h] = DistrictAt(px, pz, bx0, bz0, bx1, bz1);
                }
            }

            private int DistrictAt(long x, long z, int[] bx0, int[] bz0, int[] bx1, int[] bz1)
            {
                for (int d = 0; d < input.Districts.Length; d++)
                {
                    if (x < bx0[d] || x > bx1[d] || z < bz0[d] || z > bz1[d]) continue;
                    var di = input.Districts[d];
                    if (FixedGeometry.InPolygon(x, z, m_DistrictXs, m_DistrictZs, di.FirstRingPoint, di.RingPointCount)) return d;
                }
                return -1;
            }

            // ------------------------------------------------------------ units

            private readonly List<BlockUnit> m_Units = new List<BlockUnit>();
            private readonly List<int> m_UnitHalfEdges = new List<int>();

            private void BuildUnits()
            {
                int hCount = 2 * g.SubEdgeCount;
                g.UnitOf = new int[hCount];
                for (int i = 0; i < hCount; i++) g.UnitOf[i] = -1;
                var homeTarget = new int[input.Homes.Length]; // the half-edge a home's voters count on (same district), or -1
                for (int i = 0; i < homeTarget.Length; i++) homeTarget[i] = -1;
                var heVoters = new long[hCount];
                var orphanHomes = new Dictionary<long, List<int>>(); // (face, district) -> homes
                var faceUnitLists = new List<int>[g.FaceCount];

                var order = new List<int>();
                var posInOrder = new Dictionary<int, int>();
                var byDistrict = new SortedDictionary<int, List<int>>(); // district -> positions in order
                int minorityLog = 0;

                for (int f = 0; f < g.FaceCount; f++)
                {
                    // Canonical start: the leftmost (then lowest) origin node, preferring a half-edge that isn't a bridge.
                    int first = g.FaceFirst[f], n = g.FaceFirst[f + 1] - first;
                    int startIndex = 0;
                    for (int i = 1; i < n; i++)
                        if (StartKeyLess(g.FaceHalfEdges[first + i], g.FaceHalfEdges[first + startIndex], f)) startIndex = i;
                    order.Clear();
                    posInOrder.Clear();
                    for (int i = 0; i < n; i++)
                    {
                        int h = g.FaceHalfEdges[first + (startIndex + i) % n];
                        posInOrder[h] = i;
                        order.Add(h);
                    }

                    byDistrict.Clear();
                    for (int i = 0; i < n; i++)
                    {
                        int d = g.DistrictOf[order[i]];
                        if (!byDistrict.TryGetValue(d, out var list)) byDistrict[d] = list = new List<int>();
                        list.Add(i);
                    }

                    // Homes go by their own district: onto the nearest street side of their block in that district.
                    for (int i = 0; i < n; i++)
                    {
                        int h = order[i];
                        for (int k = m_HeHomeStart[h]; k < m_HeHomeStart[h + 1]; k++)
                        {
                            int home = m_HeHomes[k];
                            int d = input.Homes[home].District;
                            if (d == g.DistrictOf[h]) { homeTarget[home] = h; heVoters[h] += m_HomeVoters[home]; continue; }
                            stats.MinorityHomes++;
                            if (byDistrict.TryGetValue(d, out var positions))
                            {
                                int best = positions[0], bestGap = int.MaxValue;
                                foreach (int p in positions)
                                {
                                    int gap = Math.Abs(p - i);
                                    gap = Math.Min(gap, n - gap);
                                    if (gap < bestGap) { bestGap = gap; best = p; }
                                }
                                homeTarget[home] = order[best];
                                heVoters[order[best]] += m_HomeVoters[home];
                            }
                            else
                            {
                                long key = ((long)f << 32) | (uint)(d + 1);
                                if (!orphanHomes.TryGetValue(key, out var homes)) orphanHomes[key] = homes = new List<int>();
                                homes.Add(home);
                                Note(ref minorityLog, $"[home] building {input.Homes[home].SourceId} is in district {d} but its block has no street side there: placed on its own");
                            }
                        }
                    }

                    var unitsOfFace = faceUnitLists[f] = new List<int>();
                    bool ring = g.FaceIsRing[f];
                    foreach (var kv in byDistrict)
                    {
                        var positions = kv.Value;
                        var chunks = Chunk(order, positions, heVoters, ring, out var chunkLinks);
                        int firstUnit = m_Units.Count;
                        UnitKind kind = ring ? UnitKind.Ring : chunks.Count > 1 ? UnitKind.BlockChunk : UnitKind.Block;
                        foreach (var chunk in chunks)
                        {
                            int u = m_Units.Count;
                            int firstHe = m_UnitHalfEdges.Count;
                            long length = 0;
                            foreach (int h in chunk)
                            {
                                g.UnitOf[h] = u;
                                m_UnitHalfEdges.Add(h);
                                length += g.SubLength[h >> 1];
                            }
                            m_Units.Add(new BlockUnit
                            {
                                District = kv.Key, Kind = kind, Face = f, LengthCm = length,
                                FirstHalfEdge = firstHe, HalfEdgeCount = chunk.Count,
                            });
                            unitsOfFace.Add(u);
                        }
                        foreach (var link in chunkLinks) m_PendingLinks.Add((firstUnit + link.A, firstUnit + link.B, LinkKind.Chunk));
                    }
                }

                // Homes -> units; polling candidates -> the unit of their street side.
                for (int i = 0; i < homeTarget.Length; i++)
                    if (homeTarget[i] >= 0) g.HomeUnit[i] = g.UnitOf[homeTarget[i]];
                for (int i = 0; i < g.CandidateHalfEdge.Length; i++)
                {
                    int h = g.CandidateHalfEdge[i];
                    g.CandidateUnit[i] = h >= 0 ? g.UnitOf[h] : -1;
                    if (g.CandidateUnit[i] >= 0) stats.CandidatesPlaced++;
                }

                // Orphans: one unit per (block, district), linked across the street when the unit there is in its district.
                var orphanKeys = new List<long>(orphanHomes.Keys);
                orphanKeys.Sort();
                foreach (long key in orphanKeys)
                {
                    int f = (int)(key >> 32), d = (int)(uint)key - 1;
                    int u = m_Units.Count;
                    m_Units.Add(new BlockUnit { District = d, Kind = UnitKind.Orphan, Face = f, FirstHalfEdge = m_UnitHalfEdges.Count });
                    faceUnitLists[f].Add(u);
                    foreach (int home in orphanHomes[key])
                    {
                        g.HomeUnit[home] = u;
                        int across = g.UnitOf[g.HomeHalfEdge[home] ^ 1];
                        if (across >= 0 && m_Units[across].District == d) m_PendingLinks.Add((u, across, LinkKind.Orphan));
                    }
                }

                g.Units = m_Units.ToArray();
                g.UnitHalfEdges = m_UnitHalfEdges.ToArray();
                FinishUnits();

                m_FaceUnitStart = new int[g.FaceCount + 1];
                for (int f = 0; f < g.FaceCount; f++) m_FaceUnitStart[f + 1] = m_FaceUnitStart[f] + faceUnitLists[f].Count;
                m_FaceUnits = new int[m_FaceUnitStart[g.FaceCount]];
                for (int f = 0; f < g.FaceCount; f++) faceUnitLists[f].CopyTo(m_FaceUnits, m_FaceUnitStart[f]);
            }

            private bool StartKeyLess(int a, int b, int face)
            {
                int va = g.Origin(a), vb = g.Origin(b);
                if (g.NodeX[va] != g.NodeX[vb]) return g.NodeX[va] < g.NodeX[vb];
                if (g.NodeZ[va] != g.NodeZ[vb]) return g.NodeZ[va] < g.NodeZ[vb];
                if (va != vb) return va < vb;
                bool ba = g.IsBridgeOf(a, face), bb = g.IsBridgeOf(b, face);
                if (ba != bb) return !ba;
                return a < b;
            }

            /// <summary>
            /// Cuts one (face, district) cycle of street sides into chunks and says which consecutive chunks are linked.
            /// A block's cycle closes on itself. An outer cycle is also broken at every highway half-edge: the street-side
            /// chain never links across an at-grade highway, even around the highway's end.
            /// </summary>
            private List<List<int>> Chunk(List<int> order, List<int> positions, long[] heVoters, bool ring, out List<(int A, int B)> links)
            {
                var pairs = new List<(int A, int B)>();
                links = pairs;
                int n = positions.Count;
                var all = new List<int>(n);
                for (int i = 0; i < n; i++) all.Add(order[positions[i]]);

                // On an outer cycle, a run boundary sits before every highway half-edge that follows a non-highway one;
                // consecutive highway half-edges (both sides of a highway's end) stay together.
                bool Highway(int i) => g.SubClass[all[(i % n + n) % n] >> 1] == RoadClass.Highway;
                int firstBoundary = -1;
                if (ring)
                    for (int i = 0; i < n && firstBoundary < 0; i++)
                        if (Highway(i) && !Highway(i - 1)) firstBoundary = i;

                if (firstBoundary < 0)
                {
                    var chunks = ChunkRun(all, heVoters, ring);
                    for (int c = 0; c + 1 < chunks.Count; c++) links.Add((c, c + 1));
                    if (chunks.Count > 2) links.Add((chunks.Count - 1, 0));
                    return chunks;
                }

                var result = new List<List<int>>();
                var run = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    int at = firstBoundary + i;
                    if (i > 0 && Highway(at) && !Highway(at - 1)) Flush();
                    run.Add(all[at % n]);
                }
                Flush();
                return result;

                void Flush()
                {
                    if (run.Count == 0) return;
                    var chunks = ChunkRun(run, heVoters, ring);
                    int first = result.Count;
                    result.AddRange(chunks);
                    for (int c = 0; c + 1 < chunks.Count; c++) pairs.Add((first + c, first + c + 1));
                    run = new List<int>();
                }
            }

            /// <summary>
            /// Cuts a run of street sides into chunks of at most <see cref="BlockSettings.ChunkVoters"/> voters (and, on
            /// outer cycles, <see cref="BlockSettings.RingChunkMaxLengthCm"/> of frontage). Chunks follow subtrees: a
            /// dead-end branch (a bridge and everything behind it, contiguous in the cycle) stays whole if it fits, and a
            /// branch over the limit is split into its own subtrees.
            /// </summary>
            private List<List<int>> ChunkRun(List<int> run, long[] heVoters, bool ring)
            {
                int n = run.Count;
                var seq = new int[n];
                var voters = new long[n + 1];
                var length = new long[n + 1];
                var index = new Dictionary<int, int>(n);
                for (int i = 0; i < n; i++)
                {
                    seq[i] = run[i];
                    index[seq[i]] = i;
                    voters[i + 1] = voters[i] + heVoters[seq[i]];
                    length[i + 1] = length[i] + g.SubLength[seq[i] >> 1];
                }

                var result = new List<List<int>>();
                long limit = s.ChunkVoters, maxLength = ring ? s.RingChunkMaxLengthCm : long.MaxValue;
                if (voters[n] <= limit && length[n] <= maxLength)
                {
                    result.Add(new List<int>(seq));
                    return result;
                }

                // Pair each bridge's two half-edges (both in this run); the pairs nest like parentheses.
                var match = new int[n];
                for (int i = 0; i < n; i++) match[i] = -1;
                var stack = new Stack<int>();
                bool proper = true;
                for (int i = 0; i < n && proper; i++)
                {
                    if (!index.TryGetValue(seq[i] ^ 1, out int j)) continue;
                    if (j > i) stack.Push(i);
                    else if (stack.Count > 0 && stack.Peek() == j) { stack.Pop(); match[i] = j; match[j] = i; }
                    else proper = false;
                }
                if (!proper) for (int i = 0; i < n; i++) match[i] = -1;

                var current = new List<int>();
                long curVoters = 0, curLength = 0;

                void Emit()
                {
                    if (current.Count == 0) return;
                    result.Add(current);
                    current = new List<int>();
                    curVoters = 0;
                    curLength = 0;
                }

                void Place(int i, int j)
                {
                    long v = voters[j + 1] - voters[i], len = length[j + 1] - length[i];
                    if (current.Count > 0 && (curVoters + v > limit || curLength + len > maxLength)) Emit();
                    for (int k = i; k <= j; k++) current.Add(seq[k]);
                    curVoters += v;
                    curLength += len;
                }

                void Process(int i, int j)
                {
                    if (i == j) { Place(i, i); return; }
                    long v = voters[j + 1] - voters[i], len = length[j + 1] - length[i];
                    if (curVoters + v <= limit && curLength + len <= maxLength) { Place(i, j); return; }
                    if (v <= limit && len <= maxLength) { Emit(); Place(i, j); return; }
                    Place(i, i);
                    for (int k = i + 1; k < j;)
                    {
                        int m = match[k] > k ? match[k] : k;
                        Process(k, m);
                        k = m + 1;
                    }
                    Place(j, j);
                }

                for (int k = 0; k < n;)
                {
                    int m = match[k] > k ? match[k] : k;
                    Process(k, m);
                    k = m + 1;
                }
                Emit();
                return result;
            }

            /// <summary>Voters, centroids, representative points, slots and large-empty flags.</summary>
            private void FinishUnits()
            {
                var units = g.Units;
                var sumX = new long[units.Length]; var sumZ = new long[units.Length]; var homeCount = new int[units.Length];
                var byUnit = new List<int>[units.Length];
                for (int i = 0; i < input.Homes.Length; i++)
                {
                    int u = g.HomeUnit[i];
                    if (u < 0) continue;
                    long w = Math.Max(1, m_HomeVoters[i]);
                    units[u].Voters += m_HomeVoters[i];
                    sumX[u] += w * input.Homes[i].X;
                    sumZ[u] += w * input.Homes[i].Z;
                    homeCount[u] += (int)w;
                    (byUnit[u] ?? (byUnit[u] = new List<int>())).Add(i);
                }

                var slots = new List<SlotCount>();
                var counts = new int[GroupKey.SlotsPerDistrict];
                var happy = new int[GroupKey.SlotsPerDistrict];
                var blockAreas = new List<long>();
                for (int f = 0; f < g.FaceCount; f++) if (!g.FaceIsRing[f]) blockAreas.Add(g.FaceArea2[f] / 2);
                blockAreas.Sort();
                long median = blockAreas.Count > 0 ? blockAreas[blockAreas.Count / 2] : 0;
                stats.MedianBlockAreaM2 = median / 10_000;
                stats.LargestBlockAreaM2 = blockAreas.Count > 0 ? blockAreas[blockAreas.Count - 1] / 10_000 : 0;

                for (int u = 0; u < units.Length; u++)
                {
                    ref var unit = ref units[u];
                    if (homeCount[u] > 0)
                    {
                        unit.CentroidX = (int)(sumX[u] / homeCount[u]);
                        unit.CentroidZ = (int)(sumZ[u] / homeCount[u]);
                    }
                    else FrontageCentre(unit, out unit.CentroidX, out unit.CentroidZ);

                    Representative(unit, byUnit[u], out unit.RepX, out unit.RepZ);

                    unit.FirstSlot = slots.Count;
                    if (byUnit[u] != null)
                    {
                        foreach (int home in byUnit[u])
                        {
                            var h = input.Homes[home];
                            for (int k = 0; k < h.SlotCount; k++)
                            {
                                var sc = input.Slots[h.FirstSlot + k];
                                counts[sc.Slot] += sc.Count;
                                happy[sc.Slot] += sc.HappinessSum;
                            }
                        }
                        for (int k = 0; k < counts.Length; k++)
                        {
                            if (counts[k] == 0 && happy[k] == 0) continue;
                            slots.Add(new SlotCount { Slot = k, Count = counts[k], HappinessSum = happy[k] });
                            counts[k] = 0;
                            happy[k] = 0;
                        }
                    }
                    unit.SlotCount = slots.Count - unit.FirstSlot;

                    bool blockUnit = unit.Face >= 0 && !g.FaceIsRing[unit.Face];
                    unit.LargeEmpty = blockUnit && unit.Voters == 0 && median > 0 && g.FaceArea2[unit.Face] / 2 > s.LargeEmptyFactor * median;

                    stats.Units++;
                    switch (unit.Kind)
                    {
                        case UnitKind.Block: stats.BlockUnits++; break;
                        case UnitKind.BlockChunk: stats.ChunkUnits++; break;
                        case UnitKind.Ring: stats.RingUnits++; break;
                        default: stats.OrphanUnits++; break;
                    }
                    if (unit.LargeEmpty) stats.LargeEmptyUnits++;
                    if (unit.Kind == UnitKind.Ring) stats.VotersOnRingUnits += unit.Voters;
                    if (unit.Face >= 0 && g.NetworkLoopFree[g.FaceNetwork[unit.Face]]) stats.VotersOnLoopFreeNetworks += unit.Voters;
                    if (unit.Voters > stats.MaxUnitVoters) stats.MaxUnitVoters = unit.Voters;
                }
                g.UnitSlots = slots.ToArray();
            }

            private void FrontageCentre(BlockUnit unit, out int x, out int z)
            {
                long sx = 0, sz = 0, sw = 0;
                for (int i = 0; i < unit.HalfEdgeCount; i++)
                {
                    int h = g.UnitHalfEdges[unit.FirstHalfEdge + i];
                    g.HalfEdgeMidpoint(h, out long mx, out long mz, out _, out _);
                    long w = Math.Max(1, g.SubLength[h >> 1]);
                    sx += mx * w; sz += mz * w; sw += w;
                }
                x = sw > 0 ? (int)(sx / sw) : 0;
                z = sw > 0 ? (int)(sz / sw) : 0;
            }

            /// <summary>A point 1 m inside the unit's first half-edge (the one with the smallest quantized midpoint),
            /// quantized to 25 cm; for a unit without street sides, its first home.</summary>
            private void Representative(BlockUnit unit, List<int> homes, out int x, out int z)
            {
                long bestX = long.MaxValue, bestZ = long.MaxValue;
                int best = -1;
                for (int i = 0; i < unit.HalfEdgeCount; i++)
                {
                    int h = g.UnitHalfEdges[unit.FirstHalfEdge + i];
                    g.HalfEdgeMidpoint(h, out long mx, out long mz, out _, out _);
                    long qx = Quantize(mx), qz = Quantize(mz);
                    if (qx < bestX || (qx == bestX && (qz < bestZ || (qz == bestZ && h < best)))) { bestX = qx; bestZ = qz; best = h; }
                }
                if (best < 0)
                {
                    var home = homes != null && homes.Count > 0 ? input.Homes[homes[0]] : default;
                    x = (int)Quantize(home.X);
                    z = (int)Quantize(home.Z);
                    return;
                }
                g.HalfEdgeMidpoint(best, out long px, out long pz, out long dx, out long dz);
                long len = FixedGeometry.ISqrt(dx * dx + dz * dz);
                if (len > 0) { px -= dz * 100 / len; pz += dx * 100 / len; }
                x = (int)Quantize(px);
                z = (int)Quantize(pz);
            }

            private static long Quantize(long cm) => FloorDiv(cm + 12, 25) * 25;

            // ------------------------------------------------------------ links

            private struct LinkAcc
            {
                public long Length, Cut;
                public int Step;
                public LinkKind Kind;
            }

            private readonly Dictionary<long, LinkAcc> m_Links = new Dictionary<long, LinkAcc>();

            private void AddLink(int a, int b, LinkKind kind, long length, int cutFactor, int stepFactor)
            {
                if (a == b || a < 0 || b < 0) return;
                var ua = g.Units[a];
                if (ua.District < 0 || ua.District != g.Units[b].District) return;
                if (a > b) { int t = a; a = b; b = t; }
                long key = ((long)a << 32) | (uint)b;
                if (m_Links.TryGetValue(key, out var acc))
                {
                    acc.Length += length;
                    acc.Cut += cutFactor * length;
                    acc.Step = Math.Min(acc.Step, stepFactor);
                    if (kind < acc.Kind) acc.Kind = kind;
                }
                else acc = new LinkAcc { Length = length, Cut = cutFactor * length, Step = stepFactor, Kind = kind };
                m_Links[key] = acc;
            }

            private void BuildLinks()
            {
                // Across streets: h and twin(h) in different units of one district. Never across an at-grade highway.
                for (int e = 0; e < g.SubEdgeCount; e++)
                {
                    int a = g.UnitOf[2 * e], b = g.UnitOf[2 * e + 1];
                    if (a < 0 || b < 0 || a == b) continue;
                    var cls = g.SubClass[e];
                    if (cls == RoadClass.Highway) continue;
                    bool empty = g.Units[a].LargeEmpty || g.Units[b].LargeEmpty;
                    LinkKind kind = cls == RoadClass.Local ? LinkKind.Street : cls == RoadClass.Rail ? LinkKind.Rail : LinkKind.Arterial;
                    int cut = empty ? s.LargeEmptyCut : cls == RoadClass.Local ? s.LocalCut : s.ArterialCut;
                    int step = empty ? s.LargeEmptyStep : cls == RoadClass.Local ? s.LocalStep : s.ArterialStep;
                    AddLink(a, b, kind, g.SubLength[e], cut, step);
                }

                foreach (var p in m_PendingLinks)
                {
                    if (p.Kind == LinkKind.Chunk) AddLink(p.A, p.B, LinkKind.Chunk, s.ChunkBoundaryCm, g.Units[p.A].Kind == UnitKind.Ring ? s.RingCut : s.ChunkCut, s.ChunkStep);
                    else AddLink(p.A, p.B, LinkKind.Orphan, 1_000, s.LocalCut, s.LocalStep);
                }

                LinkBridges();
                LinkNested();

                var keys = new List<long>(m_Links.Keys);
                keys.Sort();
                g.Links = new BlockLink[keys.Count];
                for (int i = 0; i < keys.Count; i++)
                {
                    var acc = m_Links[keys[i]];
                    g.Links[i] = new BlockLink
                    {
                        A = (int)(keys[i] >> 32), B = (int)(uint)keys[i], Kind = acc.Kind,
                        LengthCm = acc.Length, CutWeight = acc.Cut, StepFactor = Math.Max(1, acc.Step),
                    };
                    stats.LinksByKind[(int)acc.Kind]++;
                }
                stats.Links = g.Links.Length;

                int nu = g.Units.Length;
                g.AdjStart = new int[nu + 1];
                foreach (var l in g.Links) { g.AdjStart[l.A + 1]++; g.AdjStart[l.B + 1]++; }
                for (int u = 0; u < nu; u++) g.AdjStart[u + 1] += g.AdjStart[u];
                g.AdjLinks = new int[g.AdjStart[nu]];
                var fill = new int[nu];
                for (int i = 0; i < g.Links.Length; i++)
                {
                    var l = g.Links[i];
                    g.AdjLinks[g.AdjStart[l.A] + fill[l.A]++] = i;
                    g.AdjLinks[g.AdjStart[l.B] + fill[l.B]++] = i;
                }
            }

            /// <summary>Bridges and tunnels (off the surface, or raised edges dropped at a crossing) link the units touching
            /// the surface nodes at their two ends. Highway and rail structures link nothing.</summary>
            private void LinkBridges()
            {
                var chainEdges = new List<int>();
                foreach (int e in m_Excluded) chainEdges.Add(e);
                for (int w = 0; w < m_Wedges.Count; w++) if (m_Dropped[w]) chainEdges.Add(m_Wedges[w].Source);
                chainEdges.Sort();

                var uf = new MinUnionFind(input.Nodes.Length);
                var inChain = new bool[input.Nodes.Length];
                var useful = new List<int>();
                foreach (int e in chainEdges)
                {
                    var edge = input.Edges[e];
                    if (edge.Class == RoadClass.Highway || edge.Class == RoadClass.Rail) continue;
                    uf.Union(edge.Start, edge.End);
                    inChain[edge.Start] = inChain[edge.End] = true;
                    useful.Add(e);
                }

                var chainLength = new Dictionary<int, long>();
                foreach (int e in useful)
                {
                    int root = uf.Find(input.Edges[e].Start);
                    chainLength.TryGetValue(root, out long len);
                    chainLength[root] = len + input.Edges[e].LengthCm;
                }

                var degree = new int[g.NodeCount];
                for (int e = 0; e < g.SubEdgeCount; e++) { degree[g.SubStart[e]]++; degree[g.SubEnd[e]]++; }
                var endpoints = new SortedDictionary<int, SortedSet<int>>();
                for (int v = 0; v < input.Nodes.Length; v++)
                {
                    if (!inChain[v]) continue;
                    int surface = FindSurfaceNode(v, degree);
                    if (surface < 0) continue;
                    int root = uf.Find(v);
                    if (!endpoints.TryGetValue(root, out var set)) endpoints[root] = set = new SortedSet<int>();
                    set.Add(surface);
                }

                var unitsA = new SortedSet<int>();
                var unitsB = new SortedSet<int>();
                int log = 0;
                foreach (var kv in endpoints)
                {
                    var ends = new List<int>(kv.Value);
                    if (ends.Count < 2) continue;
                    stats.BridgeChains++;
                    if (ends.Count > s.MaxBridgeEndpoints)
                    {
                        stats.BridgeLinksSkipped++;
                        Note(ref log, $"[bridge] a bridge or tunnel chain touches {ends.Count} surface nodes: not linked");
                        continue;
                    }
                    long length = chainLength[kv.Key];
                    for (int i = 0; i < ends.Count; i++)
                    for (int j = i + 1; j < ends.Count; j++)
                    {
                        UnitsAt(ends[i], unitsA);
                        UnitsAt(ends[j], unitsB);
                        foreach (int a in unitsA)
                        foreach (int b in unitsB)
                            AddLink(a, b, LinkKind.Bridge, length, s.BridgeCut, s.BridgeStep);
                    }
                }
            }

            /// <summary>The surface node an input node ended up as (after contraction), or -1 if no surface edge meets it.</summary>
            private int FindSurfaceNode(int v, int[] degree)
            {
                int rep = m_NodeRep[v];
                return degree[rep] > 0 ? rep : -1;
            }

            private void UnitsAt(int node, SortedSet<int> units)
            {
                units.Clear();
                for (int i = m_OutStart[node]; i < m_OutStart[node + 1]; i++)
                {
                    int h = m_OutList[i];
                    if (g.UnitOf[h] >= 0) units.Add(g.UnitOf[h]);
                    if (g.UnitOf[h ^ 1] >= 0) units.Add(g.UnitOf[h ^ 1]);
                }
            }

            /// <summary>A network inside another network's block: its street-side pieces link to the nearest unit of that
            /// block in their district.</summary>
            private void LinkNested()
            {
                for (int u = 0; u < g.Units.Length; u++)
                {
                    var unit = g.Units[u];
                    if (unit.Face < 0 || !g.FaceIsRing[unit.Face] || g.FaceKinds[unit.Face] == FaceKind.Block) continue;
                    int container = g.NetworkContainer[g.FaceNetwork[unit.Face]];
                    if (container < 0) continue;
                    int best = -1;
                    long bestD = long.MaxValue;
                    for (int i = m_FaceUnitStart[container]; i < m_FaceUnitStart[container + 1]; i++)
                    {
                        int v = m_FaceUnits[i];
                        if (g.Units[v].District != unit.District) continue;
                        long dx = g.Units[v].CentroidX - unit.CentroidX, dz = g.Units[v].CentroidZ - unit.CentroidZ;
                        long d = dx * dx + dz * dz;
                        if (d < bestD) { bestD = d; best = v; }
                    }
                    if (best < 0) continue;
                    bool empty = g.Units[best].LargeEmpty;
                    AddLink(u, best, LinkKind.Nested, Math.Min(unit.LengthCm, 10_000), empty ? s.LargeEmptyCut : s.NestedCut, empty ? s.LargeEmptyStep : s.NestedStep);
                }
            }
        }
    }
}
