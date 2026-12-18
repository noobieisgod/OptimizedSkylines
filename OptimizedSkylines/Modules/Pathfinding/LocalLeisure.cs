#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Agents;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using AmusementRideBuilding = Game.Buildings.AmusementRideBuilding;
using LeisureProvider = Game.Buildings.LeisureProvider;
using Transform = Game.Objects.Transform;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static class LocalLeisure
    {
        private const float Radius = 192f;
        private const int MaxPending = 2048;
        private static readonly Dictionary<LeisureSystem, State> States = new();
        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));

        internal static void Register(Harmony harmony)
        {
            if (!Phase12.Leisure || Mod.Conflicts?.HasMapExtOrEconomyEx == true ||
                Mod.Conflicts?.HasTrafficSimulationAdjuster == true ||
                Harmony.HasAnyPatches("TevBenji.BigCityPerformance") ||
                typeof(LeisureSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            if (!HarmonyGuard.PatchMethod(harmony, typeof(LeisureSystem), "PreDeserialize",
                prefix: AccessTools.Method(typeof(LocalLeisure), nameof(Clear))) ||
                !HarmonyGuard.PatchMethod(harmony, typeof(LeisureSystem), "OnDestroy",
                    prefix: AccessTools.Method(typeof(LocalLeisure), nameof(Release)))) return;
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(LocalLeisure), nameof(InsertBroker)));
        }

        private static void Clear(LeisureSystem __instance)
        {
            if (!States.TryGetValue(__instance, out var state)) return;
            state.Writer.Complete();
            state.Pending.Clear();
        }

        private static void Release(LeisureSystem __instance)
        {
            if (!States.TryGetValue(__instance, out var state)) return;
            state.Dispose();
            States.Remove(__instance);
        }

        internal static void Dispose()
        {
            foreach (var state in States.Values) state.Dispose();
            States.Clear();
        }

        private static IEnumerable<CodeInstruction> InsertBroker(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var queues = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(PathfindSetupSystem) &&
                m.Name == "GetQueue" && m.ReturnType == typeof(NativeQueue<SetupQueueItem>)).ToArray();
            var producers = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions) &&
                m.Name == "ScheduleParallel" && m.GetParameters().Length == 3 && m.IsGenericMethod &&
                m.GetGenericArguments()[0].Name == "LeisureJob").ToArray();
            if (queues.Length != 1 || producers.Length != 1 || code.IndexOf(queues[0]) >= code.IndexOf(producers[0])) return code;
            var queue = generator.DeclareLocal(typeof(NativeQueue<SetupQueueItem>));
            code.InsertRange(code.IndexOf(queues[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, queue) });
            var load = new CodeInstruction(OpCodes.Ldloc, queue).MoveLabelsFrom(producers[0]);
            code.InsertRange(code.IndexOf(producers[0]), new[] { load, new CodeInstruction(OpCodes.Ldarg_0) });
            producers[0].operand = AccessTools.Method(typeof(LocalLeisure), nameof(Schedule))
                .MakeGenericMethod(((MethodInfo)producers[0].operand).GetGenericArguments()[0]);
            return code;
        }

        private static JobHandle Schedule<T>(T job, EntityQuery query, JobHandle dependencies,
            NativeQueue<SetupQueueItem> queue, LeisureSystem system) where T : struct, IJobChunk
        {
            bool active = Mod.CpuActive && Phase12.Leisure;
            if (!States.TryGetValue(system, out var state))
            {
                if (!active) return job.ScheduleParallel(query, dependencies);
                using var builder = new EntityQueryBuilder(Allocator.Temp);
                var venues = builder.WithAll<Building, LeisureProvider, PrefabRef, Transform>()
                    .WithNone<Deleted, Destroyed, Temp, PropertyRenter, ServiceAvailable, AmusementRideBuilding>().Build(system);
                builder.Reset();
                var config = builder.WithAll<LeisureConfigData>().WithOptions(EntityQueryOptions.IncludeSystems).Build(system);
                builder.Reset();
                var rules = builder.WithAll<LeisurePathfindParametersData>().WithOptions(EntityQueryOptions.IncludeSystems).Build(system);
                state = new State { Venues = venues, Config = config, Rules = rules };
                States.Add(system, state);
            }

            float lastStay = 0f, timeTolerance = 0f, hardCap = 0f;
            if (state.Config.TryGetSingleton<LeisureConfigData>(out var configData))
            {
                lastStay = math.max(1f, configData.m_MaxRequiredStayRounds) * configData.m_VisitDuration;
                timeTolerance = configData.m_RoundTripTimeTolerance;
            }
            if (state.Rules.TryGetSingleton<LeisurePathfindParametersData>(out var rulesData))
                hardCap = rulesData.m_CapacityHardCapMultiplier;
            var venuesNow = new LiveVenues
            {
                Eligible = state.Venues.GetEntityQueryMask(),
                Buildings = system.GetComponentLookup<Building>(true), Positions = system.GetComponentLookup<Transform>(true),
                Prefabs = system.GetComponentLookup<PrefabRef>(true), Providers = system.GetComponentLookup<LeisureProviderData>(true),
                Overlays = system.GetComponentLookup<CurrentOverlayDistrict>(true), Districts = system.GetComponentLookup<LeisureDistrict>(true),
                Owners = system.GetComponentLookup<Owner>(true), Efficiencies = system.GetBufferLookup<Efficiency>(true),
                Renters = system.GetComponentLookup<PropertyRenter>(true), Visitors = system.GetBufferLookup<LocationVisitor>(true),
                RideVisitors = system.GetBufferLookup<RideVisitors>(true), Upgrades = system.GetBufferLookup<InstalledUpgrade>(true),
                Capacities = system.GetComponentLookup<VisitLocationData>(true), RideData = system.GetComponentLookup<AmusementRideData>(true)
            };
            var tick = system.World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
            var recovery = new Recover
            {
                Pending = state.Pending, RetryCount = state.RetryCount, Queue = queue, Tick = tick,
                LastStay = lastStay, TimeTolerance = timeTolerance, HardCap = hardCap, VenuesNow = venuesNow,
                Leisures = system.GetComponentLookup<Leisure>(true), Locations = system.GetComponentLookup<CurrentBuilding>(true),
                Targets = system.GetComponentLookup<Target>(true), Purposes = system.GetComponentLookup<TravelPurpose>(true),
                AreaVisitors = system.GetComponentLookup<AreaVisitor>(true), Transport = system.GetComponentLookup<CurrentTransport>(true),
                Visits = system.GetComponentLookup<CurrentVisit>(true), Paths = system.GetComponentLookup<PathInformation>(false)
            };
            var produced = job.ScheduleParallel(query, recovery.Schedule(JobHandle.CombineDependencies(dependencies, state.Writer, Dependencies(system))));
            if (!active || !(lastStay > 0f && timeTolerance > 0f && hardCap > 0f) ||
                !math.all(math.isfinite(new float3(lastStay, timeTolerance, hardCap)))) return state.Writer = produced;
            var broker = new Broker
            {
                Pending = state.Pending, RetryCount = state.RetryCount, Queue = queue, Tick = tick,
                Venues = state.Venues.ToEntityListAsync(system.World.UpdateAllocator.ToAllocator, out var gathered),
                LastStay = lastStay, TimeTolerance = timeTolerance, CapacityShare = math.min(0.75f, hardCap), VenuesNow = venuesNow,
                Leisures = system.GetComponentLookup<Leisure>(true), Locations = system.GetComponentLookup<CurrentBuilding>(true),
                Members = system.GetComponentLookup<HouseholdMember>(true), Households = system.GetComponentLookup<Household>(true),
                MovingAway = system.GetComponentLookup<MovingAway>(true), Visitors = system.GetComponentLookup<AreaVisitor>(true),
                Transport = system.GetComponentLookup<CurrentTransport>(true), Traced = system.GetBufferLookup<LeisureCandidate>(true)
            };
            // The stock writer, barrier, and spend job all receive this combined dependency.
            return state.Writer = broker.Schedule(JobHandle.CombineDependencies(produced, gathered, Dependencies(system)));
        }

        private static bool IsOrdinary(SetupQueueItem item)
        {
            const PathMethod allowed = PathMethod.Pedestrian | PathMethod.Taxi | PathMethod.PublicTransportDay | PathMethod.PublicTransportNight;
            var type = (LeisureType)item.m_Destination.m_Value;
            return item.m_Origin.m_Type == SetupTargetType.CurrentLocation && item.m_Origin.m_Entity == Entity.Null &&
                item.m_Origin.m_Methods == PathMethod.Pedestrian && item.m_Destination.m_Type == SetupTargetType.Leisure &&
                item.m_Destination.m_Entity == item.m_Owner && item.m_Destination.m_Methods == PathMethod.Pedestrian &&
                item.m_Destination.m_Flags == 0 && item.m_Parameters.m_PathfindFlags == 0 &&
                (item.m_Parameters.m_Methods & ~allowed) == 0 && (item.m_Parameters.m_Methods & PathMethod.Pedestrian) != 0 &&
                item.m_Parameters.m_ParkingTarget == Entity.Null && (uint)type < (uint)LeisureType.Count &&
                !LeisureUtils.IsMeetingLeisureType(type) && !LeisureUtils.IsAmenityLeisureType(type);
        }

        private static SetupQueueItem WalkingRequest(SetupQueueItem item, Entity venue)
        {
            item.m_Parameters.m_Methods = PathMethod.Pedestrian;
            item.m_Destination.m_Type = SetupTargetType.CurrentLocation;
            item.m_Destination.m_Entity = venue;
            item.m_Destination.m_Value = 0;
            return item;
        }

        private static int2 Cell(float2 point) => (int2)math.floor(point / Radius);
        private static bool Prefer(float distance, int index, float best, int incumbent) =>
            distance < best || (distance == best && index < incumbent);
        private static float RouteBudget(uint tick, uint until, float lastStay, float roundTripTolerance) =>
            tick < until && lastStay > 0f && roundTripTolerance > 0f
                ? ((until - tick) / 60f * roundTripTolerance - lastStay) * 0.5f : -1f;
        private static bool UsefulRoute(PathInformation path, Entity venue, float seconds) =>
            path.m_Destination == venue && (path.m_State & PathFlags.Failed) == 0 &&
            math.isfinite(path.m_Duration) && path.m_Duration >= 0f && path.m_Duration <= seconds;
        private static bool OpenFor(LeisureType actual, int requested, int present, int capacity, float hardCap) =>
            (int)actual == requested && capacity > 0 && math.isfinite(hardCap) && (float)present / capacity < hardCap;
        private static bool IsTravelingToVenue(Entity target, Entity venue, Entity location, bool visiting, uint tick, uint until) =>
            target == venue && (location != venue || !visiting) && tick < until;

        private struct LiveVenues
        {
            public EntityQueryMask Eligible;
            [ReadOnly] public ComponentLookup<Building> Buildings;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<LeisureProviderData> Providers;
            [ReadOnly] public ComponentLookup<CurrentOverlayDistrict> Overlays;
            [ReadOnly] public ComponentLookup<LeisureDistrict> Districts;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public BufferLookup<Efficiency> Efficiencies;
            [ReadOnly] public BufferLookup<LocationVisitor> Visitors;
            [ReadOnly] public BufferLookup<RideVisitors> RideVisitors;
            [ReadOnly] public BufferLookup<InstalledUpgrade> Upgrades;
            [ReadOnly] public ComponentLookup<VisitLocationData> Capacities;
            [ReadOnly] public ComponentLookup<AmusementRideData> RideData;

            public bool TryGetPosition(Entity entity, out float2 point)
            {
                point = default;
                if (!Buildings.TryGetComponent(entity, out var building) || building.m_RoadEdge == Entity.Null ||
                    BuildingUtils.CheckOption(building, BuildingOption.Inactive) || !Positions.TryGetComponent(entity, out var transform)) return false;
                point = transform.m_Position.xz;
                return math.all(math.isfinite(point));
            }

            public bool TryRead(Entity entity, out float2 point, out LeisureType type, out int present, out int capacity)
            {
                type = default;
                present = capacity = 0;
                if (!TryGetPosition(entity, out point) || !Eligible.MatchesIgnoreFilter(entity) ||
                    !Prefabs.TryGetComponent(entity, out var reference) || !Providers.TryGetComponent(reference.m_Prefab, out var provider) ||
                    provider.m_Resources != Resource.NoResource ||
                    (Overlays.TryGetComponent(entity, out var overlay) && Districts.HasComponent(overlay.m_District)) ||
                    OverlayDistrictUtils.IsOutsideRequiredDistrict(entity, ref Efficiencies, ref Owners, ref Renters) ||
                    !Visitors.TryGetBuffer(entity, out var visitors) ||
                    !LeisureUtils.TryGetProviderCapacity(entity, reference.m_Prefab, ref Prefabs, ref Upgrades, ref Capacities, ref RideData, out capacity)) return false;
                type = provider.m_LeisureType;
                present = LeisureUtils.CountPresent(entity, visitors, ref RideVisitors);
                return true;
            }
        }

        private sealed class State : IDisposable
        {
            internal EntityQuery Venues, Config, Rules;
            internal NativeList<Attempt> Pending = new(MaxPending, Allocator.Persistent);
            internal NativeReference<int> RetryCount = new(Allocator.Persistent);
            internal JobHandle Writer;

            public void Dispose()
            {
                Writer.Complete();
                Pending.Dispose();
                RetryCount.Dispose();
            }
        }

        private struct Attempt
        {
            internal SetupQueueItem Original;
            internal Entity Origin, Venue;
            internal uint Started, Until;
        }

        [BurstCompile]
        private struct Recover : IJob
        {
            public NativeList<Attempt> Pending;
            public NativeReference<int> RetryCount;
            public NativeQueue<SetupQueueItem> Queue;
            public uint Tick;
            public float LastStay, TimeTolerance, HardCap;
            public LiveVenues VenuesNow;
            public ComponentLookup<PathInformation> Paths;
            [ReadOnly] public ComponentLookup<Leisure> Leisures;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Locations;
            [ReadOnly] public ComponentLookup<Target> Targets;
            [ReadOnly] public ComponentLookup<TravelPurpose> Purposes;
            [ReadOnly] public ComponentLookup<AreaVisitor> AreaVisitors;
            [ReadOnly] public ComponentLookup<CurrentTransport> Transport;
            [ReadOnly] public ComponentLookup<CurrentVisit> Visits;

            public void Execute()
            {
                int retries = 0, remaining = 0;
                for (int i = 0; i < Pending.Length; i++)
                {
                    var attempt = Pending[i];
                    Entity citizen = attempt.Original.m_Owner;
                    if (!Leisures.TryGetComponent(citizen, out var leisure) || leisure.m_LastPossibleFrame != attempt.Until) continue;
                    Locations.TryGetComponent(citizen, out var location);
                    if (leisure.m_TargetAgent != Entity.Null)
                    {
                        // Stock enables CurrentVisit when it has recorded arrival in LocationVisitor.
                        bool visiting = Visits.HasComponent(citizen) && Visits.IsComponentEnabled(citizen);
                        if (IsTravelingToVenue(leisure.m_TargetAgent, attempt.Venue, location.m_CurrentBuilding, visiting, Tick, attempt.Until))
                            Pending[remaining++] = attempt;
                        continue;
                    }
                    if (Targets.HasComponent(citizen) || Purposes.HasComponent(citizen)) continue;
                    bool hasPath = Paths.TryGetComponent(citizen, out var path);
                    if (!hasPath || (path.m_State & PathFlags.Pending) != 0)
                    {
                        if (hasPath || (Tick < attempt.Until && unchecked(Tick - attempt.Started) < 256)) Pending[remaining++] = attempt;
                        continue;
                    }
                    bool canRetry = Tick < attempt.Until && location.m_CurrentBuilding == attempt.Origin && !Transport.HasComponent(citizen) &&
                        (!AreaVisitors.HasComponent(citizen) || !AreaVisitors.IsComponentEnabled(citizen));
                    if (canRetry && UsefulRoute(path, attempt.Venue, RouteBudget(Tick, attempt.Until, LastStay, TimeTolerance)) &&
                        VenuesNow.TryRead(attempt.Venue, out _, out var type, out int present, out int capacity) &&
                        OpenFor(type, attempt.Original.m_Destination.m_Value, present, capacity, HardCap))
                    {
                        Pending[remaining++] = attempt;
                        continue;
                    }
                    if (!canRetry)
                    {
                        // A stale local destination must still reach stock failed-result cleanup.
                        if (path.m_Destination == attempt.Venue) Paths[citizen] = new PathInformation
                        {
                            m_Distance = -1f, m_Duration = -1f, m_TotalCost = -1f,
                            m_TargetAvailability = path.m_TargetAvailability
                        };
                        continue;
                    }
                    // Keep the stock consumer waiting for the untouched citywide request.
                    Paths[citizen] = new PathInformation { m_State = PathFlags.Pending };
                    Queue.Enqueue(attempt.Original);
                    retries++;
                }
                Pending.ResizeUninitialized(remaining);
                RetryCount.Value = retries;
                TrialWork.Add(121, retries);
            }
        }

        private struct Venue
        {
            internal Entity Entity;
            internal float2 Position;
            internal int Slots;
        }

        [BurstCompile]
        private struct Broker : IJob
        {
            public NativeList<Attempt> Pending;
            public NativeQueue<SetupQueueItem> Queue;
            [ReadOnly] public NativeReference<int> RetryCount;
            public uint Tick;
            public float LastStay, TimeTolerance, CapacityShare;
            public LiveVenues VenuesNow;
            [ReadOnly] public NativeList<Entity> Venues;
            [ReadOnly] public ComponentLookup<Leisure> Leisures;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Locations;
            [ReadOnly] public ComponentLookup<HouseholdMember> Members;
            [ReadOnly] public ComponentLookup<Household> Households;
            [ReadOnly] public ComponentLookup<MovingAway> MovingAway;
            [ReadOnly] public ComponentLookup<AreaVisitor> Visitors;
            [ReadOnly] public ComponentLookup<CurrentTransport> Transport;
            [ReadOnly] public BufferLookup<LeisureCandidate> Traced;

            public void Execute()
            {
                int retries = RetryCount.Value;
                int count = Queue.Count;
                TrialWork.Add(113, count - retries);
                if (count == retries || Venues.Length == 0 || Pending.Length == Pending.Capacity) return;

                using var index = new NativeParallelMultiHashMap<int3, int>(Venues.Length, Allocator.Temp);
                using var offers = new NativeList<Venue>(Venues.Length, Allocator.Temp);
                int eligible = 0, local = 0, candidates = 0;
                using var input = Queue.ToArray(Allocator.Temp);
                Queue.Clear();
                for (int i = 0; i < count; i++)
                {
                    var item = input[i];
                    if (i >= retries && Pending.Length < Pending.Capacity && TryGetOrigin(item, out var origin, out var position, out uint until))
                    {
                        if (eligible++ == 0) IndexVenues(index, offers);
                        float speed = math.cmin(item.m_Parameters.m_WalkSpeed);
                        float usableSeconds = RouteBudget(Tick, until, LastStay, TimeTolerance);
                        float budgetSeconds = item.m_Parameters.m_MaxCost / item.m_Parameters.m_Weights.time;
                        float radius = math.min(Radius, speed * math.min(usableSeconds, budgetSeconds) * 0.5f);
                        int offer = radius > 0f ? Choose(item.m_Destination.m_Value, origin, position, radius, index, offers, ref candidates) : -1;
                        if (offer >= 0)
                        {
                            ref var venue = ref offers.ElementAt(offer);
                            venue.Slots--;
                            Pending.AddNoResize(new Attempt { Original = item, Origin = origin, Venue = venue.Entity, Started = Tick, Until = until });
                            item = WalkingRequest(item, venue.Entity);
                            local++;
                        }
                    }
                    Queue.Enqueue(item);
                }
                TrialWork.Add(114, eligible);
                TrialWork.Add(115, local);
                TrialWork.Add(116, candidates);
            }

            private bool TryGetOrigin(SetupQueueItem item, out Entity origin, out float2 point, out uint until)
            {
                origin = Entity.Null;
                point = default;
                until = 0;
                var citizen = item.m_Owner;
                if (!IsOrdinary(item) || Transport.HasComponent(citizen) || Traced.HasBuffer(citizen) ||
                    (Visitors.HasComponent(citizen) && Visitors.IsComponentEnabled(citizen)) ||
                    !Members.TryGetComponent(citizen, out var member) || !Households.TryGetComponent(member.m_Household, out var household) ||
                    household.m_Flags != HouseholdFlags.MovedIn || MovingAway.HasComponent(member.m_Household) ||
                    !Leisures.TryGetComponent(citizen, out var leisure) || leisure.m_TargetAgent != Entity.Null || leisure.m_LastPossibleFrame <= Tick ||
                    !Locations.TryGetComponent(citizen, out var location) || location.m_CurrentBuilding != item.m_Parameters.m_Authorization1 ||
                    !(item.m_Parameters.m_Weights.time > 0f) || !math.all(math.isfinite(item.m_Parameters.m_WalkSpeed))) return false;
                origin = location.m_CurrentBuilding;
                until = leisure.m_LastPossibleFrame;
                return VenuesNow.TryGetPosition(origin, out point);
            }

            private void IndexVenues(NativeParallelMultiHashMap<int3, int> index, NativeList<Venue> offers)
            {
                using var reservationStorage = new NativeParallelHashMap<Entity, int>(math.max(1, Pending.Length), Allocator.Temp);
                var reserved = reservationStorage;
                for (int i = 0; i < Pending.Length; i++)
                {
                    var attempt = Pending[i];
                    if (Tick >= attempt.Until) continue;
                    Entity venue = attempt.Venue;
                    reserved.TryGetValue(venue, out int count);
                    reserved[venue] = count + 1;
                }

                for (int i = 0; i < Venues.Length; i++)
                {
                    Entity venue = Venues[i];
                    if (!VenuesNow.TryRead(venue, out var point, out var type, out int present, out int capacity)) continue;
                    reserved.TryGetValue(venue, out int pending);
                    int slots = (int)math.floor(capacity * CapacityShare) - present - pending;
                    if (slots <= 0) continue;
                    index.Add(new int3(Cell(point), (int)type), offers.Length);
                    offers.AddNoResize(new Venue { Entity = venue, Position = point, Slots = slots });
                }
            }

            private static int Choose(int type, Entity origin, float2 point, float radius,
                NativeParallelMultiHashMap<int3, int> index, NativeList<Venue> offers, ref int candidates)
            {
                int2 first = Cell(point - radius), last = Cell(point + radius);
                float distance = radius * radius;
                int best = -1, incumbent = int.MaxValue;
                for (int x = first.x; x <= last.x; x++)
                for (int y = first.y; y <= last.y; y++)
                {
                    if (!index.TryGetFirstValue(new int3(x, y, type), out int offer, out var iterator)) continue;
                    do
                    {
                        candidates++;
                        var venue = offers[offer];
                        if (venue.Entity == origin || venue.Slots <= 0) continue;
                        float d = math.distancesq(venue.Position, point);
                        if (!Prefer(d, venue.Entity.Index, distance, incumbent)) continue;
                        distance = d;
                        incumbent = venue.Entity.Index;
                        best = offer;
                    } while (index.TryGetNextValue(out offer, ref iterator));
                }
                return best;
            }
        }
    }
}
#endif
