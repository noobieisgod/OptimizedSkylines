using System;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Jobs;
using UnityEngine;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class FrameTrials
    {
        private static readonly FrameTiming[] Timings = new FrameTiming[8];
        private static int s_LastSample = -12;
        internal static int Selection { get; private set; }
        internal static double MainMs { get; private set; }
        internal static double GpuMs { get; private set; }
        private static WindTextureSystem s_Ready;
        private static WindTextureSystem s_Deferred;
        private static Unity.Entities.World s_WriterWorld;

        internal static void Register(Harmony harmony)
        {
            if (typeof(WindTextureSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            if (HarmonyGuard.PatchMethod(harmony, typeof(WindTextureSystem), "OnUpdate",
                    prefix: AccessTools.Method(typeof(FrameTrials), nameof(Drain))))
                HarmonyGuard.PatchMethod(harmony, typeof(WindTextureSystem), "CompleteUpdate",
                    prefix: AccessTools.Method(typeof(FrameTrials), nameof(Publish)));
        }

        internal static void Reset()
        {
            if (s_WriterWorld?.IsCreated == true && s_WriterWorld.GetExistingSystemManaged<WindTextureSystem>() == s_Deferred)
                s_Deferred?.CompleteUpdate();
            s_WriterWorld = null;
            s_Deferred = s_Ready = null;
            s_LastSample = -12;
            MainMs = GpuMs = 0;
            Selection = 0;
        }

        // Retain the prior GPU texture for one render. Drain before the next CPU writer.
        private static bool Publish(WindTextureSystem __instance, bool ___m_RequireApply, JobHandle ___m_UpdateHandle)
        {
            if (!___m_RequireApply) return true;
            if (s_Ready == __instance && s_Deferred == null && Mod.GraphicsActive && Phase12.Frames &&
                !___m_UpdateHandle.IsCompleted)
            {
                s_Deferred = __instance;
                s_WriterWorld = __instance.World;
                TrialWork.Add(75, 1);
                return false;
            }
            s_Ready = __instance;
            if (s_Deferred == __instance)
            {
                s_Deferred = null;
                s_WriterWorld = null;
            }
            return true;
        }

        private static void Drain(WindTextureSystem __instance)
        {
            if (__instance == s_Deferred) __instance.CompleteUpdate();
        }

        // Negative selects stock GPU animation, positive spends CPU to reuse resident poses.
        internal static int Choose(int current, double main, double gpu)
        {
            if (!(main > 0 && gpu > 0) || double.IsInfinity(main + gpu)) return 0;
            if (main > gpu * 1.10) return -1;
            if (gpu > main * 1.10) return 1;
            return current;
        }

        internal static int Mode()
        {
            int frame = Time.frameCount;
            if (frame - s_LastSample < 12) return Selection;
            s_LastSample = frame;
            double cpu = 0, gpu = 0;
            int valid = 0;
            uint count = FrameTimingManager.GetLatestTimings((uint)Timings.Length, Timings);
            for (int i = 0; i < count; i++)
            {
                var t = Timings[i];
                double busy = t.cpuMainThreadFrameTime - t.cpuMainThreadPresentWaitTime;
                if (!(busy > 0 && t.gpuFrameTime > 0) || double.IsInfinity(busy + t.gpuFrameTime)) continue;
                valid++;
                cpu += busy;
                gpu += t.gpuFrameTime;
            }
            MainMs = valid > 0 ? cpu / valid : 0;
            GpuMs = valid > 0 ? gpu / valid : 0;
            return Selection = Choose(Selection, MainMs, GpuMs);
        }
    }
}
