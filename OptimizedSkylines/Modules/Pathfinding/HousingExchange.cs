#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.Mathematics;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Zones;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Curve = Game.Net.Curve;
using Edge = Game.Net.Edge;
using EdgeLane = Game.Net.EdgeLane;
using Lane = Game.Net.Lane;
using Outside = Game.Objects.OutsideConnection;
using Park = Game.Buildings.Park;
using PedestrianLane = Game.Net.PedestrianLane;
using ServiceCoverage = Game.Net.ServiceCoverage;
using SpawnLocation = Game.Objects.SpawnLocation;
using SubLane = Game.Net.SubLane;
using Transform = Game.Objects.Transform;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static class HousingExchange
    {
        private const float Radius = 384f;
        private const float FrontageGap = 8f;
        private const int LaneLimit = 48;
        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));
        private static readonly AccessTools.FieldRef<HouseholdFindPropertySystem, EntityQuery> EconomyQuery =
            AccessTools.FieldRefAccess<HouseholdFindPropertySystem, EntityQuery>("m_EconomyParameterQuery");

        internal static void Register(Harmony harmony)
        {
            if (!Phase12.Housing || Mod.Conflicts?.HasMapExtOrEconomyEx == true ||
                Mod.Conflicts?.HasTrafficSimulationAdjuster == true || Harmony.HasAnyPatches("TevBenji.BigCityPerformance") ||
                typeof(HouseholdFindPropertySystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(HouseholdFindPropertySystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(HousingExchange), nameof(InsertBroker)));
        }

        private static IEnumerable<CodeInstruction> InsertBroker(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var queues = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(PathfindSetupSystem) &&
                m.Name == "GetQueue" && m.ReturnType == typeof(NativeQueue<SetupQueueItem>)).ToArray();
            var caches = code.Where(i => i.opcode == OpCodes.Stfld && i.operand is FieldInfo f &&
                f.DeclaringType.Name == "FindPropertyJob" && f.Name == "m_CachedPropertyInfo" &&
                f.FieldType == typeof(NativeParallelHashMap<Entity, HouseholdFindPropertySystem.CachedPropertyInformation>)).ToArray();
            var producers = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(IJobExtensions) &&
                m.Name == "Schedule" && m.IsGenericMethod && m.GetGenericArguments()[0].Name == "FindPropertyJob").ToArray();
            if (queues.Length != 1 || caches.Length != 1 || producers.Length != 1 ||
                code.IndexOf(caches[0]) >= code.IndexOf(queues[0]) || code.IndexOf(queues[0]) >= code.IndexOf(producers[0])) return code;

            var queue = generator.DeclareLocal(typeof(NativeQueue<SetupQueueItem>));
            var vacancies = generator.DeclareLocal(((FieldInfo)caches[0].operand).FieldType);
            var capture = new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(caches[0]);
            code.InsertRange(code.IndexOf(caches[0]), new[] { capture, new CodeInstruction(OpCodes.Stloc, vacancies) });
            code.InsertRange(code.IndexOf(queues[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, queue) });
            code.InsertRange(code.IndexOf(producers[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Ldloc, queue), new CodeInstruction(OpCodes.Ldloc, vacancies),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(HousingExchange), nameof(Schedule))) });
            return code;
        }

        private static JobHandle Schedule(JobHandle writer, NativeQueue<SetupQueueItem> queue,
            NativeParallelHashMap<Entity, HouseholdFindPropertySystem.CachedPropertyInformation> vacancies,
            HouseholdFindPropertySystem system)
        {
            if (!Mod.CpuActive || !Phase12.Housing) return writer;
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            var listings = builder.WithAll<PropertyOnMarket, ResidentialProperty, Building, PrefabRef, Transform, Renter>()
                .WithNone<Abandoned, Park, Deleted, Destroyed, Temp, Condemned, Outside>().Build(system);
            var world = system.World;
            var entities = listings.ToEntityListAsync(world.UpdateAllocator.ToAllocator, out var gather);
            var broker = new Broker
            {
                Requests = queue, Listings = entities, Vacancies = vacancies,
                Commands = world.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer(),
                Seekers = system.GetComponentLookup<PropertySeeker>(true), Households = system.GetComponentLookup<Household>(true),
                HouseholdCitizens = system.GetBufferLookup<HouseholdCitizen>(true), Renters = system.GetBufferLookup<Renter>(true),
                PropertyRenters = system.GetComponentLookup<PropertyRenter>(true), Homeless = system.GetComponentLookup<HomelessHousehold>(true),
                Companies = system.GetComponentLookup<CompanyData>(true), Citizens = system.GetComponentLookup<Citizen>(true),
                Workers = system.GetComponentLookup<Worker>(true), Students = system.GetComponentLookup<Game.Citizens.Student>(true),
                Health = system.GetComponentLookup<HealthProblem>(true), ListingsData = system.GetComponentLookup<PropertyOnMarket>(true),
                Prefabs = system.GetComponentLookup<PrefabRef>(true), Spawnables = system.GetComponentLookup<SpawnableBuildingData>(true),
                BuildingPrefabs = system.GetComponentLookup<BuildingData>(true), Sizes = system.GetComponentLookup<BuildingPropertyData>(true),
                Zones = system.GetComponentLookup<ZoneData>(true), ZoneProperties = system.GetComponentLookup<ZonePropertiesData>(true),
                Buildings = system.GetComponentLookup<Building>(true), Positions = system.GetComponentLookup<Transform>(true),
                Edges = system.GetComponentLookup<Edge>(true), Curves = system.GetComponentLookup<Curve>(true),
                Connections = system.GetBufferLookup<ConnectedEdge>(true), Lanes = system.GetBufferLookup<SubLane>(true),
                Sidewalks = system.GetComponentLookup<PedestrianLane>(true), Coverage = system.GetBufferLookup<ServiceCoverage>(true),
                Topology = system.GetComponentLookup<Lane>(true), EdgeLanes = system.GetComponentLookup<EdgeLane>(true),
                Owners = system.GetComponentLookup<Owner>(true), Attachments = system.GetComponentLookup<LaneConnection>(true),
                Frontages = system.GetBufferLookup<ConnectedBuilding>(true), Entrances = system.GetBufferLookup<SpawnLocationElement>(true),
                SpawnPoints = system.GetComponentLookup<SpawnLocation>(true), SpawnPrefabs = system.GetComponentLookup<SpawnLocationData>(true),
                LaneUpdates = system.GetComponentLookup<PathfindUpdated>(true),
                Deleted = system.GetComponentLookup<Deleted>(true), Destroyed = system.GetComponentLookup<Destroyed>(true),
                Temporary = system.GetComponentLookup<Temp>(true), Outsides = system.GetComponentLookup<Outside>(true),
                Economy = EconomyQuery(system).GetSingleton<EconomyParameterData>(),
                TaxRates = world.GetExistingSystemManaged<TaxSystem>().GetTaxRates(),
                Tick = world.GetExistingSystemManaged<SimulationSystem>().frameIndex
            };
            // Stock registrations cover this job's ECB, native queue, vacancy map and tax reads.
            return broker.Schedule(JobHandle.CombineDependencies(writer, gather, Dependencies(system)));
        }

        private static bool IsSearch(SetupQueueItem item, out bool homeFirst)
        {
            var flags = item.m_Parameters.m_PathfindFlags;
            const PathfindFlags common = PathfindFlags.Simplified | PathfindFlags.IgnorePath;
            homeFirst = flags == (common | PathfindFlags.MultipleOrigins);
            if (!homeFirst && flags != (common | PathfindFlags.MultipleDestinations)) return false;
            var home = homeFirst ? item.m_Origin : item.m_Destination;
            var anchor = homeFirst ? item.m_Destination : item.m_Origin;
            return item.m_Owner != Entity.Null && home.m_Type == SetupTargetType.FindHome && home.m_Entity == item.m_Owner &&
                anchor.m_Type == SetupTargetType.CurrentLocation && anchor.m_Entity != Entity.Null &&
                home.m_Flags == 0 && anchor.m_Flags == 0 && (home.m_Methods & anchor.m_Methods & PathMethod.Pedestrian) != 0 &&
                (item.m_Parameters.m_Methods & PathMethod.Pedestrian) != 0 && item.m_Parameters.m_MaxResultCount == 10;
        }

        private static bool Affordable(int rent, int income, bool support, float share) =>
            rent >= 0 && (support || (rent < income && rent <= income * share));

        private static float WalkCost(float distance, float speed, float weight, float limit)
        {
            if (!(distance >= 0f && distance <= Radius && speed > 0f && math.isfinite(speed) && weight > 0f)) return 0f;
            float cost = math.max(1f, distance / speed) * weight;
            return math.isfinite(cost) && (limit == 0f || cost <= limit) ? cost : 0f;
        }

        private static PathInformation Result(bool homeFirst, Entity home, Entity anchor, float distance, float speed, float cost) =>
            new PathInformation
            {
                m_Origin = homeFirst ? home : anchor, m_Destination = homeFirst ? anchor : home,
                m_Methods = PathMethod.Pedestrian, m_TargetAvailability = PathTargetAvailability.HadTargets,
                m_Distance = distance, m_Duration = math.max(1f, distance / speed), m_TotalCost = cost
            };

        private struct Stop
        {
            public Entity Road, Sidewalk;
            public WalkLane Walk;
            public float Delta, Access;
        }

        private struct WalkLane
        {
            public PathNode Start, End;
            public float Length;
        }

        private static float DistanceToNode(WalkLane lane, float delta, PathNode node) =>
            math.min(lane.Start.Equals(node) ? lane.Length * delta : float.PositiveInfinity,
                lane.End.Equals(node) ? lane.Length * (1f - delta) : float.PositiveInfinity);

        private static float ViaConnector(WalkLane origin, float start, WalkLane destination, float end, WalkLane connector) =>
            connector.Length + math.min(
                DistanceToNode(origin, start, connector.Start) + DistanceToNode(destination, end, connector.End),
                DistanceToNode(origin, start, connector.End) + DistanceToNode(destination, end, connector.Start));

        private struct Offer
        {
            public Entity Property;
            public Stop Stop;
            public int Free, Rent;
            public float Share;
        }

        [BurstCompile]
        private struct Broker : IJob
        {
            public NativeQueue<SetupQueueItem> Requests;
            public EntityCommandBuffer Commands;
            public EconomyParameterData Economy;
            public uint Tick;
            [ReadOnly] public NativeList<Entity> Listings;
            [ReadOnly] public NativeParallelHashMap<Entity, HouseholdFindPropertySystem.CachedPropertyInformation> Vacancies;
            [ReadOnly] public NativeArray<int> TaxRates;
            [ReadOnly] public ComponentLookup<PropertySeeker> Seekers;
            [ReadOnly] public ComponentLookup<Household> Households;
            [ReadOnly] public BufferLookup<HouseholdCitizen> HouseholdCitizens;
            [ReadOnly] public BufferLookup<Renter> Renters;
            [ReadOnly] public ComponentLookup<PropertyRenter> PropertyRenters;
            [ReadOnly] public ComponentLookup<HomelessHousehold> Homeless;
            [ReadOnly] public ComponentLookup<CompanyData> Companies;
            [ReadOnly] public ComponentLookup<Citizen> Citizens;
            [ReadOnly] public ComponentLookup<Worker> Workers;
            [ReadOnly] public ComponentLookup<Game.Citizens.Student> Students;
            [ReadOnly] public ComponentLookup<HealthProblem> Health;
            [ReadOnly] public ComponentLookup<PropertyOnMarket> ListingsData;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<SpawnableBuildingData> Spawnables;
            [ReadOnly] public ComponentLookup<BuildingData> BuildingPrefabs;
            [ReadOnly] public ComponentLookup<BuildingPropertyData> Sizes;
            [ReadOnly] public ComponentLookup<ZoneData> Zones;
            [ReadOnly] public ComponentLookup<ZonePropertiesData> ZoneProperties;
            [ReadOnly] public ComponentLookup<Building> Buildings;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            [ReadOnly] public ComponentLookup<Edge> Edges;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public BufferLookup<ConnectedEdge> Connections;
            [ReadOnly] public BufferLookup<SubLane> Lanes;
            [ReadOnly] public ComponentLookup<PedestrianLane> Sidewalks;
            [ReadOnly] public BufferLookup<ServiceCoverage> Coverage;
            [ReadOnly] public ComponentLookup<Lane> Topology;
            [ReadOnly] public ComponentLookup<EdgeLane> EdgeLanes;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<LaneConnection> Attachments;
            [ReadOnly] public BufferLookup<ConnectedBuilding> Frontages;
            [ReadOnly] public BufferLookup<SpawnLocationElement> Entrances;
            [ReadOnly] public ComponentLookup<SpawnLocation> SpawnPoints;
            [ReadOnly] public ComponentLookup<SpawnLocationData> SpawnPrefabs;
            [ReadOnly] public ComponentLookup<PathfindUpdated> LaneUpdates;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Destroyed> Destroyed;
            [ReadOnly] public ComponentLookup<Temp> Temporary;
            [ReadOnly] public ComponentLookup<Outside> Outsides;

            public void Execute()
            {
                int count = Requests.Count;
                if (count == 0) return;
                TrialWork.Add(109, count);
                if (Listings.Length == 0) return;
                NativeParallelMultiHashMap<Entity, int> market = default;
                NativeList<Offer> offers = default;
                int eligible = 0, cleared = 0, examined = 0;
                // Snapshot before writing back. A parallel producer can leave a partial non-tail block.
                using var input = Requests.ToArray(Allocator.Temp);
                Requests.Clear();
                for (int i = 0; i < count; i++)
                {
                    var item = input[i];
                    if (TryApplicant(item, out bool homeFirst, out Entity anchor, out var origin, out int income, out bool support))
                    {
                        eligible++;
                        if (!market.IsCreated) BuildMarket(out market, out offers);
                        if (TryMatch(item, homeFirst, anchor, origin, income, support, market, offers, ref examined))
                        {
                            cleared++;
                            continue;
                        }
                    }
                    Requests.Enqueue(item);
                }
                TrialWork.Add(110, eligible);
                TrialWork.Add(111, cleared);
                TrialWork.Add(112, examined);
            }

            private bool TryApplicant(SetupQueueItem item, out bool homeFirst, out Entity anchor, out Stop origin,
                out int income, out bool support)
            {
                anchor = default;
                origin = default;
                income = 0;
                support = false;
                var owner = item.m_Owner;
                if (!IsSearch(item, out homeFirst) || !Seekers.TryGetComponent(owner, out var seeker) ||
                    seeker.m_LastPropertySeekFrame != Tick || !Households.TryGetComponent(owner, out var household) ||
                    (household.m_Flags & (HouseholdFlags.Tourist | HouseholdFlags.Commuter)) != 0 ||
                    !HouseholdCitizens.TryGetBuffer(owner, out var members) || members.Length == 0) return false;

                var home = homeFirst ? item.m_Origin : item.m_Destination;
                anchor = (homeFirst ? item.m_Destination : item.m_Origin).m_Entity;
                if (seeker.m_TargetProperty != (homeFirst ? anchor : Entity.Null) || seeker.m_BestProperty != home.m_Entity2 ||
                    Outsides.HasComponent(anchor) || Deleted.HasComponent(anchor) || Destroyed.HasComponent(anchor)) return false;
                var building = PropertyRenters.TryGetComponent(anchor, out var location) ? location.m_Property : anchor;
                if (!TryStop(building, out origin)) return false;

                income = EconomyUtils.GetHouseholdIncome(members, ref Workers, ref Citizens, ref Health, ref Economy, TaxRates);
                support = CitizenUtils.IsHouseholdNeedSupport(members, ref Citizens, ref Students);
                // If the stock score comparison keeps the old lease, its rent must still be affordable.
                return Homeless.HasComponent(owner) || !PropertyRenters.TryGetComponent(owner, out var renter) ||
                    support || income >= renter.m_Rent;
            }

            private bool TryStop(Entity property, out Stop stop)
            {
                stop = default;
                if (!Live(property) || Outsides.HasComponent(property) || !Buildings.TryGetComponent(property, out var building) ||
                    BuildingUtils.CheckOption(building, BuildingOption.Inactive) || !Prefabs.TryGetComponent(property, out var prefab) ||
                    !BuildingPrefabs.TryGetComponent(prefab.m_Prefab, out var data)) return false;
                Entity road = building.m_RoadEdge;
                if (!Live(road) || !Edges.HasComponent(road) || !Lanes.TryGetBuffer(road, out var lanes) ||
                    lanes.Length > LaneLimit || !Entrances.TryGetBuffer(property, out var entrances)) return false;

                bool hasPedestrianEntrance = false;
                for (int i = 0; i < entrances.Length; i++)
                {
                    var marker = entrances[i].m_SpawnLocation;
                    if (entrances[i].m_Type != SpawnLocationType.SpawnLocation || !Prefabs.TryGetComponent(marker, out var markerPrefab) ||
                        !SpawnPrefabs.TryGetComponent(markerPrefab.m_Prefab, out var access) ||
                        access.m_ConnectionType != RouteConnectionType.Pedestrian || access.m_ActivityMask.m_Mask != 0) continue;
                    hasPedestrianEntrance = true;
                    if (!Live(marker) || access.m_RequireAuthorization || !SpawnPoints.TryGetComponent(marker, out var spawn) ||
                        spawn.m_AccessRestriction != Entity.Null || !Positions.TryGetComponent(marker, out var markerPosition) ||
                        !TryRoadStop(road, spawn.m_ConnectedLane1, spawn.m_CurvePosition1, 0f, out stop)) continue;
                    stop.Access = math.distance(markerPosition.m_Position,
                        MathUtils.Position(Curves[stop.Sidewalk].m_Bezier, stop.Delta));
                    if (stop.Access <= Radius) return true;
                }

                if (Lanes.TryGetBuffer(property, out var paths))
                {
                    for (int i = 0; i < paths.Length; i++)
                    {
                        if ((paths[i].m_PathMethods & PathMethod.Pedestrian) == 0) continue;
                        hasPedestrianEntrance = true;
                        var lane = paths[i].m_SubLane;
                        if (!TryWalkLane(lane, out var walk) || !Attachments.TryGetComponent(lane, out var attached)) continue;
                        if (TryRoadStop(road, attached.m_StartLane, attached.m_StartPosition, walk.Length, out stop) ||
                            TryRoadStop(road, attached.m_EndLane, attached.m_EndPosition, walk.Length, out stop)) return true;
                    }
                }

                // Stock uses the implicit lot frontage even when the building has restricted internal lanes.
                const Game.Prefabs.BuildingFlags front = Game.Prefabs.BuildingFlags.RequireRoad;
                if (hasPedestrianEntrance || (data.m_Flags & (front | Game.Prefabs.BuildingFlags.NoRoadConnection)) != front ||
                    (Owners.TryGetComponent(road, out var roadOwner) && roadOwner.m_Owner == property) ||
                    !Positions.TryGetComponent(property, out var position) ||
                    !Frontages.TryGetBuffer(road, out var connected) || !connected.AsNativeArray().Contains(new ConnectedBuilding(property))) return false;

                var point = BuildingUtils.CalculateFrontPosition(position, data.m_LotSize.y);
                float nearest = float.PositiveInfinity, delta = 0f;
                Entity choice = Entity.Null;
                for (int i = 0; i < lanes.Length; i++)
                {
                    var lane = lanes[i].m_SubLane;
                    if ((lanes[i].m_PathMethods & PathMethod.Pedestrian) == 0 || !Curves.TryGetComponent(lane, out var curve)) continue;
                    float distance = MathUtils.Distance(curve.m_Bezier, point, out float t);
                    if (!(distance < nearest)) continue;
                    choice = lane;
                    nearest = distance;
                    delta = t;
                }
                return nearest <= FrontageGap && TryRoadStop(road, choice, delta, nearest, out stop);
            }

            private bool Live(Entity entity) => entity != Entity.Null && !Deleted.HasComponent(entity) &&
                !Destroyed.HasComponent(entity) && !Temporary.HasComponent(entity);

            private bool TryRoadStop(Entity road, Entity lane, float delta, float access, out Stop stop)
            {
                stop = default;
                if (!(delta >= 0f && delta <= 1f) || !EdgeLanes.HasComponent(lane) ||
                    Attachments.HasComponent(lane) ||
                    !Owners.TryGetComponent(lane, out var owner) || owner.m_Owner != road || !TryWalkLane(lane, out var walk)) return false;
                if ((Sidewalks[lane].m_Flags & PedestrianLaneFlags.AllowMiddle) == 0) return false;
                stop = new Stop { Road = road, Sidewalk = lane, Walk = walk, Delta = delta, Access = access };
                return true;
            }

            private bool TryWalkLane(Entity lane, out WalkLane walk)
            {
                walk = default;
                if (!Live(lane) || LaneUpdates.HasComponent(lane) || !Sidewalks.TryGetComponent(lane, out var pedestrian) ||
                    pedestrian.m_AccessRestriction != Entity.Null || (pedestrian.m_Flags & (PedestrianLaneFlags.Unsafe |
                    PedestrianLaneFlags.ForbidTransitTraffic | PedestrianLaneFlags.OnWater)) != 0 ||
                    !Topology.TryGetComponent(lane, out var path) || path.m_StartNode.IsSecondary() || path.m_EndNode.IsSecondary() ||
                    path.m_StartNode.GetOwnerIndex() == 0 || path.m_EndNode.GetOwnerIndex() == 0 ||
                    !Curves.TryGetComponent(lane, out var curve) || !(curve.m_Length > 0f && curve.m_Length <= Radius)) return false;
                walk = new WalkLane { Start = path.m_StartNode, End = path.m_EndNode, Length = curve.m_Length };
                return true;
            }

            private void BuildMarket(out NativeParallelMultiHashMap<Entity, int> market, out NativeList<Offer> offers)
            {
                market = new NativeParallelMultiHashMap<Entity, int>(Listings.Length, Allocator.Temp);
                offers = new NativeList<Offer>(Listings.Length, Allocator.Temp);
                for (int i = 0; i < Listings.Length; i++)
                {
                    var property = Listings[i];
                    var prefab = Prefabs[property].m_Prefab;
                    int rent = ListingsData[property].m_AskingRent;
                    if (rent < 0 || !Sizes.TryGetComponent(prefab, out var sizes) || !BuildingPrefabs.HasComponent(prefab) ||
                        !Spawnables.TryGetComponent(prefab, out var spawn) || !Zones.TryGetComponent(spawn.m_ZonePrefab, out var zone) ||
                        zone.m_AreaType != AreaType.Residential || !ZoneProperties.TryGetComponent(spawn.m_ZonePrefab, out var zoneProperties)) continue;
                    var renters = Renters[property];
                    int free = sizes.CountProperties(AreaType.Residential);
                    int mixedFree = sizes.CountProperties() - renters.Length;
                    if (free <= 0 || mixedFree <= 0) continue;
                    for (int j = 0; j < renters.Length; j++)
                        if (!Companies.HasComponent(renters[j].m_Renter)) free--;
                    free = math.min(free, mixedFree);
                    // The producer decrements cached vacancy for the leases it just approved.
                    if (Vacancies.TryGetValue(property, out var stock)) free = math.min(free, stock.free);
                    if (free <= 0 || !TryStop(property, out var stop) || !Coverage.HasBuffer(stop.Road)) continue;
                    var density = PropertyUtils.GetZoneDensity(zone, zoneProperties);
                    float share = density == ZoneDensity.Low ? 0.5f : density == ZoneDensity.Medium ? 0.7f : 1f;
                    market.Add(stop.Road, offers.Length);
                    offers.Add(new Offer { Property = property, Stop = stop, Free = free, Rent = rent, Share = share });
                }
            }

            private FixedList512Bytes<WalkLane> JunctionConnectors(Entity junction)
            {
                FixedList512Bytes<WalkLane> connectors = default;
                if (!Live(junction) || !Lanes.TryGetBuffer(junction, out var lanes) || lanes.Length > LaneLimit) return connectors;
                for (int i = 0; i < lanes.Length && connectors.Length < connectors.Capacity; i++)
                {
                    var lane = lanes[i];
                    if ((lane.m_PathMethods & PathMethod.Pedestrian) != 0 && !Attachments.HasComponent(lane.m_SubLane) &&
                        TryWalkLane(lane.m_SubLane, out var connector)) connectors.Add(connector);
                }
                return connectors;
            }

            private static float Distance(Stop origin, Stop destination, in FixedList512Bytes<WalkLane> first,
                in FixedList512Bytes<WalkLane> second)
            {
                if (origin.Sidewalk == destination.Sidewalk)
                    return origin.Access + destination.Access + origin.Walk.Length * math.abs(origin.Delta - destination.Delta);

                float best = math.min(
                    origin.Walk.Length * origin.Delta + DistanceToNode(destination.Walk, destination.Delta, origin.Walk.Start),
                    origin.Walk.Length * (1f - origin.Delta) + DistanceToNode(destination.Walk, destination.Delta, origin.Walk.End));
                for (int i = 0; i < first.Length; i++)
                    best = math.min(best, ViaConnector(origin.Walk, origin.Delta, destination.Walk, destination.Delta, first[i]));
                for (int i = 0; i < second.Length; i++)
                    best = math.min(best, ViaConnector(origin.Walk, origin.Delta, destination.Walk, destination.Delta, second[i]));
                return origin.Access + destination.Access + best;
            }

            private bool TryMatch(SetupQueueItem item, bool homeFirst, Entity anchor, Stop origin, int income, bool support,
                NativeParallelMultiHashMap<Entity, int> market, NativeList<Offer> offers, ref int examined)
            {
                var oldHome = (homeFirst ? item.m_Origin : item.m_Destination).m_Entity2;
                var parameters = item.m_Parameters;
                var start = Edges[origin.Road];
                var first = JunctionConnectors(start.m_Start);
                var second = JunctionConnectors(start.m_End);
                int best = -1, visits = 0;
                float nearest = Radius, lowestCost = 0f;
                // shortcut: one explicit junction connector, use stock routing for more complex paths.
                void Scan(Entity road, in FixedList512Bytes<WalkLane> connectors, in FixedList512Bytes<WalkLane> also)
                {
                    if (!market.TryGetFirstValue(road, out int index, out var it)) return;
                    do
                    {
                        visits++;
                        var offer = offers[index];
                        if (offer.Free <= 0 || offer.Property == oldHome || !Affordable(offer.Rent, income, support, offer.Share)) continue;
                        float distance = Distance(origin, offer.Stop, connectors, also);
                        if (distance > nearest || (distance == nearest && best >= 0 && offer.Property.Index >= offers[best].Property.Index)) continue;
                        float cost = WalkCost(distance, parameters.m_WalkSpeed.x, parameters.m_Weights.time, parameters.m_MaxCost);
                        if (cost <= 0f) continue;
                        nearest = distance;
                        lowestCost = cost;
                        best = index;
                    } while (market.TryGetNextValue(out index, ref it));
                }

                Scan(origin.Road, first, second);
                for (int end = 0; end < 2; end++)
                {
                    Entity node = end == 0 ? start.m_Start : start.m_End;
                    if (!Connections.TryGetBuffer(node, out var connections)) continue;
                    for (int i = 0; i < connections.Length; i++)
                    {
                        var road = connections[i].m_Edge;
                        if (road != origin.Road && Edges.TryGetComponent(road, out var edge) &&
                            (edge.m_Start == node || edge.m_End == node))
                            Scan(road, end == 0 ? first : second, default);
                    }
                }
                examined += visits;
                if (best < 0) return false;

                ref var chosen = ref offers.ElementAt(best);
                chosen.Free--;
                var result = Result(homeFirst, chosen.Property, anchor, nearest, parameters.m_WalkSpeed.x, lowestCost);
                Commands.SetComponent(item.m_Owner, result);
                Commands.SetBuffer<PathInformations>(item.m_Owner).Add(new PathInformations
                {
                    m_Origin = result.m_Origin, m_Destination = result.m_Destination, m_Methods = result.m_Methods,
                    m_Distance = result.m_Distance, m_Duration = result.m_Duration, m_TotalCost = result.m_TotalCost
                });
                return true;
            }
        }
    }
}
#endif
