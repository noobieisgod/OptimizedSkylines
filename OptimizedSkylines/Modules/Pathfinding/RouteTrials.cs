#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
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
using Transform = Game.Objects.Transform;
using Outside = Game.Objects.OutsideConnection;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static partial class RouteTrials
    {
        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));

        internal static void Register(Harmony harmony)
        {
            if (!Phase12.Routes || Mod.Conflicts?.HasMapExtOrEconomyEx == true ||
                Mod.Conflicts?.HasTrafficSimulationAdjuster == true ||
                typeof(FindJobSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            if (Phase13.Referral && !HarmonyGuard.PatchMethod(harmony, typeof(PathfindResultSystem), "ProcessResults",
                new[] { typeof(PathfindQueueSystem.ActionList<PathfindAction>), typeof(JobHandle).MakeByRefType(), typeof(JobHandle) },
                transpiler: AccessTools.Method(typeof(RouteTrials), nameof(InsertReferralRetry)))) return;
            HarmonyGuard.PatchMethod(harmony, typeof(FindJobSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(RouteTrials), nameof(InsertBroker)));
        }

        // Retain the original native queue and chain our pass before AddQueueWriter and both barriers.
        private static IEnumerable<CodeInstruction> InsertBroker(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var queues = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(PathfindSetupSystem) &&
                m.Name == "GetQueue" && m.ReturnType == typeof(NativeQueue<SetupQueueItem>)).ToArray();
            var writes = code.Where(i => i.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions) &&
                m.Name == "ScheduleParallel" && m.IsGenericMethod && m.GetGenericArguments()[0].Name == "FindJobJob").ToArray();
            if (queues.Length != 1 || writes.Length != 1 || code.IndexOf(queues[0]) >= code.IndexOf(writes[0])) return code;
            var queue = generator.DeclareLocal(typeof(NativeQueue<SetupQueueItem>));
            code.InsertRange(code.IndexOf(queues[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, queue) });
            if (Phase12.Labor || Phase13.AfterHires)
            {
                // Settle the previous wave's hires before reading the remaining vacancies.
                var exit = code.Single(i => i.opcode == OpCodes.Ret);
                var load = new CodeInstruction(OpCodes.Ldloc, queue).MoveLabelsFrom(exit);
                code.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldloca, queue),
                    new CodeInstruction(OpCodes.Initobj, queue.LocalType) });
                code.InsertRange(code.IndexOf(exit), new[] { load, new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RouteTrials), nameof(AfterHires))) });
                return code;
            }
            code.InsertRange(code.IndexOf(writes[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Ldloc, queue), new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RouteTrials), nameof(Schedule))) });
            return code;
        }

        private static JobHandle Schedule(JobHandle writer, NativeQueue<SetupQueueItem> queue, FindJobSystem system)
        {
            if (!Mod.CpuActive || !Phase12.Routes) return writer;
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            var jobs = builder.WithAll<FreeWorkplaces, WorkProvider, Employee, PrefabRef>()
                .WithNone<Deleted, Destroyed, Temp, Outside>().Build(system);
            var world = system.World;
            var employers = jobs.ToEntityListAsync(world.UpdateAllocator.ToAllocator, out var gathered);
            var pending = world.GetExistingSystemManaged<PathfindResultSystem>().pendingRequestCount;
            var broker = new Broker
            {
                Tick = world.GetExistingSystemManaged<SimulationSystem>().frameIndex,
                PaceVacancies = Phase13.PaceVacancies, FirstWaveOnly = Phase13.Referral,
                ReserveSeats = Phase13.ReserveSeats,
                Limit = pending >= 1024 ? 128 : pending >= 256 ? 192 : 256,
                Applicants = queue, Employers = employers,
                Commands = world.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer(),
                Owners = system.GetComponentLookup<Owner>(true),
                Seekers = system.GetComponentLookup<HasJobSeeker>(true),
                Workers = system.GetComponentLookup<Worker>(true),
                Locations = system.GetComponentLookup<CurrentBuilding>(true),
                Households = system.GetComponentLookup<HouseholdMember>(true),
                Citizens = system.GetBufferLookup<HouseholdCitizen>(true),
                Renters = system.GetComponentLookup<PropertyRenter>(true),
                Vacancies = system.GetComponentLookup<FreeWorkplaces>(true),
                Providers = system.GetComponentLookup<WorkProvider>(true),
                Positions = system.GetComponentLookup<Transform>(true),
                Buildings = system.GetComponentLookup<Building>(true)
            };
            JobHandle input = JobHandle.CombineDependencies(writer, gathered);
            if (Phase12.Labor) return ScheduleExchange(system, broker, input);
            return broker.Schedule(JobHandle.CombineDependencies(input, Dependencies(system)));
        }

        // One stock seeker period is 16 ticks. Preserve the original creation time across retries.
        private static bool Defer(int sent, int limit, uint tick, uint created) =>
            sent >= limit && unchecked(tick - created) < 96;

        // Stock paths can overlap five 16-tick waves. Never make a vacancy estimate a hard hiring limit.
        private static int WaveShare(int free, int limit) => math.clamp((free + 4) / 5, 12, limit);

        private const float Radius = 768f;
        private const float Tolerance = 128f;
        private static int2 Cell(float2 point) => (int2)math.floor(point / Radius);
        private static bool CloseEnough(float squared) => squared <= Tolerance * Tolerance;

        // The grid and the vacancy snapshot share a lifetime. Only seat counts change during a wave.
        private struct Site
        {
            public Entity Employer;
            public float2 Position;
        }

        private static bool OutsideSearch(int2 cell, float2 origin, float distanceSq)
        {
            // Expand by a metre to cover float rounding at the edges of the 768 m grid.
            float2 delta = math.max(0f, math.abs(origin - ((float2)cell + .5f) * Radius) - (Radius * .5f + 1f));
            return math.lengthsq(delta) >= distanceSq;
        }

        private struct Offer
        {
            public Entity Employer, Property;
            public float2 Position;
            public FreeWorkplaces Free;
        }

        [BurstCompile]
        private struct Broker : IJob
        {
            public uint Tick;
            public int Limit;
            public bool PaceVacancies, FirstWaveOnly, ReserveSeats;
            public NativeQueue<SetupQueueItem> Applicants;
            [ReadOnly] public NativeList<Entity> Employers;
            public EntityCommandBuffer Commands;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<HasJobSeeker> Seekers;
            [ReadOnly] public ComponentLookup<Worker> Workers;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Locations;
            [ReadOnly] public ComponentLookup<HouseholdMember> Households;
            [ReadOnly] public BufferLookup<HouseholdCitizen> Citizens;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public ComponentLookup<FreeWorkplaces> Vacancies;
            [ReadOnly] public ComponentLookup<WorkProvider> Providers;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            [ReadOnly] public ComponentLookup<Building> Buildings;

            public void Execute()
            {
                int count = Applicants.Count;
                if (count == 0) return;
                var input = Applicants.ToArray(Allocator.Temp);
                Applicants.Clear();
                Submit(input, count, default, default);
            }

            public void Submit(NativeArray<SetupQueueItem> input, int count,
                NativeParallelMultiHashMap<int2, Site> market, NativeParallelHashMap<Entity, Offer> offers)
            {
                if (count == 0) return;
                NativeParallelHashSet<Entity> reserved = default;
                // With per-seat accounting this set only measures repeated referrals.
                bool trackEmployers = !ReserveSeats;
                int sent = 0, deferred = 0, referrals = 0, warm = 0;
                int3 scans = default;
                int paced = 0, expired = 0, repeats = 0;
                FixedList64Bytes<int> shares = default;
                if (PaceVacancies && offers.IsCreated)
                {
                    shares.Length = 5;
                    foreach (var pair in offers)
                        for (int level = 0; level < 5; level++)
                            shares[level] += pair.Value.Free.GetFree(level);
                    for (int level = 0; level < 5; level++)
                        shares[level] = WaveShare(shares[level], Limit);
                }
                for (int i = 0; i < input.Length; i++)
                {
                    var item = input[i];
                    if (item.m_Owner == Entity.Null) continue;
                    if (LocalSeeker(item, out var household, out var home, out uint created) &&
                        (!FirstWaveOnly || FirstWave(Tick, created)))
                    {
                        int band = item.m_Destination.m_Value / 5 - 1;
                        bool hasBand = (uint)band < (uint)shares.Length;
                        bool overShare = hasBand && shares[band] <= 0;
                        if (!FirstWaveOnly && (Defer(sent, Limit, Tick, created) || (overShare && Defer(sent, 0, Tick, created))))
                        {
                            // Stock just recorded Pending. Undo that marker in the next ECB, so
                            // this seeker stays in the unprocessed query with its original owner.
                            Commands.RemoveComponent<PathInformation>(item.m_Owner);
                            if (overShare && sent < Limit) paced++;
                            deferred++;
                            continue;
                        }
                        if (overShare) expired++;
                        if (hasBand) shares[band]--;
                        // Only a local, admitted request needs a current vacancy index.
                        if (!market.IsCreated) BuildMarket(out market, out offers);
                        if (trackEmployers && !reserved.IsCreated) reserved = new NativeParallelHashSet<Entity>(count, Allocator.Temp);
                        sent++;
                        int level = item.m_Destination.m_Value % 5;
                        Entity choice = Choose(household, home, level, market, offers, reserved, ref warm, ref scans);
                        if (choice != Entity.Null)
                        {
                            // Spend only this wave's snapshot. Stock rechecks live capacity after routing.
                            if (ReserveSeats)
                            {
                                Offer offer = offers[choice];
                                if (!Reserve(ref offer.Free, level))
                                {
                                    Applicants.Enqueue(item);
                                    continue;
                                }
                                offers[choice] = offer;
                            }
                            if (trackEmployers && !reserved.Add(choice)) repeats++;
                            item.m_Destination.m_Type = SetupTargetType.CurrentLocation;
                            item.m_Destination.m_Entity = choice;
                            item.m_Destination.m_Value = 0;
                            item.m_Destination.m_Value2 = 0;
                            referrals++;
                        }
                    }
                    Applicants.Enqueue(item);
                }
                TrialWork.Add(60, count - deferred);
                TrialWork.Add(61, deferred);
                TrialWork.Add(62, referrals);
                TrialWork.Add(63, warm);
                TrialWork.Add(122, paced);
                TrialWork.Add(123, expired);
                if (FirstWaveOnly) TrialWork.Add(136, sent);
                TrialWork.Add(137, repeats);
                TrialWork.Add(147, scans.x);
                TrialWork.Add(148, scans.y);
                TrialWork.Add(149, scans.z);
            }

            public void BuildMarket(out NativeParallelMultiHashMap<int2, Site> market,
                out NativeParallelHashMap<Entity, Offer> offers)
            {
                market = new NativeParallelMultiHashMap<int2, Site>(Employers.Length, Allocator.Temp);
                offers = new NativeParallelHashMap<Entity, Offer>(Employers.Length, Allocator.Temp);
                for (int i = 0; i < Employers.Length; i++)
                {
                    Entity employer = Employers[i];
                    FreeWorkplaces free = Vacancies[employer];
                    if (free.Count == 0 || Providers[employer].m_MaxWorkers <= 0) continue;
                    Entity property = Renters.TryGetComponent(employer, out var renter) ? renter.m_Property : employer;
                    if (!Position(property, out var point)) continue;
                    market.Add(Cell(point), new Site { Employer = employer, Position = point });
                    offers.TryAdd(employer, new Offer { Employer = employer, Property = property, Position = point, Free = free });
                }
            }

            private bool Position(Entity building, out float2 point)
            {
                point = default;
                if (!Buildings.TryGetComponent(building, out var b) || b.m_RoadEdge == Entity.Null ||
                    !Positions.TryGetComponent(building, out var t)) return false;
                point = t.m_Position.xz;
                return math.all(math.isfinite(point));
            }

            public bool LocalSeeker(SetupQueueItem item, out Entity household, out float2 home, out uint created)
            {
                household = Entity.Null;
                home = default;
                created = 0;
                if (item.m_Destination.m_Type != SetupTargetType.JobSeekerTo || item.m_Destination.m_Value < 5 ||
                    item.m_Destination.m_Flags != 0 || item.m_Destination.m_Entity != Entity.Null ||
                    item.m_Parameters.m_PathfindFlags != (PathfindFlags.Simplified | PathfindFlags.IgnorePath) ||
                    !Owners.TryGetComponent(item.m_Owner, out var owner) || Workers.HasComponent(owner.m_Owner) ||
                    !Seekers.TryGetComponent(owner.m_Owner, out var state) || state.m_Seeker != item.m_Owner ||
                    !Households.TryGetComponent(owner.m_Owner, out var member) ||
                    !Renters.TryGetComponent(member.m_Household, out var renter) ||
                    !Locations.TryGetComponent(item.m_Owner, out var location) ||
                    renter.m_Property != location.m_CurrentBuilding || !Position(renter.m_Property, out home)) return false;
                household = member.m_Household;
                created = state.m_LastJobSeekFrameIndex;
                return true;
            }

            private Entity Choose(Entity household, float2 origin, int level,
                NativeParallelMultiHashMap<int2, Site> market, NativeParallelHashMap<Entity, Offer> offers,
                NativeParallelHashSet<Entity> reserved, ref int warm, ref int3 scans)
            {
                // Warm start with a household member's solved commute. Revalidate its
                // endpoint against the current market. The game always solves the new route.
                Entity best = Entity.Null;
                float distance = Radius * Radius;
                if (Citizens.TryGetBuffer(household, out var members))
                {
                    for (int i = 0; i < members.Length; i++)
                    {
                        if (!Workers.TryGetComponent(members[i].m_Citizen, out var worker) ||
                            !(worker.m_LastCommuteTime > 0f) || !offers.TryGetValue(worker.m_Workplace, out var seed) ||
                            seed.Free.GetFree(level) == 0 || (!ReserveSeats && reserved.Contains(seed.Employer))) continue;
                        float d = math.distancesq(seed.Position, origin);
                        if (d > distance) continue;
                        distance = d;
                        best = seed.Employer;
                    }
                    if (best != Entity.Null)
                    {
                        warm++;
                        if (CloseEnough(distance)) return best;
                    }
                }
                float radius = math.sqrt(distance);
                int2 first = Cell(origin - radius), last = Cell(origin + radius);
                for (int x = first.x; x <= last.x; x++)
                for (int y = first.y; y <= last.y; y++)
                {
                    int2 cell = new int2(x, y);
                    if (OutsideSearch(cell, origin, distance))
                    {
                        continue;
                    }
                    if (!market.TryGetFirstValue(cell, out var site, out var it)) continue;
                    do
                    {
                        float d = math.distancesq(origin, site.Position);
                        if (d >= distance) continue;
                        Entity key = site.Employer;
                        if (offers[key].Free.GetFree(level) == 0 || (!ReserveSeats && reserved.Contains(key))) continue;
                        distance = d;
                        best = key;
                        if (CloseEnough(d)) return best;
                    } while (market.TryGetNextValue(out site, ref it));
                }
                return best;
            }
        }
    }
}
#endif
