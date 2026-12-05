using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model.Precincts;
using Xunit;
using static ElectionAtlas.Model.Tests.PrecinctFixtures;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>The planner on the fixtures of PRECINCTS.md section 13, in both modes.</summary>
    public class PrecinctPlannerTests
    {
        private static readonly PrecinctMode[] Modes = { PrecinctMode.Random, PrecinctMode.PollingPlaces };

        public static IEnumerable<object[]> FixturesAndModes()
        {
            foreach (var name in Fixtures.Keys)
                foreach (var mode in Modes)
                    yield return new object[] { name, mode };
        }

        [Theory]
        [MemberData(nameof(FixturesAndModes))]
        public void EveryFixturePlansIntoConnectedPrecinctsWithinTheLimits(string fixture, PrecinctMode mode)
        {
            var (graph, settings) = Fixtures[fixture]();
            settings.Mode = mode;
            var plan = PrecinctPlanner.Plan(graph, settings, 7);
            var again = PrecinctPlanner.Plan(graph, settings, 7);

            CheckPlan(graph, plan, fixture != "sparse district");
            Assert.Equal(plan.UnitPrecinct, again.UnitPrecinct);
            Assert.Equal(plan.Precincts, again.Precincts);
        }

        [Fact]
        public void EmptyDistrictsGetAPrecinctOnlyAfterVotersArrive()
        {
            var b = new PrecinctInputBuilder();
            int live = b.District("Live", -50, -50, 140, 140);
            int empty = b.District("Empty", 150, -50, 290, 140);
            var first = Grid(b, 2, 2, 100);
            int vacantRoad = b.Edge(b.Node(170, 0), b.Node(270, 0));
            int outsideRoad = b.Edge(first[1, 1], b.Node(100, 200));
            b.Home(outsideRoad, 0.75, 108, 175, -1, 40);
            var settings = new PlanSettings { CapOverride = 100, MinimumOverride = 20 };

            foreach (var mode in Modes)
            {
                settings.Mode = mode;
                var graph = BlockGraph.Build(b.Build());
                var plan = PrecinctPlanner.Plan(graph, settings, 1);
                Assert.Empty(plan.Precincts);
                Assert.Empty(plan.Districts);
                Assert.All(plan.UnitPrecinct, q => Assert.Equal(-1, q));
            }

            b.Home(0, 0.5, 50, 8, live, 40);
            foreach (var mode in Modes)
            {
                settings.Mode = mode;
                var graph = BlockGraph.Build(b.Build());
                var plan = PrecinctPlanner.Plan(graph, settings, 1);
                Assert.Contains(graph.Units, unit => unit.District == empty);
                Assert.Equal(live, Assert.Single(plan.Districts).District);
                Assert.Equal(40, Assert.Single(plan.Precincts).Voters);
                Assert.Equal(40, graph.Stats.VotersOutside);
                Assert.Equal(-1, plan.UnitPrecinct[graph.HomeUnit[0]]);
                CheckPlan(graph, plan, true);
            }

            b.Home(vacantRoad, 0.5, 220, 8, empty, 40);
            foreach (var mode in Modes)
            {
                settings.Mode = mode;
                var graph = BlockGraph.Build(b.Build());
                var plan = PrecinctPlanner.Plan(graph, settings, 1);
                Assert.Equal(2, plan.Districts.Count);
                Assert.Equal(40, Assert.Single(plan.Precincts, p => p.District == empty).Voters);
                CheckPlan(graph, plan, true);
            }
        }

        [Theory]
        [InlineData(85_513, 2_000, 500)]
        [InlineData(320_000, 2_000, 500)]
        [InlineData(327_188, 2_045, 511)]
        [InlineData(640_000, 4_000, 1_000)]
        public void MediumCapHasAFloorAndGrowsWithTheEligibleCity(int voters, int cap, int minimum)
        {
            var settings = new PlanSettings();
            Assert.Equal(cap, settings.CapForCity(voters));
            Assert.Equal(minimum, settings.MinimumForCap(cap));
        }

        [Fact]
        public void CompactDistrictRaisesItsVoterCapBeforeSeparatingOversizedBlocks()
        {
            var b = new PrecinctInputBuilder();
            int district = b.District("Compact", -15, -15, 195, 195);
            Grid(b, 4, 4, 60);
            HomesAlongEveryEdge(b, b.Build(), 3, 50, (x, z) => district);
            b.Home(0, 0.5, 30, 8, district, 2_100);
            var graph = BlockGraph.Build(b.Build(), new BlockSettings { ChunkVoters = 100_000 });

            var baseline = PrecinctPlanner.Plan(graph, new PlanSettings(), 1);
            var sized = PrecinctPlanner.Plan(graph, new PlanSettings { MinimumAverageAreaM2 = 80_000 }, 1);

            Assert.True(baseline.Precincts.Length > 1);
            Assert.Contains(baseline.Precincts, p => p.Oversized);
            var precinct = Assert.Single(sized.Precincts);
            Assert.False(precinct.Oversized);
            Assert.Equal(graph.Input.TotalVoters, precinct.Voters);
            Assert.Contains(sized.Log, line => line.Contains("area target"));
            CheckPlan(graph, sized, true);
        }

        [Fact]
        public void KIsOneAndKIsThirtyTwo()
        {
            var (small, s1) = Fixtures["k = 1"]();
            var one = PrecinctPlanner.Plan(small, s1, 1);
            Assert.Single(one.Precincts);

            var (big, s32) = Fixtures["k = 32"]();
            foreach (var mode in Modes)
            {
                s32.Mode = mode;
                var plan = PrecinctPlanner.Plan(big, s32, 1);
                Assert.Equal(32, plan.Precincts.Length);
                CheckPlan(big, plan, true);
            }
        }

        [Fact]
        public void AnOversizedTowerIsItsOwnPrecinct()
        {
            var (graph, settings) = Fixtures["oversized tower"]();
            foreach (var mode in Modes)
            {
                settings.Mode = mode;
                var plan = PrecinctPlanner.Plan(graph, settings, 3);
                var tower = plan.Precincts.Single(p => p.Oversized);
                Assert.Equal(1, tower.Units);
                Assert.InRange(tower.Voters, 5000, 5030); // the tower, plus its street side's houses
                Assert.Contains(graph.HomeUnit[graph.HomeUnit.Length - 1], Enumerable.Range(0, graph.Units.Length).Where(u => plan.UnitPrecinct[u] == Array.IndexOf(plan.Precincts, tower)));
            }
        }

        [Fact]
        public void RaisingTheCapForThePrecinctLimitReconsidersOversizedUnits()
        {
            // 1,440 voters in houses and a 300-voter tower, cap 200, at most 4 precincts: the cap must rise to about 545,
            // and the tower then fits in an ordinary precinct instead of standing alone as an oversized one.
            var b = new PrecinctInputBuilder();
            int d = b.District("D", -50, -50, 400, 400);
            Grid(b, 4, 4, 100);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 3, 10, (x, z) => d);
            b.Home(0, 0.5, 50, 9, d, 300);
            var graph = BlockGraph.Build(b.Build(), BlockSettings.ForCap(200));
            foreach (var mode in Modes)
            {
                var settings = new PlanSettings { Mode = mode, CapOverride = 200, MinimumOverride = 50, MaxPrecinctsPerDistrict = 4 };
                var plan = PrecinctPlanner.Plan(graph, settings, 1);
                var stats = plan.Districts.Single();
                Assert.True(stats.Cap > 330, $"cap {stats.Cap}");
                Assert.Equal(stats.Cap / 4, stats.Minimum);
                Assert.DoesNotContain(plan.Precincts, p => p.Oversized);
                Assert.True(plan.Precincts.Length <= 4);
            }
        }

        [Fact]
        public void APieceTooSmallForAPrecinctBecomesAFlaggedExclave()
        {
            var (graph, settings) = Fixtures["highway through the district"]();
            foreach (var mode in Modes)
            {
                settings.Mode = mode;
                var plan = PrecinctPlanner.Plan(graph, settings, 5);
                var stats = plan.Districts.Single();
                Assert.Equal(2, stats.Pieces);
                Assert.Equal(1, stats.ExclavePieces);
                Assert.Single(plan.Precincts, p => p.HasExclave);
            }
        }

        [Fact]
        public void LinesPreferArterialsOverLocalStreets()
        {
            // Random mode chooses among the same 16 trees either way, so one seed can pick the same plan: sum over seeds.
            var (graph, settings) = ArterialGrid();
            foreach (var mode in Modes)
            {
                long real = 0, blind = 0;
                for (ulong seed = 1; seed <= 6; seed++)
                {
                    settings.Mode = mode;
                    settings.UniformWeights = false;
                    var weighted = PrecinctPlanner.Plan(graph, settings, seed);
                    settings.UniformWeights = true;
                    var uniform = PrecinctPlanner.Plan(graph, settings, seed);
                    long r = PrecinctPlanner.CutWeight(graph, weighted.UnitPrecinct), u = PrecinctPlanner.CutWeight(graph, uniform.UnitPrecinct);
                    Assert.Equal(r, weighted.CutWeight);
                    if (mode == PrecinctMode.Random) Assert.True(r <= u, $"seed {seed}: weighted plan cuts {r}, the uniform-weight plan {u}");
                    real += r;
                    blind += u;
                }
                Assert.True(real < blind, $"{mode}: weighted plans cut {real}, the uniform-weight plans {blind}");
            }
        }

        [Fact]
        public void RefiningShortensTheBordersAndKeepsTheLimits()
        {
            foreach (string fixture in new[] { "grid", "L shape", "k = 32" })
            {
                var (graph, settings) = Fixtures[fixture]();
                long refined = 0, drawn = 0;
                for (ulong seed = 1; seed <= 5; seed++)
                {
                    settings.Refine = false;
                    var before = PrecinctPlanner.Plan(graph, settings, seed);
                    settings.Refine = true;
                    var after = PrecinctPlanner.Plan(graph, settings, seed);
                    CheckPlan(graph, after, true);
                    Assert.Equal(before.Precincts.Length, after.Precincts.Length);
                    Assert.True(after.Districts.Sum(d => d.SizeViolations) <= before.Districts.Sum(d => d.SizeViolations));
                    drawn += before.CutWeight;
                    refined += after.CutWeight;
                }
                Assert.True(refined < drawn * 95 / 100, $"{fixture}: {refined} after refining, {drawn} before");
            }
        }

        [Fact]
        public void LinesFollowStreetsRatherThanCutBlocks()
        {
            // Blocks of about 360 voters in chunks of up to 150: with a block cut priced like any street, lines run through
            // blocks; at the default price they stay on the streets.
            int cheap = 0, priced = 0;
            foreach (int chunkCut in new[] { 10, new BlockSettings().ChunkCut })
            {
                var b = new PrecinctInputBuilder();
                int d = b.District("D", -50, -50, 1000, 1000);
                Grid(b, 10, 10, 90);
                var sofar = b.Build();
                HomesAlongEveryEdge(b, sofar, 3, 30, (x, z) => d);
                var graph = BlockGraph.Build(b.Build(), new BlockSettings { ChunkVoters = 150, ChunkCut = chunkCut });
                Assert.True(graph.Stats.ChunkUnits > 0);
                for (ulong seed = 1; seed <= 4; seed++)
                {
                    var plan = PrecinctPlanner.Plan(graph, new PlanSettings { CapOverride = 4000 }, seed);
                    int split = 0;
                    for (int f = 0; f < graph.FaceCount; f++)
                    {
                        if (graph.FaceIsRing[f]) continue;
                        var owners = new HashSet<int>();
                        for (int i = graph.FaceFirst[f]; i < graph.FaceFirst[f + 1]; i++) owners.Add(plan.UnitPrecinct[graph.UnitOf[graph.FaceHalfEdges[i]]]);
                        if (owners.Count > 1) split++;
                    }
                    if (chunkCut == 10) cheap += split; else priced += split;
                }
            }
            Assert.True(priced * 4 < cheap, $"{priced} blocks split at the default price, {cheap} at a street's");
        }

        [Fact]
        public void DifferentSeedsGiveDifferentRandomPlans()
        {
            var (graph, settings) = Fixtures["grid"]();
            var a = PrecinctPlanner.Plan(graph, settings, 1);
            var b = PrecinctPlanner.Plan(graph, settings, 2);
            Assert.NotEqual(a.UnitPrecinct, b.UnitPrecinct);
        }

        // ------------------------------------------------------------ polling place mode

        [Fact]
        public void TransportDualsReproduceTheAssignmentApartFromAtMostKMinusOneSplits()
        {
            var rng = new Random(5);
            for (int trial = 0; trial < 40; trial++)
            {
                int n = rng.Next(5, 60), k = rng.Next(1, 7);
                var supply = new long[n];
                for (int i = 0; i < n; i++) supply[i] = rng.Next(0, 4) == 0 ? 0 : rng.Next(1, 300);
                long total = supply.Sum();
                var capacity = new long[k];
                for (int s = 0; s < k; s++) capacity[s] = total / k + (s < total % k ? 1 : 0);
                // Distances from points on a grid (ties are common, as on real street grids).
                var px = Enumerable.Range(0, n).Select(_ => rng.Next(0, 10)).ToArray();
                var pz = Enumerable.Range(0, n).Select(_ => rng.Next(0, 10)).ToArray();
                var cost = new long[n * k];
                for (int i = 0; i < n; i++)
                    for (int s = 0; s < k; s++)
                        cost[i * k + s] = 100L * (Math.Abs(px[i] - px[s % n]) + Math.Abs(pz[i] - pz[s % n]));

                var t = TransportSolver.Solve(n, k, supply, capacity, cost);

                int split = 0;
                for (int i = 0; i < n; i++)
                {
                    long row = 0;
                    int used = 0;
                    long best = long.MaxValue;
                    for (int s = 0; s < k; s++) best = Math.Min(best, cost[i * k + s] - t.Potential[s]);
                    for (int s = 0; s < k; s++)
                    {
                        long f = t.Flow[i * k + s];
                        row += f;
                        if (f > 0)
                        {
                            used++;
                            Assert.Equal(best, cost[i * k + s] - t.Potential[s]); // the duals pick every center it uses
                        }
                    }
                    Assert.Equal(supply[i], row);
                    if (used > 1) split++;
                }
                for (int s = 0; s < k; s++) Assert.Equal(capacity[s], Enumerable.Range(0, n).Sum(i => t.Flow[i * k + s]));
                Assert.True(split <= Math.Max(0, k - 1), $"trial {trial}: {split} split units with k = {k}");
            }
        }

        [Fact]
        public void NoCenterIsCapturedAndEveryPrecinctHoldsItsCenter()
        {
            foreach (var build in Fixtures.Values)
            {
                var (graph, settings) = build();
                settings.Mode = PrecinctMode.PollingPlaces;
                var plan = PrecinctPlanner.Plan(graph, settings, 9);
                if (plan.Districts.Any(d => d.FellBack)) continue;
                for (int q = 0; q < plan.Precincts.Length; q++)
                {
                    var p = plan.Precincts[q];
                    if (p.Oversized || p.CenterUnit < 0) continue;
                    Assert.Equal(q, plan.UnitPrecinct[p.CenterUnit]);
                }
            }
        }

        [Fact]
        public void TwoCandidatesInOneUnitAreDedupedByPriority()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("D", -50, -50, 500, 500);
            Grid(b, 4, 4, 120);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 3, 10, (x, z) => d);
            b.Candidate(PollingKind.Park, 0, 0.5, 60, 8, d, "Park");          // edge 0 runs (0,0)->(120,0); left is north
            b.Candidate(PollingKind.School, 0, 0.4, 48, 8, d, "School");      // same street side, same unit
            var graph = BlockGraph.Build(b.Build(), BlockSettings.ForCap(2000));
            Assert.Equal(graph.CandidateUnit[0], graph.CandidateUnit[1]);

            var plan = PrecinctPlanner.Plan(graph, new PlanSettings { Mode = PrecinctMode.PollingPlaces }, 1);
            Assert.Equal(1, plan.Districts.Single().Candidates);
            var real = plan.Precincts.Single(p => !p.VirtualCenter);
            Assert.Equal(1, real.PollingPlace); // the school, not the park
        }

        [Fact]
        public void VirtualCentersShareTheNearestRealPollingPlace()
        {
            var b = new PrecinctInputBuilder();
            int d = b.District("D", -50, -50, 1300, 400);
            Grid(b, 12, 3, 100);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, 4, 20, (x, z) => d); // 12x3 grid: 57 edges x 8 x 20 = 9,120 voters
            b.Candidate(PollingKind.School, 0, 0.5, 8, 50, d, "Only School");
            var graph = BlockGraph.Build(b.Build(), BlockSettings.ForCap(4000));
            var plan = PrecinctPlanner.Plan(graph, new PlanSettings { Mode = PrecinctMode.PollingPlaces, Size = PrecinctSize.Large }, 1);

            Assert.False(plan.Districts.Single().FellBack, string.Join("; ", plan.Log));
            Assert.Equal(3, plan.Precincts.Length);
            Assert.Equal(2, plan.Precincts.Count(p => p.VirtualCenter));
            Assert.All(plan.Precincts, p => Assert.Equal(0, p.PollingPlace));
        }

        [Fact]
        public void PollingModeFallsBackToRandomWhenTheCapIsBroken()
        {
            // Three blocks in a row: 1,900 voters, 200, 1,900, no chunking. Two catchments of 2,000 must split the middle
            // block, which then goes wholly to one side: 2,100, over the cap.
            var b = new PrecinctInputBuilder();
            int d = b.District("D", -50, -50, 400, 200);
            Grid(b, 4, 2, 100);
            int bottomA = 0, bottomB = 3, bottomC = 6; // the horizontal edges along z = 0 (Grid's edge order)
            var sofar = b.Build();
            Assert.All(new[] { bottomA, bottomB, bottomC }, e => Assert.Equal(0, sofar.Nodes[sofar.Edges[e].Start].Z));
            b.Home(bottomA, 0.5, 50, 8, d, 1900);
            b.Home(bottomB, 0.5, 150, 8, d, 200);
            b.Home(bottomC, 0.5, 250, 8, d, 1900);
            b.Candidate(PollingKind.School, bottomA, 0.4, 40, 8, d, "West School");
            b.Candidate(PollingKind.School, bottomC, 0.6, 260, 8, d, "East School");
            var graph = BlockGraph.Build(b.Build(), new BlockSettings { ChunkVoters = 100_000 });

            var plan = PrecinctPlanner.Plan(graph, new PlanSettings { Mode = PrecinctMode.PollingPlaces }, 1);
            var stats = plan.Districts.Single();
            Assert.True(stats.FellBack);
            Assert.Equal(PrecinctMode.Random, stats.Mode);
            Assert.Contains(plan.Log, l => l.Contains("drew it in random mode"));
        }

        // ------------------------------------------------------------ fixtures

        private static readonly Dictionary<string, Func<(BlockGraph, PlanSettings)>> Fixtures = new Dictionary<string, Func<(BlockGraph, PlanSettings)>>
        {
            ["grid"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 1000, 1000);
                Grid(b, 10, 10, 90);
                return (x, z) => d;
            }, 3, 10),

            ["L shape"] = () => Make(b =>
            {
                int d = b.District("L", (-50, -50), (900, -50), (900, 400), (400, 400), (400, 900), (-50, 900));
                Grid(b, 10, 10, 90);
                return (x, z) => x < 400 || z < 400 ? d : -1;
            }, 3, 10),

            ["district with a hole"] = () => Make(b =>
            {
                int inner = b.District("Inner", 280, 280, 530, 530);
                int outer = b.District("Outer", -50, -50, 900, 900);
                Grid(b, 10, 10, 90);
                return (x, z) => x > 280 && x < 530 && z > 280 && z < 530 ? inner : outer;
            }, 3, 10),

            ["two lobes joined by one street"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 1400, 500);
                var west = Grid(b, 5, 5, 100);
                var east = Grid(b, 5, 5, 100, 900, 0);
                b.Edge(west[4, 2], east[0, 2]);
                return (x, z) => d;
            }, 3, 12),

            ["river with one bridge"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 1400, 500);
                var west = Grid(b, 5, 5, 100);
                var east = Grid(b, 5, 5, 100, 700, 0);
                b.Edge(west[4, 2], east[0, 2], RoadClass.Local, RoadEdgeFlags.Elevated);
                return (x, z) => d;
            }, 3, 12),

            // A highway at x = 800 runs on past both edges of the grid, so it really cuts the district; few live east of it.
            ["highway through the district"] = () => Make(b =>
            {
                int d = b.District("D", -50, -150, 1000, 600);
                var nodes = Grid(b, 10, 5, 100, 0, 0, (i, j, horizontal) => !horizontal && i == 8 ? RoadClass.Highway : RoadClass.Local);
                b.Edge(nodes[8, 0], b.Node(800, -100), RoadClass.Highway);
                b.Edge(nodes[8, 4], b.Node(800, 500), RoadClass.Highway);
                return (x, z) => d;
            }, 3, 10, skip: (input, e) => input.Nodes[input.Edges[e].Start].X >= 80_000 && input.Nodes[input.Edges[e].Start].Z > 0),

            ["sparse district"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 600, 600);
                Grid(b, 6, 6, 100);
                return (x, z) => d;
            }, 1, 3, skip: (input, e) => e % 4 != 0),

            ["one populated block"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 600, 600);
                Grid(b, 6, 6, 100);
                return (x, z) => d;
            }, 10, 20, skip: (input, e) => !(input.Nodes[input.Edges[e].Start].X == 20_000 && input.Nodes[input.Edges[e].Start].Z == 20_000)),

            ["oversized tower"] = () =>
            {
                var b = new PrecinctInputBuilder();
                int d = b.District("D", -50, -50, 1000, 1000);
                Grid(b, 8, 8, 100);
                var sofar = b.Build();
                HomesAlongEveryEdge(b, sofar, 3, 10, (x, z) => d);
                b.Home(10, 0.5, 108, 250, d, 5000);
                return (BlockGraph.Build(b.Build(), BlockSettings.ForCap(2000)), new PlanSettings());
            },

            ["k = 1"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 400, 400);
                Grid(b, 4, 4, 100);
                return (x, z) => d;
            }, 3, 10), // 24 edges x 6 homes x 10 = 1,440 voters

            ["k = 32"] = () => Make(b =>
            {
                int d = b.District("D", -50, -50, 2000, 2000);
                Grid(b, 17, 17, 80);
                return (x, z) => d;
            }, 3, 6, cap: 200, minimum: 50),
        };

        private static (BlockGraph, PlanSettings) Make(Func<PrecinctInputBuilder, Func<double, double, int>> roads, int perSide, int voters,
            Func<PrecinctInput, int, bool> skip = null, int cap = 0, int minimum = 0)
        {
            var b = new PrecinctInputBuilder();
            var districtAt = roads(b);
            var sofar = b.Build();
            HomesAlongEveryEdge(b, sofar, perSide, voters, districtAt, skip == null ? (Func<int, bool>)null : e => skip(sofar, e), slots: 4);
            // A couple of candidates per fixture, so polling place mode has real centers.
            var built = b.Build();
            for (int e = 0; e < built.Edges.Length; e += Math.Max(1, built.Edges.Length / 5))
            {
                var edge = built.Edges[e];
                var a = built.Nodes[edge.Start];
                int dist = districtAt(a.X / 100.0, a.Z / 100.0);
                if (dist >= 0) b.Candidate(e % 2 == 0 ? PollingKind.School : PollingKind.FireStation, e, 0.5, a.X / 100.0 + 1, a.Z / 100.0 + 9, dist, $"Candidate {e}");
            }
            var settings = new PlanSettings { CapOverride = cap, MinimumOverride = minimum };
            return (BlockGraph.Build(b.Build(), BlockSettings.ForCap(settings.Cap)), settings);
        }

        /// <summary>A 13x13 grid with arterials every fourth street: lines along them cost 0.3 per metre.</summary>
        private static (BlockGraph, PlanSettings) ArterialGrid()
        {
            return Make(b =>
            {
                int d = b.District("D", -50, -50, 1300, 1300);
                Grid(b, 13, 13, 100, 0, 0, (i, j, horizontal) => (horizontal ? j : i) % 4 == 0 ? RoadClass.Arterial : RoadClass.Local);
                return (x, z) => d;
            }, 3, 12);
        }

        // ------------------------------------------------------------ checks

        private static void CheckPlan(BlockGraph graph, PrecinctPlan plan, bool sizesWithinLimits)
        {
            int cap = plan.Districts.Count > 0 ? plan.Districts[0].Cap : plan.Settings.Cap;
            var populatedDistricts = new HashSet<int>(graph.Units.Where(u => u.Voters > 0 && u.District >= 0).Select(u => u.District));
            for (int u = 0; u < graph.Units.Length; u++)
            {
                if (!populatedDistricts.Contains(graph.Units[u].District)) { Assert.Equal(-1, plan.UnitPrecinct[u]); continue; }
                Assert.True(plan.UnitPrecinct[u] >= 0, $"unit {u} has no precinct");
                Assert.Equal(graph.Units[u].District, plan.Precincts[plan.UnitPrecinct[u]].District);
            }

            for (int q = 0; q < plan.Precincts.Length; q++)
            {
                var units = Enumerable.Range(0, graph.Units.Length).Where(u => plan.UnitPrecinct[u] == q).ToList();
                Assert.Equal(plan.Precincts[q].Units, units.Count);
                Assert.Equal(plan.Precincts[q].Voters, units.Sum(u => graph.Units[u].Voters));
                int pieces = Components(graph, plan.UnitPrecinct, q, units);
                if (!plan.Precincts[q].HasExclave) Assert.Equal(1, pieces);
            }

            if (sizesWithinLimits)
                Assert.All(plan.Districts, d => Assert.True(d.SizeViolations == 0, $"district {d.District}: {d.SizeViolations} precincts outside [{d.Minimum}, {d.Cap}]: " + string.Join("; ", plan.Log)));

            // Numbers run 1..n per district, north-west first.
            foreach (var group in plan.Precincts.GroupBy(p => p.District))
                Assert.Equal(Enumerable.Range(1, group.Count()), group.Select(p => p.Number).OrderBy(x => x));
            _ = cap;
        }

        private static int Components(BlockGraph graph, int[] unitPrecinct, int q, List<int> units)
        {
            var seen = new HashSet<int>();
            int pieces = 0;
            foreach (int start in units)
            {
                if (!seen.Add(start)) continue;
                pieces++;
                var stack = new Stack<int>();
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int u = stack.Pop();
                    for (int i = graph.AdjStart[u]; i < graph.AdjStart[u + 1]; i++)
                    {
                        int v = graph.Links[graph.AdjLinks[i]].Other(u);
                        if (unitPrecinct[v] == q && seen.Add(v)) stack.Push(v);
                    }
                }
            }
            return pieces;
        }
    }
}
