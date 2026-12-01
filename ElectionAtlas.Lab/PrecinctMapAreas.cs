using System;
using System.Collections.Generic;
using ElectionAtlas.Model.Precincts;

namespace ElectionAtlas.Lab
{
    /// <summary>Whole faces and merged zone cells for the results preview and the triangle estimate.</summary>
    internal sealed class PrecinctMapAreas
    {
        public readonly int[] WholeFacePrecinct;
        public readonly List<ZoneRectangle> Zones = new List<ZoneRectangle>();

        public readonly record struct ZoneRectangle(int Block, int Precinct, int Left, int Top, int Right, int Bottom);

        public PrecinctMapAreas(BlockGraph graph, PrecinctPlan plan)
        {
            WholeFacePrecinct = new int[graph.FaceCount];
            Array.Fill(WholeFacePrecinct, -1);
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

            Span<int> columns = stackalloc int[byte.MaxValue];
            Span<int> previous = stackalloc int[byte.MaxValue];
            Span<int> current = stackalloc int[byte.MaxValue];
            var cells = graph.Input.Cells;
            var blocks = graph.Input.ZoneBlocks;
            for (int b = 0; b < blocks.Length; b++)
            {
                var block = blocks[b];
                bool assigned = false;
                for (int col = 0; col < block.Width; col++)
                {
                    var (x, z) = Position(block, col + 0.5, block.Depth * 0.5);
                    int halfEdge = graph.NearestHalfEdgeOnRoad(block.Edge, x, z);
                    if (halfEdge < 0) halfEdge = graph.NearestHalfEdge(x, z, 10_000);
                    columns[col] = halfEdge >= 0 && needsZones[graph.FaceOf[halfEdge]]
                        ? PrecinctAt(graph, plan, halfEdge) : -1;
                    assigned |= columns[col] >= 0;
                }
                if (!assigned) continue;

                previous.Slice(0, block.Width).Fill(-1);
                for (int row = 0; row < block.Depth; row++)
                {
                    current.Slice(0, block.Width).Fill(-1);
                    int firstCell = block.FirstCell + row * block.Width;
                    int col = 0;
                    while (col < block.Width)
                    {
                        int precinct = columns[col];
                        if (precinct < 0 || !Drawable(cells[firstCell + col])) { col++; continue; }
                        int left = col++;
                        while (col < block.Width && columns[col] == precinct && Drawable(cells[firstCell + col])) col++;

                        int previousIndex = previous[left];
                        if (previousIndex >= 0 && Zones[previousIndex].Right == col)
                        {
                            Zones[previousIndex] = Zones[previousIndex] with { Bottom = row + 1 };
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

        /// <summary>Same 8 m grid and axes as the game's ZoneUtils, in exported centimetres.</summary>
        public static (long X, long Z) Position(ZoneBlockInput block, double col, double row)
        {
            double along = (block.Width - 2 * col) * 400;
            double depth = (block.Depth - 2 * row) * 400;
            return (block.X + (long)Math.Round((along * block.DirZ + depth * block.DirX) / 32767),
                block.Z + (long)Math.Round((-along * block.DirX + depth * block.DirZ) / 32767));
        }
    }
}
