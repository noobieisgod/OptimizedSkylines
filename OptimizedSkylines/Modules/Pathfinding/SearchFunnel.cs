#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Pathfind;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Worker = Game.Pathfind.PathfindQueueSystem.PathfindWorkerJob;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static class SearchFunnel
    {
        private const int Limit = 32;

        internal static void Register(Harmony harmony, ConflictDetector conflicts)
        {
            if ((Phase10.Search || Phase10.LocalRoutes) && !conflicts.HasMapExtOrEconomyEx && !conflicts.HasTrafficSimulationAdjuster &&
                typeof(Worker).Module.ModuleVersionId == new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d"))
                HarmonyGuard.PatchMethod(harmony, typeof(PathfindQueueSystem), "ScheduleWorkerJobs",
                    transpiler: AccessTools.Method(typeof(SearchFunnel), nameof(Redirect)));
        }

        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(IJobExtensions) &&
                m.Name == "Schedule" && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(Worker));
            call.operand = AccessTools.Method(typeof(SearchFunnel), nameof(Schedule));
            return code;
        }

        private static JobHandle Schedule(Worker job, JobHandle dependency) =>
            Mod.CpuActive && (Phase10.Search || Phase10.LocalRoutes)
                ? new SearchJob { Work = job, Local = Phase10.LocalRoutes, Search = Phase10.Search }.Schedule(dependency)
                : job.Schedule(dependency);

        private static bool LocalEligible(in PathfindActionData action, float passengerSpeed)
        {
            var p = action.m_Parameters;
            const PathMethod transit = PathMethod.PublicTransportDay | PathMethod.PublicTransportNight;
            const PathMethod allowed = PathMethod.Pedestrian | PathMethod.Taxi | transit;
            return action.m_OriginType == SetupTargetType.CurrentLocation &&
                action.m_DestinationType == SetupTargetType.CurrentLocation &&
                action.m_StartTargets.Length > 0 && action.m_StartTargets.Length <= 16 &&
                action.m_EndTargets.Length > 0 && action.m_EndTargets.Length <= 16 &&
                action.m_Result.Length == 0 && action.m_Path.Length == 0 &&
                p.m_PathfindFlags == 0 && p.m_MaxResultCount <= 1 && p.m_ParkingTarget == Entity.Null &&
                (p.m_Methods & PathMethod.Pedestrian) != 0 && (p.m_Methods & transit) != 0 &&
                (p.m_Methods & ~allowed) == 0 && p.m_Weights.time > 0f && math.all(math.isfinite(p.m_Weights.m_Value)) &&
                p.m_MaxCost >= 0f && math.isfinite(p.m_MaxCost) &&
                passengerSpeed > LocalSpeed && math.isfinite(passengerSpeed);
        }

        // Change only the ordering estimate. Keep the game's edge costs and trip priority ceiling.
        private const float LocalSpeed = 100f / 3.6f;
        private static float EstimateSpeed(float passengerSpeed) => math.max(LocalSpeed, passengerSpeed * 0.5f);

        private static bool Eligible(in PathfindActionData action)
        {
            if (action.m_OriginType != SetupTargetType.CurrentLocation || action.m_StartTargets.Length == 0 ||
                action.m_EndTargets.Length < 4 * Limit || action.m_Parameters.m_MaxResultCount > 1 ||
                action.m_Parameters.m_ParkingTarget != Entity.Null || action.m_Result.Length != 0 || action.m_Path.Length != 0)
                return false;
            var flags = action.m_Parameters.m_PathfindFlags;
            return (action.m_DestinationType == SetupTargetType.JobSeekerTo &&
                    flags == (PathfindFlags.Simplified | PathfindFlags.IgnorePath)) ||
                   (action.m_DestinationType == SetupTargetType.ResourceSeller && flags == 0);
        }

        private static bool Position(ref UnsafePathfindData graph, PathTarget target, out float3 position)
        {
            var edges = (target.m_Flags & EdgeFlags.Secondary) != 0 ? graph.m_SecondaryEdges : graph.m_PathEdges;
            position = default;
            if (!edges.TryGetValue(target.m_Entity, out var id)) return false;
            position = MathUtils.Position(graph.GetEdge(id).m_Location.m_Line, target.m_Delta);
            return math.all(math.isfinite(position));
        }

        // Stable ties keep the earlier lane. Only the probe sees this reordered subset.
        private static unsafe int Insert(PathTarget* targets, float* ranks, int count, PathTarget target, float rank)
        {
            if (count == Limit && rank >= ranks[Limit - 1]) return count;
            int i = math.min(count, Limit - 1);
            while (i > 0 && rank < ranks[i - 1])
            {
                ranks[i] = ranks[i - 1];
                targets[i] = targets[i - 1];
                i--;
            }
            targets[i] = target;
            ranks[i] = rank;
            return math.min(count + 1, Limit);
        }

        [BurstCompile]
        private unsafe struct SearchJob : IJob
        {
            public Worker Work;
            public bool Local, Search;

            public void Execute()
            {
                ref int cursor = ref Work.m_ActionIndex.ValueAsRef();
                ref var scratch = ref Work.m_Allocator.Allocator;
                var allocator = scratch.Handle.ToAllocator;
                while (true)
                {
                    int index = Interlocked.Increment(ref cursor) - 1;
                    if (index >= Work.m_Actions.Length) break;
                    var item = Work.m_Actions[index];
                    switch (item.m_Type)
                    {
                        case PathfindQueueSystem.ActionType.Pathfind:
                            ref var path = ref UnsafeUtility.AsRef<PathfindActionData>(item.m_ActionData);
                            bool success = Local && LocalEligible(in path, Work.m_MaxPassengerTransportSpeed)
                                ? LocalProbe(ref path, index, allocator)
                                : Search && Eligible(in path) && Probe(ref path, index, allocator);
                            if (!success) Solve(ref path, index, allocator, Work.m_MaxPassengerTransportSpeed);
                            Interlocked.MemoryBarrier();
                            path.m_State = PathfindActionState.Completed;
                            break;
                        case PathfindQueueSystem.ActionType.Coverage:
                            ref var coverage = ref UnsafeUtility.AsRef<CoverageActionData>(item.m_ActionData);
                            CoverageJobs.CoverageJob.Execute(Work.m_PathfindData, allocator, ref coverage);
                            Interlocked.MemoryBarrier();
                            coverage.m_State = PathfindActionState.Completed;
                            break;
                        case PathfindQueueSystem.ActionType.Availability:
                            ref var availability = ref UnsafeUtility.AsRef<AvailabilityActionData>(item.m_ActionData);
                            AvailabilityJobs.AvailabilityJob.Execute(Work.m_PathfindData, allocator, ref availability);
                            Interlocked.MemoryBarrier();
                            availability.m_State = PathfindActionState.Completed;
                            break;
                    }
                    scratch.Rewind();
                }
                scratch.Rewind(true);
            }

            private void Solve(ref PathfindActionData action, int index, Allocator allocator, float passengerSpeed) =>
                PathfindJobs.PathfindJob.Execute(Work.m_PathfindData, allocator, Work.m_RandomSeed.GetRandom(index),
                    Work.m_PathfindHeuristicData, passengerSpeed, Work.m_MaxCargoTransportSpeed, ref action);

            private bool LocalProbe(ref PathfindActionData action, int index, Allocator allocator)
            {
                var graph = Work.m_PathfindData.GetReadOnlyData();
                if (!Position(ref graph, action.m_StartTargets[0], out var origin)) return false;
                for (int i = 1; i < action.m_StartTargets.Length; i++)
                    if (!Position(ref graph, action.m_StartTargets[i], out var start) ||
                        math.distancesq(origin, start) > 250f * 250f) return false;
                for (int i = 0; i < action.m_EndTargets.Length; i++)
                    if (!Position(ref graph, action.m_EndTargets[i], out var end) ||
                        math.distancesq(origin, end) > 3000f * 3000f) return false;

                TrialWork.Add(39, 1);
                var probe = action;
                Solve(ref probe, index, allocator, EstimateSpeed(Work.m_MaxPassengerTransportSpeed));
                return Accept(ref action, in probe, 40);
            }

            private bool Probe(ref PathfindActionData action, int index, Allocator allocator)
            {
                var graph = Work.m_PathfindData.GetReadOnlyData();
                if (!Position(ref graph, action.m_StartTargets[0], out var origin)) return false;
                // Approximate travel at 50 km/h for ranking only. Vanilla computes the actual route.
                float factor = action.m_Parameters.m_Weights.time * (3.6f / 50f);
                PathTarget* targets = stackalloc PathTarget[Limit];
                float* ranks = stackalloc float[Limit];
                int count = 0;
                for (int i = 0; i < action.m_EndTargets.Length; i++)
                {
                    var target = action.m_EndTargets[i];
                    if (!Position(ref graph, target, out var destination)) return false;
                    float rank = target.m_Cost + factor * math.distance(origin, destination);
                    if (!math.isfinite(rank)) return false;
                    count = Insert(targets, ranks, count, target, rank);
                }
                TrialWork.Add(28, 1);
                var probe = action;
                probe.m_EndTargets = new UnsafeList<PathTarget>(targets, count);
                Solve(ref probe, index, allocator, Work.m_MaxPassengerTransportSpeed);
                return Accept(ref action, in probe, 27);
            }

            private bool Accept(ref PathfindActionData action, in PathfindActionData probe, int hitSlot)
            {
                // The solver can resize either output. Keep the live buffers even on retry.
                action.m_Result = probe.m_Result;
                action.m_Path = probe.m_Path;
                if (action.m_Result.Length == 1 && WithinBudget(action.m_Result[0], action.m_Parameters.m_MaxCost) &&
                    Usable(action.m_Result[0], action.m_Path.Length,
                        action.m_Parameters.m_PathfindFlags))
                {
                    TrialWork.Add(hitSlot, 1);
                    return true;
                }
                action.m_Result.Clear();
                if (action.m_Path.IsCreated) action.m_Path.Clear();
                Work.m_Allocator.Allocator.Rewind();
                return false;
            }

            private static bool WithinBudget(PathfindResult result, float ceiling) =>
                (ceiling == 0f || result.m_TotalCost <= ceiling) &&
                result.m_Distance >= 0f && math.isfinite(result.m_Distance);

            private static bool Usable(PathfindResult result, int pathLength, PathfindFlags flags) =>
                result.m_ErrorCode == ErrorCode.None && result.m_PathLength > 0 &&
                ((flags & PathfindFlags.IgnorePath) != 0 || result.m_PathLength == pathLength) &&
                result.m_Destination != Entity.Null && math.isfinite(result.m_TotalCost) &&
                math.isfinite(result.m_Duration) && result.m_Duration >= 0f;
        }
    }
}
#endif
