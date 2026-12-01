using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// Lab question 5: how much precinct margins vary inside a district, with and without E8. Runs the model on three
    /// tables built from the same voters: by district, by precinct using the exact allocator, and by precinct with each
    /// precinct's own happiness (E8), then rescaled to the district totals by iterative proportional fitting.
    /// </summary>
    internal sealed class Margins
    {
        public long ReturnsBytes;
        public IReadOnlyList<PrecinctResult> PreviewResults { get; private set; } = Array.Empty<PrecinctResult>();
        private readonly List<string> m_Lines = new List<string>();

        public static Margins Measure(BlockGraph g, PrecinctPlan plan, Party[] parties, ulong seed)
        {
            var m = new Margins();
            int D = g.Input.Districts.Length, P = plan.Precincts.Length, S = GroupKey.SlotsPerDistrict;
            if (D == 0 || P == 0) return m;
            // Use the full census for the district election, even if the plan cannot place a home.
            var dCount = new int[(D + 1) * S]; var dHappy = new long[(D + 1) * S];
            foreach (var home in g.Input.Homes)
            {
                int d = home.District >= 0 ? home.District : D;
                for (int i = 0; i < home.SlotCount; i++)
                {
                    var slot = g.Input.Slots[home.FirstSlot + i];
                    dCount[d * S + slot.Slot] += slot.Count;
                    dHappy[d * S + slot.Slot] += slot.HappinessSum;
                }
            }
            var pCount = new int[P * S]; var pHappy = new long[P * S];
            for (int u = 0; u < g.Units.Length; u++)
            {
                var unit = g.Units[u];
                int q = plan.UnitPrecinct[u];
                if (unit.District < 0 || q < 0) continue;
                for (int i = 0; i < unit.SlotCount; i++)
                {
                    var sc = g.UnitSlots[unit.FirstSlot + i];
                    pCount[q * S + sc.Slot] += sc.Count; pHappy[q * S + sc.Slot] += sc.HappinessSum;
                }
            }

            var cfg = new ModelConfig();
            var election = ElectionModel.RunElectionWithRates(GroupTable.FromSlots(D + 1, dCount, dHappy),
                parties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, seed, outsideDistrict: D);
            var byDistrict = election.Result;
            var precinctTable = GroupTable.FromSlots(P, pCount, pHappy);
            var allocationTime = Stopwatch.StartNew();
            var allocation = PrecinctAllocator.Allocate(election, precinctTable.Groups, plan.Precincts.Select(q => q.District).ToArray());
            allocationTime.Stop();
            m.PreviewResults = allocation.Returns;
            var local = ElectionModel.RunElection(precinctTable, parties, null, GoverningRule.PopularVote, TurnoutPreset.UsGeneral, cfg, seed);

            var byDistrictPrecincts = Enumerable.Range(0, P).Where(q => allocation.Returns[q] != null)
                .ToLookup(q => plan.Precincts[q].District);
            int matched = 0;
            for (int d = 0; d < D; d++)
            {
                var precincts = byDistrictPrecincts[d].Select(q => allocation.Returns[q]).ToArray();
                if (precincts.Length == 0) continue;
                matched++;
                var district = byDistrict.Districts[d];
                if (precincts.Any(p => p.Tally.Votes > p.Tally.Eligible) ||
                    precincts.Sum(p => p.Tally.Eligible) != district.Eligible ||
                    precincts.Sum(p => p.Tally.Votes) != district.Votes)
                    throw new InvalidOperationException($"Precinct ballot or electorate totals differ in {g.Input.Districts[d].Name}.");
                for (int p = 0; p < parties.Length; p++)
                    if (precincts.Sum(q => q.PartyVotes[p]) != district.PartyVotes[p])
                        throw new InvalidOperationException($"Precinct party totals differ in {g.Input.Districts[d].Name}.");
            }

            m.m_Lines.Add($"- **Precinct allocation** matched every party and ballot total in {matched:N0} districts " +
                $"in {allocationTime.Elapsed.TotalMilliseconds:0.0} ms. " +
                $"{byDistrict.Districts[D].Votes:N0} outside-district ballots remain citywide.");
            if (allocation.UnallocatedDistricts.Count > 0)
                m.m_Lines.Add($"  - District-only results: {string.Join(", ", allocation.UnallocatedDistricts.Select(d => g.Input.Districts[d].Name))}.");

            var ipf = new double[P][];
            for (int d = 0; d < D; d++)
            {
                var qs = Enumerable.Range(0, P).Where(q => plan.Precincts[q].District == d).ToList();
                if (qs.Count == 0) continue;
                var target = byDistrict.Districts[d];
                double localTotal = qs.Sum(q => (double)local.Districts[q].Votes);
                var rows = qs.Select(q => localTotal > 0 ? local.Districts[q].Votes * target.Votes / localTotal : 0).ToArray();
                var cell = qs.Select(q => local.Districts[q].PartyVotes.Select(v => (double)v + 1e-9).ToArray()).ToArray();
                for (int it = 0; it < 50; it++)
                {
                    for (int i = 0; i < qs.Count; i++)
                    {
                        double sum = cell[i].Sum();
                        if (sum > 0) for (int p = 0; p < parties.Length; p++) cell[i][p] *= rows[i] / sum;
                    }
                    for (int p = 0; p < parties.Length; p++)
                    {
                        double sum = cell.Sum(r => r[p]);
                        if (sum > 0) for (int i = 0; i < qs.Count; i++) cell[i][p] *= target.PartyVotes[p] / sum;
                    }
                }
                for (int i = 0; i < qs.Count; i++) ipf[qs[i]] = cell[i];
            }

            foreach (var precinct in allocation.Returns)
            {
                if (precinct == null) continue;
                m.ReturnsBytes += PrecinctLab.Varint((ulong)precinct.Tally.Eligible);
                foreach (long v in precinct.PartyVotes) m.ReturnsBytes += PrecinctLab.Varint((ulong)v);
            }

            double[] Shares(ElectionResult r, int q) => r.Districts[q].PartyVotes.Select(v => r.Districts[q].Votes > 0 ? (double)v / r.Districts[q].Votes : 0).ToArray();
            double[] AllocatedShares(int q)
            {
                var result = allocation.Returns[q];
                return result.PartyVotes.Select(v => result.Tally.Votes > 0 ? (double)v / result.Tally.Votes : 0).ToArray();
            }
            double[] IpfShares(int q) { var c = ipf[q]; double t = c?.Sum() ?? 0; return c == null || t <= 0 ? new double[parties.Length] : c.Select(v => v / t).ToArray(); }

            var flatSpread = new List<double>(); var localSpread = new List<double>(); var ipfSpread = new List<double>();
            int splitFlat = 0, splitIpf = 0, multi = 0, crossFlat = 0, crossIpf = 0;
            var rowsOut = new List<string>();
            for (int d = 0; d < D; d++)
            {
                var qs = byDistrictPrecincts[d].Where(q => allocation.Returns[q].Tally.Votes > 0).ToList();
                if (qs.Count < 2) continue;
                multi++;
                int dw = byDistrict.Districts[d].WinnerIndex;
                double Spread(Func<int, double[]> f) { var s = qs.Select(q => f(q)[0]).ToList(); return s.Max() - s.Min(); }
                int Winner(double[] s) => s.Length == 0 ? -1 : Array.IndexOf(s, s.Max());
                double fs = Spread(AllocatedShares), ls = Spread(q => Shares(local, q)), ips = Spread(IpfShares);
                flatSpread.Add(fs); localSpread.Add(ls); ipfSpread.Add(ips);
                var wf = qs.Select(q => allocation.Returns[q].Tally.WinnerIndex).ToList();
                var wi = qs.Select(q => Winner(IpfShares(q))).ToList();
                if (wf.Distinct().Count() > 1) splitFlat++;
                if (wi.Distinct().Count() > 1) splitIpf++;
                crossFlat += wf.Count(w => w != dw);
                crossIpf += wi.Count(w => w != dw);
                rowsOut.Add($"| {g.Input.Districts[d].Name} | {qs.Count} | {Shares(byDistrict, d)[0]:P1} | {fs * 100:0.0} | {ls * 100:0.0} | {ips * 100:0.0} |");
            }

            string party0 = parties[0].Name;
            m.m_Lines.Add($"- **Q5 precinct margins** ({parties.Length} parties, US General, no incumbent): the spread is the range of {party0}'s share across a district's precincts, in points.");
            if (multi == 0) { m.m_Lines.Add("  - No district has two populated precincts."); return m; }
            m.m_Lines.Add($"  - District-wide rates (no E8): mean spread {flatSpread.Average() * 100:0.0}, widest {flatSpread.Max() * 100:0.0}; {splitFlat} of {multi} districts have precincts won by different parties, {crossFlat} precincts go against their district.");
            m.m_Lines.Add($"  - Precinct-local happiness (E8, raw): mean spread {localSpread.Average() * 100:0.0}, widest {localSpread.Max() * 100:0.0}.");
            m.m_Lines.Add($"  - E8 fitted back to district totals (IPF): mean spread {ipfSpread.Average() * 100:0.0}, widest {ipfSpread.Max() * 100:0.0}; {splitIpf} split districts, {crossIpf} precincts against their district.");
            m.m_Lines.Add("");
            m.m_Lines.Add($"  | District | Precincts | {party0} (district) | Spread, no E8 | Spread, E8 raw | Spread, E8 + IPF |");
            m.m_Lines.Add("  | --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var row in rowsOut) m.m_Lines.Add("  " + row);
            return m;
        }

        public void Report(PrecinctLab.Report r, PrecinctInput input)
        {
            foreach (var l in m_Lines) r.Line(l);
        }
    }
}
