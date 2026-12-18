using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Audio;
using Game.Prefabs;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Modules.Simulation;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    internal static class Phase10Agents
    {
        internal static void Register(Harmony harmony)
        {
            if (typeof(StudentSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            if (Phase10.School && Mod.Conflicts?.HasMapExtOrEconomyEx != true)
                HarmonyGuard.PatchMethod(harmony, typeof(StudentSystem), "OnUpdate", Type.EmptyTypes,
                    transpiler: AccessTools.Method(typeof(Phase10Agents), nameof(School)));
            if (Phase10.Audio)
                HarmonyGuard.PatchMethod(harmony, typeof(AudioManager), "SyncAudioSources", Type.EmptyTypes,
                    transpiler: AccessTools.Method(typeof(Phase10Agents), nameof(Audio)));
        }

        private static IEnumerable<CodeInstruction> School(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions)
                && m.Name == "ScheduleParallel" && m.GetParameters().Length == 3 &&
                m.GetGenericArguments()[0].Name == "GoToSchoolJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (AccessTools.Field(job, "m_Frame")?.FieldType != typeof(uint))
                throw new InvalidOperationException("Unsupported student frame field");
            call.operand = typeof(Departures<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static class Departures<T> where T : struct, IJobChunk
        {
            private static readonly AccessTools.StructFieldRef<T, uint> Frame =
                AccessTools.StructFieldRefAccess<T, uint>("m_Frame");

            public static JobHandle Schedule(T job, EntityQuery query, JobHandle dependencies)
            {
                if (!Mod.CpuActive || !Phase10.School ||
                    Phase10Cadence.Due(Frame(ref job), 16, 4, 1, 2))
                    return job.ScheduleParallel(query, dependencies);
                TrialWork.Add(41, 1);
                return dependencies;
            }
        }

        // OnUpdate already reads PrefabRef and completes its dependency before SyncAudioSources.
        private static ComponentLookup<PrefabRef> Prefabs(AudioManager system)
        {
            TrialWork.Add(42, 1);
            return system.GetComponentLookup<PrefabRef>(true);
        }

        private static IEnumerable<CodeInstruction> Audio(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            int read = code.FindIndex(i => i.operand is MethodInfo m && m.Name == "TryGetComponent" &&
                m.DeclaringType == typeof(Colossal.Entities.EntitiesExtensions) && m.IsGenericMethod &&
                m.GetGenericArguments()[0] == typeof(PrefabRef));
            int complete = code.FindIndex(i => i.Calls(AccessTools.Method(typeof(JobHandle), "Complete")));
            if (complete < 0 || read < complete + 7 || code[read - 6].opcode != OpCodes.Ldarg_0 ||
                !code[read - 5].Calls(AccessTools.PropertyGetter(typeof(ComponentSystemBase), "EntityManager")))
                throw new InvalidOperationException("Unsupported audio source lookup");
            var lookup = generator.DeclareLocal(typeof(ComponentLookup<PrefabRef>));
            code[read - 6].opcode = OpCodes.Ldloca;
            code[read - 6].operand = lookup;
            code[read - 5].opcode = OpCodes.Nop;
            code[read - 5].operand = null;
            code[read].operand = AccessTools.Method(typeof(ComponentLookup<PrefabRef>), "TryGetComponent",
                new[] { typeof(Entity), typeof(PrefabRef).MakeByRefType() });
            code.InsertRange(complete + 1, new[] {
                new CodeInstruction(OpCodes.Ldarg_0),
                CodeInstruction.Call(typeof(Phase10Agents), nameof(Prefabs)),
                new CodeInstruction(OpCodes.Stloc, lookup)
            });
            return code;
        }
    }
}
