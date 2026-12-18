#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using Outside = Game.Objects.OutsideConnection;
using StorageCompany = Game.Companies.StorageCompany;
using Transform = Game.Objects.Transform;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static class LocalTrade
    {
        private const float Radius = 256f;
        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));

        internal static void Register(Harmony harmony)
        {
            if (!Phase12.Trade || Mod.Conflicts?.HasMapExtOrEconomyEx == true ||
                Mod.Conflicts?.HasTrafficSimulationAdjuster == true ||
                Harmony.HasAnyPatches("TevBenji.BigCityPerformance") ||
                typeof(ResourceBuyerSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(ResourceBuyerSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(LocalTrade), nameof(InsertBroker)));
        }

        private static IEnumerable<CodeInstruction> InsertBroker(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var queues = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(PathfindSetupSystem) &&
                m.Name == "GetQueue" && m.ReturnType == typeof(NativeQueue<SetupQueueItem>)).ToArray();
            var producers = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions) &&
                m.Name == "ScheduleParallel" && m.IsGenericMethod && m.GetGenericArguments()[0].Name == "HandleBuyersJob").ToArray();
            var settlements = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(IJobExtensions) &&
                m.Name == "Schedule" && m.IsGenericMethod && m.GetGenericArguments()[0].Name == "BuyJob").ToArray();
            if (queues.Length != 1 || producers.Length != 1 || settlements.Length != 1 ||
                code.IndexOf(queues[0]) >= code.IndexOf(producers[0]) || code.IndexOf(producers[0]) >= code.IndexOf(settlements[0])) return code;
            var queue = generator.DeclareLocal(typeof(NativeQueue<SetupQueueItem>));
            code.InsertRange(code.IndexOf(queues[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, queue) });
            // Let stock debit the previous wave before the broker reads inventory and service.
            code.InsertRange(code.IndexOf(settlements[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Ldloc, queue), new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LocalTrade), nameof(Schedule))) });
            return code;
        }

        private static JobHandle Schedule(JobHandle settlement, NativeQueue<SetupQueueItem> queue, ResourceBuyerSystem system)
        {
            if (!Mod.CpuActive || !Phase12.Trade) return settlement;
            TrialWork.Add(90, 1);
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            var sellers = builder.WithAll<ResourceSeller, ServiceAvailable, PropertyRenter, PrefabRef, Resources>()
                .WithNone<Deleted, Destroyed, Temp, Outside, StorageCompany, CargoTransportStation>()
                .WithNone<ShipStop, AirplaneStop, TrainStop>().Build(system);
            var world = system.World;
            var entities = sellers.ToEntityListAsync(world.UpdateAllocator.ToAllocator, out var gather);

            // Playback follows the stock Pending PathInformation and OnlineShopping commands.
            var broker = new Broker
            {
                Requests = queue, Sellers = entities,
                Commands = world.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer(),
                Buyers = system.GetComponentLookup<ResourceBuyer>(true), Members = system.GetComponentLookup<HouseholdMember>(true),
                Households = system.GetComponentLookup<Household>(true), Meetings = system.GetComponentLookup<AttendingMeeting>(true),
                Locations = system.GetComponentLookup<CurrentBuilding>(true), Renters = system.GetComponentLookup<PropertyRenter>(true),
                Buildings = system.GetComponentLookup<Building>(true), Positions = system.GetComponentLookup<Transform>(true),
                Deleted = system.GetComponentLookup<Deleted>(true), Destroyed = system.GetComponentLookup<Destroyed>(true),
                Prefabs = system.GetComponentLookup<PrefabRef>(true), Processes = system.GetComponentLookup<IndustrialProcessData>(true),
                Services = system.GetComponentLookup<ServiceAvailable>(true), Inventories = system.GetBufferLookup<Resources>(true),
                Trucks = system.GetComponentLookup<DeliveryTruck>(true), Guests = system.GetBufferLookup<GuestVehicle>(true),
                Layouts = system.GetBufferLookup<LayoutElement>(true)
            };
            var handle = broker.Schedule(JobHandle.CombineDependencies(settlement, gather, Dependencies(system)));
            world.GetExistingSystemManaged<PathfindSetupSystem>().AddQueueWriter(handle);
            return handle;
        }

        private static bool SingleResource(Resource resource)
        {
            ulong bits = (ulong)resource;
            return bits != 0 && (bits & (bits - 1)) == 0;
        }

        private static bool IsOnlineRetail(SetupQueueItem item)
        {
            var destination = item.m_Destination;
            // The stock producer adds Import for weightless citizen purchases.
            return (item.m_Parameters.m_PathfindFlags & ~PathfindFlags.ParkingReset) == PathfindFlags.SkipPathfind &&
                item.m_Origin.m_Type == SetupTargetType.CurrentLocation && item.m_Origin.m_Entity == Entity.Null &&
                destination.m_Type == SetupTargetType.ResourceSeller && destination.m_Entity == Entity.Null &&
                destination.m_Flags == SetupTargetFlags.Commercial && destination.m_Methods == PathMethod.Pedestrian &&
                destination.m_Value > 0 && SingleResource(destination.m_Resource) &&
                destination.m_Resource > Resource.Money && destination.m_Resource < Resource.Last &&
                destination.m_Resource != Resource.Vehicles;
        }

        private static int2 Cell(float2 point) => (int2)math.floor(point / Radius);

        private static bool Prefer(float distance, int seller, float bestDistance, int incumbent) =>
            distance < bestDistance || (distance == bestDistance && seller < incumbent);

        private struct Offer
        {
            public Entity Seller;
            public float2 Position;
            public int Available;
        }

        [BurstCompile]
        private struct Broker : IJob
        {
            public NativeQueue<SetupQueueItem> Requests;
            public EntityCommandBuffer Commands;
            [ReadOnly] public NativeList<Entity> Sellers;
            [ReadOnly] public ComponentLookup<ResourceBuyer> Buyers;
            [ReadOnly] public ComponentLookup<HouseholdMember> Members;
            [ReadOnly] public ComponentLookup<Household> Households;
            [ReadOnly] public ComponentLookup<AttendingMeeting> Meetings;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Locations;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public ComponentLookup<Building> Buildings;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Destroyed> Destroyed;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<IndustrialProcessData> Processes;
            [ReadOnly] public ComponentLookup<ServiceAvailable> Services;
            [ReadOnly] public BufferLookup<Resources> Inventories;
            [ReadOnly] public ComponentLookup<DeliveryTruck> Trucks;
            [ReadOnly] public BufferLookup<GuestVehicle> Guests;
            [ReadOnly] public BufferLookup<LayoutElement> Layouts;

            public void Execute()
            {
                int count = Requests.Count;
                if (count == 0) return;
                TrialWork.Add(86, count);
                using var requests = Requests.ToArray(Allocator.Temp);
                using var originStorage = new NativeArray<float2>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                var origins = originStorage;
                Resource requested = Resource.NoResource;
                int eligible = 0, cleared = 0, candidates = 0;
                for (int i = 0; i < count; i++)
                {
                    if (TryGetOrigin(requests[i], out float2 origin))
                    {
                        origins[i] = origin;
                        requested |= requests[i].m_Destination.m_Resource;
                        eligible++;
                    }
                    else origins[i] = new float2(float.NaN);
                }
                TrialWork.Add(87, eligible);
                if (eligible == 0) return;

                using var market = new NativeParallelMultiHashMap<int3, int>(Sellers.Length, Allocator.Temp);
                using var offers = new NativeList<Offer>(Sellers.Length, Allocator.Temp);
                BuildMarket(requested, market, offers);
                if (offers.Length == 0) return;
                Requests.Clear();
                for (int i = 0; i < count; i++)
                {
                    var item = requests[i];
                    var origin = origins[i];
                    int chosen = math.isfinite(origin.x) ? Choose(item, origin, market, offers, ref candidates) : -1;
                    if (chosen < 0)
                    {
                        Requests.Enqueue(item);
                        continue;
                    }

                    ref var offer = ref offers.ElementAt(chosen);
                    offer.Available -= item.m_Destination.m_Value;
                    Commands.SetComponent(item.m_Owner, new PathInformation
                    {
                        m_Origin = item.m_Owner,
                        m_Destination = offer.Seller,
                        m_TargetAvailability = PathTargetAvailability.HadTargets
                    });
                    cleared++;
                }
                TrialWork.Add(88, cleared);
                TrialWork.Add(89, candidates);
            }

            private bool TryGetOrigin(SetupQueueItem item, out float2 origin)
            {
                origin = default;
                var shopper = item.m_Owner;
                if (!IsOnlineRetail(item) || Meetings.HasComponent(shopper) ||
                    !Members.TryGetComponent(shopper, out var member) || !Buyers.TryGetComponent(shopper, out var buyer) ||
                    buyer.m_Payer != member.m_Household || buyer.m_ResourceNeeded != item.m_Destination.m_Resource ||
                    buyer.m_AmountNeeded != item.m_Destination.m_Value ||
                    !Households.TryGetComponent(member.m_Household, out var household) || household.m_Flags != HouseholdFlags.MovedIn ||
                    !Inventories.HasBuffer(member.m_Household) || !Renters.TryGetComponent(member.m_Household, out var renter) ||
                    !Locations.TryGetComponent(shopper, out var location) || location.m_CurrentBuilding != renter.m_Property) return false;
                return TryGetPosition(renter.m_Property, out origin);
            }

            private bool TryGetPosition(Entity property, out float2 point)
            {
                point = default;
                if (!Buildings.TryGetComponent(property, out var building) || building.m_RoadEdge == Entity.Null ||
                    BuildingUtils.CheckOption(building, BuildingOption.Inactive) ||
                    Deleted.HasComponent(property) || Destroyed.HasComponent(property) ||
                    !Positions.TryGetComponent(property, out var transform)) return false;
                point = transform.m_Position.xz;
                return math.all(math.isfinite(point));
            }

            private void BuildMarket(Resource requested, NativeParallelMultiHashMap<int3, int> market, NativeList<Offer> offers)
            {
                for (int i = 0; i < Sellers.Length; i++)
                {
                    var seller = Sellers[i];
                    if (!Processes.TryGetComponent(Prefabs[seller].m_Prefab, out var process)) continue;
                    var resource = process.m_Output.m_Resource;
                    // shortcut: multi-output shops use vanilla, share service capacity across outputs if these become common.
                    if ((requested & resource) == Resource.NoResource || !SingleResource(resource) ||
                        (Buildings.TryGetComponent(seller, out var building) && BuildingUtils.CheckOption(building, BuildingOption.Inactive)) ||
                        !TryGetPosition(Renters[seller].m_Property, out var point)) continue;
                    int service = Services[seller].m_ServiceAvailable;
                    if (service <= 0) continue;
                    int stock = EconomyUtils.GetResources(resource, Inventories[seller]);
                    int committed = math.max(0, VehicleUtils.GetAllBuyingResourcesTrucks(seller, resource, ref Trucks, ref Guests, ref Layouts));
                    if (stock <= committed) continue;
                    var cell = Cell(point);
                    market.Add(new int3(cell, EconomyUtils.GetResourceIndex(resource)), offers.Length);
                    offers.Add(new Offer { Seller = seller, Position = point, Available = math.min(stock - committed, service) });
                }
            }

            private static int Choose(SetupQueueItem item, float2 origin, NativeParallelMultiHashMap<int3, int> market,
                NativeList<Offer> offers, ref int candidates)
            {
                int resource = EconomyUtils.GetResourceIndex(item.m_Destination.m_Resource);
                int amount = item.m_Destination.m_Value;
                var first = Cell(origin - Radius);
                var last = Cell(origin + Radius);
                float bestDistance = Radius * Radius;
                int best = -1, incumbent = int.MaxValue;
                for (int x = first.x; x <= last.x; x++)
                for (int y = first.y; y <= last.y; y++)
                {
                    if (!market.TryGetFirstValue(new int3(x, y, resource), out int index, out var iterator)) continue;
                    do
                    {
                        candidates++;
                        var offer = offers[index];
                        if (offer.Seller == item.m_Owner || offer.Available < amount) continue;
                        float distance = math.distancesq(origin, offer.Position);
                        if (!Prefer(distance, offer.Seller.Index, bestDistance, incumbent)) continue;
                        bestDistance = distance;
                        incumbent = offer.Seller.Index;
                        best = index;
                    } while (market.TryGetNextValue(out index, ref iterator));
                }
                return best;
            }
        }
    }
}
#endif
