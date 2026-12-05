using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ElectionAtlas.Model
{
    /// <summary>
    /// A captured city's voter groups as CSV, so the model can be run on real cities without launching the game.
    /// Format (v2):
    /// <code>
    /// # ElectionAtlas voter groups v2
    /// # source: My City, 2026-11-21 19:30
    /// # district 0: Downtown
    /// # profile 0: UrbanCore
    /// district,age,education,wealth,job,count,avgHappiness,avgHousingDensity,avgRegionalPopulation
    /// 0,Adult,2,1,Commercial,153,61.25,3.125,182340.5
    /// </code>
    /// The two place columns are each group's typical value (geometric mean over its members; 0 when not measured).
    /// v1 files (no profile lines, the first seven columns) still read: their groups get no place measurements, so
    /// the place terms are neutral, and every district is Unknown.
    /// </summary>
    public static class GroupTableCsv
    {
        public const string Magic = "# ElectionAtlas voter groups v2";
        public const string MagicV1 = "# ElectionAtlas voter groups v1";
        private const string Header = "district,age,education,wealth,job,count,avgHappiness,avgHousingDensity,avgRegionalPopulation";
        private const string HeaderV1 = "district,age,education,wealth,job,count,avgHappiness";
        private const string DistrictPrefix = "# district ";
        private const string ProfilePrefix = "# profile ";
        private const string SourcePrefix = "# source: ";

        public static void Write(TextWriter writer, GroupTable table, IReadOnlyList<string> districtNames, string source)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (table == null) throw new ArgumentNullException(nameof(table));

            var inv = CultureInfo.InvariantCulture;
            writer.WriteLine(Magic);
            if (!string.IsNullOrEmpty(source))
                writer.WriteLine(SourcePrefix + OneLine(source));
            for (int d = 0; d < table.DistrictCount; d++)
            {
                string name = districtNames != null && d < districtNames.Count ? districtNames[d] : null;
                writer.WriteLine(DistrictPrefix + d.ToString(inv) + ": " + OneLine(name ?? $"District {d}"));
            }

            for (int d = 0; d < table.DistrictCount; d++)
                if (table.Profile(d) != DistrictProfile.Unknown)
                    writer.WriteLine(ProfilePrefix + d.ToString(inv) + ": " + table.Profile(d));

            writer.WriteLine(Header);
            foreach (var g in table.Groups)
            {
                writer.WriteLine(string.Join(",",
                    g.District.ToString(inv), g.Age.ToString(), g.Education.ToString(inv), g.WealthBand.ToString(inv),
                    g.Job.ToString(), g.Count.ToString(inv), g.AvgHappiness.ToString("0.###", inv),
                    g.AvgHousingDensity.ToString("0.####", inv), g.AvgRegionalPopulation.ToString("0.#", inv)));
            }
        }

        public static GroupTable Read(TextReader reader, out string[] districtNames, out string source)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));

            var inv = CultureInfo.InvariantCulture;
            var names = new SortedDictionary<int, string>();
            var profiles = new SortedDictionary<int, DistrictProfile>();
            var groups = new List<VoterGroup>();
            source = null;
            int lineNo = 0;
            int version = 0; // from the magic line, which comes before any data
            string line;

            while ((line = reader.ReadLine()) != null)
            {
                lineNo++;
                if (line.Length == 0) continue;

                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    if (line == Magic) version = 2;
                    else if (line == MagicV1) version = 1;
                    else if (line.StartsWith(SourcePrefix, StringComparison.Ordinal)) source = line.Substring(SourcePrefix.Length);
                    else if (TrySplitIndexed(line, DistrictPrefix, out int idx, out string name)) names[idx] = name;
                    else if (TrySplitIndexed(line, ProfilePrefix, out idx, out string profile))
                    {
                        if (!Enum.TryParse(profile, false, out DistrictProfile parsed) || !Enum.IsDefined(typeof(DistrictProfile), parsed)
                            || profile != parsed.ToString())
                            throw new FormatException($"Line {lineNo}: unknown district profile '{profile}'.");
                        profiles[idx] = parsed;
                    }

                    continue;
                }

                if (version == 0)
                    throw new FormatException("Not an ElectionAtlas voter-groups file (missing the v1 or v2 header line before the data).");
                if (line == Header || line == HeaderV1) continue;

                var f = line.Split(',');
                int fields = version == 1 ? 7 : 9;
                if (f.Length != fields)
                    throw new FormatException($"Line {lineNo}: expected {fields} fields, got {f.Length}.");
                try
                {
                    groups.Add(new VoterGroup(
                        int.Parse(f[0], inv),
                        (AgeBand)Enum.Parse(typeof(AgeBand), f[1]),
                        int.Parse(f[2], inv),
                        int.Parse(f[3], inv),
                        (JobSector)Enum.Parse(typeof(JobSector), f[4]),
                        int.Parse(f[5], inv),
                        float.Parse(f[6], inv),
                        version == 1 ? 0f : float.Parse(f[7], inv),
                        version == 1 ? 0f : float.Parse(f[8], inv)));
                }
                catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is OverflowException)
                {
                    throw new FormatException($"Line {lineNo}: {ex.Message}", ex);
                }
            }

            if (version == 0)
                throw new FormatException("Not an ElectionAtlas voter-groups file (missing the v1 or v2 header line).");

            int districtCount = 1;
            foreach (var g in groups) districtCount = Math.Max(districtCount, g.District + 1);
            foreach (var idx in names.Keys) districtCount = Math.Max(districtCount, idx + 1);
            foreach (var idx in profiles.Keys) districtCount = Math.Max(districtCount, idx + 1);

            districtNames = new string[districtCount];
            var districtProfiles = new DistrictProfile[districtCount];
            for (int d = 0; d < districtCount; d++)
            {
                districtNames[d] = names.TryGetValue(d, out var n) ? n : $"District {d}";
                districtProfiles[d] = profiles.TryGetValue(d, out var p) ? p : DistrictProfile.Unknown;
            }

            return new GroupTable(districtCount, groups, districtProfiles);
        }

        /// <summary>Parses "# prefix N: text" lines.</summary>
        private static bool TrySplitIndexed(string line, string prefix, out int index, out string text)
        {
            index = 0;
            text = null;
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string rest = line.Substring(prefix.Length);
            int colon = rest.IndexOf(':');
            if (colon <= 0 || !int.TryParse(rest.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out index))
                return false;
            text = rest.Substring(colon + 1).Trim();
            return true;
        }

        private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');
    }
}
