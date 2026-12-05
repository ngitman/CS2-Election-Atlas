using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>Tuning for <see cref="BlockGraph.Build"/>. All weights are starting values for the Lab (PRECINCTS.md 3.5).</summary>
    public sealed class BlockSettings
    {
        /// <summary>Edges shorter than this are contracted, merging their two nodes.</summary>
        public int ContractBelowCm = 100;

        /// <summary>A unit with more voters than this is cut into chunks along its cycle: 15% of the precinct cap.</summary>
        public int ChunkVoters = 300;

        /// <summary>Street-side pieces of a network's outer cycle are also cut at this frontage, so the outside of the
        /// city is never one giant unit even where nobody lives.</summary>
        public int RingChunkMaxLengthCm = 100_000;

        /// <summary>The nominal length of the line between two consecutive chunks (about a lot's depth).</summary>
        public int ChunkBoundaryCm = 4_000;

        /// <summary>A local road at least this wide (composition width) counts as an arterial; 0 turns the test off.</summary>
        public int ArterialMinWidthCm = 2_000;

        /// <summary>A local road with at least this prefab speed limit (the export's units) counts as an arterial; 0 off.</summary>
        public int ArterialMinSpeed = 0;

        /// <summary>An empty block more than this many times the median block area is a barrier (water, farmland, big parks).</summary>
        public int LargeEmptyFactor = 4;

        // Cut weights per metre of line, in tenths: how undesirable a precinct line along a link is. A line through a
        // block (ChunkCut) costs far more than one down the street beside it, so lines leave the roads only to keep a
        // precinct within its limits; between street-side pieces of an outer cycle (RingCut) no block is cut.
        public int LocalCut = 10, ArterialCut = 3, ChunkCut = 100, RingCut = 10, BridgeCut = 2, LargeEmptyCut = 2, NestedCut = 10;

        // Step-cost factors (polling place mode): how far a step across a link counts, times the centroid distance.
        public int LocalStep = 1, ArterialStep = 3, ChunkStep = 1, BridgeStep = 5, LargeEmptyStep = 3, NestedStep = 1;

        /// <summary>Bridge and tunnel chains touching more surface nodes than this are skipped (logged).</summary>
        public int MaxBridgeEndpoints = 8;

        /// <summary>Keep edges with an Owner (roads inside building lots), which the design leaves out.</summary>
        public bool IncludeOwnedEdges;

        public static BlockSettings ForCap(int cap) => new BlockSettings { ChunkVoters = Math.Max(1, cap * 15 / 100) };
    }

    public enum FaceKind : byte
    {
        /// <summary>A bounded block (counter-clockwise cycle).</summary>
        Block = 0,

        /// <summary>A connected network's outer cycle (clockwise).</summary>
        Outer = 1,

        /// <summary>The outline of a network with no loops (zero area): treated as an outer cycle.</summary>
        Outline = 2,
        /// <summary>An almost zero-area face in a multi-face network.</summary>
        Sliver = 3,
        /// <summary>An extra clockwise face handled as street frontage.</summary>
        Anomalous = 4,
    }

    public enum UnitKind : byte
    {
        /// <summary>A whole block (or the part of one in a district).</summary>
        Block = 0,

        /// <summary>A chunk of a block with too many voters.</summary>
        BlockChunk = 1,

        /// <summary>A street-side piece of a network's outer cycle.</summary>
        Ring = 2,

        /// <summary>Homes whose district differs from every street side of their block: placed on their own.</summary>
        Orphan = 3,
    }

    public enum LinkKind : byte
    {
        Street = 0,
        Arterial = 1,
        Rail = 2,
        Chunk = 3,
        Bridge = 4,
        Nested = 5,
        Orphan = 6,
    }

    public struct BlockUnit
    {
        /// <summary>Index into the input's districts; -1 outside every district.</summary>
        public int District;
        public int Voters;
        public UnitKind Kind;
        public int Face;

        /// <summary>Voter-weighted centre of its homes, or the middle of its street frontage when empty.</summary>
        public int CentroidX, CentroidZ;

        /// <summary>A point 1 m inside its first street side (smallest quantized midpoint), quantized to 25 cm: the unit's
        /// identity across road changes (PRECINCTS.md section 5).</summary>
        public int RepX, RepZ;

        /// <summary>Street frontage: the summed length of its half-edges.</summary>
        public long LengthCm;

        /// <summary>Its half-edges: [FirstHalfEdge, +HalfEdgeCount) of <see cref="BlockGraph.UnitHalfEdges"/>, in cycle order.</summary>
        public int FirstHalfEdge, HalfEdgeCount;

        /// <summary>Its voters by slot: [FirstSlot, +SlotCount) of <see cref="BlockGraph.UnitSlots"/>.</summary>
        public int FirstSlot, SlotCount;

        /// <summary>An empty block much bigger than the median: precinct lines along it are cheap.</summary>
        public bool LargeEmpty;
    }

    public struct BlockLink
    {
        public int A, B;
        public LinkKind Kind;

        /// <summary>Shared length.</summary>
        public long LengthCm;

        /// <summary>How undesirable a precinct line along it is: tenths times centimetres.</summary>
        public long CutWeight;

        /// <summary>Step cost factor for polling place catchments (times the centroid distance).</summary>
        public int StepFactor;

        public int Other(int unit) => unit == A ? B : A;
    }

    /// <summary>What the builder saw and did, for the Lab's answers (PRECINCTS.md section 12).</summary>
    public sealed class BlockGraphStats
    {
        public int InputNodes, InputEdges, SurfaceEdges, ExcludedEdges, ContractedEdges, OwnedEdges;
        public int CrossingsFound, CrossingsRepaired, CrossingsDropped, RaisedEdgesDropped, TouchesWithoutNode;
        public int SubEdges, Faces, Blocks, OuterCycles, Outlines, Networks, InconsistentNetworks, NestedNetworks;
        public int Slivers, AnomalousFaces;
        public int LoopFreeNetworks;
        public int Units, BlockUnits, ChunkUnits, RingUnits, OrphanUnits, LargeEmptyUnits;
        public int Links;
        public readonly int[] LinksByKind = new int[7];
        public int Homes, HomesOnEdge, HomesByFallback, HomesUnplaced, HomesSideFromPolyline, MinorityHomes;
        public long Voters, VotersOnRingUnits, VotersOnLoopFreeNetworks, VotersUnplaced, VotersOutside;
        public int Candidates, CandidatesPlaced;
        public int BridgeChains, BridgeLinksSkipped;
        public long MedianBlockAreaM2, LargestBlockAreaM2;
        public int MaxUnitVoters;
        public readonly List<(string Stage, double Ms)> Timings = new List<(string, double)>();

        public double TotalMs
        {
            get
            {
                double t = 0;
                foreach (var s in Timings) t += s.Ms;
                return t;
            }
        }
    }
}
