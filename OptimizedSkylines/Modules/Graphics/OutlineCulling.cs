#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using Colossal.Rendering;
using Game;
using Game.Rendering;
using Game.SceneFlow;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class OutlineCulling
    {
        private enum Outcome
        {
            NoCallback, Scene, Camera, Mask, Roster, Underground, NoOutline, NoManager,
            View, Data, PendingWriters, OutlineBatch, Skipped, Error
        }

        private struct Scope
        {
            internal BatchManagerSystem Manager;
            internal int CameraId;
            internal uint Mask;
            internal Outcome Result;
            internal int Groups, Batches;
            internal long CallbackTicks;
        }

        private struct Totals
        {
            internal long Calls, Groups, Batches, GuardTicks, CallbackTicks, CullTicks;
        }

        private static readonly Outcome[] s_Outcomes = (Outcome[])Enum.GetValues(typeof(Outcome));
        private static readonly Totals[] s_Totals = new Totals[s_Outcomes.Length];
        [ThreadStatic] private static Scope s_Scope;
        private static AccessTools.FieldRef<List<CustomPassVolume>> s_Volumes;
        private static AccessTools.FieldRef<UndergroundPass, UndergroundViewSystem> s_Underground;
        private static bool s_Ready;
        private static string s_UnknownPass;

        internal static void Register(Harmony harmony)
        {
            s_Ready = false;
            if (typeof(BatchManagerSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d") ||
                typeof(CustomPassVolume).Module.ModuleVersionId != new Guid("53610c5a-8f66-4353-9eff-5bb43216fe97") ||
                typeof(NativeBatchGroups<,,,>).Module.ModuleVersionId != new Guid("1219256e-74b8-46e2-a180-57dfc62132b3") ||
                typeof(BatchRendererGroup).Module.ModuleVersionId != new Guid("3f4ee31e-4ddf-4e8a-936e-abcff96e3617"))
            {
                Mod.Log.Warn("Outline culling requires the verified game, Colossal, HDRP and Unity assemblies.");
                return;
            }
            try
            {
                s_Volumes = AccessTools.StaticFieldRefAccess<List<CustomPassVolume>>(
                    AccessTools.Field(typeof(CustomPassVolume), "m_OverlappingPassVolumes"));
                s_Underground = AccessTools.FieldRefAccess<UndergroundPass, UndergroundViewSystem>("m_UndergroundViewSystem");
                s_Ready = HarmonyGuard.PatchMethod(harmony, typeof(CustomPassVolume), "Cull",
                    new[] { typeof(ScriptableRenderContext), typeof(HDCamera) },
                    transpiler: AccessTools.Method(typeof(OutlineCulling), nameof(InjectCustomCull))) &&
                    HarmonyGuard.PatchMethod(harmony, typeof(BatchManagerSystem), "OnPerformCulling",
                    new[] { typeof(BatchRendererGroup), typeof(BatchCullingContext), typeof(BatchCullingOutput), typeof(IntPtr) },
                    transpiler: AccessTools.Method(typeof(OutlineCulling), nameof(InjectBatchCull)));
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"Outline culling binding failed: {ex.GetBaseException().Message}");
            }
        }

        private static IEnumerable<CodeInstruction> InjectCustomCull(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var original = AccessTools.Method(typeof(ScriptableRenderContext), nameof(ScriptableRenderContext.Cull),
                new[] { typeof(ScriptableCullingParameters).MakeByRefType() });
            var call = code.Single(i => i.opcode == OpCodes.Call && Equals(i.operand, original));
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(call).MoveBlocksFrom(call));
            call.operand = AccessTools.Method(typeof(OutlineCulling), nameof(CullCustom));
            return code;
        }

        private static IEnumerable<CodeInstruction> InjectBatchCull(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            if (code[0].blocks.Count != 0) throw new InvalidOperationException("Unexpected batch culling entry.");
            var stock = generator.DefineLabel();
            var empty = generator.DeclareLocal(typeof(JobHandle));
            code[0].labels.Add(stock);
            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(OutlineCulling), nameof(TrySkip))),
                new CodeInstruction(OpCodes.Brfalse, stock), new CodeInstruction(OpCodes.Ldloca, empty),
                new CodeInstruction(OpCodes.Initobj, typeof(JobHandle)), new CodeInstruction(OpCodes.Ldloc, empty),
                new CodeInstruction(OpCodes.Ret)
            });
            return code;
        }

        private static CullingResults CullCustom(ref ScriptableRenderContext context, ref ScriptableCullingParameters parameters,
            HDCamera hdCamera)
        {
            if (!s_Ready || !Phase13.OutlineCulling || !Mod.GraphicsActive) return context.Cull(ref parameters);
            var previous = s_Scope;
            s_Scope = default;
            long start = Stopwatch.GetTimestamp();
            try
            {
                s_Scope.Result = Prepare(parameters.cullingMask, parameters.cullingOptions, hdCamera.camera);
            }
            catch (Exception ex)
            {
                Stop(ex);
            }
            long cullStart = Stopwatch.GetTimestamp();
            try
            {
                return context.Cull(ref parameters);
            }
            finally
            {
                ref var totals = ref s_Totals[(int)s_Scope.Result];
                totals.Calls++;
                totals.Groups += s_Scope.Groups;
                totals.Batches += s_Scope.Batches;
                totals.GuardTicks += cullStart - start;
                totals.CallbackTicks += s_Scope.CallbackTicks;
                totals.CullTicks += Stopwatch.GetTimestamp() - cullStart;
                s_Scope = previous;
            }
        }

        private static Outcome Prepare(uint mask, CullingOptions options, Camera camera)
        {
            var game = GameManager.instance;
            var world = World.DefaultGameObjectInjectionWorld;
            if (game == null || game.state != GameManager.State.WorldReady || game.gameMode != GameMode.Game ||
                world == null || !world.IsCreated) return Outcome.Scene;
            if (camera == null || camera.cameraType != CameraType.Game || camera.stereoEnabled || camera.orthographic ||
                camera.targetTexture != null || world.GetExistingSystemManaged<CameraUpdateSystem>()?.activeCamera != camera)
                return Outcome.Camera;
            int layer = LayerMask.NameToLayer("Outline");
            if ((uint)layer >= 32 || mask != 1u << layer || ((uint)camera.cullingMask & mask) != 0 ||
                options != CullingOptions.None) return Outcome.Mask;

            bool outline = false;
            foreach (var volume in s_Volumes())
            {
                if (volume == null || volume.customPasses == null) return Outcome.Roster;
                foreach (var pass in volume.customPasses)
                {
                    if (pass == null || !pass.enabled) continue;
                    var type = pass.GetType();
                    if (type == typeof(OutlinesWorldUIPass) && (uint)(int)((OutlinesWorldUIPass)pass).m_OutlineLayer == mask)
                    {
                        outline = true;
                        continue;
                    }
                    if (type == typeof(DebugCustomPass) || type == typeof(FullScreenCustomPass) || IsBackdrop(type)) continue;
                    if (type == typeof(UndergroundPass))
                    {
                        var underground = s_Underground((UndergroundPass)pass) ?? world.GetExistingSystemManaged<UndergroundViewSystem>();
                        if (underground == null || underground.World != world || underground.tunnelsOn ||
                            underground.pipelinesOn || underground.subPipelinesOn) return Outcome.Underground;
                        continue;
                    }
                    s_UnknownPass = type.FullName;
                    return Outcome.Roster;
                }
            }
            if (!outline) return Outcome.NoOutline;
            s_Scope.Manager = world.GetExistingSystemManaged<BatchManagerSystem>();
            if (s_Scope.Manager == null) return Outcome.NoManager;
            s_Scope.CameraId = camera.GetInstanceID();
            s_Scope.Mask = mask;
            return Outcome.NoCallback;
        }

        private static bool TrySkip(BatchManagerSystem manager, BatchCullingContext context, BatchCullingOutput output)
        {
            if (!s_Ready || s_Scope.Manager != manager || s_Scope.Result != Outcome.NoCallback) return false;
            long start = Stopwatch.GetTimestamp();
            try
            {
                s_Scope.Result = ProveEmpty(manager, context, output);
                return s_Scope.Result == Outcome.Skipped;
            }
            catch (Exception ex)
            {
                Stop(ex);
                return false;
            }
            finally
            {
                s_Scope.CallbackTicks += Stopwatch.GetTimestamp() - start;
            }
        }

        // This build's backdrop copy draws fullscreen without reading culling results.
        private static readonly Guid BackdropBuild = new Guid("8b54d087-d4aa-446c-a9be-586f96b3da0a");
        private static bool IsBackdrop(Type type) => type.FullName == "Colossal.UI.UIBlitPass" &&
            type.Module.ModuleVersionId == BackdropBuild;

        private static Outcome ProveEmpty(BatchManagerSystem manager, BatchCullingContext context, BatchCullingOutput output)
        {
            if (context.viewType != BatchCullingViewType.Camera ||
                context.projectionType != BatchCullingProjectionType.Perspective || context.cullingSplits.Length != 1 ||
                context.viewID.GetInstanceID() != s_Scope.CameraId || context.viewID.GetSliceIndex() != 0 ||
                context.cullingLayerMask != s_Scope.Mask) return Outcome.View;
            var commands = output.drawCommands;
            var groups = manager.GetNativeBatchGroups(true, out var groupWriter);
            var instances = manager.GetNativeBatchInstances(true, out var instanceWriter);
            if (!commands.IsCreated || commands.Length != 1 || !groups.IsCreated || !instances.IsCreated) return Outcome.Data;
            // Colossal's accessors are raw reads and stock main-thread code owns writer scheduling.
            if (!groupWriter.IsCompleted || !instanceWriter.IsCompleted) return Outcome.PendingWriters;
            int count = instances.GetActiveGroupCount();
            for (int i = 0; i < count; i++)
            {
                int group = instances.GetGroupIndex(i);
                s_Scope.Groups++;
                if ((groups.GetGroupData(group).m_RenderFlags & BatchRenderFlags.IsEnabled) == 0) continue;
                var batches = groups.GetBatchAccessor(group);
                for (int j = 0; j < batches.Length; j++)
                {
                    var batch = batches.GetBatchData(j);
                    s_Scope.Batches++;
                    if (batch.m_Layer >= 32 || ((s_Scope.Mask & (1u << batch.m_Layer)) != 0 &&
                        (batch.m_RenderFlags & BatchRenderFlags.IsEnabled) != 0)) return Outcome.OutlineBatch;
                }
            }
            commands[0] = default;
            return Outcome.Skipped;
        }

        private static void Stop(Exception ex)
        {
            s_Scope.Result = Outcome.Error;
            s_Ready = false;
            Mod.Log.Warn($"Outline culling stopped: {ex.GetBaseException().Message}");
        }

    }
}
#endif
