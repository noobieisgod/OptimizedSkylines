#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Graphics
{
    // Both workers index the same frame's list solely to read the current entry.
    internal static class CompactUploads
    {
        private static NativeList<PreCullingData> s_Entries;
        private static JobHandle s_LastUse;
        private static World s_World;
        private static int s_Frame;
        private static bool s_Bound;

        internal static void Register(Harmony harmony)
        {
            if (typeof(ProceduralUploadSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            var hook = AccessTools.Method(typeof(CompactUploads), nameof(Inject));
            s_Bound = HarmonyGuard.PatchMethod(harmony, typeof(ProceduralUploadSystem.Prepare), "OnUpdate", transpiler: hook)
                && HarmonyGuard.PatchMethod(harmony, typeof(ProceduralUploadSystem), "OnUpdate", transpiler: hook);
        }

        internal static void Clear()
        {
            s_World = null;
            if (!s_Entries.IsCreated) return;
            s_LastUse.Complete();
            s_Entries.Dispose();
            s_LastUse = default;
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod && m.Name == "Schedule" &&
                (m.GetGenericArguments()[0].Name == "ProceduralPrepareJob" ||
                 m.GetGenericArguments()[0].Name == "ProceduralUploadJob"));
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (AccessTools.Field(job, "m_CullingData")?.FieldType != typeof(NativeList<PreCullingData>))
                throw new InvalidOperationException("Unexpected procedural list type");
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call));
            call.operand = typeof(Hook<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static class Hook<T> where T : struct, IJobParallelForDefer
        {
            private static readonly AccessTools.StructFieldRef<T, NativeList<PreCullingData>> Data =
                AccessTools.StructFieldRefAccess<T, NativeList<PreCullingData>>("m_CullingData");

            public static JobHandle Schedule(T job, NativeList<PreCullingData> source, int batch,
                JobHandle deps, SystemBase system)
            {
                if (!s_Bound || !Mod.GraphicsActive) return job.Schedule(source, batch, deps);
                int frame = UnityEngine.Time.frameCount;
                if (system is ProceduralUploadSystem.Prepare)
                {
                    if (!s_Entries.IsCreated) s_Entries = new NativeList<PreCullingData>(1024, Allocator.Persistent);
                    s_World = null;
                    s_LastUse = new SelectEntries { Source = source, Entries = s_Entries }
                        .Schedule(JobHandle.CombineDependencies(deps, s_LastUse));
                    Data(ref job) = s_Entries;
                    s_LastUse = job.Schedule(s_Entries, batch, s_LastUse);
                    s_Frame = frame;
                    s_World = system.World;
                    return s_LastUse;
                }
                if (s_World != system.World || s_Frame != frame) return job.Schedule(source, batch, deps);
                s_World = null;
                Data(ref job) = s_Entries;
                s_LastUse = job.Schedule(s_Entries, batch, JobHandle.CombineDependencies(deps, s_LastUse));
                TrialWork.Add(50, 1);
                return s_LastUse;
            }
        }

        private static bool Keep(PreCullingFlags flags) =>
            (flags & PreCullingFlags.NearCamera) != 0 &&
            (flags & (PreCullingFlags.Skeleton | PreCullingFlags.Emissive)) != 0;

        [BurstCompile]
        private struct SelectEntries : IJob
        {
            [ReadOnly] public NativeList<PreCullingData> Source;
            public NativeList<PreCullingData> Entries;
            public void Execute()
            {
                Entries.Clear();
                for (int i = 0; i < Source.Length; i++)
                {
                    var entry = Source[i];
                    if (Keep(entry.m_Flags)) Entries.Add(entry);
                }
                TrialWork.Add(49, Source.Length - Entries.Length);
            }
        }
    }
}
#endif
