using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// SVG maps of precinct plans and modeled results. Results fill whole blocks and zone cells along their own roads.
    /// </summary>
    internal static class SvgMap
    {
        // Colorblind-friendly categorical colors, assigned so neighbouring precincts differ.
        private static readonly string[] Palette =
        {
            "#4e79a7", "#f28e2b", "#59a14f", "#e15759", "#b07aa1", "#edc948", "#76b7b2", "#ff9da7", "#9c755f", "#bab0ac",
        };

        public static void Write(string path, BlockGraph g, PrecinctPlan plan, string title, Party[] parties = null,
            IReadOnlyList<PrecinctResult> results = null, PrecinctMapAreas areas = null, PrecinctDistrictFill districtFill = null)
        {
            bool showResults = parties != null;
            long minX = long.MaxValue, minZ = long.MaxValue, maxX = long.MinValue, maxZ = long.MinValue;
            for (int i = 0; i < g.PX.Length; i++)
            {
                minX = Math.Min(minX, g.PX[i]); maxX = Math.Max(maxX, g.PX[i]);
                minZ = Math.Min(minZ, g.PZ[i]); maxZ = Math.Max(maxZ, g.PZ[i]);
            }
            if (showResults)
                foreach (var point in g.Input.RingPoints)
                {
                    minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
                    minZ = Math.Min(minZ, point.Z); maxZ = Math.Max(maxZ, point.Z);
                }
            if (minX > maxX) { minX = minZ = 0; maxX = maxZ = 100; }
            const double width = 2000;
            double scale = width / Math.Max(1, maxX - minX);
            double height = Math.Max(200, (maxZ - minZ) * scale);
            double top = showResults ? 120 : 40;
            string X(long x) => ((x - minX) * scale).ToString("0.#", CultureInfo.InvariantCulture);
            string Y(long z) => (top + (maxZ - z) * scale).ToString("0.#", CultureInfo.InvariantCulture);
            string W(double metres) => Math.Max(0.4, metres * 100 * scale).ToString("0.##", CultureInfo.InvariantCulture);

            var tint = new MapTint();
            var color = showResults
                ? Enumerable.Range(0, plan.Precincts.Length).Select(q => ResultColor(tint, parties, results[q])).ToArray()
                : Colors(g, plan);
            string Fill(int precinct) => precinct >= 0 ? color[precinct] : "#d9d9d9";
            // Precompose the 80% block and lot tints against the map background so they look identical above the fill.
            var surfaceColors = districtFill == null ? color : color.Select(c =>
                $"#{MapTint.Blend(0xFBFAF7, uint.Parse(c.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture), 0.8f):x6}").ToArray();
            string DistrictPoints(DistrictInput district) => string.Join(" ",
                Enumerable.Range(district.FirstRingPoint, district.RingPointCount)
                    .Select(i => $"{X(g.Input.RingPoints[i].X)},{Y(g.Input.RingPoints[i].Z)}"));
            string Clip(int precinct)
            {
                int district = plan.Precincts[precinct].District;
                return g.Input.Districts[district].RingPointCount >= 3 ? $" clip-path=\"url(#district-{district})\"" : "";
            }

            var sb = new StringBuilder();
            sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width:0} {height + top:0}\" font-family=\"Segoe UI, sans-serif\">\n");
            sb.Append("<rect width=\"100%\" height=\"100%\" fill=\"#fbfaf7\"/>\n");
            if (showResults)
            {
                ResultsLegend(sb, title, parties, tint, plan.Precincts.Length, districtFill != null);
                sb.Append("<defs>\n");
                for (int i = 0; i < g.Input.Districts.Length; i++)
                {
                    var district = g.Input.Districts[i];
                    if (district.RingPointCount >= 3)
                        sb.Append($"<clipPath id=\"district-{i}\"><polygon points=\"{DistrictPoints(district)}\"/></clipPath>\n");
                }
                sb.Append("</defs>\n");
                if (districtFill != null) WriteDistrictFill(sb, districtFill, X, Y, Fill);
            }
            else sb.Append($"<text x=\"10\" y=\"26\" font-size=\"20\" fill=\"#222\">{Escape(title)}</text>\n");

            // Blocks, largest first so nested ones draw on top.
            var faceSplit = new bool[g.FaceCount];
            var order = Enumerable.Range(0, g.FaceCount).Where(f => !g.FaceIsRing[f]).OrderByDescending(f => g.FaceArea2[f]).ToList();
            sb.Append("<g stroke=\"none\" fill-rule=\"evenodd\">\n");
            foreach (int f in order)
            {
                int main;
                if (showResults)
                {
                    main = areas.WholeFacePrecinct[f];
                    if (main < 0) continue;
                }
                else
                {
                    // The division diagnostic keeps the dominant tint as context for a block with several assignments.
                    var voters = new Dictionary<int, long>();
                    for (int i = g.FaceFirst[f]; i < g.FaceFirst[f + 1]; i++)
                    {
                        int u = g.UnitOf[g.FaceHalfEdges[i]];
                        int q = u >= 0 ? plan.UnitPrecinct[u] : -1;
                        voters.TryGetValue(q, out long v);
                        voters[q] = v + (u >= 0 ? g.Units[u].Voters + 1 : 0);
                    }
                    if (voters.Count == 1 && voters.ContainsKey(-1)) continue;
                    faceSplit[f] = voters.Count > 1;
                    main = voters.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                }
                string fill = showResults ? surfaceColors[main] : Fill(main);
                string opacity = districtFill != null ? "1" : faceSplit[f] ? "0.35" : "0.8";
                var path0 = new StringBuilder();
                foreach (var ring in g.Rings(f))
                {
                    path0.Append('M');
                    for (int i = 0; i < ring.Length; i += 2) path0.Append(X(ring[i])).Append(',').Append(Y(ring[i + 1])).Append(i + 2 < ring.Length ? " " : "");
                    path0.Append('Z');
                }
                if (path0.Length > 0)
                    sb.Append($"<path d=\"{path0}\" fill=\"{fill}\" fill-opacity=\"{opacity}\"{(showResults ? Clip(main) : "")}/>\n");
            }
            sb.Append("</g>\n");

            if (showResults)
            {
                sb.Append($"<g id=\"zone-lots\" fill-opacity=\"{(districtFill == null ? "0.8" : "1")}\" stroke=\"none\">\n");
                foreach (var zone in areas.Zones)
                {
                    var block = g.Input.ZoneBlocks[zone.Block];
                    string Corner(int col, int row)
                    {
                        var (x, z) = PrecinctMapAreas.Position(block, col, row);
                        return $"{X(x)},{Y(z)}";
                    }
                    sb.Append($"<polygon data-precinct=\"{zone.Precinct}\" points=\"{Corner(zone.Left, zone.Top)} {Corner(zone.Right, zone.Top)} " +
                        $"{Corner(zone.Right, zone.Bottom)} {Corner(zone.Left, zone.Bottom)}\" fill=\"{surfaceColors[zone.Precinct]}\"{Clip(zone.Precinct)}/>\n");
                }
                sb.Append("</g>\n");
            }
            else
            {
                // Street-side bands retain the diagnostic view of the planner's frontage assignments.
                sb.Append($"<g stroke-width=\"{W(14)}\" stroke-linecap=\"butt\" fill=\"none\" stroke-opacity=\"0.85\">\n");
                for (int h = 0; h < 2 * g.SubEdgeCount; h++)
                {
                    int f = g.FaceOf[h];
                    if (!g.FaceIsRing[f] && !faceSplit[f]) continue;
                    int u = g.UnitOf[h];
                    if (u < 0 || plan.UnitPrecinct[u] < 0) continue;
                    var pts = new List<int>();
                    g.HalfEdgePoints(h, pts);
                    var d = new StringBuilder();
                    for (int i = 0; i + 3 < pts.Count; i += 2)
                    {
                        double ax = pts[i], az = pts[i + 1], bx = pts[i + 2], bz = pts[i + 3];
                        double len = Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
                        if (len < 1) continue;
                        double ox = -(bz - az) / len * 900, oz = (bx - ax) / len * 900;
                        d.Append($"M{X((long)(ax + ox))},{Y((long)(az + oz))}L{X((long)(bx + ox))},{Y((long)(bz + oz))}");
                    }
                    if (d.Length > 0) sb.Append($"<path d=\"{d}\" stroke=\"{Fill(plan.UnitPrecinct[u])}\"/>\n");
                }
                sb.Append("</g>\n");
            }

            // Roads.
            sb.Append("<g fill=\"none\" stroke-linecap=\"round\">\n");
            for (int s = 0; s < g.SubEdgeCount; s++)
            {
                var cls = g.SubClass[s];
                string style = cls == RoadClass.Highway ? $"stroke=\"#111\" stroke-width=\"{W(9)}\""
                    : cls == RoadClass.Arterial ? $"stroke=\"#444\" stroke-width=\"{W(5)}\""
                    : cls == RoadClass.Rail ? $"stroke=\"#6b3fa0\" stroke-width=\"{W(4)}\" stroke-dasharray=\"6 3\""
                    : $"stroke=\"#8a8a8a\" stroke-width=\"{W(2.5)}\"";
                sb.Append($"<polyline points=\"{Points(g, s, X, Y)}\" {style}/>\n");
            }
            foreach (var e in g.Input.Edges.Where(e => !e.IsSurface))
            {
                var pts = string.Join(" ", Enumerable.Range(e.FirstPoint, e.PointCount).Select(i => $"{X(g.Input.Points[i].X)},{Y(g.Input.Points[i].Z)}"));
                sb.Append($"<polyline points=\"{pts}\" stroke=\"{(showResults ? "#777b83" : "#3a7bd5")}\" stroke-width=\"{W(4)}\" stroke-dasharray=\"3 3\"/>\n");
            }
            sb.Append("</g>\n");

            if (showResults)
            {
                sb.Append($"<g fill=\"none\" stroke=\"#40444b\" stroke-width=\"{W(5)}\" stroke-opacity=\"0.75\">\n");
                for (int s = 0; s < g.SubEdgeCount; s++)
                {
                    int a = g.UnitOf[2 * s], b = g.UnitOf[2 * s + 1];
                    if (a < 0 || b < 0) continue;
                    int left = plan.UnitPrecinct[a], right = plan.UnitPrecinct[b];
                    if (left >= 0 && right >= 0 && left != right)
                        sb.Append($"<polyline points=\"{Points(g, s, X, Y)}\"/>\n");
                }
                sb.Append("</g>\n");
            }

            // District outlines.
            sb.Append($"<g fill=\"none\" stroke=\"#1b1b1b\" stroke-width=\"{W(6)}\" stroke-opacity=\"0.9\">\n");
            foreach (var d in g.Input.Districts)
            {
                if (d.RingPointCount < 3) continue;
                sb.Append($"<polygon points=\"{DistrictPoints(d)}\"/>\n");
            }
            sb.Append("</g>\n");

            // Polling places and precinct numbers.
            foreach (var p in plan.Precincts.Where(p => p.PollingPlace >= 0).GroupBy(p => p.PollingPlace))
            {
                var c = g.Input.Candidates[p.Key];
                bool shared = p.Count() > 1 || p.All(x => x.VirtualCenter);
                sb.Append($"<circle cx=\"{X(c.X)}\" cy=\"{Y(c.Z)}\" r=\"5\" fill=\"{(shared ? "#fff" : "#111")}\" stroke=\"#111\" stroke-width=\"2\"><title>{Escape(c.Name)} ({c.Kind})</title></circle>\n");
            }
            for (int q = 0; q < plan.Precincts.Length; q++)
            {
                var p = plan.Precincts[q];
                string label = p.Number.ToString(CultureInfo.InvariantCulture) + (p.HasExclave ? "*" : "");
                string district = g.Input.Districts[p.District].Name;
                string detail = $"{district} {p.Number}: {p.Voters:N0} voters, {p.Units} units{(p.Oversized ? ", one oversized unit" : "")}";
                if (showResults)
                {
                    var result = results[q];
                    detail = $"{district} · Precinct {p.Number}";
                    if (result == null) detail += " · District-only results";
                    else
                    {
                        var tally = result.Tally;
                        detail += $" · {tally.Votes:N0} ballots";
                        if (tally.HasWinner) detail += $" · {parties[tally.WinnerIndex].Name} +{tally.Margin * 100:0.0} points";
                    }
                }
                sb.Append($"<text x=\"{X(p.CentroidX)}\" y=\"{Y(p.CentroidZ)}\" font-size=\"13\" text-anchor=\"middle\" fill=\"#111\" stroke=\"#fff\" stroke-width=\"3\" paint-order=\"stroke\" data-precinct=\"{q}\">" +
                    $"{label}<title>{Escape(detail)}</title></text>\n");
            }
            sb.Append("</svg>\n");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        private static string ResultColor(MapTint tint, Party[] parties, PrecinctResult result)
        {
            if (result == null) return $"#{tint.NoResult:x6}";
            int winner = result.Tally.WinnerIndex;
            uint partyColor = winner >= 0 ? parties[winner].Color : 0;
            return $"#{tint.DistrictColor(winner, partyColor, result.Tally.Margin):x6}";
        }

        private static void ResultsLegend(StringBuilder sb, string title, Party[] parties, MapTint tint, int count, bool districtFill)
        {
            sb.Append($"<text x=\"24\" y=\"32\" font-size=\"29\" font-weight=\"600\" fill=\"#222\">{Escape(title)}</text>\n");
            sb.Append($"<text x=\"24\" y=\"57\" font-size=\"17\" fill=\"#4b4d52\">Lab simulation · {count:N0} precincts · Darker fills show wider winning margins</text>\n");
            int x = 24;
            foreach (var party in parties)
            {
                foreach (float margin in new[] { 0f, 0.15f, 0.30f })
                {
                    uint color = tint.DistrictColor(0, party.Color, margin);
                    sb.Append($"<rect x=\"{x}\" y=\"70\" width=\"21\" height=\"16\" fill=\"#{color:x6}\"/>\n");
                    x += 21;
                }
                sb.Append($"<text x=\"{x + 8}\" y=\"84\" font-size=\"18\" fill=\"#222\">{Escape(party.Name)}</text>\n");
                x += party.Name.Length * 12 + 42;
            }
            string note = districtFill
                ? "Pale fills and dashed precinct boundaries are inferred · Gray dashed roads are bridges or tunnels"
                : "Unshaded areas can still have voters · Dashed gray lines show bridges and tunnels";
            sb.Append($"<text x=\"24\" y=\"107\" font-size=\"15\" fill=\"#4b4d52\">{note}</text>\n");
        }

        private static void WriteDistrictFill(StringBuilder sb, PrecinctDistrictFill fill, Func<long, string> x, Func<long, string> y,
            Func<int, string> color)
        {
            sb.Append("<g id=\"district-edge-fill\">\n");
            foreach (var grid in fill.Districts)
            {
                var patches = new Dictionary<int, StringBuilder>();
                var borders = new StringBuilder();
                for (int row = 0; row < grid.Depth; row++)
                {
                    long z = grid.Z + (long)row * grid.Step;
                    string bottom = y(z), top = y(z + grid.Step);
                    int offset = row * grid.Width;
                    int col = 0;
                    while (col < grid.Width)
                    {
                        int q = grid.Owner[offset + col];
                        if (q < 0) { col++; continue; }
                        int start = col++;
                        while (col < grid.Width && grid.Owner[offset + col] == q) col++;
                        if (!patches.TryGetValue(q, out var path)) patches[q] = path = new StringBuilder();
                        string left = x(grid.X + (long)start * grid.Step);
                        string right = x(grid.X + (long)col * grid.Step);
                        path.Append('M').Append(left).Append(' ').Append(bottom).Append('H').Append(right)
                            .Append('V').Append(top).Append('H').Append(left).Append('Z');

                        if (col < grid.Width && grid.Owner[offset + col] >= 0)
                            borders.Append('M').Append(right).Append(' ').Append(bottom).Append('V').Append(top);
                        if (row + 1 >= grid.Depth) continue;
                        int nextRow = offset + grid.Width;
                        for (int c = start; c < col; c++)
                        {
                            int above = grid.Owner[nextRow + c];
                            if (above >= 0 && above != q)
                                borders.Append('M').Append(x(grid.X + (long)c * grid.Step)).Append(' ').Append(top)
                                    .Append('H').Append(x(grid.X + (long)(c + 1) * grid.Step));
                        }
                    }
                }

                sb.Append($"<g data-district=\"{grid.District}\" clip-path=\"url(#district-{grid.District})\">\n");
                foreach (var patch in patches)
                    sb.Append($"<path data-precinct=\"{patch.Key}\" d=\"{patch.Value}\" fill=\"{color(patch.Key)}\" fill-opacity=\"0.32\"/>\n");
                if (borders.Length > 0)
                    sb.Append($"<path d=\"{borders}\" fill=\"none\" stroke=\"#596173\" stroke-width=\"0.65\" stroke-dasharray=\"2 1.5\" opacity=\"0.55\"/>\n");
                sb.Append("</g>\n");
            }
            sb.Append("</g>\n");
        }

        private static string Points(BlockGraph g, int s, Func<long, string> x, Func<long, string> y)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < g.SubPointCount[s]; i++)
            {
                int p = g.SubFirstPoint[s] + i;
                if (i > 0) sb.Append(' ');
                sb.Append(x(g.PX[p])).Append(',').Append(y(g.PZ[p]));
            }
            return sb.ToString();
        }

        /// <summary>Greedy coloring over precinct adjacency (links between units of different precincts).</summary>
        private static string[] Colors(BlockGraph g, PrecinctPlan plan)
        {
            int n = plan.Precincts.Length;
            var adj = new HashSet<int>[n];
            for (int i = 0; i < n; i++) adj[i] = new HashSet<int>();
            foreach (var l in g.Links)
            {
                int a = plan.UnitPrecinct[l.A], b = plan.UnitPrecinct[l.B];
                if (a >= 0 && b >= 0 && a != b) { adj[a].Add(b); adj[b].Add(a); }
            }
            for (int s = 0; s < g.SubEdgeCount; s++)
            {
                int ua = g.UnitOf[2 * s], ub = g.UnitOf[2 * s + 1];
                int a = ua >= 0 ? plan.UnitPrecinct[ua] : -1, b = ub >= 0 ? plan.UnitPrecinct[ub] : -1;
                if (a >= 0 && b >= 0 && a != b) { adj[a].Add(b); adj[b].Add(a); }
            }
            var color = new string[n];
            var index = new int[n];
            for (int q = 0; q < n; q++)
            {
                var used = new HashSet<int>(adj[q].Where(o => o < q).Select(o => index[o]));
                int c = 0;
                while (used.Contains(c) && c < Palette.Length - 1) c++;
                index[q] = c;
                color[q] = Palette[c];
            }
            return color;
        }

        private static string Escape(string s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
