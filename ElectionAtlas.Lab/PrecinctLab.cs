using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// The precinct experiment (PRECINCTS.md section 12, phase 2): builds the block graph from an exported city, plans
    /// both modes, and writes an SVG map per mode plus a report of stats, timings and the Lab questions' measurements.
    /// </summary>
    internal static class PrecinctLab
    {
        public const string Usage = @"Usage: dotnet run --project ElectionAtlas.Lab -- precincts <city.eapi | folder> [options]
       dotnet run --project ElectionAtlas.Lab -- precincts --sample [out.eapi]
       dotnet run --project ElectionAtlas.Lab -- precincts --compare <before.eapi> <after.eapi>

  <city.eapi>          a file from Developer > Export precinct inputs
  <folder>             runs the newest .eapi in that folder
  --sample [out.eapi]  writes a synthetic city (and plans it when no path follows)
  --compare A B        how far roads and representative points moved between two exports (Lab questions 3 and 4)
  --size NAME          Small | Medium | Large (default Medium)
  --mode NAME          random | polling | both (default both)
  --seed N             plan seed (default 1)
  --out FOLDER         where the maps and report go (default: <city>-precincts next to the input)
  --arterial-width M   local roads at least this wide count as arterials (default 20; 0 turns it off)
  --parties 2|4        lineup for the precinct margin comparison (default 2)
  --choropleth yes    also write a map of the modeled precinct winners and margins
  --district-fill yes also write a results map with inferred coverage to district edges
  --min-precinct-area M2  size precincts using a minimum average district area (0 disables it)
  --diagnose yes      list non-block faces with bounds and source road IDs
  --include-owned yes  keep edges that have an Owner (roads inside building lots; left out by default)";

        public static int Run(string[] args)
        {
            if (args.Length > 0 && args[0] == "--compare")
            {
                if (args.Length < 3) throw new ArgumentException("--compare needs two .eapi files.");
                Compare(Load(args[1]), Load(args[2]), args[1], args[2]);
                return 0;
            }

            PrecinctInput input;
            string path, name;
            int first = 1;
            if (args.Length > 0 && args[0] == "--sample")
            {
                input = PrecinctSampleCity.Build();
                if (args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal))
                {
                    using (var f = File.Create(args[1])) PrecinctInputFile.Write(f, input);
                    Console.WriteLine($"Wrote the synthetic city to {Path.GetFullPath(args[1])}");
                    return 0;
                }
                path = Path.Combine(Directory.GetCurrentDirectory(), "sample-city.eapi");
                name = "sample-city";
            }
            else
            {
                if (args.Length == 0) { Console.WriteLine(Usage); return 1; }
                path = Resolve(args[0]);
                name = Path.GetFileNameWithoutExtension(path);
                var sw0 = Stopwatch.StartNew();
                input = Load(path);
                Console.WriteLine($"Read {Path.GetFileName(path)} in {sw0.Elapsed.TotalMilliseconds:0} ms");
            }

            var opts = Options(args.Skip(first).ToArray());
            var size = (PrecinctSize)Enum.Parse(typeof(PrecinctSize), Get(opts, "size", "Medium"), true);
            string modes = Get(opts, "mode", "both").ToLowerInvariant();
            ulong seed = ulong.Parse(Get(opts, "seed", "1"), CultureInfo.InvariantCulture);
            var parties = SampleParties.Get(int.Parse(Get(opts, "parties", "2"), CultureInfo.InvariantCulture));
            bool districtFill = Get(opts, "district-fill", "no").StartsWith("y", StringComparison.OrdinalIgnoreCase);
            bool choropleth = districtFill || Get(opts, "choropleth", "no").StartsWith("y", StringComparison.OrdinalIgnoreCase);
            string outDir = Get(opts, "out", Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), name + "-precincts"));
            Directory.CreateDirectory(outDir);

            var settings = new PlanSettings
            {
                Size = size,
                MinimumAverageAreaM2 = int.Parse(Get(opts, "min-precinct-area", "0"), CultureInfo.InvariantCulture),
            };
            if (settings.MinimumAverageAreaM2 < 0)
                throw new ArgumentException("--min-precinct-area must be zero or positive.");
            long totalVoters = input.TotalVoters;
            int cityCap = settings.CapForCity(totalVoters);
            var blockSettings = BlockSettings.ForCap(cityCap);
            blockSettings.ArterialMinWidthCm = (int)Math.Round(100 * double.Parse(Get(opts, "arterial-width", "20"), CultureInfo.InvariantCulture));
            blockSettings.IncludeOwnedEdges = Get(opts, "include-owned", "no").StartsWith("y", StringComparison.OrdinalIgnoreCase);

            var report = new Report();
            report.Line($"# Precincts: {input.City} ({name})");
            report.Line($"Source: {input.Source}. Size {size} (starting cap {settings.Cap:N0}, city cap {cityCap:N0}, minimum {settings.MinimumForCap(cityCap):N0}), seed {seed}.");
            if (settings.MinimumAverageAreaM2 > 0)
                report.Line($"District sizing targets at least {settings.MinimumAverageAreaM2:N0} m² per precinct on average.");
            report.Line($"Input: {input.Nodes.Length:N0} nodes, {input.Edges.Length:N0} edges, {input.Points.Length:N0} polyline points, {input.Homes.Length:N0} homes, " +
                $"{totalVoters:N0} voters, {input.Districts.Length} districts, {input.Candidates.Length:N0} polling place candidates, {input.ZoneBlocks.Length:N0} zone blocks. " +
                $"Road content fingerprint {RoadNetworkFingerprint.Compute(input.Nodes, input.Edges, input.Points):X16} (recorded at export {input.RoadFingerprint:X16}).");

            var sw = Stopwatch.StartNew();
            var graph = BlockGraph.Build(input, blockSettings);
            double buildMs = sw.Elapsed.TotalMilliseconds;
            ReportGraph(report, graph, buildMs);
            if (Get(opts, "diagnose", "no").StartsWith("y", StringComparison.OrdinalIgnoreCase)) Diagnose(report, graph);
            ReportRoadWidths(report, input);

            foreach (var mode in new[] { PrecinctMode.Random, PrecinctMode.PollingPlaces })
            {
                if (modes != "both" && !(modes.StartsWith("poll") ? mode == PrecinctMode.PollingPlaces : mode == PrecinctMode.Random)) continue;
                settings.Mode = mode;
                sw.Restart();
                var plan = PrecinctPlanner.Plan(graph, settings, seed);
                double planMs = sw.Elapsed.TotalMilliseconds;
                string tag = mode == PrecinctMode.Random ? "random" : "polling";
                ReportPlan(report, graph, plan, planMs, tag);
                var margins = Margins.Measure(graph, plan, parties, seed);
                margins.Report(report, input);
                var areas = new PrecinctMapAreas(graph, plan);
                ReportBytes(report, graph, plan, margins, areas);
                string svg = Path.Combine(outDir, $"{name}-{tag}-{size.ToString().ToLowerInvariant()}.svg");
                SvgMap.Write(svg, graph, plan, $"{input.City} · {(mode == PrecinctMode.Random ? "Random" : "Polling places")} · {size} · {plan.Precincts.Length} precincts");
                report.Line($"Map: {svg}");
                if (choropleth)
                {
                    string resultsSvg = Path.Combine(outDir, $"{name}-{tag}-{size.ToString().ToLowerInvariant()}-results.svg");
                    SvgMap.Write(resultsSvg, graph, plan, $"{input.City} · Modeled precinct results", parties, margins.PreviewResults, areas);
                    report.Line($"Results preview: {resultsSvg}");
                    if (districtFill)
                    {
                        var fill = new PrecinctDistrictFill(graph, plan, areas);
                        string fillSvg = Path.Combine(outDir, $"{name}-{tag}-{size.ToString().ToLowerInvariant()}-results-district-fill.svg");
                        SvgMap.Write(fillSvg, graph, plan, $"{input.City} · Modeled precinct results", parties, margins.PreviewResults, areas, fill);
                        report.Line($"District-fill preview: {fillSvg}");
                        report.Line($"- Visual interpolation in {fill.Districts.Count} populated districts. " +
                            $"{fill.Districts.Sum(d => d.InferredCells):N0} grid cells filled, {fill.Districts.Sum(d => d.UnclaimedCells):N0} unclaimed.");
                    }
                }
            }

            if (graph.Log.Count > 0)
            {
                report.Line();
                report.Line("## Builder log (first entries)");
                foreach (var l in graph.Log.Take(60)) report.Line("- " + l);
            }

            string md = Path.Combine(outDir, $"{name}-precincts-{size.ToString().ToLowerInvariant()}.md");
            File.WriteAllText(md, report.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"Report: {md}");
            return 0;
        }

        private static PrecinctInput Load(string path)
        {
            using (var f = File.OpenRead(path)) return PrecinctInputFile.Read(f);
        }

        private static string Resolve(string arg)
        {
            if (Directory.Exists(arg))
            {
                var newest = new DirectoryInfo(arg).GetFiles("*" + PrecinctInputFile.Extension).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest == null) throw new IOException($"No {PrecinctInputFile.Extension} files in {arg}.");
                return newest.FullName;
            }
            if (!File.Exists(arg)) throw new IOException($"File not found: {arg}");
            return arg;
        }

        // ------------------------------------------------------------ graph (Lab questions 1 and 2)

        private static void ReportGraph(Report r, BlockGraph g, double ms)
        {
            var s = g.Stats;
            r.Line();
            r.Line("## Block graph");
            r.Line($"Built in {ms:0.0} ms: " + string.Join(", ", s.Timings.Select(t => $"{t.Stage} {t.Ms:0.0}")) + ".");
            r.Line($"- Edges: {s.SurfaceEdges:N0} on the surface, {s.ExcludedEdges:N0} bridges and tunnels left out, {s.OwnedEdges:N0} with an Owner left out, {s.ContractedEdges:N0} under 1 m contracted, {s.SubEdges:N0} after splits.");
            r.Line($"- **Q2 crossings without a node:** {s.CrossingsFound:N0} found, {s.CrossingsRepaired:N0} repaired with a node, {s.CrossingsDropped:N0} dropped (raised edge; {s.RaisedEdgesDropped:N0} edges dropped). " +
                $"{s.TouchesWithoutNode:N0} ends touch another edge without a node (counted, not repaired).");
            r.Line($"- Faces: {s.Blocks:N0} blocks, {s.OuterCycles:N0} outer cycles, {s.Outlines:N0} loop-free outlines, {s.Slivers:N0} slivers, {s.AnomalousFaces:N0} extra clockwise faces; {s.Networks:N0} networks ({s.LoopFreeNetworks:N0} loop-free, {s.InconsistentNetworks:N0} inconsistent, {s.NestedNetworks:N0} nested in another's block).");
            r.Line($"- Blocks: median {s.MedianBlockAreaM2:N0} m², largest {s.LargestBlockAreaM2:N0} m².");
            r.Line($"- Units: {s.Units:N0} ({s.BlockUnits:N0} whole blocks, {s.ChunkUnits:N0} block chunks, {s.RingUnits:N0} street-side pieces, {s.OrphanUnits:N0} orphans; {s.LargeEmptyUnits:N0} large empty blocks). Largest unit {s.MaxUnitVoters:N0} voters.");
            r.Line($"- Links: {s.Links:N0} (" + string.Join(", ", Enum.GetValues(typeof(LinkKind)).Cast<LinkKind>().Select(k => $"{k} {s.LinksByKind[(int)k]:N0}")) + $"); {s.BridgeChains:N0} bridge or tunnel chains, {s.BridgeLinksSkipped:N0} skipped.");
            r.Line($"- Homes: {s.Homes:N0}; {s.HomesOnEdge:N0} on their road edge ({s.HomesSideFromPolyline:N0} with the side worked out from the polyline), {s.HomesByFallback:N0} by the nearest street side, {s.HomesUnplaced:N0} unplaced ({s.VotersUnplaced:N0} voters); {s.MinorityHomes:N0} in a district other than their street side's.");
            long voters = Math.Max(1, s.Voters);
            r.Line($"- **Q1 ring share:** {Pct(s.VotersOnRingUnits, voters)} of voters live on street-side pieces, {Pct(s.VotersOnLoopFreeNetworks, voters)} on loop-free networks. {Pct(s.VotersOutside, voters)} live outside every district.");
            r.Line($"- Candidates: {s.CandidatesPlaced:N0} of {s.Candidates:N0} placed on a unit.");
        }

        /// <summary>Networks whose faces don't add up: their non-positive faces, biggest first, with where they are.</summary>
        private static void Diagnose(Report r, BlockGraph g)
        {
            r.Line();
            r.Line("## Diagnosis: networks and their non-block faces");
            for (int n = 0; n < g.NetworkCount; n++)
            {
                var faces = Enumerable.Range(0, g.FaceCount).Where(f => g.FaceNetwork[f] == n).ToList();
                if (faces.Count < 3 && g.NetworkConsistent[n]) continue;
                var rings = faces.Where(f => g.FaceIsRing[f]).OrderBy(f => g.FaceArea2[f]).ToList();
                r.Line($"- Network {n}: {faces.Count} faces ({faces.Count - rings.Count} blocks, {rings.Count} street-side), consistent {g.NetworkConsistent[n]}");
                foreach (int f in rings.Take(12))
                {
                    int count = g.FaceFirst[f + 1] - g.FaceFirst[f];
                    long x0 = long.MaxValue, z0 = long.MaxValue, x1 = long.MinValue, z1 = long.MinValue;
                    var sources = new SortedSet<int>();
                    for (int i = g.FaceFirst[f]; i < g.FaceFirst[f + 1]; i++)
                    {
                        int h = g.FaceHalfEdges[i];
                        int v = g.Origin(h);
                        x0 = Math.Min(x0, g.NodeX[v]); x1 = Math.Max(x1, g.NodeX[v]);
                        z0 = Math.Min(z0, g.NodeZ[v]); z1 = Math.Max(z1, g.NodeZ[v]);
                        if (sources.Count < 8) sources.Add(g.Input.Edges[g.SubSource[h >> 1]].SourceId);
                    }
                    r.Line($"  - face {f} ({g.FaceKinds[f]}): area {g.FaceArea2[f] / 20_000.0:N2} m², {count} half-edges, x {x0 / 100} to {x1 / 100}, z {z0 / 100} to {z1 / 100}; edges {string.Join(" ", sources)}");
                }
            }
        }

        /// <summary>E3: composition widths and speed limits of road edges, to pick the arterial threshold.</summary>
        private static void ReportRoadWidths(Report r, PrecinctInput input)
        {
            var roads = input.Edges.Where(e => e.Class == RoadClass.Local || e.Class == RoadClass.Arterial).ToList();
            if (roads.Count == 0 || roads.All(e => e.WidthCm == 0)) return;
            r.Line();
            r.Line("## E3: road widths (non-highway roads, by total length)");
            foreach (var group in roads.GroupBy(e => (e.WidthCm + 50) / 100).OrderBy(gr => gr.Key))
            {
                long len = group.Sum(e => (long)e.LengthCm);
                string speeds = string.Join(", ", group.GroupBy(e => e.SpeedLimit).OrderBy(x => x.Key).Select(x => $"{x.Key / 10.0:0.#}"));
                r.Line($"- {group.Key} m wide: {group.Count():N0} edges, {len / 100_000.0:0.0} km; speed limits {speeds}");
            }
        }

        // ------------------------------------------------------------ plans (Lab questions 1 and 7)

        private static void ReportPlan(Report r, BlockGraph g, PrecinctPlan plan, double ms, string tag)
        {
            r.Line();
            r.Line($"## {(tag == "random" ? "Random mode" : "Polling place mode")}");
            var d = plan.Districts;
            var sizes = plan.Precincts.Where(p => !p.Oversized).Select(p => p.Voters).OrderBy(v => v).ToList();
            r.Line($"{plan.Precincts.Length} precincts in {ms:0.0} ms (slowest district {d.Select(x => x.Ms).DefaultIfEmpty().Max():0.0} ms). Sizes: min {sizes.FirstOrDefault():N0}, median {(sizes.Count > 0 ? sizes[sizes.Count / 2] : 0):N0}, max {sizes.LastOrDefault():N0}; " +
                $"{plan.Precincts.Count(p => p.Oversized)} oversized single-unit precincts. Cut weight {plan.CutWeight / 1000:N0}.");
            r.Line($"- Districts planned: {d.Count} of {g.Input.Districts.Length}. Districts with no eligible voters in the graph are skipped.");
            r.Line($"- **Q1 pieces per district:** " + string.Join(", ", d.GroupBy(x => x.Pieces).OrderBy(x => x.Key).Select(x => $"{x.Count()} with {x.Key}")) +
                $"; {d.Sum(x => x.ExclavePieces)} populated pieces too small for a precinct became exclaves, {d.Sum(x => x.EmptyExclavePieces)} empty pieces merged.");
            r.Line($"- **Q7:** in the kept plans {d.Sum(x => x.Relaxations)} splits needed the minimum halved and {d.Sum(x => x.LastResorts)} took the closest-to-valid edge (over every plan drawn: {d.Sum(x => x.RelaxationsAllPlans)} and {d.Sum(x => x.LastResortsAllPlans)}); " +
                $"{d.Count(x => x.FellBack)} of {d.Count} districts fell back to random mode ({d.Sum(x => x.StarvedCenters)} starved centers re-planned first), {d.Sum(x => x.SizeViolations)} precincts outside the limits (exclaves aside); {d.Sum(x => x.TreesDrawn):N0} trees drawn.");
            if (tag != "random")
                r.Line($"- Centers: {d.Sum(x => x.VirtualCenters)} virtual; {plan.Precincts.Count(p => p.PollingPlace < 0 && !p.Oversized)} precincts with a temporary polling place; " +
                    $"{plan.Precincts.Where(p => p.PollingPlace >= 0).GroupBy(p => p.PollingPlace).Count(x => x.Count() > 1)} buildings shared by several precincts.");
            r.Line();
            r.Line("| District | Voters | Units | Pieces | Precincts | Cap | Relaxed | Last resort | Fallback | ms |");
            r.Line("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: |");
            foreach (var x in d)
                r.Line($"| {g.Input.Districts[x.District].Name} | {x.Voters:N0} | {x.Units:N0} | {x.Pieces} | {x.Precincts} | {x.Cap:N0} | {x.Relaxations} | {x.LastResorts} | {(x.FellBack ? x.FallbackReason : "")} | {x.Ms:0.0} |");
            foreach (var l in plan.Log.Take(30)) r.Line("- " + l);
            if (plan.Log.Count > 30) r.Line($"- ... {plan.Log.Count - 30} more log lines");
        }

        // ------------------------------------------------------------ bytes and triangles (Lab question 6)

        private static void ReportBytes(Report r, BlockGraph g, PrecinctPlan plan, Margins margins, PrecinctMapAreas areas)
        {
            // Random mode plan: every unit's representative point in Morton order, delta and varint coded, plus its precinct
            // number run-length coded in that order. Polling place mode: centers (a point each) and their potentials.
            var units = Enumerable.Range(0, g.Units.Length).Where(u => plan.UnitPrecinct[u] >= 0).ToList();
            var keyed = units.Select(u => (Key: Morton((uint)((g.Units[u].RepX / 25) + (1 << 20)), (uint)((g.Units[u].RepZ / 25) + (1 << 20))), Unit: u)).OrderBy(x => x.Key).ToList();
            long pointBytes = 0, runBytes = 0;
            ulong prev = 0;
            int runPrecinct = -1;
            foreach (var x in keyed)
            {
                pointBytes += Varint(x.Key - prev);
                prev = x.Key;
                int p = plan.UnitPrecinct[x.Unit];
                if (p != runPrecinct) { runBytes += Varint((ulong)plan.Precincts[p].Number) + 2; runPrecinct = p; }
            }
            long pollingBytes = plan.Districts.Count * 12 + plan.Precincts.Count(p => p.CenterUnit >= 0) * 12;
            long returns = margins.ReturnsBytes;
            r.Line($"- **Q6 bytes:** random-mode plan about {(pointBytes + runBytes) / 1024.0:0.0} KB ({units.Count:N0} unit points {pointBytes / 1024.0:0.0} KB, runs {runBytes / 1024.0:0.0} KB); " +
                $"polling place plan about {pollingBytes / 1024.0:0.0} KB; returns {returns:N0} bytes per election ({returns * 8 / 1024.0:0.0} KB for the last 8).");

            // Triangles: blocks in one precinct as simplified polygons, split blocks and street-side pieces as
            // zone rectangles, and precinct lines as strips along the streets between precincts.
            long polygon = 0, lines = 0;
            for (int f = 0; f < g.FaceCount; f++)
            {
                if (areas.WholeFacePrecinct[f] < 0) continue;
                foreach (var ring in g.Rings(f))
                {
                    int n = Simplify(ring, 100);
                    polygon += Math.Max(0, n - 2) + (BlockGraph.RingArea2(ring) < 0 ? 2 : 0);
                }
            }
            long cells = 2L * areas.Zones.Count;
            for (int s = 0; s < g.SubEdgeCount; s++)
            {
                int a = g.UnitOf[2 * s], b = g.UnitOf[2 * s + 1];
                int pa = a >= 0 ? plan.UnitPrecinct[a] : -1, pb = b >= 0 ? plan.UnitPrecinct[b] : -1;
                if (pa != pb) lines += 2L * (g.SubPointCount[s] - 1);
            }
            r.Line($"- **Q6 triangles (estimate):** {polygon + cells + lines:N0} (block polygons {polygon:N0}, zone rectangles {cells:N0}{(g.Input.ZoneBlocks.Length == 0 ? " (no zone cells in this input)" : "")}, precinct lines {lines:N0}); budget 100,000.");
        }

        private static ulong Morton(uint x, uint z)
        {
            ulong r = 0;
            for (int i = 0; i < 32; i++) r |= ((ulong)((x >> i) & 1) << (2 * i)) | ((ulong)((z >> i) & 1) << (2 * i + 1));
            return r;
        }

        internal static int Varint(ulong v)
        {
            int n = 1;
            while (v >= 0x80) { v >>= 7; n++; }
            return n;
        }

        /// <summary>Douglas-Peucker on a closed ring (interleaved x, z, cm); returns the vertices kept.</summary>
        private static int Simplify(int[] ring, long tolerance)
        {
            int n = ring.Length / 2;
            if (n <= 3) return n;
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
            Dp(ring, 0, far, tolerance, keep);
            Dp(ring, far, n, tolerance, keep);
            return keep.Count(k => k);
        }

        private static void Dp(int[] ring, int a, int b, long tol, bool[] keep)
        {
            int n = ring.Length / 2;
            if (b - a < 2) return;
            double ax = ring[2 * a], az = ring[2 * a + 1], bx = ring[2 * (b % n)], bz = ring[2 * (b % n) + 1];
            double best = -1;
            int idx = -1;
            for (int i = a + 1; i < b; i++)
            {
                double d = Math.Sqrt(FixedGeometrySegment(ring[2 * i], ring[2 * i + 1], ax, az, bx, bz));
                if (d > best) { best = d; idx = i; }
            }
            if (best <= tol) return;
            keep[idx] = true;
            Dp(ring, a, idx, tol, keep);
            Dp(ring, idx, b, tol, keep);
        }

        private static double FixedGeometrySegment(double px, double pz, double ax, double az, double bx, double bz)
        {
            double dx = bx - ax, dz = bz - az, len2 = dx * dx + dz * dz;
            double t = len2 > 0 ? Math.Max(0, Math.Min(1, ((px - ax) * dx + (pz - az) * dz) / len2)) : 0;
            double cx = ax + t * dx - px, cz = az + t * dz - pz;
            return cx * cx + cz * cz;
        }

        // ------------------------------------------------------------ compare (Lab questions 3 and 4)

        private static void Compare(PrecinctInput a, PrecinctInput b, string pathA, string pathB)
        {
            ulong beforeFingerprint = RoadNetworkFingerprint.Compute(a.Nodes, a.Edges, a.Points);
            ulong afterFingerprint = RoadNetworkFingerprint.Compute(b.Nodes, b.Edges, b.Points);
            Console.WriteLine($"Before: {pathA} ({a.Source}), content fingerprint {beforeFingerprint:X16} (recorded {a.RoadFingerprint:X16})");
            Console.WriteLine($"After:  {pathB} ({b.Source}), content fingerprint {afterFingerprint:X16} (recorded {b.RoadFingerprint:X16})");
            Console.WriteLine($"Q4: the road content fingerprint {(beforeFingerprint == afterFingerprint ? "did not change" : "changed")}.");

            // Edges matched by their end positions (within 50 cm, either direction).
            var index = new Dictionary<(long, long, long, long), int>();
            long Q(int v) => (v + 25) / 50;
            for (int e = 0; e < b.Edges.Length; e++)
            {
                var s = b.Nodes[b.Edges[e].Start]; var t = b.Nodes[b.Edges[e].End];
                index[(Q(s.X), Q(s.Z), Q(t.X), Q(t.Z))] = e;
                index[(Q(t.X), Q(t.Z), Q(s.X), Q(s.Z))] = e;
            }
            int matched = 0, refit = 0, sameId = 0;
            var deviations = new List<double>();
            for (int e = 0; e < a.Edges.Length; e++)
            {
                var s = a.Nodes[a.Edges[e].Start]; var t = a.Nodes[a.Edges[e].End];
                if (!index.TryGetValue((Q(s.X), Q(s.Z), Q(t.X), Q(t.Z)), out int other)) continue;
                matched++;
                if (a.Edges[e].SourceId == b.Edges[other].SourceId) sameId++;
                double worst = 0;
                var eb = b.Edges[other];
                for (int i = 0; i < a.Edges[e].PointCount; i++)
                {
                    var p = a.Points[a.Edges[e].FirstPoint + i];
                    double best = double.MaxValue;
                    for (int k = 0; k + 1 < eb.PointCount; k++)
                    {
                        var q0 = b.Points[eb.FirstPoint + k]; var q1 = b.Points[eb.FirstPoint + k + 1];
                        best = Math.Min(best, FixedGeometrySegment(p.X, p.Z, q0.X, q0.Z, q1.X, q1.Z));
                    }
                    worst = Math.Max(worst, Math.Sqrt(best));
                }
                deviations.Add(worst);
                if (worst > 10) refit++;
            }
            deviations.Sort();
            Console.WriteLine($"Q3 edges: {a.Edges.Length:N0} before, {b.Edges.Length:N0} after; {matched:N0} kept their ends ({sameId:N0} with the same entity index), " +
                $"{a.Edges.Length - matched:N0} gone or moved. Of the kept ones, {refit:N0} were refitted by more than 10 cm; worst {Percentile(deviations, 1.0) / 100:0.00} m, 99th percentile {Percentile(deviations, 0.99) / 100:0.00} m.");

            // Representative points: each unit before, looked up after with the nearest-street-side rule.
            var blockSettings = BlockSettings.ForCap(new PlanSettings().CapForCity(a.TotalVoters));
            var ga = BlockGraph.Build(a, blockSettings);
            var gb = BlockGraph.Build(b, blockSettings);
            var moves = new List<double>();
            int lost = 0;
            for (int u = 0; u < ga.Units.Length; u++)
            {
                var unit = ga.Units[u];
                int h = gb.NearestHalfEdge(unit.RepX, unit.RepZ, 800);
                if (h < 0 || gb.UnitOf[h] < 0) { lost++; continue; }
                var hit = gb.Units[gb.UnitOf[h]];
                double dx = hit.RepX - unit.RepX, dz = hit.RepZ - unit.RepZ;
                moves.Add(Math.Sqrt(dx * dx + dz * dz));
            }
            moves.Sort();
            Console.WriteLine($"Q3 points: {ga.Units.Length:N0} units before, {gb.Units.Length:N0} after. {lost:N0} representative points find no street side within 8 m. " +
                $"The unit they land in has its own point within 1 m for {Pct(moves.Count(m => m <= 100), Math.Max(1, moves.Count))}, within 8 m for {Pct(moves.Count(m => m <= 800), Math.Max(1, moves.Count))}; " +
                $"median {Percentile(moves, 0.5) / 100:0.00} m, 99th percentile {Percentile(moves, 0.99) / 100:0.00} m.");
        }

        private static double Percentile(List<double> sorted, double p) => sorted.Count == 0 ? 0 : sorted[(int)Math.Min(sorted.Count - 1, Math.Round(p * (sorted.Count - 1)))];

        internal static string Pct(long part, long whole) => whole > 0 ? ((double)part / whole).ToString("P1", CultureInfo.InvariantCulture) : "-";

        private static Dictionary<string, string> Options(string[] args)
        {
            var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unexpected argument '{args[i]}'.");
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"'{args[i]}' needs a value.");
                opts[args[i].Substring(2)] = args[++i];
            }
            return opts;
        }

        private static string Get(Dictionary<string, string> o, string k, string fallback) => o.TryGetValue(k, out var v) ? v : fallback;

        internal sealed class Report
        {
            private readonly StringBuilder m_Text = new StringBuilder();

            public void Line(string text = "")
            {
                Console.WriteLine(text);
                m_Text.AppendLine(text);
            }

            public override string ToString() => m_Text.ToString();
        }
    }
}
