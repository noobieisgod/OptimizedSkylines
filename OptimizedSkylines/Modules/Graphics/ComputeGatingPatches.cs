using System;
using System.Reflection;
using Game.Rendering;
using Game.Settings;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    /// <summary>
    /// GPU compute gating patches verified against CS2 1.7.0f1:
    /// - WaterSystem.OnSimulateGPU: pause-freeze and unpaused frame throttling via temporary WaterSimSpeed = 0.
    /// - TerrainSystem.DownSampleHeightMap: dirty-latched gating for per-frame OnUpdate dispatches.
    /// - SnowSystem.OnUpdate: skips compute when snowVisual is off or after sustained warm/dry cooldown.
    /// - LightingSystem.BlendLUT: caches 32x32x32 3D LUT compute blend within 0.002 delta epsilon.
    /// - WaterRenderSystem.UpdateWaterVerticesQueries: pause-gates GPU boat height queries and clears queue cleanly.
    /// </summary>
    internal static class ComputeGatingPatches
    {
        private const int kWaterPauseSettleFrames = 2;
        private const int kWaterQueryPauseSettleFrames = 1;
        private const int kSnowDryCooldownUpdates = 120;
        private const float kLutDeltaEpsilon = 0.002f;

        private static int s_ColossalSnowScaleId;

        // Fast zero-allocation field accessors initialized once in RegisterPatches
        private static AccessTools.FieldRef<WaterSystem, SimulationSystem> s_WaterSimSystemRef;
        private static AccessTools.FieldRef<WaterSystem, int> s_WaterTerrainChangeCounterRef;
        private static AccessTools.FieldRef<SnowSystem, ClimateSystem> s_SnowClimateSystemRef;
        private static AccessTools.FieldRef<SnowSystem, WaterSystem> s_SnowWaterSystemRef;
        private static AccessTools.FieldRef<LightingSystem, ComputeShader> s_LightingLutBlendRef;
        private static AccessTools.FieldRef<LightingSystem, RenderTexture> s_LightingBlendResultRef;
        private static AccessTools.FieldRef<LightingSystem, Tonemapping> s_LightingTonemapRef;

        // Water GPU compute state
        private static int s_WaterPausedSettleFrames;
        private static uint s_WaterUnpausedFrameCounter;

        // Terrain downsample dirty-latch state
        private static bool s_TerrainDownsampleDirty = true;
        private static bool s_InTerrainOnUpdate;

        // Snow dry-weather cooldown state (-1 = unknown, 0 = false, 1 = true)
        private static int s_SnowDryUpdateCount;
        private static int s_LastSnowVisualApplied = -1;

        // Lighting twilight LUT cache state
        private static bool s_LutCacheValid;
        private static Texture3D s_LastLutSource;
        private static Texture3D s_LastLutDestination;
        private static RenderTexture s_LastLutBlendResult;
        private static float s_LastLutDelta;

        // WaterRenderSystem boat height query pause-gating state
        private static int s_WaterQueryPausedSettleFrames;
        private static World s_CachedWorld;
        private static SimulationSystem s_CachedSimulationSystem;

        public static void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            s_ColossalSnowScaleId = Shader.PropertyToID("colossal_SnowScale");
            ResetTransientState();

            bool yieldMapExt = conflicts != null && conflicts.HasMapExtOrEconomyEx;
            if (yieldMapExt)
            {
                Mod.Log.Info("[Graphics] MapExt2/EconomyEX detected — yielding WaterSystem, TerrainSystem, and SnowSystem compute patches to avoid double-patching.");
            }
            else
            {
                RegisterWaterPatches(harmony);
                RegisterTerrainPatches(harmony);
                RegisterSnowPatches(harmony);
            }

            RegisterLightingLutPatch(harmony);
            RegisterWaterQueryPatch(harmony);
        }

        public static void ResetTransientState()
        {
            s_WaterPausedSettleFrames = 0;
            s_WaterUnpausedFrameCounter = 0;

            s_TerrainDownsampleDirty = true;
            s_InTerrainOnUpdate = false;

            s_SnowDryUpdateCount = 0;
            s_LastSnowVisualApplied = -1;

            InvalidateLutCache();

            s_WaterQueryPausedSettleFrames = 0;
        }

        public static void OnDispose()
        {
            ResetTransientState();
            s_CachedWorld = null;
            s_CachedSimulationSystem = null;
        }

        private static void InvalidateLutCache()
        {
            s_LutCacheValid = false;
            s_LastLutSource = null;
            s_LastLutDestination = null;
            s_LastLutBlendResult = null;
            s_LastLutDelta = -1f;
        }

        private static AccessTools.FieldRef<T, F> TryCreateFieldRef<T, F>(string fieldName, string tag)
            where T : class
        {
            FieldInfo field = HarmonyGuard.FindField(typeof(T), fieldName, tag);
            if (field == null || field.FieldType != typeof(F))
            {
                if (field != null)
                {
                    Mod.Log.Warn($"[Reflect:{tag}] Field '{fieldName}' on {typeof(T).FullName} had unexpected type {field.FieldType.FullName} (expected {typeof(F).FullName}).");
                }
                return null;
            }

            try
            {
                return AccessTools.FieldRefAccess<T, F>(fieldName);
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Reflect:{tag}] Failed to bind FieldRef for {typeof(T).Name}.{fieldName}: {ex.Message}");
                return null;
            }
        }

        // -----------------------------------------------------------------
        // 1. WaterSystem GPU Compute Gating
        // -----------------------------------------------------------------

        private static void RegisterWaterPatches(Harmony harmony)
        {
            s_WaterSimSystemRef = TryCreateFieldRef<WaterSystem, SimulationSystem>("m_SimulationSystem", "WaterSystem.m_SimulationSystem");
            s_WaterTerrainChangeCounterRef = TryCreateFieldRef<WaterSystem, int>("m_terrainChangeCounter", "WaterSystem.m_terrainChangeCounter");

            if (s_WaterSimSystemRef == null || s_WaterTerrainChangeCounterRef == null)
            {
                Mod.Log.Warn("[Graphics] Skipping WaterSystem.OnSimulateGPU patch because required fields were not found.");
                return;
            }

            // Note: WaterSystem.OnUpdate (PostSimulation) schedules SourceJob backed by World.UpdateAllocator,
            // polls UpdateSaveReadback(), updates colossal_WaterParams, and completes m_ActiveReaders.
            // We intentionally keep WaterSystem.OnUpdate unpatched and gate GPU compute exclusively via
            // WaterSystem.OnSimulateGPU (temporary WaterSimSpeed = 0), which avoids any UpdateAllocator or save-while-paused hazards.
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(WaterSystem),
                "OnSimulateGPU",
                new Type[] { typeof(CommandBuffer) },
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(WaterOnSimulateGpuPrefix)),
                postfix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(WaterOnSimulateGpuPostfix)),
                tag: "WaterSystem.OnSimulateGPU");
        }

        private static void WaterOnSimulateGpuPrefix(WaterSystem __instance, out int __state)
        {
            __state = -1;

            OptimizedSkylinesSettings settings = Mod.Settings;
            if (!Mod.GraphicsActive || settings == null || __instance == null)
            {
                s_WaterPausedSettleFrames = 0;
                return;
            }

            if (!__instance.Loaded ||
                __instance.IsNewMap ||
                __instance.SeaLevelChanged ||
                __instance.ForceUpdateFlow ||
                __instance.MaxSpeed <= 0)
            {
                s_WaterPausedSettleFrames = 0;
                return;
            }

            int currentSimSpeed = __instance.WaterSimSpeed;
            if (currentSimSpeed <= 0)
            {
                // Vanilla (e.g., TerrainWillChange or Save) already paused water compute; do not interfere.
                s_WaterPausedSettleFrames = 0;
                return;
            }

            int terrainChangeCounter = s_WaterTerrainChangeCounterRef(__instance);
            if (terrainChangeCounter > 0)
            {
                s_WaterPausedSettleFrames = 0;
                return;
            }

            SimulationSystem sim = s_WaterSimSystemRef(__instance);
            if (sim == null)
            {
                return;
            }

            if (sim.selectedSpeed <= 0f)
            {
                if (s_WaterPausedSettleFrames < kWaterPauseSettleFrames)
                {
                    s_WaterPausedSettleFrames++;
                    return;
                }

                if (settings.PauseFreezeWaterCompute)
                {
                    __state = currentSimSpeed;
                    __instance.WaterSimSpeed = 0;
                }
            }
            else
            {
                s_WaterPausedSettleFrames = 0;

                int throttle = settings.UnpausedWaterThrottle;
                if (throttle > 1)
                {
                    s_WaterUnpausedFrameCounter++;
                    if ((s_WaterUnpausedFrameCounter % (uint)throttle) != 0u)
                    {
                        __state = currentSimSpeed;
                        __instance.WaterSimSpeed = 0;
                    }
                }
            }
        }

        private static void WaterOnSimulateGpuPostfix(WaterSystem __instance, int __state)
        {
            if (__state >= 0 && __instance != null)
            {
                __instance.WaterSimSpeed = __state;
            }
        }

        // -----------------------------------------------------------------
        // 2. TerrainSystem Dirty-Gated DownSampleHeightMap
        // -----------------------------------------------------------------

        private static void RegisterTerrainPatches(Harmony harmony)
        {
            bool hookedOnUpdate = HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainOnUpdatePrefix)),
                postfix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainOnUpdatePostfix)),
                tag: "TerrainSystem.OnUpdate");

            if (!hookedOnUpdate)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "FinalizeTerrainData",
                new Type[]
                {
                    typeof(Texture2D),
                    typeof(Texture2D),
                    typeof(float2),
                    typeof(float2),
                    typeof(float2),
                    typeof(float2),
                    typeof(float2),
                    typeof(float2)
                },
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainMarkDirtyPrefix)),
                tag: "TerrainSystem.FinalizeTerrainData");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "InitializeBackdrop",
                new Type[] { typeof(RenderTexture) },
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainMarkDirtyPrefix)),
                tag: "TerrainSystem.InitializeBackdrop");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "OnHeightsChanged",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainMarkDirtyPrefix)),
                tag: "TerrainSystem.OnHeightsChanged");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "RenderCascades",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainRenderCascadesPrefix)),
                tag: "TerrainSystem.RenderCascades");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TerrainSystem),
                "DownSampleHeightMap",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(TerrainDownSampleHeightMapPrefix)),
                tag: "TerrainSystem.DownSampleHeightMap");
        }

        private static void TerrainOnUpdatePrefix()
        {
            s_InTerrainOnUpdate = true;
        }

        private static void TerrainOnUpdatePostfix()
        {
            s_InTerrainOnUpdate = false;
        }

        private static void TerrainMarkDirtyPrefix()
        {
            s_TerrainDownsampleDirty = true;
        }

        private static void TerrainRenderCascadesPrefix(TerrainSystem __instance)
        {
            if (__instance != null && __instance.heightMapRenderRequired)
            {
                // RenderCascades writes new GPU heights to m_HeightmapCascade during the render phase,
                // so latch dirty so the following frame's DownSampleHeightMap refreshes m_DownscaledHeightmap once.
                s_TerrainDownsampleDirty = true;
            }
        }

        private static bool TerrainDownSampleHeightMapPrefix(TerrainSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (!Mod.GraphicsActive || settings == null || !settings.DirtyGateTerrainDownsample)
            {
                s_TerrainDownsampleDirty = false;
                return true;
            }

            if (!s_InTerrainOnUpdate)
            {
                // Direct callers (InitializeBackdrop, OnHeightsChanged, WaterSystem.PostDeserialize) always execute.
                s_TerrainDownsampleDirty = false;
                return true;
            }

            if (s_TerrainDownsampleDirty || (__instance != null && (__instance.heightMapRenderRequired || __instance.NewMap)))
            {
                s_TerrainDownsampleDirty = false;
                return true;
            }

            return false;
        }

        // -----------------------------------------------------------------
        // 3. SnowSystem Dry-Weather / Disabled-Visual Compute Gating
        // -----------------------------------------------------------------

        private static void RegisterSnowPatches(Harmony harmony)
        {
            s_SnowClimateSystemRef = TryCreateFieldRef<SnowSystem, ClimateSystem>("m_ClimateSystem", "SnowSystem.m_ClimateSystem");
            s_SnowWaterSystemRef = TryCreateFieldRef<SnowSystem, WaterSystem>("m_WaterSystem", "SnowSystem.m_WaterSystem");

            if (s_SnowClimateSystemRef == null || s_SnowWaterSystemRef == null)
            {
                Mod.Log.Warn("[Graphics] Skipping SnowSystem.OnUpdate patch because required fields were not found.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(SnowSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(SnowOnUpdatePrefix)),
                tag: "SnowSystem.OnUpdate");
        }

        private static bool SnowOnUpdatePrefix(SnowSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (!Mod.GraphicsActive || settings == null || !settings.GateSnowComputeInDryWeather || __instance == null)
            {
                s_SnowDryUpdateCount = 0;
                s_LastSnowVisualApplied = -1;
                return true;
            }

            WaterSystem waterSystem = s_SnowWaterSystemRef(__instance);
            if (waterSystem == null || !waterSystem.Loaded)
            {
                s_SnowDryUpdateCount = 0;
                return true;
            }

            GameplaySettings gameplay = SharedSettings.instance?.gameplay;
            if (gameplay != null && !gameplay.snowVisual)
            {
                // Ensure the shader's colossal_SnowScale reflects snowVisual == false before skipping dispatches.
                if (s_LastSnowVisualApplied != 0)
                {
                    Shader.SetGlobalVector(s_ColossalSnowScaleId, new Vector4(0f, 1f, 1f, 1f));
                    s_LastSnowVisualApplied = 0;
                }
                return false;
            }

            if (s_LastSnowVisualApplied == 0)
            {
                // User re-enabled snow visuals: reset cooldown so snow textures update cleanly.
                s_SnowDryUpdateCount = 0;
                s_LastSnowVisualApplied = 1;
            }

            ClimateSystem climate = s_SnowClimateSystemRef(__instance);
            if (climate == null)
            {
                return true;
            }

            float precipitation = (float)climate.precipitation;
            float temperature = (float)climate.temperature;
            float freezingTemperature = climate.freezingTemperature;

            if (precipitation < 0.01f && temperature > freezingTemperature + 2f)
            {
                if (s_SnowDryUpdateCount >= kSnowDryCooldownUpdates)
                {
                    return false;
                }

                s_SnowDryUpdateCount++;
                return true;
            }

            s_SnowDryUpdateCount = 0;
            return true;
        }

        // -----------------------------------------------------------------
        // 4. LightingSystem Twilight 3D LUT Blend Cache
        // -----------------------------------------------------------------

        private static void RegisterLightingLutPatch(Harmony harmony)
        {
            s_LightingLutBlendRef = TryCreateFieldRef<LightingSystem, ComputeShader>("m_LUTBlend", "LightingSystem.m_LUTBlend");
            s_LightingBlendResultRef = TryCreateFieldRef<LightingSystem, RenderTexture>("m_BlendResult", "LightingSystem.m_BlendResult");
            s_LightingTonemapRef = TryCreateFieldRef<LightingSystem, Tonemapping>("m_Tonemap", "LightingSystem.m_Tonemap");

            if (s_LightingLutBlendRef == null || s_LightingBlendResultRef == null || s_LightingTonemapRef == null)
            {
                Mod.Log.Warn("[Graphics] Skipping LightingSystem.BlendLUT patch because required fields were not found.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(LightingSystem),
                "BlendLUT",
                new Type[] { typeof(Texture3D), typeof(Texture3D), typeof(float), typeof(float) },
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(LightingBlendLutPrefix)),
                tag: "LightingSystem.BlendLUT");
        }

        private static bool LightingBlendLutPrefix(
            LightingSystem __instance,
            Texture3D source,
            Texture3D destination,
            float delta,
            float lutContribution)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (!Mod.GraphicsActive || settings == null || !settings.CacheTwilightLutBlend || __instance == null)
            {
                InvalidateLutCache();
                return true;
            }

            // Only gate the 32x32x32 compute dispatch path when both textures and compute shader are present.
            if (source == null || destination == null)
            {
                InvalidateLutCache();
                return true;
            }

            ComputeShader lutBlend = s_LightingLutBlendRef(__instance);
            RenderTexture blendResult = s_LightingBlendResultRef(__instance);
            Tonemapping tonemap = s_LightingTonemapRef(__instance);

            if (lutBlend == null || blendResult == null || tonemap == null)
            {
                InvalidateLutCache();
                return true;
            }

            float clampedDelta = math.clamp(delta, 0f, 1f);

            if (s_LutCacheValid &&
                ReferenceEquals(source, s_LastLutSource) &&
                ReferenceEquals(destination, s_LastLutDestination) &&
                ReferenceEquals(blendResult, s_LastLutBlendResult) &&
                math.abs(clampedDelta - s_LastLutDelta) < kLutDeltaEpsilon)
            {
                // Still keep tonemapper pointing at the cached blend result (in case Day/Night ran in between).
                tonemap.lutTexture.value = blendResult;
                tonemap.lutContribution.value = lutContribution;
                return false;
            }

            s_LastLutSource = source;
            s_LastLutDestination = destination;
            s_LastLutBlendResult = blendResult;
            s_LastLutDelta = clampedDelta;
            s_LutCacheValid = true;
            return true;
        }

        // -----------------------------------------------------------------
        // 5. WaterRenderSystem Pause-Gated Boat Height GPU Queries
        // -----------------------------------------------------------------

        private static void RegisterWaterQueryPatch(Harmony harmony)
        {
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(WaterRenderSystem),
                "UpdateWaterVerticesQueries",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(ComputeGatingPatches), nameof(WaterUpdateVerticesQueriesPrefix)),
                tag: "WaterRenderSystem.UpdateWaterVerticesQueries");
        }

        private static bool WaterUpdateVerticesQueriesPrefix(WaterRenderSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (!Mod.GraphicsActive || settings == null || !settings.PauseGateWaterQueries || __instance == null)
            {
                s_WaterQueryPausedSettleFrames = 0;
                return true;
            }

            SimulationSystem sim = GetSimulationSystem(__instance.World);
            if (sim == null)
            {
                return true;
            }

            if (sim.selectedSpeed > 0f)
            {
                s_WaterQueryPausedSettleFrames = 0;
                return true;
            }

            if (s_WaterQueryPausedSettleFrames < kWaterQueryPauseSettleFrames)
            {
                s_WaterQueryPausedSettleFrames++;
                return true;
            }

            // Drain queued height requests so the NativeQueue never grows unboundedly while paused.
            if (__instance.m_RequestedPositions.IsCreated)
            {
                __instance.m_RequestedPositions.Clear();
            }

            return false;
        }

        private static SimulationSystem GetSimulationSystem(World world)
        {
            if (world == null || !world.IsCreated)
            {
                s_CachedWorld = null;
                s_CachedSimulationSystem = null;
                return null;
            }

            if (!ReferenceEquals(s_CachedWorld, world) || s_CachedSimulationSystem == null)
            {
                s_CachedWorld = world;
                s_CachedSimulationSystem = world.GetExistingSystemManaged<SimulationSystem>();
            }

            return s_CachedSimulationSystem;
        }
    }
}
