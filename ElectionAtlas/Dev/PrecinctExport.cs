#if DEV_TOOLS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Colossal.Mathematics;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using ElectionAtlas.Systems;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Game.UI;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using AreaNode = Game.Areas.Node;
using NetNode = Game.Net.Node;
using ObjectTransform = Game.Objects.Transform;
using ZoneBlock = Game.Zones.Block;
using ZoneCell = Game.Zones.Cell;
using School = Game.Buildings.School;
using WelfareOffice = Game.Buildings.WelfareOffice;
using PostFacility = Game.Buildings.PostFacility;
using FireStation = Game.Buildings.FireStation;
using Hospital = Game.Buildings.Hospital;
using Park = Game.Buildings.Park;
using PoliceStation = Game.Buildings.PoliceStation;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only (DEV_TOOLS). "Export precinct inputs" for the Lab's precinct experiment (PRECINCTS.md section 12,
    /// phase 2): surface roads and ground-level rail with sampled polylines, homes (road edge, side, curve position,
    /// position, district, members' voter-group slots), district rings, polling place candidates and zone cells, written
    /// with the Model's <see cref="PrecinctInputFile"/>. Road and zone data are copied by read-only Burst jobs; the voters
    /// come from the one voter reader. Nothing is written to the game.
    /// </summary>
    internal sealed class PrecinctExport
    {
        private const float kTurnCos = 0.99619f; // cos 5 degrees: a new polyline point when the curve turns more than this
        private const float kMaxStep = 32f;      // and at least every 32 m

        private readonly SystemBase m_Owner;
        private readonly EntityManager m_EntityManager;
        private readonly NameSystem m_NameSystem;
        private readonly EntityQuery m_RoadQuery, m_ZoneQuery, m_CandidateQuery;
        private ulong m_LastFingerprint;
        private bool m_HasFingerprint;

        public PrecinctExport(SystemBase owner)
        {
            m_Owner = owner;
            m_EntityManager = owner.EntityManager;
            m_NameSystem = owner.World.GetOrCreateSystemManaged<NameSystem>();
            m_RoadQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                Any = new[] { ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<TrainTrack>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Hidden>() },
            });
            m_ZoneQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ZoneBlock>(), ComponentType.ReadOnly<ZoneCell>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            m_CandidateQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<School>(), ComponentType.ReadOnly<WelfareOffice>(), ComponentType.ReadOnly<PostFacility>(),
                    ComponentType.ReadOnly<FireStation>(), ComponentType.ReadOnly<Hospital>(), ComponentType.ReadOnly<Park>(),
                    ComponentType.ReadOnly<AdminBuilding>(), ComponentType.ReadOnly<PoliceStation>(),
                },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Owner>() },
            });
        }

        // ---------------------------------------------------------------- fingerprint (Lab question 4)

        private void CopyRoads(NativeParallelHashMap<Entity, int> edgeIndex, NativeParallelHashMap<Entity, int> nodeIndex,
            NativeList<RoadNode> nodes, NativeList<RoadEdge> edges, NativeList<PolylinePoint> points)
        {
            var em = m_EntityManager;
            em.CompleteDependencyBeforeRO<Edge>();
            em.CompleteDependencyBeforeRO<Curve>();
            em.CompleteDependencyBeforeRO<Composition>();
            em.CompleteDependencyBeforeRO<Elevation>();
            em.CompleteDependencyBeforeRO<PrefabRef>();
            em.CompleteDependencyBeforeRO<Owner>();
            em.CompleteDependencyBeforeRO<NetNode>();
            em.CompleteDependencyBeforeRO<NetCompositionData>();
            em.CompleteDependencyBeforeRO<RoadData>();
            new CopyRoadsJob
            {
                Entities = em.GetEntityTypeHandle(),
                Edges = em.GetComponentTypeHandle<Edge>(true),
                Curves = em.GetComponentTypeHandle<Curve>(true),
                Compositions = em.GetComponentTypeHandle<Composition>(true),
                Elevations = em.GetComponentTypeHandle<Elevation>(true),
                Prefabs = em.GetComponentTypeHandle<PrefabRef>(true),
                Owners = em.GetComponentTypeHandle<Owner>(true),
                Roads = em.GetComponentTypeHandle<Road>(true),
                CompositionData = m_Owner.GetComponentLookup<NetCompositionData>(true),
                RoadData = m_Owner.GetComponentLookup<RoadData>(true),
                NodeData = m_Owner.GetComponentLookup<NetNode>(true),
                NodeIndex = nodeIndex,
                EdgeIndex = edgeIndex,
                NodesOut = nodes,
                EdgesOut = edges,
                Points = points,
            }.Run(m_RoadQuery);
        }

        public void ResetFingerprint() => m_HasFingerprint = false;

        /// <summary>Logs the fingerprint and whether it changed since the last check.</summary>
        public string CheckFingerprint()
        {
            var sw = Stopwatch.StartNew();
            using var edgeIndex = new NativeParallelHashMap<Entity, int>(1024, Allocator.TempJob);
            using var nodeIndex = new NativeParallelHashMap<Entity, int>(1024, Allocator.TempJob);
            using var nodes = new NativeList<RoadNode>(1024, Allocator.TempJob);
            using var edges = new NativeList<RoadEdge>(1024, Allocator.TempJob);
            using var points = new NativeList<PolylinePoint>(4096, Allocator.TempJob);
            CopyRoads(edgeIndex, nodeIndex, nodes, edges, points);
            ulong now = RoadNetworkFingerprint.Compute(nodes.AsArray().ToArray(), edges.AsArray().ToArray(), points.AsArray().ToArray());
            string change = !m_HasFingerprint ? "first check" : now == m_LastFingerprint ? "unchanged since the last check" : "CHANGED since the last check";
            m_LastFingerprint = now;
            m_HasFingerprint = true;
            Mod.Log.Info($"[precincts] road fingerprint {now:X16} ({change}); {edges.Length} road and rail edges, {sw.Elapsed.TotalMilliseconds:0.0} ms");
            return $"Road fingerprint {now:X16}: {change}. {edges.Length:N0} road and rail edges.";
        }

        // ---------------------------------------------------------------- export

        /// <summary>Exports the city's precinct inputs to a file for the Lab; returns the status line.</summary>
        public string Export(VoterReader reader, string city, string source, string directory)
        {
            var total = Stopwatch.StartNew();
            var input = BuildInput(reader, city, source, out var table, out _, out string timing);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"precincts-{DateTime.Now:yyyyMMdd-HHmmss}{PrecinctInputFile.Extension}");
            using (var file = File.Create(path)) PrecinctInputFile.Write(file, input);
            long bytes = new FileInfo(path).Length;

            int owned = 0, offSurface = 0, raised = 0, rail = 0, highway = 0, onEdge = 0, sides = 0;
            foreach (var e in input.Edges)
            {
                if ((e.Flags & RoadEdgeFlags.Owned) != 0) owned++;
                if (!e.IsSurface) offSurface++;
                if ((e.Flags & RoadEdgeFlags.Raised) != 0) raised++;
                if (e.Class == RoadClass.Rail) rail++;
                if (e.Class == RoadClass.Highway) highway++;
            }
            foreach (var h in input.Homes) { if (h.Edge >= 0) onEdge++; if (h.Side >= 0) sides++; }
            int zoneOwned = 0;
            foreach (var z in input.ZoneBlocks) if (z.Edge >= 0) zoneOwned++;

            string summary =
                $"{input.Edges.Length} edges ({rail} rail, {highway} highway, {offSurface} bridge/tunnel, {raised} raised, {owned} with an Owner), " +
                $"{input.Nodes.Length} nodes, {input.Points.Length} polyline points; {input.Homes.Length} homes ({onEdge} on an exported edge, {sides} with a side) " +
                $"with {table.TotalVoters} voters; {input.Districts.Length} districts; {input.Candidates.Length} polling place candidates; " +
                $"{input.ZoneBlocks.Length} zone blocks ({zoneOwned} owned by an exported edge)";
            Mod.Log.Info($"[precincts] exported {summary}; fingerprint {input.RoadFingerprint:X16}; {timing}, total with the file {total.Elapsed.TotalMilliseconds:0} ms; {bytes} bytes to {path}");
            return $"Exported precinct inputs: {input.Edges.Length:N0} edges, {input.Homes.Length:N0} homes, {table.TotalVoters:N0} voters, " +
                $"{input.Candidates.Length:N0} polling place candidates, {input.ZoneBlocks.Length:N0} zone blocks in {total.Elapsed.TotalMilliseconds:0} ms ({bytes / 1024:N0} KB) to\n{path}";
        }

        /// <summary>
        /// The city's precinct inputs in memory, with the voter table and districts of the same read (so precinct
        /// returns can be allocated against that very electorate), and a timing note.
        /// </summary>
        public PrecinctInput BuildInput(VoterReader reader, string city, string source, out GroupTable table, out DistrictInfo[] districts, out string timing)
        {
            var total = Stopwatch.StartNew();
            var em = m_EntityManager;
            em.CompleteDependencyBeforeRO<Building>();
            em.CompleteDependencyBeforeRO<ObjectTransform>();
            em.CompleteDependencyBeforeRO<ZoneBlock>();
            em.CompleteDependencyBeforeRO<ZoneCell>();
            em.CompleteDependencyBeforeRO<CurrentDistrict>();
            em.CompleteDependencyBeforeRO<AreaNode>();

            // Voters through the one reader, recording where each household lives.
            reader.RecordHomes = true;
            string[] names;
            try { table = reader.ReadAll(out districts, out names); }
            finally { reader.RecordHomes = false; }
            var homes = reader.Homes ?? throw new InvalidOperationException("The voter reader kept no homes.");
            double votersMs = total.Elapsed.TotalMilliseconds;

            var input = new PrecinctInput { Source = source, City = city ?? "" };
            var edgeIndex = new NativeParallelHashMap<Entity, int>(1024, Allocator.TempJob);
            var nodeIndex = new NativeParallelHashMap<Entity, int>(1024, Allocator.TempJob);
            var nodes = new NativeList<RoadNode>(1024, Allocator.TempJob);
            var edges = new NativeList<RoadEdge>(1024, Allocator.TempJob);
            var points = new NativeList<PolylinePoint>(4096, Allocator.TempJob);
            var zoneBlocks = new NativeList<ZoneBlockInput>(1024, Allocator.TempJob);
            var cells = new NativeList<byte>(8192, Allocator.TempJob);
            var buildings = default(NativeArray<Entity>);
            var bEdge = default(NativeArray<int>);
            var bT = default(NativeArray<ushort>);
            var bSide = default(NativeArray<sbyte>);
            var bX = default(NativeArray<int>);
            var bZ = default(NativeArray<int>);
            double roadsMs, zonesMs, buildingsMs;
            try
            {
                var sw = Stopwatch.StartNew();
                CopyRoads(edgeIndex, nodeIndex, nodes, edges, points);
                roadsMs = sw.Elapsed.TotalMilliseconds;

                sw.Restart();
                new CopyZonesJob
                {
                    Blocks = em.GetComponentTypeHandle<ZoneBlock>(true),
                    Owners = em.GetComponentTypeHandle<Owner>(true),
                    Cells = em.GetBufferTypeHandle<ZoneCell>(true),
                    EdgeIndex = edgeIndex,
                    BlocksOut = zoneBlocks,
                    CellsOut = cells,
                }.Run(m_ZoneQuery);
                zonesMs = sw.Elapsed.TotalMilliseconds;

                // Homes: one per building, with its voters' slots summed from the reader's records.
                sw.Restart();
                var buildingOf = new Dictionary<Entity, int>();
                var buildingList = new List<Entity>();
                var buildingDistrict = new List<int>();
                var householdBuilding = new int[homes.HouseholdHome.Length];
                int outside = districts.Length - 1;
                for (int h = 0; h < homes.HouseholdHome.Length; h++)
                {
                    var b = homes.HouseholdHome[h];
                    if (!buildingOf.TryGetValue(b, out int index))
                    {
                        index = buildingList.Count;
                        buildingOf[b] = index;
                        buildingList.Add(b);
                        int d = homes.HouseholdDistrict[h];
                        buildingDistrict.Add(d == outside ? -1 : d);
                    }
                    householdBuilding[h] = index;
                }
                int homeCount = buildingList.Count;
                var slotSums = new Dictionary<long, (int Count, int Happy)>();
                for (int v = 0; v < homes.VoterKey.Length; v++)
                {
                    int b = householdBuilding[homes.VoterHousehold[v]];
                    long key = ((long)b << 16) | (uint)(homes.VoterKey[v] % GroupKey.SlotsPerDistrict);
                    slotSums.TryGetValue(key, out var s);
                    slotSums[key] = (s.Count + 1, s.Happy + homes.VoterHappiness[v]);
                }

                // Candidates go through the same building job as homes.
                var candidates = new List<(Entity Entity, PollingKind Kind)>();
                using (var found = m_CandidateQuery.ToEntityArray(Allocator.Temp))
                    foreach (var e in found) candidates.Add((e, KindOf(e)));
                foreach (var c in candidates) buildingList.Add(c.Entity);

                buildings = new NativeArray<Entity>(buildingList.ToArray(), Allocator.TempJob);
                bEdge = new NativeArray<int>(buildings.Length, Allocator.TempJob);
                bT = new NativeArray<ushort>(buildings.Length, Allocator.TempJob);
                bSide = new NativeArray<sbyte>(buildings.Length, Allocator.TempJob);
                bX = new NativeArray<int>(buildings.Length, Allocator.TempJob);
                bZ = new NativeArray<int>(buildings.Length, Allocator.TempJob);
                new BuildingsJob
                {
                    Buildings = buildings,
                    BuildingData = m_Owner.GetComponentLookup<Building>(true),
                    Transforms = m_Owner.GetComponentLookup<ObjectTransform>(true),
                    Curves = m_Owner.GetComponentLookup<Curve>(true),
                    EdgeIndex = edgeIndex,
                    Edge = bEdge, T = bT, Side = bSide, X = bX, Z = bZ,
                }.Run();

                var homeInputs = new HomeInput[homeCount];
                var slots = new List<SlotCount>();
                var keys = new List<long>(slotSums.Keys);
                keys.Sort();
                int k = 0;
                for (int b = 0; b < homeCount; b++)
                {
                    int first = slots.Count;
                    for (; k < keys.Count && (int)(keys[k] >> 16) == b; k++)
                    {
                        var s = slotSums[keys[k]];
                        slots.Add(new SlotCount { Slot = (int)(keys[k] & 0xFFFF), Count = s.Count, HappinessSum = s.Happy });
                    }
                    homeInputs[b] = new HomeInput
                    {
                        Edge = bEdge[b], T = bT[b], Side = bSide[b], X = bX[b], Z = bZ[b], District = buildingDistrict[b],
                        FirstSlot = first, SlotCount = slots.Count - first, SourceId = buildingList[b].Index,
                    };
                }
                input.Homes = homeInputs;
                input.Slots = slots.ToArray();

                var districtIndex = new Dictionary<long, int>();
                for (int d = 0; d < outside; d++) districtIndex[districts[d].Id] = d;
                var candidateInputs = new PollingCandidate[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    int b = homeCount + i;
                    var e = candidates[i].Entity;
                    int district = -1;
                    if (em.HasComponent<CurrentDistrict>(e))
                    {
                        var cd = em.GetComponentData<CurrentDistrict>(e).m_District;
                        if (cd != Entity.Null && districtIndex.TryGetValue(DistrictKey.Of(cd), out int d)) district = d;
                    }
                    candidateInputs[i] = new PollingCandidate
                    {
                        Kind = candidates[i].Kind, Edge = bEdge[b], T = bT[b], Side = bSide[b], X = bX[b], Z = bZ[b],
                        District = district, SourceId = e.Index, Name = Label(e),
                    };
                }
                input.Candidates = candidateInputs;
                buildingsMs = sw.Elapsed.TotalMilliseconds;

                // Districts and their outlines (the reader's order; its outside bucket isn't a district).
                var districtInputs = new DistrictInput[outside];
                var ring = new List<RingPoint>();
                for (int d = 0; d < outside; d++)
                {
                    var entity = DistrictKey.ToEntity(districts[d].Id);
                    int first = ring.Count;
                    if (em.Exists(entity) && em.HasBuffer<AreaNode>(entity))
                    {
                        var outline = em.GetBuffer<AreaNode>(entity, true);
                        for (int i = 0; i < outline.Length; i++)
                            ring.Add(new RingPoint { X = Cm(outline[i].m_Position.x), Z = Cm(outline[i].m_Position.z) });
                    }
                    districtInputs[d] = new DistrictInput { Id = districts[d].Id, Name = names[d], FirstRingPoint = first, RingPointCount = ring.Count - first };
                }
                input.Districts = districtInputs;
                input.RingPoints = ring.ToArray();

                input.Nodes = nodes.AsArray().ToArray();
                input.Edges = edges.AsArray().ToArray();
                input.Points = points.AsArray().ToArray();
                input.ZoneBlocks = zoneBlocks.AsArray().ToArray();
                input.Cells = cells.AsArray().ToArray();
            }
            finally
            {
                edgeIndex.Dispose(); nodeIndex.Dispose(); nodes.Dispose(); edges.Dispose(); points.Dispose();
                zoneBlocks.Dispose(); cells.Dispose();
                if (buildings.IsCreated) buildings.Dispose();
                if (bEdge.IsCreated) bEdge.Dispose();
                if (bT.IsCreated) bT.Dispose();
                if (bSide.IsCreated) bSide.Dispose();
                if (bX.IsCreated) bX.Dispose();
                if (bZ.IsCreated) bZ.Dispose();
            }

            input.Validate();
            input.RoadFingerprint = RoadNetworkFingerprint.Compute(input.Nodes, input.Edges, input.Points);
            timing = $"voters {votersMs:0} ms, roads {roadsMs:0.0} ms, zones {zonesMs:0.0} ms, homes and candidates {buildingsMs:0.0} ms, input {total.Elapsed.TotalMilliseconds:0} ms";
            return input;
        }

        /// <summary>Polling place kind of a civic building, in priority order (police last; the planner skips them).</summary>
        private PollingKind KindOf(Entity e)
        {
            var em = m_EntityManager;
            if (em.HasComponent<School>(e))
            {
                var prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                int level = em.HasComponent<SchoolData>(prefab) ? em.GetComponentData<SchoolData>(prefab).m_EducationLevel : 1;
                return level <= 2 ? PollingKind.School : PollingKind.College;
            }
            if (em.HasComponent<WelfareOffice>(e)) return PollingKind.WelfareOffice;
            if (em.HasComponent<PostFacility>(e)) return PollingKind.PostFacility;
            if (em.HasComponent<FireStation>(e)) return PollingKind.FireStation;
            if (em.HasComponent<Hospital>(e)) return PollingKind.Hospital;
            if (em.HasComponent<Park>(e)) return PollingKind.Park;
            if (em.HasComponent<AdminBuilding>(e)) return PollingKind.AdminBuilding;
            return PollingKind.PoliceStation;
        }

        private static int Cm(float metres) => (int)math.round(metres * 100f);

        private string Label(Entity e)
        {
            try { return m_NameSystem.GetRenderedLabelName(e); }
            catch { return $"Building {e.Index}"; }
        }

        // ---------------------------------------------------------------- Burst jobs (read-only)

        [BurstCompile]
        private struct CopyRoadsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<Edge> Edges;
            [ReadOnly] public ComponentTypeHandle<Curve> Curves;
            [ReadOnly] public ComponentTypeHandle<Composition> Compositions;
            [ReadOnly] public ComponentTypeHandle<Elevation> Elevations;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> Prefabs;
            [ReadOnly] public ComponentTypeHandle<Owner> Owners;
            [ReadOnly] public ComponentTypeHandle<Road> Roads;
            [ReadOnly] public ComponentLookup<NetCompositionData> CompositionData;
            [ReadOnly] public ComponentLookup<RoadData> RoadData;
            [ReadOnly] public ComponentLookup<NetNode> NodeData;

            public NativeParallelHashMap<Entity, int> NodeIndex;
            public NativeParallelHashMap<Entity, int> EdgeIndex;
            public NativeList<RoadNode> NodesOut;
            public NativeList<RoadEdge> EdgesOut;
            public NativeList<PolylinePoint> Points;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var edges = chunk.GetNativeArray(ref Edges);
                var curves = chunk.GetNativeArray(ref Curves);
                var prefabs = chunk.GetNativeArray(ref Prefabs);
                bool hasComposition = chunk.Has(ref Compositions);
                var compositions = hasComposition ? chunk.GetNativeArray(ref Compositions) : default;
                bool hasElevation = chunk.Has(ref Elevations);
                var elevations = hasElevation ? chunk.GetNativeArray(ref Elevations) : default;
                bool owned = chunk.Has(ref Owners);
                bool road = chunk.Has(ref Roads);

                for (int i = 0; i < chunk.Count; i++)
                {
                    var edge = edges[i];
                    var bezier = curves[i].m_Bezier;
                    var flags = owned ? RoadEdgeFlags.Owned : RoadEdgeFlags.None;
                    int width = 0, speed = 0;
                    if (hasComposition && CompositionData.TryGetComponent(compositions[i].m_Edge, out var composition))
                    {
                        if ((composition.m_Flags.m_General & CompositionFlags.General.Elevated) != 0) flags |= RoadEdgeFlags.Elevated;
                        if ((composition.m_Flags.m_General & CompositionFlags.General.Tunnel) != 0) flags |= RoadEdgeFlags.Tunnel;
                        width = (int)math.round(composition.m_Width * 100f);
                    }
                    if (hasElevation && math.any(math.abs(elevations[i].m_Elevation) > 0.1f)
                        && (flags & (RoadEdgeFlags.Elevated | RoadEdgeFlags.Tunnel)) == 0)
                        flags |= RoadEdgeFlags.Raised;

                    var cls = RoadClass.Rail;
                    if (road)
                    {
                        cls = RoadClass.Local;
                        if (RoadData.TryGetComponent(prefabs[i].m_Prefab, out var data))
                        {
                            if ((data.m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0) cls = RoadClass.Highway;
                            if ((data.m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0) flags |= RoadEdgeFlags.Zoning;
                            speed = (int)math.round(data.m_SpeedLimit * 10f);
                        }
                    }

                    int start = NodeOf(edge.m_Start, bezier.a);
                    int end = NodeOf(edge.m_End, bezier.d);
                    int first = Points.Length;
                    Sample(bezier, curves[i].m_Length);
                    Unit(MathUtils.StartTangent(bezier).xz, out short sx, out short sz);
                    Unit(MathUtils.EndTangent(bezier).xz, out short ex, out short ez);
                    EdgeIndex.TryAdd(entities[i], EdgesOut.Length);
                    EdgesOut.Add(new RoadEdge
                    {
                        Start = start, End = end, Class = cls, Flags = flags,
                        LengthCm = (int)math.round(curves[i].m_Length * 100f), WidthCm = width, SpeedLimit = speed,
                        StartTanX = sx, StartTanZ = sz, EndTanX = ex, EndTanZ = ez,
                        FirstPoint = first, PointCount = Points.Length - first, SourceId = entities[i].Index,
                    });
                }
            }

            private int NodeOf(Entity node, float3 fallback)
            {
                if (NodeIndex.TryGetValue(node, out int index)) return index;
                var p = NodeData.TryGetComponent(node, out var data) ? data.m_Position : fallback;
                index = NodesOut.Length;
                NodesOut.Add(new RoadNode { X = Cm(p.x), Z = Cm(p.z), SourceId = node.Index });
                NodeIndex.TryAdd(node, index);
                return index;
            }

            /// <summary>Adaptive samples: a new point when the curve turns more than about 5 degrees, at least every 32 m.</summary>
            private void Sample(Bezier4x3 bezier, float length)
            {
                int steps = math.clamp((int)(length / 2f), 8, 512);
                Add(bezier.a, 0f);
                float3 last = bezier.a;
                float2 lastDir = Direction(MathUtils.Tangent(bezier, 0f).xz, bezier.d.xz - bezier.a.xz);
                for (int s = 1; s < steps; s++)
                {
                    float t = (float)s / steps;
                    float3 p = MathUtils.Position(bezier, t);
                    float2 dir = Direction(MathUtils.Tangent(bezier, t).xz, lastDir);
                    if (math.distance(p.xz, last.xz) >= kMaxStep || math.dot(dir, lastDir) < kTurnCos)
                    {
                        Add(p, t);
                        last = p;
                        lastDir = dir;
                    }
                }
                Add(bezier.d, 1f);
            }

            private void Add(float3 p, float t) =>
                Points.Add(new PolylinePoint { X = Cm(p.x), Z = Cm(p.z), T = (ushort)math.clamp((int)math.round(t * 65535f), 0, 65535) });

            private static float2 Direction(float2 v, float2 fallback)
            {
                float len = math.length(v);
                if (len > 1e-6f) return v / len;
                float lf = math.length(fallback);
                return lf > 1e-6f ? fallback / lf : new float2(1f, 0f);
            }

            private static void Unit(float2 v, out short x, out short z)
            {
                float len = math.length(v);
                if (len < 1e-6f) { x = 0; z = 0; return; }
                x = (short)math.round(32767f * v.x / len);
                z = (short)math.round(32767f * v.y / len);
            }
        }

        [BurstCompile]
        private struct CopyZonesJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ZoneBlock> Blocks;
            [ReadOnly] public ComponentTypeHandle<Owner> Owners;
            [ReadOnly] public BufferTypeHandle<ZoneCell> Cells;
            [ReadOnly] public NativeParallelHashMap<Entity, int> EdgeIndex;
            public NativeList<ZoneBlockInput> BlocksOut;
            public NativeList<byte> CellsOut;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var blocks = chunk.GetNativeArray(ref Blocks);
                bool hasOwner = chunk.Has(ref Owners);
                var owners = hasOwner ? chunk.GetNativeArray(ref Owners) : default;
                var cells = chunk.GetBufferAccessor(ref Cells);
                for (int i = 0; i < chunk.Count; i++)
                {
                    var b = blocks[i];
                    int edge = -1;
                    if (hasOwner && EdgeIndex.TryGetValue(owners[i].m_Owner, out int index)) edge = index;
                    int w = math.clamp(b.m_Size.x, 0, 255), d = math.clamp(b.m_Size.y, 0, 255);
                    var buffer = cells[i];
                    if (buffer.Length < w * d) continue;
                    float len = math.length(b.m_Direction);
                    float2 dir = len > 1e-6f ? b.m_Direction / len : new float2(0f, 1f);
                    int first = CellsOut.Length;
                    // Cells in the game's buffer order, Width x Depth of them (the low byte of each cell's flags).
                    for (int k = 0; k < w * d; k++) CellsOut.Add((byte)((int)buffer[k].m_State & 0xFF));
                    BlocksOut.Add(new ZoneBlockInput
                    {
                        Edge = edge, X = Cm(b.m_Position.x), Z = Cm(b.m_Position.z),
                        DirX = (short)math.round(32767f * dir.x), DirZ = (short)math.round(32767f * dir.y),
                        Width = (byte)w, Depth = (byte)d, FirstCell = first,
                    });
                }
            }
        }

        /// <summary>Each building's road edge, curve position, position and street side (the Model's one side rule, with
        /// the exact curve tangent).</summary>
        [BurstCompile]
        private struct BuildingsJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Buildings;
            [ReadOnly] public ComponentLookup<Building> BuildingData;
            [ReadOnly] public ComponentLookup<ObjectTransform> Transforms;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public NativeParallelHashMap<Entity, int> EdgeIndex;
            public NativeArray<int> Edge, X, Z;
            public NativeArray<ushort> T;
            public NativeArray<sbyte> Side;

            public void Execute()
            {
                for (int i = 0; i < Buildings.Length; i++)
                {
                    var b = Buildings[i];
                    float3 pos = Transforms.TryGetComponent(b, out var transform) ? transform.m_Position : float3.zero;
                    X[i] = Cm(pos.x);
                    Z[i] = Cm(pos.z);
                    Edge[i] = -1;
                    T[i] = 0;
                    Side[i] = -1;
                    if (!BuildingData.TryGetComponent(b, out var data) || data.m_RoadEdge == Entity.Null) continue;
                    if (!EdgeIndex.TryGetValue(data.m_RoadEdge, out int edge)) continue;
                    float t = math.clamp(data.m_CurvePosition, 0f, 1f);
                    Edge[i] = edge;
                    T[i] = (ushort)math.round(t * 65535f);
                    if (!Curves.TryGetComponent(data.m_RoadEdge, out var curve)) continue;
                    float3 p = MathUtils.Position(curve.m_Bezier, t);
                    float3 tangent = MathUtils.Tangent(curve.m_Bezier, t);
                    Side[i] = (sbyte)StreetSide.Of(tangent.x, tangent.z, pos.x - p.x, pos.z - p.z);
                }
            }
        }
    }
}
#endif
