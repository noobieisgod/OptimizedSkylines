#if CSII_TOOLCHAIN
using System;
using Colossal.Collections;
using Game;
using HarmonyLib;
using Game.Common;
using Game.Companies;
using Game.Net;
using Game.Pathfind;
using WorkplaceData = Game.Prefabs.WorkplaceData;
using PrefabRef = Game.Prefabs.PrefabRef;
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Edge = Game.Net.Edge;
using Curve = Game.Net.Curve;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static partial class RouteTrials
    {
        private static readonly Action<SystemBase, JobHandle> SetDependency =
            AccessTools.MethodDelegate<Action<SystemBase, JobHandle>>(AccessTools.PropertySetter(typeof(SystemBase), "Dependency"));

        private static void AfterHires(NativeQueue<SetupQueueItem> queue, FindJobSystem system)
        {
            if (!queue.IsCreated || !Mod.CpuActive || (!Phase12.Labor && !Phase13.AfterHires)) return;
            TrialWork.Add(Phase12.Labor ? 80 : 139, 1);
            var handle = Schedule(Dependencies(system), queue, system);
            system.World.GetExistingSystemManaged<PathfindSetupSystem>().AddQueueWriter(handle);
            system.World.GetExistingSystemManaged<EndFrameBarrier>().AddJobHandleForProducer(handle);
            SetDependency(system, handle);
        }

        private static JobHandle ScheduleExchange(FindJobSystem system, Broker broker, JobHandle input)
        {
            var exchange = new LaborExchange
            {
                Stock = broker,
                Reverse = Phase12.Reverse,
                Edges = system.GetComponentLookup<Edge>(true),
                Curves = system.GetComponentLookup<Curve>(true),
                Junctions = system.GetBufferLookup<ConnectedEdge>(true),
                Lanes = system.GetBufferLookup<SubLane>(true),
                Sidewalks = system.GetComponentLookup<PedestrianLane>(true),
                Deleted = system.GetComponentLookup<Deleted>(true),
                Temporary = system.GetComponentLookup<Temp>(true),
                Prefabs = system.GetComponentLookup<PrefabRef>(true),
                Workplaces = system.GetComponentLookup<WorkplaceData>(true)
            };
            return exchange.Schedule(JobHandle.CombineDependencies(input, Dependencies(system)));
        }

        // The stock hiring pass refreshes actual capacity from the employees before each hire.
        // Debit a separate snapshot to keep this wave from promising one job to the whole street.
        internal static bool Reserve(ref FreeWorkplaces free, int level)
        {
            if (free.GetFree(level) == 0) return false;
            switch (level)
            {
                case 0: free.m_Uneducated--; break;
                case 1: free.m_PoorlyEducated--; break;
                case 2: free.m_Educated--; break;
                case 3: free.m_WellEducated--; break;
                case 4: free.m_HighlyEducated--; break;
                default: return false;
            }
            return true;
        }

        private const float WalkingLimit = 1500f;
        internal static float WalkSeconds(float metres, float speed, float timeWeight, float budget)
        {
            if (!(metres >= 0 && metres <= WalkingLimit && speed > 0 && math.isfinite(speed) &&
                  timeWeight > 0 && math.isfinite(budget))) return 0;
            float seconds = math.max(1f, metres / speed);
            return seconds * timeWeight <= budget ? seconds : 0;
        }

        private struct Street : ILessThan<Street>
        {
            public Entity Id, Employer;
            public float Distance;
            public bool LessThan(Street other) => Distance < other.Distance ||
                (Distance == other.Distance && (Employer != other.Employer
                    ? CompareEntity(Employer, other.Employer) < 0 : CompareEntity(Id, other.Id) < 0));
        }

        [BurstCompile]
        private partial struct LaborExchange : IJob
        {
            public Broker Stock;
            public bool Reverse;
            [ReadOnly] public ComponentLookup<Edge> Edges;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public BufferLookup<ConnectedEdge> Junctions;
            [ReadOnly] public BufferLookup<SubLane> Lanes;
            [ReadOnly] public ComponentLookup<PedestrianLane> Sidewalks;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Temp> Temporary;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<WorkplaceData> Workplaces;

            public void Execute()
            {
                int count = Stock.Applicants.Count;
                if (count == 0) return;
                var input = Stock.Applicants.ToArray(Allocator.Temp);
                Stock.Applicants.Clear();
                var origins = new NativeParallelMultiHashMap<Entity, int>(count, Allocator.Temp);
                var roots = new NativeList<Entity>(count, Allocator.Temp);
                var homes = new NativeArray<float2>(count, Allocator.Temp);
                int eligible = 0;
                for (int i = 0; i < count; i++)
                {
                    var item = input[i];
                    if (!Stock.LocalSeeker(item, out _, out var position, out _) ||
                        (item.m_Parameters.m_Methods & PathMethod.Pedestrian) == 0) continue;
                    Entity road = Stock.Buildings[Stock.Locations[item.m_Owner].m_CurrentBuilding].m_RoadEdge;
                    if (!origins.ContainsKey(road)) roots.Add(road);
                    origins.Add(road, i);
                    homes[i] = position;
                    eligible++;
                }
                TrialWork.Add(76, count);
                if (eligible == 0)
                {
                    Stock.Submit(input, count, default, default);
                    return;
                }

                Stock.BuildMarket(out var market, out var offers);
                var jobs = new NativeParallelMultiHashMap<Entity, Entity>(offers.Count(), Allocator.Temp);
                foreach (var pair in offers)
                {
                    var offer = pair.Value;
                    if (Deleted.HasComponent(offer.Property) || Temporary.HasComponent(offer.Property) ||
                        !Prefabs.HasComponent(offer.Property) || !Workplaces.HasComponent(Prefabs[offer.Employer].m_Prefab)) continue;
                    jobs.Add(Stock.Buildings[offer.Property].m_RoadEdge, offer.Employer);
                }

                var lengths = new NativeHashMap<Entity, float>(256, Allocator.Temp);
                int matched = Reverse && roots.Length >= ReverseThreshold
                    ? MatchReverse(input, homes, origins, roots.Length, jobs, offers, lengths)
                    : MatchForward(input, homes, origins, roots, jobs, offers, lengths);
                TrialWork.Add(77, eligible);
                TrialWork.Add(78, matched);
                Stock.Submit(input, count - matched, market, offers);
            }

            private int MatchForward(NativeArray<SetupQueueItem> input, NativeArray<float2> homes,
                NativeParallelMultiHashMap<Entity, int> origins, NativeList<Entity> roots,
                NativeParallelMultiHashMap<Entity, Entity> jobs, NativeParallelHashMap<Entity, Offer> offers,
                NativeHashMap<Entity, float> lengths)
            {
                var visited = new NativeHashSet<Entity>(128, Allocator.Temp);
                var heap = new NativeMinHeap<Street>(128, Allocator.Temp);
                int matched = 0, roads = 0;
                foreach (Entity root in roots)
                {
                    if (Length(root, lengths) <= 0f) continue;
                    // One distance-ordered walk serves every home on this road.
                    heap.Clear();
                    visited.Clear();
                    heap.Insert(new Street { Id = root });
                    int left = origins.CountValuesForKey(root);
                    while (left > 0 && heap.Length > 0 && visited.Count < 128)
                    {
                        Street next = heap.Extract();
                        if (!visited.Add(next.Id)) continue;
                        roads++;
                        if (jobs.TryGetFirstValue(next.Id, out var employer, out var it))
                        {
                            do
                            {
                                var offer = offers[employer];
                                if (offer.Free.Count == 0) continue;
                                if (!origins.TryGetFirstValue(root, out int id, out var applicants)) break;
                                do
                                {
                                    if (!Match(input, id, homes[id], next.Distance, ref offer)) continue;
                                    matched++;
                                    left--;
                                    if (offer.Free.Count == 0) break;
                                } while (origins.TryGetNextValue(out id, ref applicants));
                                offers[employer] = offer;
                                if (left == 0) break;
                            } while (jobs.TryGetNextValue(out employer, ref it));
                        }
                        if (left == 0) break;
                        var edge = Edges[next.Id];
                        float end = next.Distance + lengths[next.Id] * 0.5f;
                        Expand(edge.m_Start, end, lengths, visited, heap, next);
                        Expand(edge.m_End, end, lengths, visited, heap, next);
                    }
                }
                heap.Dispose();
                TrialWork.Add(79, roads);
                return matched;
            }

            private bool Match(NativeArray<SetupQueueItem> input, int index, float2 home, float roadDistance, ref Offer offer)
            {
                var item = input[index];
                if (item.m_Owner == Entity.Null) return false;
                if (!TryWalkOffer(item, home, offer.Position, roadDistance, ref offer.Free,
                        out float distance, out float seconds, out float cost)) return false;

                // Stock has queued Pending. Publish only the endpoint and estimate it consumes.
                Stock.Commands.SetComponent(item.m_Owner, new PathInformation
                {
                    m_Origin = item.m_Owner, m_TargetAvailability = PathTargetAvailability.HadTargets,
                    m_Destination = offer.Employer, m_Methods = PathMethod.Pedestrian,
                    m_Distance = distance, m_Duration = seconds, m_TotalCost = cost
                });
                input[index] = default;
                return true;
            }

            private void Expand(Entity node, float distance, NativeHashMap<Entity, float> lengths,
                NativeHashSet<Entity> visited, NativeMinHeap<Street> heap, Street from)
            {
                if (distance >= WalkingLimit || !Junctions.TryGetBuffer(node, out var links)) return;
                if (from.Employer != Entity.Null && links.Length > ReverseHeapLimit - heap.Length) return;
                for (int i = 0; i < links.Length; i++)
                {
                    Entity road = links[i].m_Edge;
                    if (road == from.Id || (from.Employer == Entity.Null && visited.Contains(road))) continue;
                    float length = Length(road, lengths);
                    float cost = distance + length * 0.5f;
                    if (length > 0 && cost <= WalkingLimit)
                        heap.Insert(new Street { Id = road, Employer = from.Employer, Distance = cost });
                }
            }

            // Approximate sidewalk continuity across a shared junction. TripNeeded still solves the real commute.
            private float Length(Entity road, NativeHashMap<Entity, float> cache)
            {
                if (cache.TryGetValue(road, out var result)) return result;
                result = 0;
                if (Edges.HasComponent(road) && !Deleted.HasComponent(road) && !Temporary.HasComponent(road) &&
                    Curves.TryGetComponent(road, out var curve) && curve.m_Length > 0 && curve.m_Length <= WalkingLimit &&
                    Lanes.TryGetBuffer(road, out var lanes))
                {
                    for (int i = 0; i < lanes.Length; i++)
                    {
                        if (!Sidewalks.TryGetComponent(lanes[i].m_SubLane, out var lane) ||
                            lane.m_AccessRestriction != Entity.Null ||
                            (lane.m_Flags & (PedestrianLaneFlags.ForbidTransitTraffic | PedestrianLaneFlags.OnWater)) != 0) continue;
                        result = curve.m_Length;
                        break;
                    }
                }
                cache.Add(road, result);
                return result;
            }
        }
    }
}
#endif
