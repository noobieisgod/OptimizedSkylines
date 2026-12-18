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
using Game.Simulation;
using HarmonyLib;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class RemoteOffice
    {
        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));

        internal static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = EventTrials.ScheduleSite(code, "GoToWorkJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (job.DeclaringType != typeof(WorkerSystem) ||
                AccessTools.Field(job, "m_CarReserverQueue")?.FieldType != typeof(NativeQueue<Entity>.ParallelWriter) ||
                AccessTools.Field(job, "m_Frame")?.FieldType != typeof(uint) ||
                AccessTools.Field(job, "m_TimeData")?.FieldType != typeof(TimeData))
                throw new InvalidOperationException("Unexpected office departure job layout.");
            var owner = new CodeInstruction(OpCodes.Ldarg_0);
            call.MoveLabelsTo(owner);
            call.MoveBlocksTo(owner);
            code.Insert(code.IndexOf(call), owner);
            call.operand = typeof(Departures<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        // The game's private queue writer identifies genuine departures without a second citywide scan.
        private static class Departures<T> where T : struct, IJobChunk
        {
            private static readonly AccessTools.StructFieldRef<T, NativeQueue<Entity>.ParallelWriter> Writer =
                AccessTools.StructFieldRefAccess<T, NativeQueue<Entity>.ParallelWriter>("m_CarReserverQueue");
            private static readonly AccessTools.StructFieldRef<T, uint> Frame =
                AccessTools.StructFieldRefAccess<T, uint>("m_Frame");
            private static readonly AccessTools.StructFieldRef<T, TimeData> Time =
                AccessTools.StructFieldRefAccess<T, TimeData>("m_TimeData");

            public static JobHandle Schedule(T job, EntityQuery query, JobHandle dependency, WorkerSystem system)
            {
                if (!Mod.CpuActive || !Phase12.Remote) return job.ScheduleParallel(query, dependency);
                TrialWork.Add(95, 1);
                var decide = new Decide
                {
                    Day = TimeSystem.GetDay(Frame(ref job), Time(ref job)),
                    Ordinary = Writer(ref job),
                    Commands = system.World.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer(),
                    Trips = system.GetBufferLookup<TripNeeded>(false),
                    Workers = system.GetComponentLookup<Worker>(true),
                    Members = system.GetComponentLookup<HouseholdMember>(true),
                    Leaving = system.GetComponentLookup<MovingAway>(true),
                    Citizens = system.GetComponentLookup<Citizen>(true),
                    Locations = system.GetComponentLookup<CurrentBuilding>(true),
                    Renters = system.GetComponentLookup<PropertyRenter>(true),
                    Providers = system.GetComponentLookup<WorkProvider>(true),
                    Offices = system.GetComponentLookup<OfficeProperty>(true)
                };
                decide.Requests = new NativeQueue<Entity>(Allocator.TempJob);
                Writer(ref job) = decide.Requests.AsParallelWriter();
                var produced = job.ScheduleParallel(query, JobHandle.CombineDependencies(dependency, Dependencies(system)));
                var scheduled = decide.Requests.Dispose(decide.Schedule(produced));
                if (((Frame(ref job) >> 4) & 15) != 0) return scheduled;

                // Moving households can lose Worker without notifying WorkJob. Repair the same
                // invalid Working state that RequiredComponentSystem strips on load.
                using var builder = new EntityQueryBuilder(Allocator.Temp);
                var former = builder.WithAll<Citizen, CurrentBuilding, TravelPurpose>()
                    .WithNone<Worker, Deleted, Game.Tools.Temp>().Build(system);
                var release = new Release
                {
                    Entities = system.GetEntityTypeHandle(),
                    PurposeType = system.GetComponentTypeHandle<TravelPurpose>(true),
                    Commands = system.World.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer().AsParallelWriter()
                };
                return release.ScheduleParallel(former, scheduled);
            }
        }

        // Alternate cohorts on calendar days. Never reroll on another poll in the same shift.
        internal static bool RemoteDay(int person, int office, int day) =>
            ((math.hash(new uint2((uint)person, (uint)office)) >> 31) ^ ((uint)day & 1u)) == 0;

        internal static bool WorkOnly(int count, TripNeeded trip, Worker worker, CitizenFlags flags) =>
            count == 1 && trip.m_Purpose == Purpose.GoingToWork && trip.m_Priority == 128 &&
            trip.m_TargetAgent == worker.m_Workplace && worker.m_Shift == Workshift.Day &&
            (flags & (CitizenFlags.Tourist | CitizenFlags.Commuter | CitizenFlags.Homeless | CitizenFlags.MovingAwayReachOC)) == 0;

        [BurstCompile]
        private struct Release : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<TravelPurpose> PurposeType;
            public EntityCommandBuffer.ParallelWriter Commands;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var purposes = chunk.GetNativeArray(ref PurposeType);
                var entities = chunk.GetNativeArray(Entities);
                int released = 0;
                for (int i = 0; i < purposes.Length; i++)
                    if (purposes[i].m_Purpose == Purpose.Working)
                    {
                        Commands.RemoveComponent<TravelPurpose>(unfilteredChunkIndex, entities[i]);
                        released++;
                    }
                TrialWork.Add(96, released);
            }
        }

        [BurstCompile]
        private struct Decide : IJob
        {
            public int Day;
            public NativeQueue<Entity> Requests;
            public NativeQueue<Entity>.ParallelWriter Ordinary;
            public EntityCommandBuffer Commands;
            public BufferLookup<TripNeeded> Trips;
            [ReadOnly] public ComponentLookup<Worker> Workers;
            [ReadOnly] public ComponentLookup<HouseholdMember> Members;
            [ReadOnly] public ComponentLookup<MovingAway> Leaving;
            [ReadOnly] public ComponentLookup<Citizen> Citizens;
            [ReadOnly] public ComponentLookup<CurrentBuilding> Locations;
            [ReadOnly] public ComponentLookup<PropertyRenter> Renters;
            [ReadOnly] public ComponentLookup<WorkProvider> Providers;
            [ReadOnly] public ComponentLookup<OfficeProperty> Offices;

            public void Execute()
            {
                int seen = 0, eligible = 0, started = 0;
                while (Requests.TryDequeue(out var person))
                {
                    seen++;
                    if (Workers.TryGetComponent(person, out var worker) &&
                        Trips.TryGetBuffer(person, out var trips) && trips.Length == 1 &&
                        WorkOnly(trips.Length, trips[0], worker, Citizens[person].m_State) &&
                        Members.TryGetComponent(person, out var member) && !Leaving.HasComponent(member.m_Household) &&
                        Renters.TryGetComponent(member.m_Household, out var home) &&
                        home.m_Property != Entity.Null && Locations[person].m_CurrentBuilding == home.m_Property &&
                        Providers.HasComponent(worker.m_Workplace) &&
                        Renters.TryGetComponent(worker.m_Workplace, out var office) &&
                        office.m_Property != home.m_Property && Offices.HasComponent(office.m_Property))
                    {
                        eligible++;
                        if (RemoteDay(person.Index, worker.m_Workplace.Index, Day))
                        {
                            trips.Clear();
                            Commands.AddComponent(person, new TravelPurpose { m_Purpose = Purpose.Working });
                            started++;
                            continue;
                        }
                    }
                    Ordinary.Enqueue(person);
                }
                TrialWork.Add(91, seen);
                TrialWork.Add(92, eligible);
                TrialWork.Add(93, started);
                TrialWork.Add(94, seen - started);
            }
        }
    }
}
#endif
