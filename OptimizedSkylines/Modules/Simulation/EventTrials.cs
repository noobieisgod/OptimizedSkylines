using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class EventTrials
    {
        private static ulong s_World;
        private static readonly int[] s_Shift = new int[16];

        internal static void Register(Harmony harmony)
        {
            if (typeof(WorkerSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            MethodInfo departures = null;
#if CSII_TOOLCHAIN
            if (Phase12.Remote && Mod.Conflicts?.HasTrafficSimulationAdjuster != true)
                departures = AccessTools.Method(typeof(RemoteOffice), nameof(RemoteOffice.Replace));
#endif
            if (!Phase12.Events && departures == null) return;
            HarmonyGuard.PatchMethod(harmony, typeof(WorkerSystem), "OnUpdate", Type.EmptyTypes,
                prefix: Phase12.Events ? AccessTools.Method(typeof(EventTrials), nameof(Worker)) : null,
                transpiler: departures);
            if (!Phase12.Events) return;
            HarmonyGuard.PatchMethod(harmony, typeof(CitizenBehaviorSystem), "OnUpdate", Type.EmptyTypes,
                transpiler: AccessTools.Method(typeof(EventTrials), nameof(Citizens)));
#if CSII_TOOLCHAIN
            HarmonyGuard.PatchMethod(harmony, typeof(BirthSystem), "OnUpdate", Type.EmptyTypes,
                transpiler: AccessTools.Method(typeof(BirthBatch), nameof(BirthBatch.Replace)));
#endif
        }

        // WorkerSystem.GetTimeToWork rounds each shift end to a whole hour.
        // IsTimeToWork includes that endpoint. Wake each bucket on its first pass after it.
        internal static int Shift(float time) => (int)Math.Ceiling(time * 24f) + 1;

        private static bool Worker(WorkerSystem __instance, SimulationSystem ___m_SimulationSystem, TimeSystem ___m_TimeSystem)
        {
            if (!Mod.CpuActive || !Phase12.Events) return true;
            if (s_World != __instance.World.SequenceNumber)
            {
                s_World = __instance.World.SequenceNumber;
                Array.Clear(s_Shift, 0, s_Shift.Length);
            }
            uint frame = ___m_SimulationSystem.frameIndex;
            uint bucket = (frame >> 4) & 15;
            int shift = Shift(___m_TimeSystem.normalizedTime);
            if (s_Shift[bucket] != shift)
            {
                if (s_Shift[bucket] != 0) TrialWork.Add(65, 1);
                s_Shift[bucket] = shift;
                return true;
            }
            if (Due(frame, ___m_SimulationSystem.selectedSpeed, true)) return true;
            TrialWork.Add(64, 1);
            return false;
        }

        internal static bool Due(uint frame, float speed, bool worker)
        {
            uint period = speed > 1f ? 4u : 2u;
            return Phase10Cadence.Due(frame, 16, worker ? period * 2 : period, 16, worker ? 1u : 0u);
        }

        // Keep all original car reservation, mail and sleep queue drains even on skipped AI passes.
        private static IEnumerable<CodeInstruction> Citizens(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = ScheduleSite(code, "CitizenAITickJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            var owner = new CodeInstruction(OpCodes.Ldarg_0);
            call.MoveLabelsTo(owner);
            call.MoveBlocksTo(owner);
            code.Insert(code.IndexOf(call), owner);
            call.operand = AccessTools.Method(typeof(EventTrials), nameof(Think)).MakeGenericMethod(job);
            return code;
        }

        internal static CodeInstruction ScheduleSite(List<CodeInstruction> code, string name) =>
            code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions) &&
                m.Name == "ScheduleParallel" && m.IsGenericMethod && m.GetParameters().Length == 3 &&
                m.GetGenericArguments()[0].Name == name);

        private static JobHandle Think<T>(T job, EntityQuery query, JobHandle dependency, CitizenBehaviorSystem system)
            where T : struct, IJobChunk
        {
            if (Mod.CpuActive && Phase12.Events)
            {
                var sim = system.World.GetExistingSystemManaged<SimulationSystem>();
                if (sim != null && !Due(sim.frameIndex, sim.selectedSpeed, false))
                {
                    TrialWork.Add(64, 1);
                    return dependency;
                }
            }
            return job.ScheduleParallel(query, dependency);
        }
    }
}
