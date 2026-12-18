#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Provider = Game.Simulation.ServiceCoverageSystem.BuildingData;
using Edge = Game.Simulation.ServiceCoverageSystem.CoverageElement;
using ApplyJob = Game.Simulation.ServiceCoverageSystem.ApplyCoverageJob;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class UltraTrials
    {
        internal static void Apply(Harmony harmony)
        {
            if (!Phase11.Coverage || typeof(ServiceCoverageSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(ServiceCoverageSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(UltraTrials), nameof(ReplaceMerge)));
        }

        private static IEnumerable<CodeInstruction> ReplaceMerge(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var calls = code.Where(i => i.operand is MethodInfo m &&
                m.DeclaringType == typeof(IJobExtensions) && m.Name == "Schedule" &&
                m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(ApplyJob)).ToArray();
            if (calls.Length == 1) calls[0].operand = AccessTools.Method(typeof(UltraTrials), nameof(Schedule));
            return code;
        }

        private static JobHandle Schedule(ApplyJob original, JobHandle dependency)
        {
            if (!Mod.CpuActive || !Phase11.Coverage) return original.Schedule(dependency);
            TrialWork.Add(53, 1);
            return new MergeJob { Providers = original.m_BuildingData, Edges = original.m_Elements }.Schedule(dependency);
        }

        private struct FirstEdge : IComparer<Provider>
        {
            public NativeList<Edge> Edges;
            public int Compare(Provider a, Provider b) =>
                Edges[a.m_ElementIndex].CompareTo(Edges[b.m_ElementIndex]);
        }

        [BurstCompile]
        private struct MergeJob : IJob
        {
            public NativeList<Provider> Providers;
            [ReadOnly] public NativeList<Edge> Edges;

            public unsafe void Execute()
            {
                // Preserve the stock initial order, including equal first-edge priorities.
                for (int i = 0; i < Providers.Length; i++)
                    if (Providers[i].m_ElementCount == 0 || Providers[i].m_Remaining <= 0f)
                        Providers.RemoveAtSwapBack(i--);
                if (Providers.Length == 0) return;
                Providers.Sort(new FirstEdge { Edges = Edges });
                Merge(Providers.Length, (IntPtr)Providers.GetUnsafePtr(), (IntPtr)Edges.GetUnsafeReadOnlyPtr());
            }
        }

        private static unsafe bool Earlier(Provider a, Provider b, Edge* edges)
        {
            int order = edges[a.m_ElementIndex].CompareTo(edges[b.m_ElementIndex]);
            return order < 0 || (order == 0 && a.m_Entity.Index < b.m_Entity.Index);
        }

        private static unsafe void Merge(int count, IntPtr providerData, IntPtr edgeData)
        {
            var heap = (Provider*)providerData;
            var edges = (Edge*)edgeData;
            // The sorted array is already a heap. This scratch list is disposed immediately
            // after this job. Its obsolete entity index holds the tie order, never an ECS write.
            for (int i = 0; i < count; i++) heap[i].m_Entity.Index = i;
            int rank = 0;
            while (count > 0)
            {
                var top = heap[0];
                var edge = edges[top.m_ElementIndex++];
                ref float2 covered = ref ((Game.Net.ServiceCoverage*)edge.m_CoveragePtr)->m_Coverage;
                if (math.any(edge.m_Coverage > covered))
                {
                    float penalty = 0.99f * (1f - top.m_Remaining / top.m_Total);
                    penalty *= penalty;
                    penalty *= penalty;
                    penalty *= penalty;
                    float2 offered = edge.m_Coverage * (1f - penalty);
                    float2 added = math.clamp(offered - covered, 0f, offered * edge.m_DensityFactor);
                    covered += added;
                    float2 fraction = math.saturate(added / edge.m_Coverage);
                    top.m_Remaining -= math.lerp(fraction.x, fraction.y, 0.5f) * edge.m_LengthFactor * edge.m_DensityFactor;
                }
                if (--top.m_ElementCount == 0 || top.m_Remaining <= 0f)
                {
                    if (--count == 0) return;
                    top = heap[count];
                }
                else
                {
                    // Stock reinsertion stops before the first equal key, including repeated ties.
                    top.m_Entity.Index = --rank;
                }

                int hole = 0;
                while (hole < count / 2)
                {
                    int child = hole * 2 + 1;
                    if (child + 1 < count && Earlier(heap[child + 1], heap[child], edges)) child++;
                    if (!Earlier(heap[child], top, edges)) break;
                    heap[hole] = heap[child];
                    hole = child;
                }
                heap[hole] = top;
            }
        }
    }
}
#endif
