#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using Unity.Jobs;
using UnityEngine;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class RenderTrials
    {
        internal static void Register(Harmony harmony)
        {
            MethodInfo Method(string name) => AccessTools.Method(typeof(RenderTrials), name);
            var work = AnimationPatches.BundleFor(RuntimeOptions.Current);
            if ((work & RenderWork.Zoom) != 0)
                HarmonyGuard.PatchMethod(harmony, typeof(BatchDataSystem), "GetLevelOfDetail", postfix: Method(nameof(AdjustLod)));
            if ((work & RenderWork.RenderWorkers) != 0)
            {
                Bundle(typeof(PreCullingSystem));
                Bundle(typeof(EffectTransformSystem));
            }
            if ((work & RenderWork.UploadWorkers) != 0)
            {
                Bundle(typeof(BatchDataSystem));
                Bundle(typeof(ProceduralUploadSystem));
            }
            switch (RuntimeOptions.Current)
            {
                case Trial.P13Pipeline:
                case Trial.P13Schedule:
                case Trial.DispatchBatch:
                    HarmonyGuard.PatchMethod(harmony, typeof(BatchDataSystem), "OnUpdate", postfix: Method(nameof(Dispatch)));
                    break;
                case Trial.DispatchOverlay:
                    HarmonyGuard.PatchMethod(harmony, typeof(OverlayRenderSystem), "AddBufferWriter", postfix: Method(nameof(Dispatch)));
                    break;
                case Trial.DispatchUpload:
                    HarmonyGuard.PatchMethod(harmony, typeof(ProceduralUploadSystem), "OnUpdate", postfix: Method(nameof(Dispatch)));
                    break;
                case Trial.Batch64: Batch(typeof(BatchDataSystem)); break;
                case Trial.CullInterpolate:
                case Trial.AnimationCull:
                case Trial.Cull64: Batch(typeof(PreCullingSystem)); break;
                case Trial.Prepare64: Batch(typeof(ProceduralUploadSystem.Prepare)); break;
                case Trial.Upload64: Batch(typeof(ProceduralUploadSystem)); break;
                case Trial.Effect64: Batch(typeof(EffectTransformSystem)); break;
                case Trial.Relative64: Batch(typeof(RelativeObjectSystem)); break;
                case Trial.LodBatch4: Batch(typeof(BatchDataSystem)); break;
                case Trial.UploadGroups4: Batch(typeof(BatchUploadSystem)); break;
            }

            void Batch(Type system) => HarmonyGuard.PatchMethod(harmony, system, "OnUpdate",
                transpiler: Method(nameof(ChangeBatchSize)), postfix: Method(nameof(BatchRan)));
            void Bundle(Type system) => HarmonyGuard.PatchMethod(harmony, system, "OnUpdate",
                transpiler: Method(nameof(ChangeWorkerBatches)));
        }

        private static void BatchRan()
        {
            if (RuntimeOptions.Current == Trial.AnimationCull || RuntimeOptions.Current == Trial.CullInterpolate)
                RuntimeOptions.CullRan();
            else RuntimeOptions.TrialApplied = true;
        }

        private static void Dispatch()
        {
            if (!Mod.GraphicsActive) return;
            RuntimeOptions.TrialApplied = true;
            JobHandle.ScheduleBatchedJobs();
        }

        private static void AdjustLod(IGameCameraController cameraController, ref float __result)
        {
            if (!Mod.GraphicsActive || cameraController == null || cameraController.zoom <= 500f) return;
            float original = __result;
            __result *= 1f - 0.10f * Mathf.InverseLerp(500f, 1000f, cameraController.zoom);
            if (__result == original) return;
            if (RuntimeOptions.Current == Trial.ZoomLod) RuntimeOptions.TrialApplied = true;
            else RuntimeOptions.RecordRender(RenderWork.Zoom);
        }

        private static IEnumerable<CodeInstruction> ChangeBatchSize(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            string job = RuntimeOptions.Current switch
            {
                Trial.Batch64 => "BatchDataJob",
                Trial.CullInterpolate => "FilterUpdatesJob",
                Trial.AnimationCull => "FilterUpdatesJob",
                Trial.Cull64 => "FilterUpdatesJob",
                Trial.Prepare64 => "ProceduralPrepareJob",
                Trial.Upload64 => "ProceduralUploadJob",
                Trial.Effect64 => "EffectTransformJob",
                Trial.Relative64 => "UpdateRelativeTransformDataJob",
                Trial.LodBatch4 => "BatchLodJob",
                Trial.UploadGroups4 => "BatchUploadJob",
                _ => throw new InvalidOperationException()
            };
            ChangeJob(code, job);
            return code;
        }

        private static IEnumerable<CodeInstruction> ChangeWorkerBatches(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            Type type = original.DeclaringType;
            if (type == typeof(PreCullingSystem)) ChangeJob(code, "FilterUpdatesJob", RenderWork.Cull);
            else if (type == typeof(EffectTransformSystem)) ChangeJob(code, "EffectTransformJob", RenderWork.Effect);
            else if (type == typeof(ProceduralUploadSystem)) ChangeJob(code, "ProceduralUploadJob", RenderWork.Upload);
            else if (type == typeof(BatchDataSystem))
            {
                ChangeJob(code, "BatchDataJob", RenderWork.Batch);
                ChangeJob(code, "BatchLodJob", RenderWork.Lod);
            }
            else throw new InvalidOperationException("Unknown render system");
            return code;
        }

        private static void ChangeJob(List<CodeInstruction> code, string job, RenderWork work = 0)
        {
            int call = Enumerable.Range(0, code.Count).Single(i => code[i].operand is MethodInfo method &&
                method.Name == "Schedule" && method.IsGenericMethod && method.GetGenericArguments()[0].Name == job);
            // Keep the list, job and dependency expression intact. Refuse unfamiliar IL.
            bool groups = job == "BatchLodJob" || job == "BatchUploadJob";
            int size = code.FindLastIndex(call - 1, instruction => instruction.LoadsConstant(groups ? 1 : 16));
            bool local = groups || job == "UpdateRelativeTransformDataJob";
            string expected = job == "EffectTransformJob" ? "m_EnabledData" : "m_CullingData";
            if (size < 1 || call - size > 12 || (local
                ? !code[size - 1].IsLdloc() || call - size != (job == "BatchUploadJob" ? 4 : 6)
                : code[size - 1].opcode != OpCodes.Ldfld || !(code[size - 1].operand is FieldInfo field) || field.Name != expected))
                throw new InvalidOperationException($"Unexpected {job} scheduling arguments.");
            code[size].opcode = OpCodes.Ldc_I4_S;
            code[size].operand = (sbyte)(groups ? 4 : 64);
            // A system can return early. Record only executed Schedule calls.
            if (work != 0)
            {
                code.Insert(call + 1, new CodeInstruction(OpCodes.Ldc_I4, (int)work));
                code.Insert(call + 2, CodeInstruction.Call(typeof(RuntimeOptions), nameof(RuntimeOptions.RecordRender)));
            }
        }
    }
}
#endif
