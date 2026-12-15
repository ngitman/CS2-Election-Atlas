using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// A precinct map ready to draw and click: each precinct's shape and triangles, its result color, its result as the
    /// same view a district's Election section shows, and what the legend says.
    /// </summary>
    internal sealed class PrecinctMapPreview
    {
        /// <summary>A party as the legend lists it for any layer: its citywide share and the regions (here precincts) it won.</summary>
        public readonly struct PartyRow
        {
            public PartyRow(string id, string name, uint color, float share, int won)
            {
                Id = id;
                Name = name;
                Color = color;
                Share = share;
                Won = won;
            }

            public readonly string Id;
            public readonly string Name;
            public readonly uint Color;
            public readonly float Share;
            public readonly int Won;
        }

        private readonly Dictionary<int, int> m_HomePrecinct;

        public PrecinctMapPreview(PrecinctMapGeometry geometry, uint[] precinctColors, long[] districtIds, DistrictView[] views, Party[] parties,
            PartyRow[] rows, Dictionary<int, int> homePrecinct, string title, string note, string caption, int[] districtIndices = null)
        {
            Geometry = geometry;
            PrecinctColors = precinctColors;
            DistrictIds = districtIds;
            DistrictIndices = districtIndices;
            Views = views;
            ElectionParties = parties;
            Parties = rows;
            m_HomePrecinct = homePrecinct;
            Title = title;
            Note = note;
            Caption = caption;
        }

        public static PrecinctMapPreview ForElection(ElectionSnapshot election)
        {
            var geometry = PrecinctMapGeometry.FromReturns(election.Precincts);
            if (geometry.Triangles.Count == 0) return null;

            var parties = election.Parties.Select(p => new Party(p.Id, p.Name, p.Color, new Position(p.Economic, p.Social))).ToArray();
            int count = election.Precincts.Count;
            var colors = new uint[count];
            var ids = new long[count];
            var districts = new int[count];
            var views = new DistrictView[count];
            var won = new int[parties.Length];
            for (int q = 0; q < count; q++)
            {
                var precinct = election.Precincts[q];
                var district = election.Districts[precinct.District];
                var tally = precinct.Tally;
                int winner = tally.WinnerIndex;
                var view = new DistrictView
                {
                    Id = -2 - q,
                    Name = $"{district.Name} · Precinct {precinct.Number}",
                    Eligible = tally.Eligible,
                    Votes = tally.Votes,
                    PartyVotes = precinct.PartyVotes,
                    Winner = winner,
                    Margin = tally.Margin,
                    Turnout = tally.Turnout,
                    Color = precinct.MapColor,
                    Trend = System.Array.Empty<float>(),
                };
                if (winner >= 0)
                {
                    view.WinnerShare = view.Share(winner);
                    won[winner]++;
                }
                views[q] = view;
                colors[q] = precinct.MapColor;
                ids[q] = district.DistrictId;
                districts[q] = precinct.District;
            }

            var rows = new PartyRow[parties.Length];
            for (int p = 0; p < rows.Length; p++)
                rows[p] = new PartyRow(parties[p].Id, parties[p].Name, parties[p].Color, election.Share(p), won[p]);
            string caption = $"Election {election.Number} · {ElectionSchedule.Format(ElectionSchedule.MonthIndex(election.Year, election.Month))}";
            return new PrecinctMapPreview(geometry, colors, ids, views, parties, rows, null, $"{caption} · {count} precincts",
                "Grey precincts have no return. Click a precinct for its result.", caption, districts);
        }

        public readonly PrecinctMapGeometry Geometry;

        /// <summary>Fill color per precinct (0xRRGGBB): the winner's, faded by margin, or the no-result grey.</summary>
        public readonly uint[] PrecinctColors;

        /// <summary>Per precinct: the game's packed id of its district (<see cref="DistrictKey"/>).</summary>
        public readonly long[] DistrictIds;
        private readonly int[] DistrictIndices;

        /// <summary>Per precinct: its name and result, shaped like a district's (the info panel's section renders both alike).</summary>
        public readonly DistrictView[] Views;

        /// <summary>The election's parties, in the order of the views' party votes.</summary>
        public readonly Party[] ElectionParties;

        public readonly PartyRow[] Parties;
        public readonly string Title;
        public readonly string Note;

        /// <summary>One line under a precinct's result in the info panel: what this result is.</summary>
        public readonly string Caption;

        public int Precincts => PrecinctColors.Length;

        /// <summary>A home building's precinct, exactly as the plan placed it (its shape's border is simplified).</summary>
        public bool HomePrecinct(int buildingIndex, out int precinct)
        {
            precinct = -1;
            return m_HomePrecinct != null && m_HomePrecinct.TryGetValue(buildingIndex, out precinct);
        }

        public bool IsReported(int precinct, ElectionNightPlayback replay) =>
            DistrictIndices == null || replay == null || replay.IsFinished || replay.IsRegionShown(DistrictIndices[precinct]);

        /// <summary>The precinct whose shape holds a point (meters), or -1 outside every precinct.</summary>
        public int PrecinctAt(float x, float z) =>
            Geometry.Shapes.PrecinctAt((long)System.Math.Round(x * 100.0), (long)System.Math.Round(z * 100.0));
    }
}
