#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using Game.Effects;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Mathematics;
using UnityEngine;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class SceneTrials
    {
        internal static void Register(Harmony harmony)
        {
            if (Phase10.Impostors)
                HarmonyGuard.PatchMethod(harmony, typeof(ManagedBatchSystem), "CreateBatch",
                    postfix: AccessTools.Method(typeof(SceneTrials), nameof(AdjustLod)));
            if (!Phase10.RenderCache) return;
            HarmonyGuard.PatchMethod(harmony, typeof(LightCullingSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(SceneTrials), nameof(ReusePlanes)));
            HarmonyGuard.PatchMethod(harmony, typeof(PlanetarySystem), "RenderMoon",
                prefix: AccessTools.Method(typeof(SceneTrials), nameof(VisibleMoon)));
            HarmonyGuard.PatchMethod(harmony, typeof(BatchDataSystem), "CalculateLightFactor",
                postfix: AccessTools.Method(typeof(SceneTrials), nameof(RoundWindows)));
        }

        private static void AdjustLod(ManagedBatchSystem __instance, ref GroupData groupData, ref BatchData batchData)
        {
            if (!Mod.GraphicsActive || groupData.m_MeshType != MeshType.Object ||
                groupData.m_Layer != MeshLayer.Default || batchData.m_LodIndex >= groupData.m_LodCount) return;
            var em = __instance.EntityManager;
            var mesh = groupData.m_Mesh;
            if (!em.HasComponent<MeshData>(mesh) || !em.HasBuffer<LodMesh>(mesh)) return;
            var root = em.GetComponentData<MeshData>(mesh);
            if ((root.m_State & (MeshFlags.Base | MeshFlags.Character | MeshFlags.Default | MeshFlags.Skeleton |
                MeshFlags.Animated | MeshFlags.Decal)) != 0 ||
                (root.m_DecalLayer & (DecalLayers.Buildings | DecalLayers.Vehicles | DecalLayers.Creatures)) != 0) return;
            var lods = em.GetBuffer<LodMesh>(mesh, true);
            if (lods.Length != groupData.m_LodCount ||
                !em.HasComponent<ImpostorData>(lods[lods.Length - 1].m_LodMesh)) return;
            if (Shift(ref batchData, groupData.m_LodCount)) TrialWork.Add(44, 1);
        }

        // Leave the coarsest tier's visibility cutoff alone. Reserve a distinct value for every finer tier.
        private static bool Shift(ref BatchData batch, int count)
        {
            if (batch.m_LodIndex >= count) return false;
            int next = Math.Min(255 - batch.m_LodIndex, batch.m_MinLod + 3);
            if (next <= batch.m_MinLod) return false;
            batch.m_MinLod = (byte)next;
            batch.m_ShadowLod = Math.Max(batch.m_ShadowLod, batch.m_MinLod);
            return true;
        }

        private static IEnumerable<CodeInstruction> ReusePlanes(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var original = AccessTools.Method(typeof(GeometryUtility), nameof(GeometryUtility.CalculateFrustumPlanes),
                new[] { typeof(Camera) });
            var calls = code.Where(i => i.Calls(original)).ToArray();
            if (calls.Length == 1) calls[0].operand = AccessTools.Method(typeof(SceneTrials), nameof(Planes));
            return code;
        }

        // LightCullingSystem copies the six planes to job-owned storage before scheduling.
        private static readonly Plane[] s_Planes = new Plane[6];
        private static Plane[] Planes(Camera camera)
        {
            if (!Mod.GraphicsActive) return GeometryUtility.CalculateFrustumPlanes(camera);
            GeometryUtility.CalculateFrustumPlanes(camera, s_Planes);
            TrialWork.Add(45, 1);
            return s_Planes;
        }

        private static bool VisibleMoon(PlanetarySystem __instance, RenderTexture ___m_MoonTexture)
        {
            if (!Mod.GraphicsActive || ___m_MoonTexture == null || !___m_MoonTexture.IsCreated()) return true;
            var moon = __instance.MoonLight;
            if (moon.transform == null || moon.additionalData == null ||
                moon.additionalData.surfaceTexture != ___m_MoonTexture || !(moon.transform.forward.y > 0.15f)) return true;
            TrialWork.Add(46, 1);
            return false;
        }

        private static void RoundWindows(ref float __result)
        {
            if (!Mod.GraphicsActive) return;
            float rounded = Quantize(__result);
            if (math.abs(rounded - __result) > 0.001f) TrialWork.Add(47, 1);
            __result = rounded;
        }

        private static float Quantize(float value) => math.round(value * 25f) / 25f;
    }
}
#endif
