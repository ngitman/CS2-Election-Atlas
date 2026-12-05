using System.Collections.Generic;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// A precinct map ready to draw and click: each precinct's shape and triangles, its result color, its result as the
    /// same view a district's Election section shows, and what the legend says. For now it's built by the Debug command
    /// "Preview precinct map" (today's voters in the next election, on today's roads); saved precinct returns per
    /// election come with phase 4.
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
            PartyRow[] rows, Dictionary<int, int> homePrecinct, string title, string note, string caption)
        {
            Geometry = geometry;
            PrecinctColors = precinctColors;
            DistrictIds = districtIds;
            Views = views;
            ElectionParties = parties;
            Parties = rows;
            m_HomePrecinct = homePrecinct;
            Title = title;
            Note = note;
            Caption = caption;
        }

        public readonly PrecinctMapGeometry Geometry;

        /// <summary>Fill color per precinct (0xRRGGBB): the winner's, faded by margin, or the no-result grey.</summary>
        public readonly uint[] PrecinctColors;

        /// <summary>Per precinct: the game's packed id of its district (<see cref="DistrictKey"/>).</summary>
        public readonly long[] DistrictIds;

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
        public bool HomePrecinct(int buildingIndex, out int precinct) => m_HomePrecinct.TryGetValue(buildingIndex, out precinct);

        /// <summary>The precinct whose shape holds a point (meters), or -1 outside every precinct.</summary>
        public int PrecinctAt(float x, float z) =>
            Geometry.Shapes.PrecinctAt((long)System.Math.Round(x * 100.0), (long)System.Math.Round(z * 100.0));
    }
}
