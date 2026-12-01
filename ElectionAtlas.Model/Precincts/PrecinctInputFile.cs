using System;
using System.IO;
using System.Text;

namespace ElectionAtlas.Model.Precincts
{
    /// <summary>
    /// The binary file "Export precinct inputs" writes (Debug builds) and the Lab and tests read: little-endian, in the
    /// order of the fields of <see cref="PrecinctInput"/>, preceded by "EAPI" and a version. The one owner of the format.
    /// </summary>
    public static class PrecinctInputFile
    {
        public const int Version = 1;
        public const string Extension = ".eapi";
        private static readonly byte[] Magic = { (byte)'E', (byte)'A', (byte)'P', (byte)'I' };

        // Sanity limits, so a corrupt file fails cleanly instead of allocating gigabytes.
        private const int MaxCount = 50_000_000;

        public static void Write(Stream stream, PrecinctInput input)
        {
            using (var w = new BinaryWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                w.Write(Magic);
                w.Write(Version);
                w.Write(input.Source ?? "");
                w.Write(input.City ?? "");
                w.Write(input.RoadFingerprint);

                w.Write(input.Districts.Length);
                foreach (var d in input.Districts)
                {
                    w.Write(d.Id); w.Write(d.Name ?? ""); w.Write(d.FirstRingPoint); w.Write(d.RingPointCount);
                }
                w.Write(input.RingPoints.Length);
                foreach (var p in input.RingPoints) { w.Write(p.X); w.Write(p.Z); }

                w.Write(input.Nodes.Length);
                foreach (var n in input.Nodes) { w.Write(n.X); w.Write(n.Z); w.Write(n.SourceId); }

                w.Write(input.Edges.Length);
                foreach (var e in input.Edges)
                {
                    w.Write(e.Start); w.Write(e.End); w.Write((byte)e.Class); w.Write((byte)e.Flags);
                    w.Write(e.LengthCm); w.Write(e.WidthCm); w.Write(e.SpeedLimit);
                    w.Write(e.StartTanX); w.Write(e.StartTanZ); w.Write(e.EndTanX); w.Write(e.EndTanZ);
                    w.Write(e.FirstPoint); w.Write(e.PointCount); w.Write(e.SourceId);
                }
                w.Write(input.Points.Length);
                foreach (var p in input.Points) { w.Write(p.X); w.Write(p.Z); w.Write(p.T); }

                w.Write(input.Homes.Length);
                foreach (var h in input.Homes)
                {
                    w.Write(h.Edge); w.Write(h.T); w.Write(h.Side); w.Write(h.X); w.Write(h.Z); w.Write(h.District);
                    w.Write(h.FirstSlot); w.Write(h.SlotCount); w.Write(h.SourceId);
                }
                w.Write(input.Slots.Length);
                foreach (var s in input.Slots) { w.Write((ushort)s.Slot); w.Write(s.Count); w.Write(s.HappinessSum); }

                w.Write(input.Candidates.Length);
                foreach (var c in input.Candidates)
                {
                    w.Write((byte)c.Kind); w.Write(c.Edge); w.Write(c.T); w.Write(c.Side); w.Write(c.X); w.Write(c.Z);
                    w.Write(c.District); w.Write(c.SourceId); w.Write(c.Name ?? "");
                }

                w.Write(input.ZoneBlocks.Length);
                foreach (var b in input.ZoneBlocks)
                {
                    w.Write(b.Edge); w.Write(b.X); w.Write(b.Z); w.Write(b.DirX); w.Write(b.DirZ);
                    w.Write(b.Width); w.Write(b.Depth); w.Write(b.FirstCell);
                }
                w.Write(input.Cells.Length);
                w.Write(input.Cells);
            }
        }

        public static PrecinctInput Read(Stream stream)
        {
            using (var r = new BinaryReader(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                var magic = r.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
                    throw new FormatException("Not a precinct input file (no EAPI header).");
                int version = r.ReadInt32();
                if (version != Version) throw new FormatException($"Precinct input version {version} isn't supported (expected {Version}).");

                var input = new PrecinctInput
                {
                    Source = r.ReadString(),
                    City = r.ReadString(),
                    RoadFingerprint = r.ReadUInt64(),
                };

                input.Districts = new DistrictInput[Count(r)];
                for (int i = 0; i < input.Districts.Length; i++)
                    input.Districts[i] = new DistrictInput { Id = r.ReadInt64(), Name = r.ReadString(), FirstRingPoint = r.ReadInt32(), RingPointCount = r.ReadInt32() };
                input.RingPoints = new RingPoint[Count(r)];
                for (int i = 0; i < input.RingPoints.Length; i++)
                    input.RingPoints[i] = new RingPoint { X = r.ReadInt32(), Z = r.ReadInt32() };

                input.Nodes = new RoadNode[Count(r)];
                for (int i = 0; i < input.Nodes.Length; i++)
                    input.Nodes[i] = new RoadNode { X = r.ReadInt32(), Z = r.ReadInt32(), SourceId = r.ReadInt32() };

                input.Edges = new RoadEdge[Count(r)];
                for (int i = 0; i < input.Edges.Length; i++)
                {
                    input.Edges[i] = new RoadEdge
                    {
                        Start = r.ReadInt32(), End = r.ReadInt32(), Class = (RoadClass)r.ReadByte(), Flags = (RoadEdgeFlags)r.ReadByte(),
                        LengthCm = r.ReadInt32(), WidthCm = r.ReadInt32(), SpeedLimit = r.ReadInt32(),
                        StartTanX = r.ReadInt16(), StartTanZ = r.ReadInt16(), EndTanX = r.ReadInt16(), EndTanZ = r.ReadInt16(),
                        FirstPoint = r.ReadInt32(), PointCount = r.ReadInt32(), SourceId = r.ReadInt32(),
                    };
                }
                input.Points = new PolylinePoint[Count(r)];
                for (int i = 0; i < input.Points.Length; i++)
                    input.Points[i] = new PolylinePoint { X = r.ReadInt32(), Z = r.ReadInt32(), T = r.ReadUInt16() };

                input.Homes = new HomeInput[Count(r)];
                for (int i = 0; i < input.Homes.Length; i++)
                {
                    input.Homes[i] = new HomeInput
                    {
                        Edge = r.ReadInt32(), T = r.ReadUInt16(), Side = r.ReadSByte(), X = r.ReadInt32(), Z = r.ReadInt32(),
                        District = r.ReadInt32(), FirstSlot = r.ReadInt32(), SlotCount = r.ReadInt32(), SourceId = r.ReadInt32(),
                    };
                }
                input.Slots = new SlotCount[Count(r)];
                for (int i = 0; i < input.Slots.Length; i++)
                    input.Slots[i] = new SlotCount { Slot = r.ReadUInt16(), Count = r.ReadInt32(), HappinessSum = r.ReadInt32() };

                input.Candidates = new PollingCandidate[Count(r)];
                for (int i = 0; i < input.Candidates.Length; i++)
                {
                    input.Candidates[i] = new PollingCandidate
                    {
                        Kind = (PollingKind)r.ReadByte(), Edge = r.ReadInt32(), T = r.ReadUInt16(), Side = r.ReadSByte(),
                        X = r.ReadInt32(), Z = r.ReadInt32(), District = r.ReadInt32(), SourceId = r.ReadInt32(), Name = r.ReadString(),
                    };
                }

                input.ZoneBlocks = new ZoneBlockInput[Count(r)];
                for (int i = 0; i < input.ZoneBlocks.Length; i++)
                {
                    input.ZoneBlocks[i] = new ZoneBlockInput
                    {
                        Edge = r.ReadInt32(), X = r.ReadInt32(), Z = r.ReadInt32(), DirX = r.ReadInt16(), DirZ = r.ReadInt16(),
                        Width = r.ReadByte(), Depth = r.ReadByte(), FirstCell = r.ReadInt32(),
                    };
                }
                int cells = Count(r);
                input.Cells = r.ReadBytes(cells);
                if (input.Cells.Length != cells) throw new FormatException("The precinct input file ends early.");

                input.Validate();
                return input;
            }
        }

        private static int Count(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > MaxCount) throw new FormatException($"Implausible count {n} in a precinct input file.");
            return n;
        }
    }
}
