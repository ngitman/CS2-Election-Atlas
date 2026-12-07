using System.Linq;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Systems
{
    /// <summary>The precinct plan and boundaries made from one census, before the votes are allocated.</summary>
    internal sealed class PreparedPrecincts
    {
        public readonly BlockGraph Graph;
        public readonly PrecinctPlan Plan;
        public readonly PrecinctShapes Shapes;

        private PreparedPrecincts(BlockGraph graph, PrecinctPlan plan, PrecinctShapes shapes)
        {
            Graph = graph;
            Plan = plan;
            Shapes = shapes;
        }

        public static PreparedPrecincts Build(PrecinctInput input)
        {
            var settings = new PlanSettings { Mode = PrecinctMode.Random, Size = PrecinctSize.Medium, MinimumAverageAreaM2 = 80_000 };
            var graph = BlockGraph.Build(input, BlockSettings.ForCap(settings.CapForCity(input.TotalVoters)));
            var plan = PrecinctPlanner.Plan(graph, settings, 1);
            var shapes = PrecinctShapes.Build(graph, plan);
            // Homes go with a stray piece that joins another precinct, before the votes are allocated.
            plan.MoveUnits(graph, shapes.UnitMoves);
            return new PreparedPrecincts(graph, plan, shapes);
        }

        public PrecinctSnapshot[] Count(ElectionWithRates election, ElectionSnapshot snapshot, MapTint tint)
        {
            if (!Shapes.Rings.Any(rings => rings.Count != 0)) return null;

            var allocation = PrecinctAllocator.Allocate(election, Graph, Plan);
            var precincts = new PrecinctSnapshot[Plan.Precincts.Length];
            for (int q = 0; q < precincts.Length; q++)
            {
                var precinct = Plan.Precincts[q];
                var result = allocation.Returns[q];
                int winner = result?.Tally.WinnerIndex ?? -1;
                uint color = tint.DistrictColor(winner, winner >= 0 ? snapshot.Parties[winner].Color : 0u, result?.Tally.Margin ?? 0f);
                precincts[q] = new PrecinctSnapshot(precinct.District, precinct.Number, Shapes.Rings[q].ToArray(),
                    result?.Tally.Eligible ?? precinct.Voters, result?.PartyVotes.ToArray() ?? new long[snapshot.Parties.Length], color);
            }
            return precincts;
        }
    }
}
