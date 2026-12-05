using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// What a precinct map draws, before triangles: the blocks that lie wholly in one precinct (drawn as their own
    /// polygon), and merged rectangles of zone cells for everything else: street-side pieces of outer cycles, and blocks
    /// split between precincts or districts. Each zone block's columns belong to the street side its own road gives them,
    /// so a lot beside a highway still follows the road it fronts. Shared by the Lab's maps and the game's overlay.
    /// </summary>
    public sealed class PrecinctMapAreas
    {
        /// <summary>A rectangle of zone cells in one precinct: columns [Left, Right) and rows [Top, Bottom) of a zone block.</summary>
        public struct ZoneRectangle
        {
            public int Block, Precinct, Left, Top, Right, Bottom;

            public ZoneRectangle(int block, int precinct, int left, int top, int right, int bottom)
            {
                Block = block; Precinct = precinct; Left = left; Top = top; Right = right; Bottom = bottom;
            }
        }

        /// <summary>Per face: the precinct a block wholly in one precinct belongs to, else -1 (drawn by zone cells, or not at all).</summary>
        public readonly int[] WholeFacePrecinct;

        public readonly List<ZoneRectangle> Zones = new List<ZoneRectangle>();

        public PrecinctMapAreas(BlockGraph graph, PrecinctPlan plan)
        {
            WholeFacePrecinct = new int[graph.FaceCount];
            for (int i = 0; i < WholeFacePrecinct.Length; i++) WholeFacePrecinct[i] = -1;
            if (plan.Precincts.Length == 0) return;

            var needsZones = new bool[graph.FaceCount];
            for (int face = 0; face < graph.FaceCount; face++)
            {
                int first = graph.FaceFirst[face];
                int precinct = PrecinctAt(graph, plan, graph.FaceHalfEdges[first]);
                bool assigned = precinct >= 0;
                bool split = false;
                for (int i = first + 1; i < graph.FaceFirst[face + 1]; i++)
                {
                    int other = PrecinctAt(graph, plan, graph.FaceHalfEdges[i]);
                    assigned |= other >= 0;
                    split |= other != precinct;
                }
                if (!assigned) continue;
                needsZones[face] = graph.FaceIsRing[face] || split;
                if (!needsZones[face]) WholeFacePrecinct[face] = precinct;
            }

            var columns = new int[byte.MaxValue + 1];
            var previous = new int[byte.MaxValue + 1];
            var current = new int[byte.MaxValue + 1];
            var cells = graph.Input.Cells;
            var blocks = graph.Input.ZoneBlocks;
            for (int b = 0; b < blocks.Length; b++)
            {
                var block = blocks[b];
                bool assigned = false;
                for (int col = 0; col < block.Width; col++)
                {
                    Position(block, col + 0.5, block.Depth * 0.5, out long x, out long z);
                    int halfEdge = graph.NearestHalfEdgeOnRoad(block.Edge, x, z);
                    if (halfEdge < 0) halfEdge = graph.NearestHalfEdge(x, z, 10_000);
                    columns[col] = halfEdge >= 0 && needsZones[graph.FaceOf[halfEdge]] ? PrecinctAt(graph, plan, halfEdge) : -1;
                    assigned |= columns[col] >= 0;
                }
                if (!assigned) continue;

                for (int i = 0; i < block.Width; i++) previous[i] = -1;
                for (int row = 0; row < block.Depth; row++)
                {
                    for (int i = 0; i < block.Width; i++) current[i] = -1;
                    int firstCell = block.FirstCell + row * block.Width;
                    int col = 0;
                    while (col < block.Width)
                    {
                        int precinct = columns[col];
                        if (precinct < 0 || !Drawable(cells[firstCell + col])) { col++; continue; }
                        int left = col++;
                        while (col < block.Width && columns[col] == precinct && Drawable(cells[firstCell + col])) col++;

                        // A run with the same columns as one in the row above extends that rectangle.
                        int previousIndex = previous[left];
                        if (previousIndex >= 0 && Zones[previousIndex].Right == col)
                        {
                            var grown = Zones[previousIndex];
                            grown.Bottom = row + 1;
                            Zones[previousIndex] = grown;
                            current[left] = previousIndex;
                        }
                        else
                        {
                            current[left] = Zones.Count;
                            Zones.Add(new ZoneRectangle(b, precinct, left, row, col, row + 1));
                        }
                    }
                    var swap = previous;
                    previous = current;
                    current = swap;
                }
            }
        }

        private static bool Drawable(byte cell)
        {
            const ZoneCellFlags excluded = ZoneCellFlags.Blocked | ZoneCellFlags.Shared | ZoneCellFlags.Redundant;
            return ((ZoneCellFlags)cell & excluded) == 0;
        }

        private static int PrecinctAt(BlockGraph graph, PrecinctPlan plan, int halfEdge)
        {
            int unit = graph.UnitOf[halfEdge];
            return unit >= 0 ? plan.UnitPrecinct[unit] : -1;
        }

        /// <summary>A point on a zone block's 8 m grid (column and row, fractions allowed), on the same axes as the game's
        /// ZoneUtils, in centimetres.</summary>
        public static void Position(ZoneBlockInput block, double col, double row, out long x, out long z)
        {
            double along = (block.Width - 2 * col) * 400;
            double depth = (block.Depth - 2 * row) * 400;
            x = block.X + (long)Math.Round((along * block.DirZ + depth * block.DirX) / 32767);
            z = block.Z + (long)Math.Round((-along * block.DirX + depth * block.DirZ) / 32767);
        }

        public static (long X, long Z) Position(ZoneBlockInput block, double col, double row)
        {
            Position(block, col, row, out long x, out long z);
            return (x, z);
        }
    }
}
