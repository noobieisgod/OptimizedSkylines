#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    // No Disabled flag or save serializer. Only the five departure/decision queries see this tag.
    internal struct RestingResident : IComponentData { }

    [DisableAutoCreation]
    public partial class HouseholdDetailSystem : GameSystemBase
    {
        private EntityQuery households, resting;
        private SimulationSystem simulation;
        private uint last;
        private readonly List<(GameSystemBase system, FieldInfo field, EntityQuery original, EntityQuery filtered)> bindings = new();

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;
        // Leave the game's automatic assignment of all other offsets untouched.
        public override int GetUpdateOffset(SystemUpdatePhase phase) => 7;

        protected override void OnCreate()
        {
            base.OnCreate();
            households = GetEntityQuery(ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.ReadOnly<HouseholdNeed>(),
                ComponentType.Exclude<MovingAway>(), ComponentType.Exclude<TouristHousehold>(),
                ComponentType.Exclude<CommuterHousehold>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            resting = GetEntityQuery(ComponentType.ReadOnly<RestingResident>());
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        }

        private void Prepare<T>(string name) where T : GameSystemBase
        {
            var system = World.GetExistingSystemManaged<T>() ?? throw new InvalidOperationException(typeof(T).Name);
            var field = typeof(T).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            var original = (EntityQuery)field.GetValue(system);
            var desc = original.GetEntityQueryDescs();
            foreach (var d in desc)
                d.None = d.None.Concat(new[] { ComponentType.ReadOnly<RestingResident>() }).ToArray();
            bindings.Add((system, field, original, EntityManager.CreateEntityQuery(desc)));
        }

        internal void StopDetail()
        {
            if (bindings.Count == 0) return;
            foreach (var b in bindings)
                if (b.filtered.Equals((EntityQuery)b.field.GetValue(b.system))) b.field.SetValue(b.system, b.original);
            // Removing the tag can move chunks. Finish jobs using the filtered queries first.
            EntityManager.CompleteAllTrackedJobs();
            EntityManager.RemoveComponent<RestingResident>(resting);
            foreach (var b in bindings) b.filtered.Dispose();
            bindings.Clear();
            Enabled = false;
        }

        protected override void OnUpdate()
        {
            if (!Mod.CpuActive || !Phase12.Homes)
            {
                StopDetail();
                return;
            }
            uint tick = simulation.frameIndex;
            if (bindings.Count > 0 && tick - last < 512) return;
            if (households.IsEmptyIgnoreFilter && resting.IsEmptyIgnoreFilter) return;
            last = tick;
            try
            {
                if (bindings.Count == 0)
                {
                    Prepare<CitizenFindJobSystem>("m_UnemployedQuery");
                    Prepare<CitizenFindJobSystem>("m_EmployedQuery");
                    Prepare<CitizenBehaviorSystem>("m_CitizenQuery");
                    Prepare<WorkerSystem>("m_GotoWorkQuery");
                    Prepare<StudentSystem>("m_GotoSchoolQuery");
                    foreach (var b in bindings) b.field.SetValue(b.system, b.filtered);
                }
                Refresh(tick);
            }
            catch (Exception error)
            {
                Mod.Log.Error(error, "Household rotation failed");
                StopDetail();
                Enabled = false;
            }
        }

        private void Refresh(uint tick)
        {
            using var homes = households.ToEntityArray(Allocator.TempJob);
            using var old = resting.ToEntityArray(Allocator.TempJob);
            using var add = new NativeList<Entity>(Allocator.TempJob);
            using var remove = new NativeList<Entity>(Allocator.TempJob);
            using var wanted = new NativeParallelHashSet<Entity>(math.max(1, homes.Length * 3), Allocator.TempJob);
            var selection = new SelectResidents
            {
                Homes = homes, Old = old, Add = add, Remove = remove, Wanted = wanted,
                Members = GetBufferLookup<HouseholdCitizen>(true), Trips = GetBufferLookup<TripNeeded>(true),
                Citizens = GetComponentLookup<Citizen>(true), Buildings = GetComponentLookup<CurrentBuilding>(true),
                Renters = GetComponentLookup<PropertyRenter>(true),
                Owners = GetComponentLookup<HouseholdMember>(true), Sick = GetComponentLookup<HealthProblem>(true),
                Buyers = GetComponentLookup<ResourceBuyer>(true), Visits = GetComponentLookup<CurrentVisit>(true),
                Travel = GetComponentLookup<CurrentTransport>(true), Needs = GetComponentLookup<HouseholdNeed>(true),
                Purposes = GetComponentLookup<TravelPurpose>(true), Activities = GetComponentLookup<EngagedInActivity>(true),
                Resting = GetComponentLookup<RestingResident>(true), Tick = tick, District = Phase12.District
            };
            Dependency.Complete();
            selection.Run();
            if (remove.Length > 0) EntityManager.RemoveComponent(remove.AsArray(), ComponentType.ReadWrite<RestingResident>());
            if (add.Length > 0) EntityManager.AddComponent(add.AsArray(), ComponentType.ReadWrite<RestingResident>());
        }

        // Coprime stride visits all bands without leaving one family asleep half a day.
        internal static bool Selected(int index, uint tick, int population, int target)
        {
            if (population <= target) return false;
            uint band = (math.hash(new uint2((uint)index, 719u)) + 31u * (tick >> 9)) & 511u;
            return band * (long)population >= 512L * target;
        }

        [BurstCompile]
        private struct SelectResidents : IJob
        {
            [ReadOnly] public NativeArray<Entity> Homes, Old;
            [ReadOnly] public BufferLookup<HouseholdCitizen> Members;
            [ReadOnly] public BufferLookup<TripNeeded> Trips;
            [ReadOnly] public ComponentLookup<Citizen> Citizens;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Buildings;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public ComponentLookup<HouseholdMember> Owners;
            [ReadOnly] public ComponentLookup<HealthProblem> Sick;
            [ReadOnly] public ComponentLookup<ResourceBuyer> Buyers;
            [ReadOnly] public ComponentLookup<CurrentVisit> Visits;
            [ReadOnly] public ComponentLookup<CurrentTransport> Travel;
            [ReadOnly] public ComponentLookup<TravelPurpose> Purposes;
            [ReadOnly] public ComponentLookup<EngagedInActivity> Activities;
            [ReadOnly] public ComponentLookup<HouseholdNeed> Needs;
            [ReadOnly] public ComponentLookup<RestingResident> Resting;
            public NativeList<Entity> Add, Remove;
            public NativeParallelHashSet<Entity> Wanted;
            public uint Tick;
            public bool District;

            private bool CanRest(Entity e, Entity home) =>
                Citizens.HasComponent(e) && Owners.HasComponent(e) && Owners[e].m_Household == home &&
                Buildings.TryGetComponent(e, out var at) && at.m_CurrentBuilding != Entity.Null &&
                at.m_CurrentBuilding == Renters[home].m_Property && !Travel.HasComponent(e) && !Sick.HasComponent(e) &&
                !Buyers.HasComponent(e) && (!Visits.HasComponent(e) || !Visits.IsComponentEnabled(e)) &&
                (!Trips.HasBuffer(e) || Trips[e].Length == 0);

            public void Execute()
            {
                int population = 0, proxies = 0;
                foreach (var home in Homes) population += Members[home].Length;
                foreach (var home in Homes)
                {
                    if (!Selected(home.Index, Tick, population, District ? 30000 : 50000)) continue;
                    var members = Members[home];
                    bool demand = Needs[home].m_Resource != Resource.NoResource;
                    bool eligible = true;
                    Entity shopper = Entity.Null;
                    for (int i = 0; i < members.Length; i++)
                    {
                        var e = members[i].m_Citizen;
                        if (!CanRest(e, home))
                        {
                            eligible = false;
                            if (!District) break;
                            continue;
                        }
                        // The sole shopper must be able to enter the stock citizen decision query.
                        if (District && demand && shopper == Entity.Null && Citizens[e].GetAge() >= CitizenAge.Adult &&
                            !Purposes.HasComponent(e) && !Activities.HasComponent(e))
                            shopper = e;
                    }
                    if ((!District && !eligible) || (demand && shopper == Entity.Null)) continue;
                    if (shopper != Entity.Null) proxies++;
                    for (int i = 0; i < members.Length; i++)
                    {
                        var e = members[i].m_Citizen;
                        if (e == shopper || (!eligible && !CanRest(e, home))) continue;
                        if (Wanted.Add(e) && !Resting.HasComponent(e)) Add.Add(e);
                    }
                }
                foreach (var e in Old) if (!Wanted.Contains(e)) Remove.Add(e);
                TrialWork.Add(56, 1);
                TrialWork.Add(57, Wanted.Count());
                TrialWork.Add(58, population);
                TrialWork.Add(59, proxies);
            }
        }
    }
}
#endif
