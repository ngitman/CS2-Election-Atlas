using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using ElectionAtlas.Model;

namespace ElectionAtlas.Lab
{
    /// <summary>
    /// Calibration helpers: lean-weight overrides from a file, district profiles from a file, the voter mix by district,
    /// and a baseline-versus-tuned comparison. Both runs use the model itself (place terms and the profile residual
    /// included), with the same parties, incumbent, preset and seed.
    /// </summary>
    internal static class DemographicCalibration
    {
        /// <summary>The model's default lean weights with name=value overrides (any float field of LeanWeights).</summary>
        public static LeanWeights ReadWeights(string path)
        {
            var weights = new LeanWeights();
            var fields = typeof(LeanWeights).GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(field => field.FieldType == typeof(float))
                .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int lineNumber = 0;
            foreach (var raw in File.ReadLines(path))
            {
                lineNumber++;
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || !fields.TryGetValue(parts[0], out FieldInfo field)
                    || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                    || !float.IsFinite(value))
                    throw new FormatException($"{path}:{lineNumber}: expected a LeanWeights field and a finite value, e.g. OfficeSocial=-0.2.");
                if (!seen.Add(field.Name))
                    throw new FormatException($"{path}:{lineNumber}: {field.Name} is specified more than once.");

                field.SetValue(weights, value);
            }

            if (seen.Count == 0) throw new FormatException($"{path}: no lean weights were specified.");
            return weights;
        }

        /// <summary>
        /// District profiles from a file of "index=Profile" lines (the export's # district indices, e.g. 0=UrbanCore).
        /// Districts not listed are Unknown. Replaces any profiles the CSV carried.
        /// </summary>
        public static DistrictProfile[] ReadProfiles(int districtCount, string path, int outsideDistrict)
        {
            var profiles = new DistrictProfile[districtCount];
            var seen = new HashSet<int>();
            int lineNumber = 0;
            foreach (string rawLine in File.ReadLines(path))
            {
                lineNumber++;
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int district)
                    || district >= districtCount || !Enum.TryParse(parts[1], true, out DistrictProfile profile)
                    || !string.Equals(parts[1], Enum.GetName(profile), StringComparison.OrdinalIgnoreCase))
                    throw new FormatException($"{path}:{lineNumber}: expected an exported district index and a profile, e.g. 0=UrbanCore.");
                if (district == outsideDistrict)
                    throw new FormatException($"{path}:{lineNumber}: residents outside districts have no district profile.");
                if (!seen.Add(district))
                    throw new FormatException($"{path}:{lineNumber}: district {district} already has a profile.");

                profiles[district] = profile;
            }

            return profiles;
        }

        public static void PrintMix(GroupTable table, string[] names)
        {
            Console.WriteLine();
            Console.WriteLine("Voter mix · education levels 3–4, the highest household wealth band, and where voters live");
            Console.WriteLine($"  City (typical, geometric mean): {table.Traits.HousingDensity:0.00} homes per lot cell, {table.Traits.RegionalPopulation:N0} residents within about 5 km");
            int width = Math.Max(8, names.Append("Citywide").Max(name => name.Length));
            Console.WriteLine($"  {"District".PadRight(width)}  {"Profile",-10}  {"Voters",8}  {"Elderly",7}  {"Edu 3–4",7}  {"Wealth 3",8}  {"Industry",8}  {"Office",7}  {"Unemployed",10}  {"Student",7}  {"Homes/cell",10}  {"Regional",9}");
            PrintMixRow("Citywide", "", table.Groups, width);
            foreach (var district in table.Groups.GroupBy(group => group.District).OrderBy(group => group.Key))
                PrintMixRow(names[district.Key], ProfileLabel(table.Profile(district.Key)), district, width);
        }

        private static void PrintMixRow(string name, string profile, IEnumerable<VoterGroup> groups, int width)
        {
            long voters = 0, elderly = 0, educated = 0, wealth = 0, industry = 0, office = 0, unemployed = 0, students = 0;
            var list = groups.ToArray();
            var place = CityTraits.Of(list); // typical values, as the lean sees them
            foreach (var group in list)
            {
                voters += group.Count;
                if (group.Age == AgeBand.Elderly) elderly += group.Count;
                if (group.Education >= 3) educated += group.Count;
                if (group.WealthBand == VoterGroup.WealthBands - 1) wealth += group.Count;
                if (group.Job == JobSector.Industrial) industry += group.Count;
                if (group.Job == JobSector.Office) office += group.Count;
                if (group.Job == JobSector.Unemployed) unemployed += group.Count;
                if (group.Job == JobSector.Student) students += group.Count;
            }

            if (voters == 0) return;
            double share(long count) => (double)count / voters;
            Console.WriteLine($"  {name.PadRight(width)}  {profile,-10}  {voters,8:N0}  {share(elderly),7:P1}  {share(educated),7:P1}  {share(wealth),8:P1}  {share(industry),8:P1}  {share(office),7:P1}  {share(unemployed),10:P1}  {share(students),7:P1}  {place.HousingDensity,10:0.00}  {place.RegionalPopulation,9:N0}");
        }

        /// <summary>
        /// The city's inferred culture under the tuned weights: its typical place values, a typical city's, and the centre
        /// each place term measures from. A centre below the city's value tilts the whole city left.
        /// </summary>
        public static void PrintCulture(GroupTable table, LeanWeights w)
        {
            var city = table.Traits;
            var centers = PlaceCenters.Of(w, city);
            string Part(string what, float cityValue, float typical, float culture, float center, string format) => typical > 0f
                ? $"{what}: city {cityValue.ToString(format, CultureInfo.InvariantCulture)}, typical city {typical.ToString(format, CultureInfo.InvariantCulture)}, " +
                  $"culture {culture:P0}, measured from {center.ToString(format, CultureInfo.InvariantCulture)}"
                : $"{what}: city {cityValue.ToString(format, CultureInfo.InvariantCulture)}, no culture";
            Console.WriteLine("Inferred culture (tuned) · " +
                Part("homes/cell", city.HousingDensity, w.HousingCenter, w.HousingCulture, (float)Math.Exp(centers.LogHousingDensity), "0.00") + " · " +
                Part("residents around", city.RegionalPopulation, w.RegionalCenter, w.RegionalCulture, (float)Math.Exp(centers.LogRegionalPopulation), "N0"));
        }

        /// <summary>Each district's shares before and after, its winner, and the citywide turnout of both runs.</summary>
        public static void PrintComparison(ElectionResult baseline, ElectionResult tuned, IReadOnlyList<Party> parties, GroupTable table,
            string[] names, int outside)
        {
            Console.WriteLine($"  Tuned: turnout {baseline.Turnout:P2} → {tuned.Turnout:P2} · governing: {baseline.GoverningPartyId ?? "nobody"} → {tuned.GoverningPartyId ?? "nobody"}");
            int width = Math.Max(8, names.Append("Citywide").Max(name => name.Length));
            var labels = parties.Select(party => party.Name).ToArray();
            var headers = labels.Select(name => name.PadLeft(Math.Max(name.Length, 15)));
            Console.WriteLine($"    {"District".PadRight(width)}  {"Profile",-10}  {"Voters",7}  {string.Join("  ", headers)}  Winner");
            string seats(ElectionResult r) => string.Join("/", r.DistrictsWon);
            PrintComparisonRow("Citywide", "", baseline.Eligible, baseline.Shares, tuned.Shares, labels, width, $"seats {seats(baseline)} → {seats(tuned)}");
            for (int d = 0; d < baseline.Districts.Count; d++)
            {
                var before = baseline.Districts[d];
                var after = tuned.Districts[d];
                if (before.Votes == 0 && after.Votes == 0) continue;

                var beforeShares = before.PartyVotes.Select(votes => before.Votes > 0 ? (float)((double)votes / before.Votes) : 0).ToArray();
                var afterShares = after.PartyVotes.Select(votes => after.Votes > 0 ? (float)((double)votes / after.Votes) : 0).ToArray();
                string winner(DistrictResult r) => r.WinnerIndex >= 0 ? parties[r.WinnerIndex].Name : "—";
                string winners = d == outside ? "(no seat)" : winner(before) == winner(after) ? winner(after) : $"{winner(before)} → {winner(after)}";
                PrintComparisonRow(names[d], ProfileLabel(table.Profile(d)), before.Eligible, beforeShares, afterShares, labels, width, winners);
            }
        }

        private static void PrintComparisonRow(string name, string profile, long voters, float[] before, float[] after, string[] labels,
            int width, string winner)
        {
            var cells = labels.Select((label, index) =>
                $"{before[index] * 100:0.0} → {after[index] * 100:0.0}".PadLeft(Math.Max(label.Length, 15)));
            Console.WriteLine($"    {name.PadRight(width)}  {profile,-10}  {voters,7:N0}  {string.Join("  ", cells)}  {winner}");
        }

        private static string ProfileLabel(DistrictProfile profile) =>
            profile == DistrictProfile.Unknown ? "" : DistrictProfiles.Label(profile);
    }
}
