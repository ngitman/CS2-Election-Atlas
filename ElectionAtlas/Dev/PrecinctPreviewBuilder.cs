#if DEV_TOOLS
using System.Diagnostics;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using ElectionAtlas.Systems;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only. "Preview precinct map": the first in-game precinct overlay (PRECINCTS.md phase 5), before precinct
    /// returns are saved with elections (phase 4). It reads the city, draws a Random Medium plan on today's roads, runs
    /// the next election as today's voters would decide it (the same parameters a real election uses), allocates its
    /// district results exactly to the precincts, and hands the map its triangles and winner-and-margin colors.
    /// Nothing is saved or recorded.
    /// </summary>
    internal static class PrecinctPreviewBuilder
    {
        /// <summary>The owner's pick for the first overlay (2026-11-30): districts aim for at least this area per precinct.</summary>
        public const int AreaTargetM2 = 80_000;

        public static string Build(PrecinctExport export, VoterReader reader, ElectionSystem elections, ElectionsUISystem ui,
            MapTint tint, string city, string source)
        {
            var total = Stopwatch.StartNew();
            var input = export.BuildInput(reader, city, source, out var table, out var districts, out string inputTiming);
            if (table.TotalVoters == 0) return "No voters yet, so there are no precincts to show.";

            var settings = new PlanSettings { Mode = PrecinctMode.Random, Size = PrecinctSize.Medium, MinimumAverageAreaM2 = AreaTargetM2 };
            var sw = Stopwatch.StartNew();
            var graph = BlockGraph.Build(input, BlockSettings.ForCap(settings.CapForCity(input.TotalVoters)));
            double graphMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            var plan = PrecinctPlanner.Plan(graph, settings, 1);
            double planMs = sw.Elapsed.TotalMilliseconds;

            // Shapes before votes: a stray piece that joins the precinct around it takes its homes along.
            sw.Restart();
            var geometry = PrecinctMapGeometry.Build(graph, plan);
            plan.MoveUnits(graph, geometry.Shapes.UnitMoves);
            double geometryMs = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            var election = elections.PreviewNextElection(table, districts);
            var allocation = PrecinctAllocator.Allocate(election, graph, plan);
            double electionMs = sw.Elapsed.TotalMilliseconds;

            // Each precinct as the same view a district's Election section shows: name, result and tint.
            var parties = elections.CurrentParties();
            var colors = new uint[plan.Precincts.Length];
            var views = new DistrictView[plan.Precincts.Length];
            var districtIds = new long[plan.Precincts.Length];
            var won = new int[parties.Length];
            for (int q = 0; q < colors.Length; q++)
            {
                var precinct = plan.Precincts[q];
                var result = allocation.Returns[q];
                var view = new DistrictView
                {
                    Id = -2 - q, // not a district entity; only read for display
                    Name = $"{input.Districts[precinct.District].Name} · Precinct {precinct.Number}",
                    Eligible = result?.Tally.Eligible ?? precinct.Voters,
                    PartyVotes = new long[parties.Length],
                    Trend = System.Array.Empty<float>(),
                };
                views[q] = view;
                districtIds[q] = input.Districts[precinct.District].Id;
                colors[q] = tint.NoResult;
                view.Color = tint.NoResult;
                if (result == null) continue;
                for (int p = 0; p < parties.Length && p < result.PartyVotes.Count; p++) view.PartyVotes[p] = result.PartyVotes[p];
                view.Votes = result.Tally.Votes;
                view.Turnout = result.Tally.Turnout;
                if (!result.Tally.HasWinner) continue;
                int winner = result.Tally.WinnerIndex;
                view.Winner = winner;
                view.WinnerShare = view.Share(winner);
                view.Margin = result.Tally.Margin;
                view.Color = colors[q] = tint.DistrictColor(winner, parties[winner].Color, result.Tally.Margin);
                won[winner]++;
            }

            // Homes by building, for clicks: the plan knows each home's precinct exactly.
            var homePrecinct = new System.Collections.Generic.Dictionary<int, int>();
            for (int h = 0; h < input.Homes.Length; h++)
            {
                int unit = graph.HomeUnit[h];
                int q = unit >= 0 ? plan.UnitPrecinct[unit] : -1;
                if (q >= 0) homePrecinct[input.Homes[h].SourceId] = q;
            }

            var rows = new PrecinctMapPreview.PartyRow[parties.Length];
            var shares = election.Result.Shares;
            for (int p = 0; p < parties.Length; p++)
                rows[p] = new PrecinctMapPreview.PartyRow(parties[p].Id, parties[p].Name, parties[p].Color, shares[p], won[p]);
            int unallocated = allocation.UnallocatedDistricts.Count;
            ui.ShowPrecinctMap(new PrecinctMapPreview(geometry, colors, districtIds, views, parties, rows, homePrecinct,
                $"Precinct preview: {plan.Precincts.Length} precincts",
                "Today's voters in the next election, on today's roads (Random, Medium). A preview: nothing is saved. Click anywhere in a precinct to see its result." +
                    (unallocated > 0 ? $" {unallocated} district(s) couldn't be split exactly and stay grey." : ""),
                "Preview: the next election with today's voters"));

            var shapes = geometry.Shapes;
            Mod.Log.Info($"[precincts] preview: {plan.Precincts.Length} precincts in {plan.Districts.Count} districts, {geometry.Triangles.Count} triangles " +
                $"({geometry.Polygons} shapes, {geometry.FailedPolygons} not fully triangulated; {shapes.Cells} grid cells, {shapes.PiecesJoined} stray pieces joined, {shapes.UnitMoves.Count} units moved with them, " +
                $"{shapes.OutlineFallbacks} edges kept on the grid, {shapes.PlainBorders} borders redrawn on the grid, {shapes.BrokenRings} broken rings), " +
                $"{allocation.UnallocatedDistricts.Count} districts without exact returns; {inputTiming}, blocks {graphMs:0} ms, plan {planMs:0} ms, " +
                $"election and allocation {electionMs:0} ms, triangles {geometryMs:0} ms, total {total.Elapsed.TotalMilliseconds:0} ms");
            return $"Precinct preview: {plan.Precincts.Length} precincts, {geometry.Triangles.Count:N0} triangles, built in {total.Elapsed.TotalMilliseconds:0} ms. " +
                "The map shows it now; switch with Districts / Precincts in the legend.";
        }
    }
}
#endif
