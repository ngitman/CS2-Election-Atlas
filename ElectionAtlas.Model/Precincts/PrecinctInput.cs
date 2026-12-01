using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model.Precincts
{
    // Everything the precinct builder needs from a city, as flat arrays of structs in fixed point, so it is the same
    // on every machine. Positions and lengths are whole centimetres in the game's ground plane (x east, z north);
    // directions are unit vectors scaled to 32767. The mod fills it from the ECS ("Export precinct inputs", Debug
    // builds); the Lab and the tests read it from the file PrecinctInputFile writes.

    /// <summary>How costly a precinct line along an edge is (PRECINCTS.md section 3.5).</summary>
    public enum RoadClass : byte
    {
        Local = 0,
        Arterial = 1,
        Highway = 2,
        Rail = 3,
    }

    [Flags]
    public enum RoadEdgeFlags : byte
    {
        None = 0,

        /// <summary>The composition is elevated (a bridge or viaduct): not part of the surface network.</summary>
        Elevated = 1,

        /// <summary>The composition is a tunnel: not part of the surface network.</summary>
        Tunnel = 2,

        /// <summary>The edge has a nonzero Elevation (raised or lowered), but no elevated or tunnel composition.</summary>
        Raised = 4,

        /// <summary>The prefab allows zoning along it (RoadFlags.EnableZoning).</summary>
        Zoning = 8,

        /// <summary>The edge has an Owner (a road inside a building's lot). Left out unless
        /// <see cref="BlockSettings.IncludeOwnedEdges"/>: whether ordinary city roads ever carry one is unconfirmed.</summary>
        Owned = 16,
    }

    public struct RoadNode
    {
        public int X, Z;

        /// <summary>The game's entity index, for logs only.</summary>
        public int SourceId;
    }

    public struct PolylinePoint
    {
        public int X, Z;

        /// <summary>The curve parameter at this point, 0 to 65535 (the game's 0 to 1).</summary>
        public ushort T;
    }

    public struct RoadEdge
    {
        public int Start, End;
        public RoadClass Class;
        public RoadEdgeFlags Flags;

        /// <summary>Curve length.</summary>
        public int LengthCm;

        /// <summary>Composition width, and the prefab speed limit in tenths of km/h (both 0 for rail): for tuning
        /// the arterial threshold (E3).</summary>
        public int WidthCm;
        public int SpeedLimit;

        /// <summary>Curve tangents at the start and at the end, both in the start-to-end direction.</summary>
        public short StartTanX, StartTanZ, EndTanX, EndTanZ;

        /// <summary>The adaptively sampled curve, from the start node to the end node: points
        /// [FirstPoint, FirstPoint + PointCount) of <see cref="PrecinctInput.Points"/>, at least two.</summary>
        public int FirstPoint, PointCount;

        public int SourceId;

        public bool IsSurface => (Flags & (RoadEdgeFlags.Elevated | RoadEdgeFlags.Tunnel)) == 0;
    }

    /// <summary>Members of one voter-group slot living in one home.</summary>
    public struct SlotCount
    {
        /// <summary>The slot within the district, 0 to <see cref="GroupKey.SlotsPerDistrict"/> - 1.</summary>
        public int Slot;

        public int Count;

        /// <summary>Sum of the members' happiness (0 to 100 each).</summary>
        public int HappinessSum;
    }

    /// <summary>A residential building and the voters living in it.</summary>
    public struct HomeInput
    {
        /// <summary>The road edge it fronts (index into <see cref="PrecinctInput.Edges"/>), or -1.</summary>
        public int Edge;

        /// <summary>Where along that edge, 0 to 65535.</summary>
        public ushort T;

        /// <summary>0: left of the edge's start-to-end direction, 1: right, -1: unknown (worked out from the polyline).</summary>
        public sbyte Side;

        public int X, Z;

        /// <summary>Index into <see cref="PrecinctInput.Districts"/>; -1 outside every district.</summary>
        public int District;

        /// <summary>Its voters by slot: [FirstSlot, FirstSlot + SlotCount) of <see cref="PrecinctInput.Slots"/>.</summary>
        public int FirstSlot, SlotCount;

        public int SourceId;
    }

    /// <summary>Kinds of polling place, in priority order (PRECINCTS.md section 4.2).</summary>
    public enum PollingKind : byte
    {
        /// <summary>Elementary and high schools.</summary>
        School = 0,
        College = 1,
        WelfareOffice = 2,
        PostFacility = 3,
        FireStation = 4,
        Hospital = 5,
        Park = 6,
        AdminBuilding = 7,

        /// <summary>Exported for completeness; real elections usually avoid them, so the planner skips them by default.</summary>
        PoliceStation = 8,
    }

    public struct PollingCandidate
    {
        public PollingKind Kind;
        public int Edge;
        public ushort T;
        public sbyte Side;
        public int X, Z;
        public int District;
        public int SourceId;
        public string Name;
    }

    public struct DistrictInput
    {
        /// <summary>The game's packed district id (as in snapshots).</summary>
        public long Id;
        public string Name;

        /// <summary>The outline: [FirstRingPoint, FirstRingPoint + RingPointCount) of <see cref="PrecinctInput.RingPoints"/>.</summary>
        public int FirstRingPoint, RingPointCount;
    }

    public struct RingPoint
    {
        public int X, Z;
    }

    /// <summary>A zone block (lots along a road), for drawing street-side pieces as their cells later.</summary>
    public struct ZoneBlockInput
    {
        /// <summary>The road edge that owns it, or -1.</summary>
        public int Edge;

        /// <summary>The block's centre.</summary>
        public int X, Z;

        /// <summary>The direction away from the road, scaled to 32767.</summary>
        public short DirX, DirZ;

        /// <summary>Cells along the road and cells deep.</summary>
        public byte Width, Depth;

        /// <summary>Low byte of each cell's state flags, Width x Depth of them: [FirstCell, ...) of <see cref="PrecinctInput.Cells"/>.</summary>
        public int FirstCell;
    }

    /// <summary>The low byte of the game's zone cell flags.</summary>
    [Flags]
    public enum ZoneCellFlags : byte
    {
        None = 0,
        Blocked = 1,
        Shared = 2,
        Roadside = 4,
        Visible = 8,
        Overridden = 16,
        Occupied = 32,
        Selected = 64,
        Redundant = 128,
    }

    public sealed class PrecinctInput
    {
        public string Source = "";
        public string City = "";

        /// <summary>The fingerprint recorded by the exporting build. The Lab can recompute it from the road contents.</summary>
        public ulong RoadFingerprint;

        public DistrictInput[] Districts = Array.Empty<DistrictInput>();
        public RingPoint[] RingPoints = Array.Empty<RingPoint>();
        public RoadNode[] Nodes = Array.Empty<RoadNode>();
        public RoadEdge[] Edges = Array.Empty<RoadEdge>();
        public PolylinePoint[] Points = Array.Empty<PolylinePoint>();
        public HomeInput[] Homes = Array.Empty<HomeInput>();
        public SlotCount[] Slots = Array.Empty<SlotCount>();
        public PollingCandidate[] Candidates = Array.Empty<PollingCandidate>();
        public ZoneBlockInput[] ZoneBlocks = Array.Empty<ZoneBlockInput>();
        public byte[] Cells = Array.Empty<byte>();

        public long TotalVoters
        {
            get
            {
                long total = 0;
                for (int i = 0; i < Slots.Length; i++) total += Slots[i].Count;
                return total;
            }
        }

        /// <summary>Checks the indices, so a corrupt or hand-made file fails here instead of deep in the builder.</summary>
        public void Validate()
        {
            for (int i = 0; i < Districts.Length; i++)
                CheckRange(Districts[i].FirstRingPoint, Districts[i].RingPointCount, RingPoints.Length, "district ring");
            for (int i = 0; i < Edges.Length; i++)
            {
                var e = Edges[i];
                if ((uint)e.Start >= (uint)Nodes.Length || (uint)e.End >= (uint)Nodes.Length)
                    throw new FormatException($"Edge {i} names node {e.Start} or {e.End}, but there are {Nodes.Length} nodes.");
                if (e.PointCount < 2) throw new FormatException($"Edge {i} has {e.PointCount} polyline points (needs 2 or more).");
                CheckRange(e.FirstPoint, e.PointCount, Points.Length, "edge polyline");
                if (e.LengthCm < 0) throw new FormatException($"Edge {i} has a negative length.");
            }
            for (int i = 0; i < Homes.Length; i++)
            {
                var h = Homes[i];
                if (h.Edge < -1 || h.Edge >= Edges.Length) throw new FormatException($"Home {i} names edge {h.Edge}.");
                if (h.District < -1 || h.District >= Districts.Length) throw new FormatException($"Home {i} names district {h.District}.");
                CheckRange(h.FirstSlot, h.SlotCount, Slots.Length, "home slots");
            }
            for (int i = 0; i < Slots.Length; i++)
            {
                if ((uint)Slots[i].Slot >= GroupKey.SlotsPerDistrict) throw new FormatException($"Slot entry {i} names slot {Slots[i].Slot}.");
                if (Slots[i].Count < 0) throw new FormatException($"Slot entry {i} has a negative count.");
            }
            for (int i = 0; i < Candidates.Length; i++)
            {
                var c = Candidates[i];
                if (c.Edge < -1 || c.Edge >= Edges.Length) throw new FormatException($"Candidate {i} names edge {c.Edge}.");
                if (c.District < -1 || c.District >= Districts.Length) throw new FormatException($"Candidate {i} names district {c.District}.");
            }
            for (int i = 0; i < ZoneBlocks.Length; i++)
            {
                var b = ZoneBlocks[i];
                if (b.Edge < -1 || b.Edge >= Edges.Length) throw new FormatException($"Zone block {i} names edge {b.Edge}.");
                CheckRange(b.FirstCell, b.Width * b.Depth, Cells.Length, "zone cells");
            }
        }

        private static void CheckRange(int first, int count, int length, string what)
        {
            if (first < 0 || count < 0 || (long)first + count > length)
                throw new FormatException($"A {what} range [{first}, +{count}) runs past the {length} entries.");
        }
    }

    /// <summary>Builds a <see cref="PrecinctInput"/> by hand: test fixtures and the Lab's synthetic cities.</summary>
    public sealed class PrecinctInputBuilder
    {
        private readonly List<DistrictInput> m_Districts = new List<DistrictInput>();
        private readonly List<RingPoint> m_Rings = new List<RingPoint>();
        private readonly List<RoadNode> m_Nodes = new List<RoadNode>();
        private readonly List<RoadEdge> m_Edges = new List<RoadEdge>();
        private readonly List<PolylinePoint> m_Points = new List<PolylinePoint>();
        private readonly List<HomeInput> m_Homes = new List<HomeInput>();
        private readonly List<SlotCount> m_Slots = new List<SlotCount>();
        private readonly List<PollingCandidate> m_Candidates = new List<PollingCandidate>();

        public string Source = "built by hand";

        /// <summary>A district outline, in metres.</summary>
        public int District(string name, params (double x, double z)[] ring)
        {
            int first = m_Rings.Count;
            foreach (var p in ring) m_Rings.Add(new RingPoint { X = Cm(p.x), Z = Cm(p.z) });
            m_Districts.Add(new DistrictInput { Id = m_Districts.Count + 1, Name = name, FirstRingPoint = first, RingPointCount = ring.Length });
            return m_Districts.Count - 1;
        }

        /// <summary>A rectangular district, in metres.</summary>
        public int District(string name, double x0, double z0, double x1, double z1) =>
            District(name, (x0, z0), (x1, z0), (x1, z1), (x0, z1));

        public int Node(double x, double z)
        {
            m_Nodes.Add(new RoadNode { X = Cm(x), Z = Cm(z), SourceId = m_Nodes.Count });
            return m_Nodes.Count - 1;
        }

        /// <summary>A straight edge between two nodes.</summary>
        public int Edge(int a, int b, RoadClass cls = RoadClass.Local, RoadEdgeFlags flags = RoadEdgeFlags.None) =>
            Curve(a, b, Array.Empty<(double, double)>(), cls, flags);

        /// <summary>An edge through intermediate points (metres), with tangents along its first and last segments
        /// unless given.</summary>
        public int Curve(int a, int b, (double x, double z)[] via, RoadClass cls = RoadClass.Local, RoadEdgeFlags flags = RoadEdgeFlags.None,
            (double x, double z)? startTangent = null, (double x, double z)? endTangent = null)
        {
            var pts = new List<(int x, int z)> { (m_Nodes[a].X, m_Nodes[a].Z) };
            foreach (var v in via) pts.Add((Cm(v.x), Cm(v.z)));
            pts.Add((m_Nodes[b].X, m_Nodes[b].Z));

            double length = 0;
            for (int i = 1; i < pts.Count; i++) length += Dist(pts[i - 1], pts[i]);

            int first = m_Points.Count;
            double run = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0) run += Dist(pts[i - 1], pts[i]);
                ushort t = length > 0 ? (ushort)Math.Round(65535.0 * run / length) : (ushort)(i == 0 ? 0 : 65535);
                m_Points.Add(new PolylinePoint { X = pts[i].x, Z = pts[i].z, T = t });
            }

            var st = startTangent ?? ((pts[1].x - pts[0].x) / 100.0, (pts[1].z - pts[0].z) / 100.0);
            var et = endTangent ?? ((pts[pts.Count - 1].x - pts[pts.Count - 2].x) / 100.0, (pts[pts.Count - 1].z - pts[pts.Count - 2].z) / 100.0);
            Unit(st, out short sx, out short sz);
            Unit(et, out short ex, out short ez);
            m_Edges.Add(new RoadEdge
            {
                Start = a, End = b, Class = cls, Flags = flags | RoadEdgeFlags.Zoning,
                LengthCm = (int)Math.Round(length),
                StartTanX = sx, StartTanZ = sz, EndTanX = ex, EndTanZ = ez,
                FirstPoint = first, PointCount = pts.Count, SourceId = m_Edges.Count,
            });
            return m_Edges.Count - 1;
        }

        /// <summary>A home on an edge at curve parameter t (0 to 1), with its side worked out from its position.</summary>
        public int Home(int edge, double t, double x, double z, int district, int voters, int slot = 0, int happiness = 50, int side = -1)
        {
            return Home(edge, t, x, z, district, new[] { new SlotCount { Slot = slot, Count = voters, HappinessSum = voters * happiness } }, side);
        }

        public int Home(int edge, double t, double x, double z, int district, SlotCount[] slots, int side = -1)
        {
            int first = m_Slots.Count;
            m_Slots.AddRange(slots);
            m_Homes.Add(new HomeInput
            {
                Edge = edge, T = (ushort)Math.Round(Math.Max(0, Math.Min(1, t)) * 65535), Side = (sbyte)side,
                X = Cm(x), Z = Cm(z), District = district, FirstSlot = first, SlotCount = slots.Length, SourceId = m_Homes.Count,
            });
            return m_Homes.Count - 1;
        }

        public int Candidate(PollingKind kind, int edge, double t, double x, double z, int district, string name)
        {
            m_Candidates.Add(new PollingCandidate
            {
                Kind = kind, Edge = edge, T = (ushort)Math.Round(Math.Max(0, Math.Min(1, t)) * 65535), Side = -1,
                X = Cm(x), Z = Cm(z), District = district, SourceId = m_Candidates.Count, Name = name,
            });
            return m_Candidates.Count - 1;
        }

        public PrecinctInput Build()
        {
            var input = new PrecinctInput
            {
                Source = Source,
                City = "fixture",
                Districts = m_Districts.ToArray(),
                RingPoints = m_Rings.ToArray(),
                Nodes = m_Nodes.ToArray(),
                Edges = m_Edges.ToArray(),
                Points = m_Points.ToArray(),
                Homes = m_Homes.ToArray(),
                Slots = m_Slots.ToArray(),
                Candidates = m_Candidates.ToArray(),
            };
            input.Validate();
            return input;
        }

        public static int Cm(double metres) => (int)Math.Round(metres * 100.0);

        private static double Dist((int x, int z) a, (int x, int z) b)
        {
            double dx = b.x - a.x, dz = b.z - a.z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static void Unit((double x, double z) v, out short x, out short z)
        {
            double len = Math.Sqrt(v.x * v.x + v.z * v.z);
            if (len <= 0) { x = 32767; z = 0; return; }
            x = (short)Math.Round(32767 * v.x / len);
            z = (short)Math.Round(32767 * v.z / len);
        }
    }
}
