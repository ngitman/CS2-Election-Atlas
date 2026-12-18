using System;
using ElectionAtlas.Model;
using Game.Agents;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Tools;
using Game.UI;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using AreaExtractor = Game.Areas.Extractor;
using CitizenStudent = Game.Citizens.Student;
using CommonOwner = Game.Common.Owner;
using ObjectTransform = Game.Objects.Transform;
using ServiceCoverage = Game.Net.ServiceCoverage;
using TerrainSystem = Game.Simulation.TerrainSystem;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The one voter reader. Turns adult and elderly residents into voter-group slots with Burst jobs
    /// and flat native data: a slice job over a snapshot of households (wealth, home, members), then an
    /// aggregate job that sorts wealth into quartile bands and sums members into slots.
    ///
    /// Two ways to run it, same code:
    ///  - Sliced and scheduled (<see cref="Begin"/>, <see cref="ScheduleStep"/>, <see cref="Finish"/>): the election
    ///    system's monthly census. Each slice runs on a worker thread after the game's jobs that write what we read,
    ///    so the main thread never waits.
    ///  - All at once on the calling thread (<see cref="ReadAll"/>): dev commands, CSV export, and fallbacks.
    ///
    /// The census gathers occupied homes and fields in district land-use jobs, and workplace counts in the voter
    /// slices, for <see cref="DistrictProfiles"/>. It also measures each voter's housing density and regional population
    /// (residents within about 5 km, from a coarse grid that is box-blurred once per read). Voter groups carry their
    /// members' typical values (the mean of the logarithms), which add up the same whether households are grouped by
    /// district or precinct.
    /// Native containers are allocated once and reused across reads; a read allocates almost nothing.
    /// Lookups come from the owning system, so ECS knows the jobs read those components.
    /// </summary>
    public sealed partial class VoterReader : IDisposable
    {
        /// <summary>What the last read saw besides the voter table: counts for logs and dev diagnostics.</summary>
        public sealed class ReadStats
        {
            public int Households;
            public int Children, Teens, Adults, Elderly; // residents of the households read
            public int Tourists, Commuters;              // skipped: not residents
#if DEV_TOOLS
            public int[] WealthSorted = Array.Empty<int>(); // household wealth, ascending (the spike logger's calibration)
#endif
        }

        /// <summary>A household's home: its district, its regional grid cell (-1 without a position) and how densely it's built.</summary>
        private struct Home
        {
            public int District;
            public int Cell;
            public float Density;    // homes per lot cell of the building (0: unknown)
            public float LogDensity; // its logarithm, the scale voter groups average it on
        }

        private struct Member
        {
            public int Household;
            public byte Age;       // AgeBand
            public byte Education; // 0-4
            public byte Job;       // JobSector
            public byte Happiness; // 0-100
        }

        private const int kChildren = 0, kTeens = 1, kAdults = 2, kElderly = 3, kTourists = 4, kCommuters = 5, kStatCount = 6;

        // Regional population: residents counted on a grid over the playable map, then summed over a box around each
        // cell. 17 cells either side of 256 m make a 35-cell square, 9 km across: the area of a 5 km circle.
        private const float kRegionCellMeters = 256f;
        private const int kRegionRadiusCells = 17;
        private const int kMaxRegionSide = 1024; // cells per side, in case a map reports an absurd size

        [BurstCompile]
        private struct ReadSliceJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Snapshot;
            public int Start, End;

            [ReadOnly] public ComponentLookup<Household> Households;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public ComponentLookup<MovingAway> MovingAway;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public BufferLookup<HouseholdCitizen> Members;
            [ReadOnly] public BufferLookup<Resources> Resources;
            [ReadOnly] public ComponentLookup<CurrentDistrict> CurrentDistricts;
            [ReadOnly] public ComponentLookup<Citizen> Citizens;
            [ReadOnly] public ComponentLookup<Worker> Workers;
            [ReadOnly] public ComponentLookup<CitizenStudent> Students;
            [ReadOnly] public ComponentLookup<OfficeCompany> Offices;
            [ReadOnly] public ComponentLookup<IndustrialCompany> Industries;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<BuildingPropertyData> BuildingProperties;
            [ReadOnly] public ComponentLookup<BuildingData> Buildings;
            [ReadOnly] public ComponentLookup<ObjectTransform> Transforms;
            [ReadOnly] public NativeParallelHashMap<Entity, int> DistrictIndex;
            public int Outside;

            // The regional grid: residents per cell, in rows of GridWidth cells from GridOrigin (the map's corner).
            public float2 GridOrigin;
            public int GridWidth, GridHeight;
            public NativeArray<int> RegionResidents;

            public NativeList<int> Wealth;
            public NativeList<Home> Homes;
            public NativeList<Member> Voters;
            public NativeArray<int> Stats;

            // Each household's home building, in household order.
            public bool RecordHomes;
            public NativeList<Entity> HomeBuilding;

            // Jobs by workplace district and sector (x3).
            public NativeArray<int> LandJobs;

            // What homes and voters see of the government's work (VoterReader.Approval).
            public bool RecordApproval;
            [ReadOnly] public ComponentLookup<Building> HomeSites;
            [ReadOnly] public BufferLookup<ServiceCoverage> Coverage;
            public NativeList<HomeDetail> HomeDetails;
            public NativeList<float2> VoterDetails;

            public void Execute()
            {
                for (int i = Start; i < End; i++)
                {
                    var hh = Snapshot[i];
                    // Households can change between slices: skip ones that left, were deleted or lost their home.
                    if (!Households.TryGetComponent(hh, out var household) || !Renters.TryGetComponent(hh, out var renter)
                        || MovingAway.HasComponent(hh) || Deleted.HasComponent(hh)
                        || !Members.TryGetBuffer(hh, out var members) || !Resources.TryGetBuffer(hh, out var resources))
                        continue;

                    int index = Wealth.Length;
                    Wealth.Add(EconomyUtils.GetHouseholdTotalWealth(household, resources));

                    int district = Outside;
                    if (CurrentDistricts.TryGetComponent(renter.m_Property, out var current) && DistrictIndex.TryGetValue(current.m_District, out int d))
                        district = d;
                    float density = Prefabs.TryGetComponent(renter.m_Property, out var prefab)
                        ? HomesPerCell(prefab.m_Prefab, ref BuildingProperties, ref Buildings) : 0f;
                    int cell = Transforms.TryGetComponent(renter.m_Property, out var transform) ? CellOf(transform.m_Position) : -1;
                    Homes.Add(new Home { District = district, Cell = cell, Density = density, LogDensity = density > 0f ? math.log(density) : 0f });
                    if (RecordHomes) HomeBuilding.Add(renter.m_Property);
                    int residents = 0;
                    bool children = false;
                    for (int m = 0; m < members.Length; m++)
                    {
                        var entity = members[m].m_Citizen;
                        if (!Citizens.TryGetComponent(entity, out var c)) continue;
                        if ((c.m_State & CitizenFlags.Tourist) != 0) { Stats[kTourists]++; continue; }
                        if ((c.m_State & CitizenFlags.Commuter) != 0) { Stats[kCommuters]++; continue; }
                        residents++;

                        var age = c.GetAge();
                        if (age == CitizenAge.Child) { Stats[kChildren]++; children = true; continue; }
                        if (age == CitizenAge.Teen) { Stats[kTeens]++; children = true; continue; }
                        bool elderly = age == CitizenAge.Elderly;
                        if (!elderly && age != CitizenAge.Adult) continue;
                        Stats[elderly ? kElderly : kAdults]++;

                        JobSector job;
                        if (Workers.TryGetComponent(entity, out var worker))
                        {
                            job = SectorOf(worker.m_Workplace);
                            CountJob(worker.m_Workplace, job);
                        }
                        else if (elderly) job = JobSector.Retired;
                        else job = Students.HasComponent(entity) ? JobSector.Student : JobSector.Unemployed;

                        int education = c.GetEducationLevel();
                        int happiness = c.Happiness;
                        Voters.Add(new Member
                        {
                            Household = index,
                            Age = (byte)(elderly ? AgeBand.Elderly : AgeBand.Adult),
                            Education = (byte)(education < 0 ? 0 : education > 4 ? 4 : education),
                            Job = (byte)job,
                            Happiness = (byte)(happiness < 0 ? 0 : happiness > 100 ? 100 : happiness),
                        });
                        if (RecordApproval)
                            VoterDetails.Add(new float2(worker.m_LastCommuteTime, job == JobSector.Unemployed ? math.max(0f, c.m_UnemploymentTimeCounter) : 0f));
                    }

                    if (RecordApproval) HomeDetails.Add(DetailOf(household, renter, transform, children));
                    if (cell >= 0) RegionResidents[cell] += residents;
                }
            }

            private HomeDetail DetailOf(in Household household, in PropertyRenter renter, in ObjectTransform transform, bool children)
            {
                var detail = new HomeDetail
                {
                    Position = transform.m_Position.xz,
                    RentShare = household.m_Income > 0 ? math.min(100f, 100f * renter.m_Rent / household.m_Income) : 100f,
                    Children = children,
                };
                if (HomeSites.TryGetComponent(renter.m_Property, out var site) && Coverage.TryGetBuffer(site.m_RoadEdge, out var coverage))
                {
                    for (int s = 0; s < 4; s++)
                    {
                        detail.Coverage.c0[s] = Game.Net.NetUtils.GetServiceCoverage(coverage, (Game.Net.CoverageService)s, site.m_CurvePosition);
                        detail.Coverage.c1[s] = Game.Net.NetUtils.GetServiceCoverage(coverage, (Game.Net.CoverageService)(s + 4), site.m_CurvePosition);
                    }
                }
                return detail;
            }

            /// <summary>The grid cell a world position falls in; positions off the grid count in its edge cells.</summary>
            private int CellOf(float3 position)
            {
                int x = math.clamp((int)math.floor((position.x - GridOrigin.x) / kRegionCellMeters), 0, GridWidth - 1);
                int z = math.clamp((int)math.floor((position.z - GridOrigin.y) / kRegionCellMeters), 0, GridHeight - 1);
                return z * GridWidth + x;
            }

            /// <summary>Counts a job in the district its workplace stands in.</summary>
            private void CountJob(Entity workplace, JobSector sector)
            {
                int slot = sector == JobSector.Industrial ? 0 : sector == JobSector.Office ? 1 : sector == JobSector.Commercial ? 2 : -1;
                if (slot < 0 || !Renters.TryGetComponent(workplace, out var site)) return;
                if (CurrentDistricts.TryGetComponent(site.m_Property, out var current) && DistrictIndex.TryGetValue(current.m_District, out int d))
                    LandJobs[d * 3 + slot]++;
            }

            private JobSector SectorOf(Entity workplace)
            {
                if (workplace == Entity.Null || !Citizens.EntityExists(workplace)) return JobSector.Unemployed;
                if (Offices.HasComponent(workplace)) return JobSector.Office;
                if (Industries.HasComponent(workplace)) return JobSector.Industrial;
                return JobSector.Commercial; // commercial companies, and for now city-service jobs (spike 4 decides)
            }
        }

        /// <summary>Homes per lot cell of a building (towers several, houses well under 1).</summary>
        private static float HomesPerCell(Entity prefab, ref ComponentLookup<BuildingPropertyData> properties,
            ref ComponentLookup<BuildingData> buildings)
        {
            if (!properties.TryGetComponent(prefab, out var property) || !buildings.TryGetComponent(prefab, out var building))
                return 0f;
            int cells = building.m_LotSize.x * building.m_LotSize.y;
            return cells > 0 ? (float)property.m_ResidentialProperties / cells : 0f;
        }

        /// <summary>Counts occupied homes from the buildings' renter lists, as the district info panel does. The count
        /// includes resident households even when the electoral census lacks the components it needs to read them.</summary>
        [BurstCompile]
        private struct ResidentialLandUseJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<CurrentDistrict> Districts;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> Prefabs;
            [ReadOnly] public BufferTypeHandle<Renter> Renters;
            [ReadOnly] public ComponentLookup<Household> Households;
            [ReadOnly] public ComponentLookup<BuildingPropertyData> BuildingProperties;
            [ReadOnly] public ComponentLookup<BuildingData> Buildings;
            [ReadOnly] public NativeParallelHashMap<Entity, int> DistrictIndex;
            public NativeArray<int> LandHouseholds;
            public NativeArray<float> LandDensity;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var districts = chunk.GetNativeArray(ref Districts);
                var prefabs = chunk.GetNativeArray(ref Prefabs);
                var renters = chunk.GetBufferAccessor(ref Renters);
                var buildings = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (buildings.NextEntityIndex(out int i))
                {
                    if (!DistrictIndex.TryGetValue(districts[i].m_District, out int district)) continue;
                    var buildingRenters = renters[i];
                    int households = 0;
                    for (int r = 0; r < buildingRenters.Length; r++)
                    {
                        if (Households.TryGetComponent(buildingRenters[r].m_Renter, out var household)
                            && (household.m_Flags & (HouseholdFlags.Tourist | HouseholdFlags.Commuter)) == 0)
                            households++;
                    }

                    if (households == 0) continue;
                    LandHouseholds[district] += households;
                    LandDensity[district] += households * HomesPerCell(prefabs[i].m_Prefab, ref BuildingProperties, ref Buildings);
                }
            }
        }

        /// <summary>
        /// Adds up each district's farm and forestry fields: the extractor areas whose prefab works fertile land or forest,
        /// counted in the district of the building that owns them. A few hundred areas in a big city; runs once per read.
        /// </summary>
        [BurstCompile]
        private struct FieldJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Fields;
            [ReadOnly] public ComponentLookup<Geometry> Geometries;
            [ReadOnly] public ComponentLookup<CommonOwner> Owners;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<ExtractorAreaData> ExtractorAreas;
            [ReadOnly] public ComponentLookup<CurrentDistrict> CurrentDistricts;
            [ReadOnly] public NativeParallelHashMap<Entity, int> DistrictIndex;
            public NativeArray<float> LandFields;

            public void Execute()
            {
                for (int i = 0; i < Fields.Length; i++)
                {
                    var area = Fields[i];
                    if (!Geometries.TryGetComponent(area, out var geometry) || !Prefabs.TryGetComponent(area, out var prefab)
                        || !ExtractorAreas.TryGetComponent(prefab.m_Prefab, out var data)
                        || (data.m_MapFeature != MapFeature.FertileLand && data.m_MapFeature != MapFeature.Forest))
                        continue;

                    // Up the owners to the first one standing in a district: the farm or forestry building itself, or
                    // the building an upgrade or sub-object hangs from.
                    var owner = area;
                    for (int depth = 0; depth < 4 && Owners.TryGetComponent(owner, out var next); depth++)
                    {
                        owner = next.m_Owner;
                        if (!CurrentDistricts.TryGetComponent(owner, out var current)) continue;
                        if (DistrictIndex.TryGetValue(current.m_District, out int d)) LandFields[d] += geometry.m_SurfaceArea;
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Regional population per grid cell: the residents of every cell within <see cref="Radius"/> cells either way,
        /// as two sliding-window passes (rows, then columns), then its logarithm (-1 where nobody lives around). Cells off
        /// the map count as empty.
        /// </summary>
        [BurstCompile]
        private struct RegionBlurJob : IJob
        {
            public int Width, Height, Radius;
            [ReadOnly] public NativeArray<int> Residents;
            public NativeArray<int> Rows;
            public NativeArray<int> Regional;
            public NativeArray<float> LogRegional;

            public void Execute()
            {
                for (int y = 0; y < Height; y++) BoxSum(Residents, Rows, y * Width, 1, Width);
                for (int x = 0; x < Width; x++) BoxSum(Rows, Regional, x, Width, Height);
                for (int i = 0; i < Regional.Length; i++) LogRegional[i] = Regional[i] > 0 ? math.log(Regional[i]) : -1f;
            }

            /// <summary>For the n cells start, start + stride, ...: each one's sum over its neighbours within Radius.</summary>
            private void BoxSum(NativeArray<int> source, NativeArray<int> target, int start, int stride, int n)
            {
                int sum = 0;
                for (int i = 0; i < n && i <= Radius; i++) sum += source[start + i * stride];
                for (int i = 0; i < n; i++)
                {
                    target[start + i * stride] = sum;
                    int enter = i + Radius + 1, leave = i - Radius;
                    if (enter < n) sum += source[start + enter * stride];
                    if (leave >= 0) sum -= source[start + leave * stride];
                }
            }
        }

        [BurstCompile]
        private struct AggregateJob : IJob
        {
            [ReadOnly] public NativeList<int> Wealth;
            [ReadOnly] public NativeList<Home> Homes;
            [ReadOnly] public NativeList<Member> Voters;
            [ReadOnly] public NativeArray<float> LogRegional;
            public NativeList<int> SortedWealth;
            public NativeArray<GroupSums> Slots;
            public NativeArray<bool> RanInBurst;

            // Each voter's group key.
            public bool RecordKeys;
            public NativeList<int> VoterKey;

            public void Execute()
            {
                RanInBurst[0] = true;
                MarkManaged(ref RanInBurst);

                // Sized here: how many households the slices kept is known only once they've run.
                SortedWealth.ResizeUninitialized(Wealth.Length);
                var sorted = SortedWealth.AsArray();
                for (int i = 0; i < Wealth.Length; i++) sorted[i] = Wealth[i];
                sorted.Sort();
                int q1 = Percentile(sorted, 0.25), q2 = Percentile(sorted, 0.50), q3 = Percentile(sorted, 0.75);
                if (RecordKeys) VoterKey.ResizeUninitialized(Voters.Length);

                for (int i = 0; i < Voters.Length; i++)
                {
                    var m = Voters[i];
                    int w = Wealth[m.Household];
                    int band = w <= q1 ? 0 : w <= q2 ? 1 : w <= q3 ? 2 : 3;
                    var home = Homes[m.Household];
                    int key = GroupKey.Encode(home.District, (AgeBand)m.Age, m.Education, band, (JobSector)m.Job);
                    float logRegional = home.Cell >= 0 ? LogRegional[home.Cell] : -1f;
                    var sums = Slots[key];
                    sums.Add(m.Happiness, home.LogDensity, home.Density > 0f, logRegional, logRegional >= 0f);
                    Slots[key] = sums;
                    if (RecordKeys) VoterKey[i] = key;
                }
            }

            private static int Percentile(NativeArray<int> sorted, double p) =>
                sorted.Length == 0 ? 0 : sorted[(int)Math.Round(p * (sorted.Length - 1))];

            /// <summary>Burst strips this call, so the flag stays true only when the job really ran as Burst code.</summary>
            [BurstDiscard]
            private static void MarkManaged(ref NativeArray<bool> flag) => flag[0] = false;
        }

        private readonly SystemBase m_Owner;
        private readonly EntityManager m_EntityManager;
        private readonly NameSystem m_NameSystem;
        private readonly TerrainSystem m_Terrain;
        private readonly EntityQuery m_HouseholdQuery;
        private readonly EntityQuery m_DistrictQuery;
        private readonly EntityQuery m_DistrictBuildingsQuery;
        private readonly EntityQuery m_FieldQuery;

        // Reused across reads.
        private NativeArray<Entity> m_Snapshot;
        private NativeList<int> m_Wealth;
        private NativeList<Home> m_Homes;
        private NativeList<Member> m_Voters;
        private NativeList<Entity> m_HomeBuilding;
        private NativeArray<int> m_Stats;
        private NativeParallelHashMap<Entity, int> m_DistrictIndex;
        private NativeArray<int> m_RegionResidents;
        private NativeArray<int> m_RegionRows, m_Regional; // the blur's passes, sized with m_RegionResidents
        private NativeArray<float> m_LogRegional;
        private NativeList<int> m_SortedWealth;
        private NativeArray<GroupSums> m_Slots;            // per read: districts x slots
        private NativeArray<bool> m_RanInBurst;
        private NativeList<int> m_VoterKey;
        private bool m_AggregateScheduled;
        private float2 m_GridOrigin;
        private int m_GridWidth, m_GridHeight;
        private NativeArray<int> m_LandHouseholds;
        private NativeArray<float> m_LandDensity;
        private NativeArray<int> m_LandJobs;
        private NativeArray<Entity> m_Fields;
        private NativeArray<float> m_LandFields;
        private float[] m_DistrictArea;
        private DistrictInfo[] m_Districts;
        private string[] m_DistrictNames;
        private int m_Next;
        private JobHandle m_Pending;

        public VoterReader(SystemBase owner)
        {
            m_Owner = owner;
            m_EntityManager = owner.EntityManager;
            m_NameSystem = owner.World.GetOrCreateSystemManaged<NameSystem>();
            m_Terrain = owner.World.GetOrCreateSystemManaged<TerrainSystem>();
            m_HouseholdQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(),
                    ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.ReadOnly<Resources>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(),
                    ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(),
                },
                // A mod that simulates part of a big city at a time (Big City Performance) disables the households that
                // aren't having their turn. They still live and vote here, and the game's population includes them.
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            m_DistrictQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<District>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            m_DistrictBuildingsQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<CurrentDistrict>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Renter>(),
                },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            m_FieldQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<AreaExtractor>(), ComponentType.ReadOnly<Geometry>(),
                    ComponentType.ReadOnly<CommonOwner>(), ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });

            m_Wealth = new NativeList<int>(1024, Allocator.Persistent);
            m_Homes = new NativeList<Home>(1024, Allocator.Persistent);
            m_Voters = new NativeList<Member>(4096, Allocator.Persistent);
            m_HomeBuilding = new NativeList<Entity>(0, Allocator.Persistent);
            m_Stats = new NativeArray<int>(kStatCount, Allocator.Persistent);
            m_DistrictIndex = new NativeParallelHashMap<Entity, int>(64, Allocator.Persistent);
            m_SortedWealth = new NativeList<int>(1024, Allocator.Persistent);
            m_RanInBurst = new NativeArray<bool>(1, Allocator.Persistent);
            m_VoterKey = new NativeList<int>(0, Allocator.Persistent);
            CreateApproval();
        }

        public bool InProgress { get; private set; }

        /// <summary>True once every slice of the current read and its aggregate step have been scheduled (they may still be running).</summary>
        public bool AllScheduled => !InProgress || m_AggregateScheduled;

        /// <summary>Whether the worker threads are done, so <see cref="Finish"/> won't wait for them.</summary>
        public bool IsDone => m_AggregateScheduled && m_Pending.IsCompleted;

        public int HouseholdCount => m_Snapshot.IsCreated ? m_Snapshot.Length : 0;

        public ReadStats Stats { get; } = new ReadStats();

        /// <summary>True when the last read's jobs ran as Burst code (false means a managed fallback).</summary>
        public bool LastReadUsedBurst { get; private set; }

        /// <summary>Land use per district from the last finished read, same order as its districts.</summary>
        public DistrictLandUse[] LandUse { get; private set; } = Array.Empty<DistrictLandUse>();

        /// <summary>Where each household lives and each voter's group, kept only by a reader that sets
        /// <see cref="RecordHomes"/> for precinct preparation.</summary>
        public sealed class HomeRecords
        {
            public Entity[] HouseholdHome = Array.Empty<Entity>();
            public int[] HouseholdDistrict = Array.Empty<int>();
            public int[] VoterHousehold = Array.Empty<int>();
            public int[] VoterKey = Array.Empty<int>();
            public byte[] VoterHappiness = Array.Empty<byte>();
        }

        /// <summary>Whether this read records home locations and voter keys for precinct preparation.</summary>
        private bool RecordHomes { get; set; }

        /// <summary>The last finished read's homes, when <see cref="RecordHomes"/> was on; otherwise null.</summary>
        public HomeRecords Homes { get; private set; }

        public HomeRecords TakeHomes()
        {
            var homes = Homes;
            Homes = null;
            return homes;
        }

        /// <summary>The thresholds the reader classifies district profiles with; the table it returns carries the result.</summary>
        public ProfileConfig ProfileConfig { get; } = new ProfileConfig();

        /// <summary>The regional grid of the current or last read, for logs: its size and where it starts.</summary>
        public string RegionGridNote =>
            $"{m_GridWidth}x{m_GridHeight} cells of {kRegionCellMeters:0} m from ({m_GridOrigin.x:0}, {m_GridOrigin.y:0}), box radius {kRegionRadiusCells} cells";

        /// <summary>Snapshots the households and districts and clears the buffers. Then schedule steps, then finish.</summary>
        /// <param name="approval">What to measure for approval; null to leave it out.</param>
        public void Begin(bool recordHomes = false, ApprovalRead approval = null)
        {
            Cancel();
            RecordHomes = recordHomes;
            m_Snapshot = m_HouseholdQuery.ToEntityArray(Allocator.Persistent);
            m_Next = 0;
            m_AggregateScheduled = false;
            m_Wealth.Clear();
            m_Homes.Clear();
            m_Voters.Clear();
            m_HomeBuilding.Clear();
            Homes = null;
            for (int i = 0; i < kStatCount; i++) m_Stats[i] = 0;
            BeginRegionGrid();

            // District names come from the (managed) NameSystem, so they're read here; districts are few.
            m_DistrictIndex.Clear();
            using (var districts = m_DistrictQuery.ToEntityArray(Allocator.Temp))
            {
                m_Districts = new DistrictInfo[districts.Length + 1];
                m_DistrictNames = new string[districts.Length + 1];
                m_DistrictArea = new float[districts.Length + 1];
                for (int i = 0; i < districts.Length; i++)
                {
                    var d = districts[i];
                    m_DistrictIndex[d] = i;
                    m_DistrictNames[i] = DistrictName(d);
                    m_Districts[i] = new DistrictInfo(DistrictKey.Of(d), m_DistrictNames[i]);
                    if (m_EntityManager.HasComponent<Geometry>(d))
                        m_DistrictArea[i] = m_EntityManager.GetComponentData<Geometry>(d).m_SurfaceArea;
                }
                m_Districts[districts.Length] = DistrictInfo.Outside;
                m_DistrictNames[districts.Length] = DistrictInfo.OutsideName;
            }

            DisposeLand();
            m_LandHouseholds = new NativeArray<int>(m_Districts.Length, Allocator.Persistent);
            m_LandDensity = new NativeArray<float>(m_Districts.Length, Allocator.Persistent);
            m_LandJobs = new NativeArray<int>(m_Districts.Length * 3, Allocator.Persistent);
            m_LandFields = new NativeArray<float>(m_Districts.Length, Allocator.Persistent);
            m_Fields = m_FieldQuery.ToEntityArray(Allocator.Persistent);
            m_Slots = new NativeArray<GroupSums>(m_Districts.Length * GroupKey.SlotsPerDistrict, Allocator.Persistent);
            BeginApproval(approval);

            InProgress = true;
        }

        /// <summary>
        /// Schedules the next step of the read after <paramref name="dependency"/> (the owning system's Dependency) and
        /// returns the handle to assign back to it: a slice of up to <paramref name="maxHouseholds"/> households, or, once
        /// every slice is scheduled, the aggregate (regional blur, wealth bands, voter-group sums). Steps run in order.
        /// The aggregate reads only the reader's own containers, so the system's Dependency doesn't wait for it.
        /// </summary>
        public JobHandle ScheduleStep(int maxHouseholds, JobHandle dependency)
        {
            if (!InProgress || m_AggregateScheduled) return dependency;
            if (m_Next == 0)
            {
                var homes = ResidentialJob().Schedule(m_DistrictBuildingsQuery, dependency);
                var fields = FieldsJob().Schedule(dependency);
                dependency = JobHandle.CombineDependencies(homes, fields);
                m_Pending = dependency;
            }
            if (m_Next >= m_Snapshot.Length)
            {
                m_Pending = ScheduleAggregate(m_Pending);
                return dependency;
            }
            var after = JobHandle.CombineDependencies(dependency, m_Pending);
            m_Pending = SliceJob(maxHouseholds).Schedule(after);
            return m_Pending;
        }

        /// <summary>The regional blur and the aggregate, on a worker thread after the slices.</summary>
        private JobHandle ScheduleAggregate(JobHandle slices)
        {
            m_AggregateScheduled = true;
            var blurred = new RegionBlurJob
            {
                Width = m_GridWidth,
                Height = m_GridHeight,
                Radius = kRegionRadiusCells,
                Residents = m_RegionResidents,
                Rows = m_RegionRows,
                Regional = m_Regional,
                LogRegional = m_LogRegional,
            }.Schedule(slices);

            var summed = new AggregateJob
            {
                Wealth = m_Wealth,
                Homes = m_Homes,
                Voters = m_Voters,
                LogRegional = m_LogRegional,
                SortedWealth = m_SortedWealth,
                Slots = m_Slots,
                RanInBurst = m_RanInBurst,
                RecordKeys = RecordHomes || Approval != null,
                VoterKey = m_VoterKey,
            }.Schedule(blurred);
            return ScheduleApproval(summed);
        }

        /// <summary>
        /// Completes the read (the scheduled census has had a whole update for its aggregate; a read on the spot runs it
        /// now) and turns it into a table, with district profiles.
        /// </summary>
        public GroupTable Finish(out DistrictInfo[] districts, out string[] districtNames)
        {
            if (!m_AggregateScheduled) m_Pending = ScheduleAggregate(m_Pending);
            m_Pending.Complete();
            m_Pending = default;
            InProgress = false;
            districts = m_Districts;
            districtNames = m_DistrictNames;

            bool record = RecordHomes && m_HomeBuilding.Length == m_Wealth.Length && m_VoterKey.Length == m_Voters.Length;
            try
            {
                if (record)
                {
                    var homes = new HomeRecords
                    {
                        HouseholdHome = m_HomeBuilding.AsArray().ToArray(),
                        HouseholdDistrict = new int[m_Homes.Length],
                        VoterHousehold = new int[m_Voters.Length],
                        VoterKey = new int[m_Voters.Length],
                        VoterHappiness = new byte[m_Voters.Length],
                    };
                    for (int h = 0; h < m_Homes.Length; h++) homes.HouseholdDistrict[h] = m_Homes[h].District;
                    for (int i = 0; i < m_Voters.Length; i++)
                    {
                        var member = m_Voters[i];
                        homes.VoterHousehold[i] = member.Household;
                        homes.VoterKey[i] = m_VoterKey[i];
                        homes.VoterHappiness[i] = member.Happiness;
                    }
                    Homes = homes;
                }

                LastReadUsedBurst = m_RanInBurst[0];
                Stats.Households = m_Wealth.Length;
                Stats.Children = m_Stats[kChildren];
                Stats.Teens = m_Stats[kTeens];
                Stats.Adults = m_Stats[kAdults];
                Stats.Elderly = m_Stats[kElderly];
                Stats.Tourists = m_Stats[kTourists];
                Stats.Commuters = m_Stats[kCommuters];
#if DEV_TOOLS
                Stats.WealthSorted = m_SortedWealth.AsArray().ToArray();
#endif

                var table = GroupTable.FromSlots(districts.Length, m_Slots.ToArray(), null, CopyApprovalSums(), Approval?.Time ?? 0);
                var places = CityTraits.ByDistrict(table.Groups, districts.Length);
                var land = new DistrictLandUse[districts.Length];
                var profiles = new DistrictProfile[districts.Length];
                for (int i = 0; i < land.Length; i++)
                {
                    land[i] = new DistrictLandUse
                    {
                        AreaM2 = m_DistrictArea[i],
                        Households = m_LandHouseholds[i],
                        HomeDensitySum = m_LandDensity[i],
                        IndustrialJobs = m_LandJobs[i * 3],
                        OfficeJobs = m_LandJobs[i * 3 + 1],
                        CommercialJobs = m_LandJobs[i * 3 + 2],
                        FieldsM2 = m_LandFields[i],
                        RegionalShare = DistrictProfiles.RegionalShare(places[i], table.Traits),
                    };
                    profiles[i] = districts[i].IsSeat ? DistrictProfiles.Classify(land[i], ProfileConfig) : DistrictProfile.Unknown;
                }
                LandUse = land;

                return table.WithProfiles(profiles);
            }
            finally
            {
                DisposeSnapshot();
                DisposeLand();
                DisposeLocalActions();
            }
        }

        /// <summary>
        /// Reads the whole city now, on the calling thread (waits only for jobs writing what it reads).
        /// Use a reader of your own, not the one a scheduled census is using.
        /// </summary>
        public GroupTable ReadAll(out DistrictInfo[] districts, out string[] districtNames, bool recordHomes = false,
            ApprovalRead approval = null)
        {
            Begin(recordHomes, approval);
            var em = m_EntityManager;
            em.CompleteDependencyBeforeRO<Household>();
            em.CompleteDependencyBeforeRO<Renter>();
            em.CompleteDependencyBeforeRO<PropertyRenter>();
            em.CompleteDependencyBeforeRO<HouseholdCitizen>();
            em.CompleteDependencyBeforeRO<Resources>();
            em.CompleteDependencyBeforeRO<CurrentDistrict>();
            em.CompleteDependencyBeforeRO<Citizen>();
            em.CompleteDependencyBeforeRO<Worker>();
            em.CompleteDependencyBeforeRO<CitizenStudent>();
            em.CompleteDependencyBeforeRO<PrefabRef>();
            em.CompleteDependencyBeforeRO<BuildingPropertyData>();
            em.CompleteDependencyBeforeRO<BuildingData>();
            em.CompleteDependencyBeforeRO<ObjectTransform>();
            em.CompleteDependencyBeforeRO<Geometry>();
            em.CompleteDependencyBeforeRO<CommonOwner>();
            em.CompleteDependencyBeforeRO<ExtractorAreaData>();
            em.CompleteDependencyBeforeRO<Building>();
            em.CompleteDependencyBeforeRO<ServiceCoverage>();
            ResidentialJob().Run(m_DistrictBuildingsQuery);
            FieldsJob().Run();
            SliceJob(int.MaxValue).Run();
            return Finish(out districts, out districtNames);
        }

        public void Cancel()
        {
            m_Pending.Complete();
            m_Pending = default;
            InProgress = false;
            m_AggregateScheduled = false;
            DisposeSnapshot();
            DisposeLand();
            DisposeLocalActions();
        }

        public void Dispose()
        {
            Cancel();
            m_DistrictBuildingsQuery.Dispose();
            m_Wealth.Dispose();
            m_Homes.Dispose();
            m_Voters.Dispose();
            m_HomeBuilding.Dispose();
            m_Stats.Dispose();
            m_DistrictIndex.Dispose();
            m_SortedWealth.Dispose();
            m_RanInBurst.Dispose();
            m_VoterKey.Dispose();
            DisposeApproval();
            DisposeRegionGrid();
        }

        public string DistrictName(Entity district)
        {
            if (district == Entity.Null) return "(none)";
            try { return m_NameSystem.GetRenderedLabelName(district); }
            catch { return $"District {district.Index}"; }
        }

        private ResidentialLandUseJob ResidentialJob() => new ResidentialLandUseJob
        {
            Districts = m_Owner.GetComponentTypeHandle<CurrentDistrict>(true),
            Prefabs = m_Owner.GetComponentTypeHandle<PrefabRef>(true),
            Renters = m_Owner.GetBufferTypeHandle<Renter>(true),
            Households = m_Owner.GetComponentLookup<Household>(true),
            BuildingProperties = m_Owner.GetComponentLookup<BuildingPropertyData>(true),
            Buildings = m_Owner.GetComponentLookup<BuildingData>(true),
            DistrictIndex = m_DistrictIndex,
            LandHouseholds = m_LandHouseholds,
            LandDensity = m_LandDensity,
        };

        /// <summary>The fields job for this read, with fresh lookups from the owning system.</summary>
        private FieldJob FieldsJob() => new FieldJob
        {
            Fields = m_Fields,
            Geometries = m_Owner.GetComponentLookup<Geometry>(true),
            Owners = m_Owner.GetComponentLookup<CommonOwner>(true),
            Prefabs = m_Owner.GetComponentLookup<PrefabRef>(true),
            ExtractorAreas = m_Owner.GetComponentLookup<ExtractorAreaData>(true),
            CurrentDistricts = m_Owner.GetComponentLookup<CurrentDistrict>(true),
            DistrictIndex = m_DistrictIndex,
            LandFields = m_LandFields,
        };

        /// <summary>The next slice's job, with fresh lookups from the owning system.</summary>
        private ReadSliceJob SliceJob(int maxHouseholds)
        {
            int start = m_Next;
            int end = (int)Math.Min((long)start + Math.Max(1, maxHouseholds), m_Snapshot.Length);
            m_Next = end;
            return new ReadSliceJob
            {
                Snapshot = m_Snapshot,
                Start = start,
                End = end,
                Households = m_Owner.GetComponentLookup<Household>(true),
                Renters = m_Owner.GetComponentLookup<PropertyRenter>(true),
                MovingAway = m_Owner.GetComponentLookup<MovingAway>(true),
                Deleted = m_Owner.GetComponentLookup<Deleted>(true),
                Members = m_Owner.GetBufferLookup<HouseholdCitizen>(true),
                Resources = m_Owner.GetBufferLookup<Resources>(true),
                CurrentDistricts = m_Owner.GetComponentLookup<CurrentDistrict>(true),
                Citizens = m_Owner.GetComponentLookup<Citizen>(true),
                Workers = m_Owner.GetComponentLookup<Worker>(true),
                Students = m_Owner.GetComponentLookup<CitizenStudent>(true),
                Offices = m_Owner.GetComponentLookup<OfficeCompany>(true),
                Industries = m_Owner.GetComponentLookup<IndustrialCompany>(true),
                Prefabs = m_Owner.GetComponentLookup<PrefabRef>(true),
                BuildingProperties = m_Owner.GetComponentLookup<BuildingPropertyData>(true),
                Buildings = m_Owner.GetComponentLookup<BuildingData>(true),
                Transforms = m_Owner.GetComponentLookup<ObjectTransform>(true),
                DistrictIndex = m_DistrictIndex,
                Outside = m_Districts.Length - 1,
                GridOrigin = m_GridOrigin,
                GridWidth = m_GridWidth,
                GridHeight = m_GridHeight,
                RegionResidents = m_RegionResidents,
                Wealth = m_Wealth,
                Homes = m_Homes,
                Voters = m_Voters,
                Stats = m_Stats,
                RecordHomes = RecordHomes,
                HomeBuilding = m_HomeBuilding,
                LandJobs = m_LandJobs,
                RecordApproval = Approval != null,
                HomeSites = m_Owner.GetComponentLookup<Building>(true),
                Coverage = m_Owner.GetBufferLookup<ServiceCoverage>(true),
                HomeDetails = m_HomeDetails,
                VoterDetails = m_VoterDetails,
            };
        }

        /// <summary>
        /// Sizes the regional grid to the playable map (read once per read, on the main thread) and empties it. The array
        /// is reused while the map size stays the same.
        /// </summary>
        private void BeginRegionGrid()
        {
            float2 area = m_Terrain.playableArea;
            m_GridOrigin = m_Terrain.playableOffset;
            m_GridWidth = GridSide(area.x);
            m_GridHeight = GridSide(area.y);
            int cells = m_GridWidth * m_GridHeight;
            if (m_RegionResidents.IsCreated && m_RegionResidents.Length != cells) DisposeRegionGrid();
            if (!m_RegionResidents.IsCreated)
            {
                m_RegionResidents = new NativeArray<int>(cells, Allocator.Persistent);
                m_RegionRows = new NativeArray<int>(cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_Regional = new NativeArray<int>(cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_LogRegional = new NativeArray<float>(cells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }
            else for (int i = 0; i < cells; i++) m_RegionResidents[i] = 0;
        }

        private void DisposeRegionGrid()
        {
            if (m_RegionResidents.IsCreated) m_RegionResidents.Dispose();
            if (m_RegionRows.IsCreated) m_RegionRows.Dispose();
            if (m_Regional.IsCreated) m_Regional.Dispose();
            if (m_LogRegional.IsCreated) m_LogRegional.Dispose();
        }

        private static int GridSide(float meters) =>
            meters > 0f ? math.clamp((int)math.ceil(meters / kRegionCellMeters), 1, kMaxRegionSide) : 1;

        private void DisposeSnapshot()
        {
            if (m_Snapshot.IsCreated) m_Snapshot.Dispose();
        }

        private void DisposeLand()
        {
            if (m_LandHouseholds.IsCreated) m_LandHouseholds.Dispose();
            if (m_LandDensity.IsCreated) m_LandDensity.Dispose();
            if (m_LandJobs.IsCreated) m_LandJobs.Dispose();
            if (m_LandFields.IsCreated) m_LandFields.Dispose();
            if (m_Fields.IsCreated) m_Fields.Dispose();
            if (m_Slots.IsCreated) m_Slots.Dispose();
        }
    }
}
