using System;
using System.Collections.Generic;
using System.Linq;

namespace ElectionAtlas.Model.Precincts
{
    internal static class PrecinctRounding
    {
        internal static bool TryRound(DistrictResult district, List<int> precincts, long[] eligible, double[] expected,
            out long[][] votes)
        {
            int rows = precincts.Count, parties = district.PartyVotes.Length;
            votes = null;
            if (district.Votes > district.Eligible) return false;

            var rounded = new long[rows][];
            var fractions = new double[rows, parties];
            var rowFractions = new double[rows];
            var room = new long[rows];
            var missing = (long[])district.PartyVotes.Clone();
            for (int r = 0; r < rows; r++)
            {
                int q = precincts[r];
                rounded[r] = new long[parties];
                room[r] = eligible[q];
                for (int p = 0; p < parties; p++)
                {
                    double value = expected[q * parties + p];
                    if (!(value >= 0) || double.IsInfinity(value)) return false;
                    long floor = (long)Math.Floor(value);
                    rounded[r][p] = floor;
                    fractions[r, p] = value - floor;
                    rowFractions[r] += fractions[r, p];
                    missing[p] -= floor;
                    room[r] -= floor;
                }
            }
            if (room.Any(n => n < 0) || missing.Any(n => n < 0)) return false;
            long remaining = missing.Sum();
            if (remaining > room.Sum()) return false;
            if (remaining == 0) { votes = rounded; return true; }

            // Allocate only the residual votes. A fractional cell can take one extra vote over its floor.
            int firstRow = 1 + parties;
            int sink = firstRow + rows;
            var flow = new BallotFlow(sink + 1);
            var additions = new List<(int Row, int Party, BallotFlow.Arc Edge)>();
            var preferred = PreferredRowTotals(room, rowFractions, remaining);
            var rowEdges = new BallotFlow.Arc[rows];
            for (int r = 0; r < rows; r++) rowEdges[r] = flow.Add(firstRow + r, sink, preferred[r]);
            for (int p = 0; p < parties; p++)
            {
                if (missing[p] == 0) continue;
                flow.Add(0, 1 + p, missing[p]);
                foreach (int r in Enumerable.Range(0, rows).OrderByDescending(r => fractions[r, p]))
                    if (fractions[r, p] > 0 && room[r] > 0)
                        additions.Add((r, p, flow.Add(1 + p, firstRow + r, 1)));
            }
            remaining -= flow.Send(0, sink, remaining);

            // Independent party rounding can make the preferred row totals infeasible. Keep the cell ceilings
            // while allowing any precinct to use its remaining eligible capacity.
            if (remaining > 0)
            {
                for (int r = 0; r < rows; r++) rowEdges[r].Capacity += room[r] - preferred[r];
                remaining -= flow.Send(0, sink, remaining);
            }

            // Some valid district counts need more than a cell's ceiling once the precinct eligibility
            // limits bind. Only the residual ballots can use these extra arcs.
            if (remaining > 0)
            {
                for (int p = 0; p < parties; p++)
                {
                    if (missing[p] == 0) continue;
                    foreach (int r in Enumerable.Range(0, rows).OrderByDescending(r => fractions[r, p]))
                        if (room[r] > 0)
                            additions.Add((r, p, flow.Add(1 + p, firstRow + r, remaining)));
                }
                remaining -= flow.Send(0, sink, remaining);
            }

            if (remaining != 0) return false;
            foreach (var addition in additions)
                rounded[addition.Row][addition.Party] += addition.Edge.Reverse.Capacity;
            votes = rounded;
            return true;
        }

        private static long[] PreferredRowTotals(long[] room, double[] fractions, long total)
        {
            var preferred = new long[room.Length];
            long left = total;
            for (int r = 0; r < room.Length; r++)
            {
                preferred[r] = Math.Min(room[r], (long)Math.Floor(fractions[r]));
                left -= preferred[r];
            }
            if (left > 0)
            {
                foreach (int r in Enumerable.Range(0, room.Length).OrderByDescending(r => fractions[r] - Math.Floor(fractions[r])))
                {
                    if (preferred[r] >= room[r] || preferred[r] >= Math.Ceiling(fractions[r])) continue;
                    preferred[r]++;
                    if (--left == 0) break;
                }
            }
            else if (left < 0)
            {
                foreach (int r in Enumerable.Range(0, room.Length).OrderBy(r => fractions[r] - Math.Floor(fractions[r])))
                {
                    long remove = Math.Min(preferred[r], -left);
                    preferred[r] -= remove;
                    left += remove;
                    if (left == 0) break;
                }
            }
            return preferred;
        }

        private sealed class BallotFlow
        {
            internal sealed class Arc
            {
                public readonly int To;
                public long Capacity;
                public Arc Reverse;

                public Arc(int to, long capacity) { To = to; Capacity = capacity; }
            }

            private readonly List<Arc>[] m_Arcs;
            private readonly Arc[] m_Parent;
            private readonly int[] m_Queue;

            public BallotFlow(int nodes)
            {
                m_Arcs = new List<Arc>[nodes];
                for (int i = 0; i < nodes; i++) m_Arcs[i] = new List<Arc>();
                m_Parent = new Arc[nodes];
                m_Queue = new int[nodes];
            }

            public Arc Add(int from, int to, long capacity)
            {
                var arc = new Arc(to, capacity);
                var reverse = new Arc(from, 0) { Reverse = arc };
                arc.Reverse = reverse;
                m_Arcs[from].Add(arc);
                m_Arcs[to].Add(reverse);
                return arc;
            }

            public long Send(int source, int sink, long demand)
            {
                long sent = 0;
                while (sent < demand)
                {
                    Array.Clear(m_Parent, 0, m_Parent.Length);
                    int first = 0, end = 1;
                    m_Queue[0] = source;
                    while (first < end && m_Parent[sink] == null)
                    {
                        foreach (var arc in m_Arcs[m_Queue[first++]])
                        {
                            if (arc.Capacity == 0 || arc.To == source || m_Parent[arc.To] != null) continue;
                            m_Parent[arc.To] = arc;
                            m_Queue[end++] = arc.To;
                        }
                    }
                    if (m_Parent[sink] == null) break;
                    long next = demand - sent;
                    for (var arc = m_Parent[sink]; arc != null; arc = m_Parent[arc.Reverse.To])
                        next = Math.Min(next, arc.Capacity);
                    for (var arc = m_Parent[sink]; arc != null; arc = m_Parent[arc.Reverse.To])
                    {
                        arc.Capacity -= next;
                        arc.Reverse.Capacity += next;
                    }
                    sent += next;
                }
                return sent;
            }
        }
    }
}
