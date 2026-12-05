using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// Triangles for a block's polygon (PRECINCTS.md section 9): ear clipping on integer centimetre coordinates, with
    /// holes bridged into the outer ring first. Rings are interleaved x, z without repeating the first point. Triangles
    /// come out counter-clockwise. Deterministic, and robust to the pinch vertices and duplicate points a bridge leaves.
    /// </summary>
    public static class PolygonTriangulator
    {
        /// <summary>
        /// Appends the triangles of <paramref name="outer"/> minus <paramref name="holes"/> to <paramref name="triangles"/>
        /// (six numbers each: ax, az, bx, bz, cx, cz). Returns false when a crossing of the rings left no clean cut:
        /// the polygon is still filled, but triangles can overlap or spill over where it crosses.
        /// </summary>
        public static bool Triangulate(int[] outer, IList<int[]> holes, List<int> triangles)
        {
            if (outer == null || outer.Length < 6) return outer == null || outer.Length == 0;
            var poly = new Ring();
            poly.AddRing(outer, BlockGraph.RingArea2(outer) < 0);
            int head = 0;

            if (holes != null && holes.Count > 0)
            {
                // Bridge holes from the one reaching farthest east, so each bridge only crosses what's already merged.
                var order = new List<(int MaxX, int Index)>();
                for (int i = 0; i < holes.Count; i++)
                {
                    if (holes[i] == null || holes[i].Length < 6) continue;
                    int maxX = int.MinValue;
                    for (int k = 0; k < holes[i].Length; k += 2) maxX = Math.Max(maxX, holes[i][k]);
                    order.Add((maxX, i));
                }
                order.Sort((a, b) => a.MaxX != b.MaxX ? b.MaxX.CompareTo(a.MaxX) : a.Index.CompareTo(b.Index));
                foreach (var (_, i) in order)
                {
                    int hole = poly.AddRing(holes[i], BlockGraph.RingArea2(holes[i]) > 0);
                    if (!poly.Bridge(head, hole)) return false;
                }
            }
            return poly.Clip(head, triangles);
        }

        /// <summary>Douglas-Peucker on a closed ring: keeps vertices more than <paramref name="toleranceCm"/> off the
        /// simplified outline. Returns the ring itself when simplifying would leave fewer than three points.</summary>
        public static int[] Simplify(int[] ring, long toleranceCm)
        {
            int n = ring.Length / 2;
            if (n <= 3) return ring;
            var keep = new bool[n];
            keep[0] = true;
            int far = 0;
            long best = -1;
            for (int i = 1; i < n; i++)
            {
                long dx = ring[2 * i] - ring[0], dz = ring[2 * i + 1] - ring[1];
                if (dx * dx + dz * dz > best) { best = dx * dx + dz * dz; far = i; }
            }
            keep[far] = true;
            double tol2 = (double)toleranceCm * toleranceCm;
            Dp(ring, 0, far, tol2, keep);
            Dp(ring, far, n, tol2, keep);
            int kept = 0;
            for (int i = 0; i < n; i++) if (keep[i]) kept++;
            if (kept < 3 || kept == n) return ring;
            var result = new int[2 * kept];
            for (int i = 0, k = 0; i < n; i++)
            {
                if (!keep[i]) continue;
                result[k++] = ring[2 * i];
                result[k++] = ring[2 * i + 1];
            }
            // Keep the orientation; a ring that flips or collapses keeps its original points.
            long before = BlockGraph.RingArea2(ring), after = BlockGraph.RingArea2(result);
            return Math.Sign(before) == Math.Sign(after) && after != 0 ? result : ring;
        }

        private static void Dp(int[] ring, int a, int b, double tol2, bool[] keep)
        {
            int n = ring.Length / 2;
            if (b - a < 2) return;
            long ax = ring[2 * a], az = ring[2 * a + 1], bx = ring[2 * (b % n)], bz = ring[2 * (b % n) + 1];
            double best = -1;
            int index = -1;
            for (int i = a + 1; i < b; i++)
            {
                double d = FixedGeometry.SegmentDistanceSquared(ring[2 * i], ring[2 * i + 1], ax, az, bx, bz, out _);
                if (d > best) { best = d; index = i; }
            }
            if (best <= tol2) return;
            keep[index] = true;
            Dp(ring, a, index, tol2, keep);
            Dp(ring, index, b, tol2, keep);
        }

        /// <summary>A polygon as a doubly linked list of vertices.</summary>
        private sealed class Ring
        {
            private readonly List<long> X = new List<long>(), Z = new List<long>();
            private readonly List<int> Prev = new List<int>(), Next = new List<int>();

            /// <summary>Adds a ring as its own cycle (reversed when asked) and returns one of its vertices.</summary>
            public int AddRing(int[] xz, bool reverse)
            {
                int n = xz.Length / 2, first = X.Count;
                for (int k = 0; k < n; k++)
                {
                    int i = reverse ? n - 1 - k : k;
                    X.Add(xz[2 * i]); Z.Add(xz[2 * i + 1]);
                    Prev.Add(first + (k + n - 1) % n);
                    Next.Add(first + (k + 1) % n);
                }
                return first;
            }

            private int Copy(int v)
            {
                X.Add(X[v]); Z.Add(Z[v]); Prev.Add(-1); Next.Add(-1);
                return X.Count - 1;
            }

            /// <summary>
            /// Joins a (clockwise) hole into the polygon through a mutually visible pair of vertices (Eberly's method):
            /// the ray east from the hole's easternmost vertex hits an edge; its eastern end is visible unless a reflex
            /// vertex inside that triangle blocks it, in which case the one closest in angle to the ray is.
            /// </summary>
            public bool Bridge(int outer, int hole)
            {
                int m = hole;
                for (int v = Next[hole]; v != hole; v = Next[v])
                    if (X[v] > X[m] || (X[v] == X[m] && Z[v] < Z[m])) m = v;
                long mx = X[m], mz = Z[m];

                int best = -1;
                double bestX = double.MaxValue;
                int v0 = outer;
                do
                {
                    int a = v0, b = Next[v0];
                    if ((Z[a] <= mz && Z[b] >= mz || Z[a] >= mz && Z[b] <= mz) && Z[a] != Z[b])
                    {
                        double x = X[a] + (double)(mz - Z[a]) * (X[b] - X[a]) / (Z[b] - Z[a]);
                        if (x >= mx && x < bestX)
                        {
                            bestX = x;
                            best = X[a] > X[b] ? a : b;
                            if (x == X[a] && Z[a] == mz) best = a;
                            else if (x == X[b] && Z[b] == mz) best = b;
                        }
                    }
                    v0 = Next[v0];
                } while (v0 != outer);
                if (best < 0) return false;

                // A reflex vertex inside the triangle (M, hit, best) would block the view: take the closest in angle.
                long ix = (long)Math.Round(bestX);
                int visible = best;
                if (!(X[best] == ix && Z[best] == mz))
                {
                    double bestTan = double.MaxValue;
                    v0 = outer;
                    do
                    {
                        if (v0 != best && X[v0] >= mx && InTriangle(mx, mz, ix, mz, X[best], Z[best], X[v0], Z[v0]) && IsReflex(v0))
                        {
                            double tan = Math.Abs(Z[v0] - mz) / Math.Max(1.0, X[v0] - mx);
                            if (tan < bestTan || (tan == bestTan && X[v0] > X[visible])) { bestTan = tan; visible = v0; }
                        }
                        v0 = Next[v0];
                    } while (v0 != outer);
                }

                // An earlier bridge leaves two copies of its corner, each facing one side: take the one that faces the hole.
                v0 = outer;
                do
                {
                    if (X[v0] == X[visible] && Z[v0] == Z[visible] && Faces(v0, mx, mz)) { visible = v0; break; }
                    v0 = Next[v0];
                } while (v0 != outer);

                // visible -> m -> (around the hole) -> m' -> visible' -> (rest of the outer ring)
                int m2 = Copy(m), v2 = Copy(visible);
                int afterVisible = Next[visible], beforeM = Prev[m];
                Next[visible] = m; Prev[m] = visible;
                Next[beforeM] = m2; Prev[m2] = beforeM;
                Next[m2] = v2; Prev[v2] = m2;
                Next[v2] = afterVisible; Prev[afterVisible] = v2;
                return true;
            }

            /// <summary>Whether the line from v to (px, pz) starts inside the polygon.</summary>
            private bool Faces(int v, long px, long pz)
            {
                int a = Prev[v], c = Next[v];
                long dx = px - X[v], dz = pz - Z[v];
                bool leftOfIn = FixedGeometry.Cross(X[v] - X[a], Z[v] - Z[a], dx, dz) > 0;
                bool leftOfOut = FixedGeometry.Cross(X[c] - X[v], Z[c] - Z[v], dx, dz) > 0;
                return IsReflex(v) ? leftOfIn || leftOfOut : leftOfIn && leftOfOut;
            }

            private bool IsReflex(int v) =>
                FixedGeometry.Cross(X[v] - X[Prev[v]], Z[v] - Z[Prev[v]], X[Next[v]] - X[v], Z[Next[v]] - Z[v]) < 0;

            private static bool InTriangle(long ax, long az, long bx, long bz, long cx, long cz, long px, long pz)
            {
                long d1 = FixedGeometry.Cross(bx - ax, bz - az, px - ax, pz - az);
                long d2 = FixedGeometry.Cross(cx - bx, cz - bz, px - bx, pz - bz);
                long d3 = FixedGeometry.Cross(ax - cx, az - cz, px - cx, pz - cz);
                bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
                return !(neg && pos);
            }

            /// <summary>Clips ears until three vertices are left. Collinear and repeated vertices are dropped without a triangle.
            /// Where a crossing leaves no ear, the smallest convex corner goes instead, so the rest still gets its triangles.</summary>
            public bool Clip(int start, List<int> triangles)
            {
                int count = 1;
                for (int v = Next[start]; v != start; v = Next[v]) count++;
                int cur = start, stall = 0;
                bool clean = true;
                while (count > 3)
                {
                    int a = Prev[cur], c = Next[cur];
                    long cross = FixedGeometry.Cross(X[cur] - X[a], Z[cur] - Z[a], X[c] - X[cur], Z[c] - Z[cur]);
                    bool same = X[cur] == X[a] && Z[cur] == Z[a] || X[cur] == X[c] && Z[cur] == Z[c];
                    if (same || cross == 0) // a repeated, straight-through or spike vertex: no area to cut
                    {
                        Remove(cur); count--; cur = c; stall = 0;
                        continue;
                    }
                    if (cross > 0 && IsEar(a, cur, c))
                    {
                        Emit(a, cur, c, triangles);
                        Remove(cur); count--; cur = c; stall = 0;
                        continue;
                    }
                    cur = c;
                    if (++stall <= count) continue;
                    clean = false;
                    int corner = SmallestCorner(cur);
                    if (corner < 0) return false; // no convex corner left: what remains is inside out
                    Emit(Prev[corner], corner, Next[corner], triangles);
                    cur = Next[corner];
                    Remove(corner); count--; stall = 0;
                }
                int p = Prev[cur], q = Next[cur];
                if (FixedGeometry.Cross(X[cur] - X[p], Z[cur] - Z[p], X[q] - X[cur], Z[q] - Z[cur]) > 0) Emit(p, cur, q, triangles);
                return clean;
            }

            private int SmallestCorner(int start)
            {
                int best = -1;
                long bestCross = long.MaxValue;
                int v = start;
                do
                {
                    long cross = FixedGeometry.Cross(X[v] - X[Prev[v]], Z[v] - Z[Prev[v]], X[Next[v]] - X[v], Z[Next[v]] - Z[v]);
                    if (cross > 0 && cross < bestCross) { bestCross = cross; best = v; }
                    v = Next[v];
                } while (v != start);
                return best;
            }

            private bool IsEar(int a, int b, int c)
            {
                for (int v = Next[c]; v != a; v = Next[v])
                {
                    if (X[v] == X[a] && Z[v] == Z[a] || X[v] == X[b] && Z[v] == Z[b] || X[v] == X[c] && Z[v] == Z[c]) continue;
                    if (InTriangle(X[a], Z[a], X[b], Z[b], X[c], Z[c], X[v], Z[v])) return false;
                }
                return true;
            }

            private void Remove(int v)
            {
                Next[Prev[v]] = Next[v];
                Prev[Next[v]] = Prev[v];
            }

            private void Emit(int a, int b, int c, List<int> triangles)
            {
                triangles.Add((int)X[a]); triangles.Add((int)Z[a]);
                triangles.Add((int)X[b]); triangles.Add((int)Z[b]);
                triangles.Add((int)X[c]); triangles.Add((int)Z[c]);
            }
        }
    }
}
