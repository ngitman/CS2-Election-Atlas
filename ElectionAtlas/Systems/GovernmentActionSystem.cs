using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using Game;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CommonOwner = Game.Common.Owner;
using ObjectTransform = Game.Objects.Transform;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Notices what the city government decides: budgets, taxes and fees, and service buildings switched off, demolished,
    /// switched on again or opened. It compares a few dozen numbers and a few hundred buildings with what they were, every
    /// <see cref="kInterval"/> frames, and hands each decision to <see cref="ElectionSystem.RecordActions"/>.
    ///
    /// The buildings are listed by a Burst job whose result is read at the next update, so the main thread never waits.
    /// Upgrades (buildings with an owner) and buildings without a service area (power, water, garbage, transit) aren't
    /// followed. A building lost to a disaster isn't the government's decision.
    ///
    /// After a hot reload the first list of buildings only becomes the new start, so one switched off or on in the few
    /// seconds before it goes unnoticed. Budgets, taxes and fees are compared with the ledger's, which is carried over.
    /// </summary>
    public partial class GovernmentActionSystem : GameSystemBase
    {
        private const int kInterval = 256;

        private struct ServiceBuilding
        {
            public Entity Building;
            public float2 Position;
            public float Range;
            public int Service; // CoverageKind
            public int Budget;  // BudgetKind, -1 when unknown
            public int Reliance;
            public bool Inactive;
            public bool Destroyed;
        }

        [BurstCompile]
        private struct ListBuildingsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<Building> Buildings;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> Prefabs;
            [ReadOnly] public ComponentTypeHandle<ObjectTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<Destroyed> DestroyedType;
            [ReadOnly] public ComponentLookup<CoverageData> Coverage;
            [ReadOnly] public ComponentLookup<ServiceObjectData> ServiceObjects;
            [ReadOnly] public ComponentLookup<ServiceData> Services;
            [ReadOnly] public ComponentLookup<SchoolData> Schools;
            public NativeList<ServiceBuilding> Found;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var buildings = chunk.GetNativeArray(ref Buildings);
                var prefabs = chunk.GetNativeArray(ref Prefabs);
                var transforms = chunk.GetNativeArray(ref Transforms);
                bool destroyed = chunk.Has(ref DestroyedType);
                var each = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (each.NextEntityIndex(out int i))
                {
                    var prefab = prefabs[i].m_Prefab;
                    if (!Coverage.TryGetComponent(prefab, out var coverage) || !(coverage.m_Range > 0f)) continue;
                    int service = (int)coverage.m_Service;
                    if (service < 0 || service >= ApprovalRow.CoverageKinds) continue;

                    int reliance = service; // the first rows are the same services
                    if (service == (int)CoverageKind.Education && Schools.TryGetComponent(prefab, out var school))
                        reliance = school.m_EducationLevel <= 2 ? (int)Reliance.School : (int)Reliance.HigherEducation;
                    int budget = ServiceObjects.TryGetComponent(prefab, out var owner) && Services.TryGetComponent(owner.m_Service, out var data)
                        ? (int)data.m_Service : -1;
                    Found.Add(new ServiceBuilding
                    {
                        Building = entities[i],
                        Position = transforms[i].m_Position.xz,
                        Range = coverage.m_Range,
                        Service = service,
                        Budget = budget,
                        Reliance = reliance,
                        Inactive = BuildingUtils.CheckOption(buildings[i], BuildingOption.Inactive),
                        Destroyed = destroyed,
                    });
                }
            }
        }

        private ElectionSystem m_Elections;
        private TaxSystem m_Taxes;
        private CitySystem m_City;
        private EntityQuery m_BudgetQuery;
        private EntityQuery m_BuildingQuery;

        private NativeList<ServiceBuilding> m_Found;
        private JobHandle m_Listing;
        private bool m_Listed;
        private Dictionary<Entity, ServiceBuilding> m_Known; // null: the next list only becomes the start
        private Dictionary<Entity, ServiceBuilding> m_Spare = new Dictionary<Entity, ServiceBuilding>();
        private readonly float[] m_Levers = new float[GovernmentLevers.Count];
        private readonly List<GovernmentAction> m_Actions = new List<GovernmentAction>();

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Elections = World.GetOrCreateSystemManaged<ElectionSystem>();
            m_Taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            m_City = World.GetOrCreateSystemManaged<CitySystem>();
            m_BudgetQuery = GetEntityQuery(ComponentType.ReadOnly<ServiceBudgetData>());
            m_BuildingQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<CityServiceUpkeep>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ObjectTransform>(),
                },
                None = new[] { ComponentType.ReadOnly<CommonOwner>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            m_Found = new NativeList<ServiceBuilding>(256, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            m_Listing.Complete();
            m_Found.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            ForgetBuildings();
        }

        protected override void OnUpdate()
        {
            if (!m_Elections.HasLoadedCity) return;
            if (!ElectionSystem.ApprovalEnabled)
            {
                // Switched back on, it starts from how things are then.
                if (m_Elections.Ledger.Approval.Levers.Settled != null) m_Elections.Ledger.Approval.Levers.Reset(null);
                ForgetBuildings();
                return;
            }

            m_Actions.Clear();
            if (m_Listed)
            {
                m_Listing.Complete(); // scheduled an update ago, so this doesn't wait
                m_Listed = false;
                CompareBuildings();
            }
            CompareLevers();
            m_Elections.RecordActions(m_Actions);

            m_Found.Clear();
            m_Listing = Dependency = BuildingsJob().Schedule(m_BuildingQuery, Dependency);
            m_Listed = true;
        }

        private ListBuildingsJob BuildingsJob() => new ListBuildingsJob
        {
            Entities = GetEntityTypeHandle(),
            Buildings = GetComponentTypeHandle<Building>(true),
            Prefabs = GetComponentTypeHandle<PrefabRef>(true),
            Transforms = GetComponentTypeHandle<ObjectTransform>(true),
            DestroyedType = GetComponentTypeHandle<Destroyed>(true),
            Coverage = GetComponentLookup<CoverageData>(true),
            ServiceObjects = GetComponentLookup<ServiceObjectData>(true),
            Services = GetComponentLookup<ServiceData>(true),
            Schools = GetComponentLookup<SchoolData>(true),
            Found = m_Found,
        };

        private void ForgetBuildings()
        {
            m_Listing.Complete();
            m_Listed = false;
            m_Known = null;
        }

        private void CompareLevers()
        {
            ReadLevers();
            double now = m_Elections.NowInMonths;
            m_Elections.Ledger.Approval.Levers.Read(m_Levers, (lever, before, after) =>
            {
                if (GovernmentLevers.TryAction(lever, before, after, now, out var action)) m_Actions.Add(action);
            });
        }

        /// <summary>Every budget, tax rate and fee as the player has it now (<see cref="GovernmentLevers"/>).</summary>
        private void ReadLevers()
        {
            for (int b = 0; b < GovernmentLevers.BudgetCount; b++) m_Levers[GovernmentLevers.Budgets + b] = 100f; // the game's default
            if (!m_BudgetQuery.IsEmptyIgnoreFilter)
            {
                var budgets = EntityManager.GetBuffer<ServiceBudgetData>(m_BudgetQuery.GetSingletonEntity(), true);
                for (int i = 0; i < budgets.Length; i++)
                {
                    if (!EntityManager.HasComponent<ServiceData>(budgets[i].m_Service)) continue;
                    int service = (int)EntityManager.GetComponentData<ServiceData>(budgets[i].m_Service).m_Service;
                    if (service >= 0 && service < GovernmentLevers.BudgetCount) m_Levers[GovernmentLevers.Budgets + service] = budgets[i].m_Budget;
                }
            }

            var rates = m_Taxes.GetTaxRates();
            for (int level = 0; level < VoterGroup.EducationLevels; level++)
                m_Levers[GovernmentLevers.ResidentialTax + level] = TaxSystem.GetResidentialTaxRate(level, rates);
            m_Levers[GovernmentLevers.BusinessTax + (int)JobSector.Commercial] = TaxSystem.GetTaxRate(TaxAreaType.Commercial, rates);
            m_Levers[GovernmentLevers.BusinessTax + (int)JobSector.Industrial] = TaxSystem.GetTaxRate(TaxAreaType.Industrial, rates);
            m_Levers[GovernmentLevers.BusinessTax + (int)JobSector.Office] = TaxSystem.GetTaxRate(TaxAreaType.Office, rates);

            for (int f = 0; f < GovernmentLevers.FeeCount; f++) m_Levers[GovernmentLevers.Fees + f] = 0f;
            if (!EntityManager.HasBuffer<ServiceFee>(m_City.City)) return;
            var fees = EntityManager.GetBuffer<ServiceFee>(m_City.City, true);
            for (int i = 0; i < fees.Length; i++)
            {
                int resource = (int)fees[i].m_Resource;
                float normal = fees[i].GetDefaultFee(fees[i].m_Resource);
                if (resource >= 0 && resource < GovernmentLevers.FeeCount && normal > 0f)
                    m_Levers[GovernmentLevers.Fees + resource] = (float)Math.Round(fees[i].m_Fee / normal * 100f);
            }
        }

        private void CompareBuildings()
        {
            var now = m_Spare;
            now.Clear();
            double time = m_Elections.NowInMonths;
            for (int i = 0; i < m_Found.Length; i++)
            {
                var building = m_Found[i];
                now[building.Building] = building;
                if (building.Budget >= 0) m_Elections.BudgetOfCoverage[building.Service] = (BudgetKind)building.Budget;
                if (m_Known == null || building.Destroyed) continue;
                if (!m_Known.TryGetValue(building.Building, out var before))
                {
                    if (!building.Inactive) Add(ActionKind.Opening, building, time);
                }
                else if (before.Inactive != building.Inactive)
                    Add(building.Inactive ? ActionKind.Closure : ActionKind.Reopening, building, time);
            }

            if (m_Known != null)
                foreach (var gone in m_Known)
                    if (!gone.Value.Inactive && !gone.Value.Destroyed && !now.ContainsKey(gone.Key)) Add(ActionKind.Closure, gone.Value, time);

            m_Spare = m_Known ?? new Dictionary<Entity, ServiceBuilding>();
            m_Known = now;
        }

        private void Add(ActionKind kind, in ServiceBuilding building, double time) => m_Actions.Add(new GovernmentAction(
            kind, building.Reliance, 0f, time, building.Position.x, building.Position.y, building.Range));

#if DEV_TOOLS
        /// <summary>Dev builds: a budget in percent as the game has it; 0 when the city can't set it yet.</summary>
        internal int DevBudget(BudgetKind kind) =>
            !m_BudgetQuery.IsEmptyIgnoreFilter && DevService(kind) is Entity service && service != Entity.Null ? World.GetOrCreateSystemManaged<CityServiceBudgetSystem>().GetServiceBudget(service) : 0;

        internal int DevResidentialTax => m_Taxes.GetTaxRate(TaxAreaType.Residential);

        private Entity DevService(BudgetKind kind)
        {
            using (var services = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<ServiceData>()))
            using (var entities = services.ToEntityArray(Allocator.Temp))
            {
                foreach (var service in entities)
                    if ((int)EntityManager.GetComponentData<ServiceData>(service).m_Service == (int)kind) return service;
            }
            return Entity.Null;
        }

        /// <summary>Dev builds: sets a budget as the player would, and voters hear of it at once, paused or not.</summary>
        internal string DevSetBudget(BudgetKind kind, int percent)
        {
            if (!m_Elections.HasLoadedCity) return "Load a city first.";
            int before = DevBudget(kind);
            if (before == 0 || m_BudgetQuery.IsEmptyIgnoreFilter) return $"The city has no {kind} budget yet.";
            DevNotice();
            World.GetOrCreateSystemManaged<CityServiceBudgetSystem>().SetServiceBudget(DevService(kind), math.clamp(percent, 50, 150));
            DevNotice();
            return $"{kind} budget {before}% to {DevBudget(kind)}%. {DevReaction()}";
        }

        internal string DevSetResidentialTax(int percent)
        {
            if (!m_Elections.HasLoadedCity) return "Load a city first.";
            int before = DevResidentialTax;
            DevNotice();
            m_Taxes.SetTaxRate(TaxAreaType.Residential, percent);
            DevNotice();
            return $"Residential tax {before}% to {DevResidentialTax}%. {DevReaction()}";
        }

        /// <summary>Dev builds: voters hear that the nearest building of a service closed, or reopened. The building itself isn't touched.</summary>
        internal string DevRumour(CoverageKind service, bool reopen)
        {
            if (!m_Elections.HasLoadedCity) return "Load a city first.";
            if (!ElectionSystem.ApprovalEnabled) return "\"Government actions affect approval\" is off, so nobody minds.";
            if (m_Known == null) DevListBuildings();
            float2 camera = World.GetOrCreateSystemManaged<Game.Rendering.CameraUpdateSystem>().position.xz;
            ServiceBuilding nearest = default;
            float best = float.MaxValue;
            foreach (var building in m_Known.Values)
            {
                if (building.Service != (int)service || math.distance(building.Position, camera) >= best) continue;
                best = math.distance(building.Position, camera);
                nearest = building;
            }
            if (best == float.MaxValue) return $"The city has no {service} building with a service area.";
            m_Actions.Clear();
            Add(reopen ? ActionKind.Reopening : ActionKind.Closure, nearest, m_Elections.NowInMonths);
            m_Elections.RecordActions(m_Actions);
            return $"Voters think the {service} building {nearest.Building.Index} ({best:N0} m away, reach {nearest.Range:N0} m) {(reopen ? "reopened" : "closed")}. " +
                "An interim census follows once the game runs.";
        }

        private void DevListBuildings()
        {
            ForgetBuildings();
            EntityManager.CompleteDependencyBeforeRO<Building>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<ObjectTransform>();
            m_Found.Clear();
            BuildingsJob().Run(m_BuildingQuery);
            CompareBuildings();
        }

        /// <summary>Two reads in a row settle a change, so a dev command doesn't wait for the next updates.</summary>
        private void DevNotice()
        {
            if (!ElectionSystem.ApprovalEnabled) return;
            m_Actions.Clear();
            CompareLevers();
            CompareLevers();
            m_Elections.RecordActions(m_Actions);
        }

        private string DevReaction() =>
            !ElectionSystem.ApprovalEnabled ? "\"Government actions affect approval\" is off, so nobody minds."
            : m_Elections.Interim != null ? $"Approval {m_Elections.Interim.Approval:0.0}; {ElectionSystem.DescribeTerms(m_Elections.Interim.Terms)}."
            : "No interim poll yet: nobody governs, or no poll was taken since loading (Run poll first).";
#endif
    }
}
