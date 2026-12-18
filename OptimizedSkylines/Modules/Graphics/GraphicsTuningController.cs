using System;
using Game.Rendering;
using Game.Rendering.Utilities;
using Game.Settings;
using Game.Simulation;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Settings;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    /// <summary>
    /// Manages hidden rendering/shadow knobs, shader quality tier keywords, the 1.7.0f1 CAS/TAAU
    /// upscaler filter swap bug fix, and the conflict-aware state-based FPS limiter.
    /// </summary>
    internal sealed class GraphicsTuningController
    {
        private const string kShaderTierHighKeyword = "COLOSSAL_QUALITY_TIER_HIGH";
        private const string kShaderTierMedKeyword = "COLOSSAL_QUALITY_TIER_MED";
        private const string kShaderTierLowKeyword = "COLOSSAL_QUALITY_TIER_LOW";

        // Static reference for Harmony callbacks (single active controller instance).
        private static GraphicsTuningController s_Instance;
        private static bool s_CascadeSplitOverridden;
        private static bool s_Disposing;

        private static bool Phase10GraphicsActive => !s_Disposing && s_Instance?.m_Loaded == true &&
            Mod.GraphicsActive && Phase10.Graphics && !Phase13.PresetControls;

        private bool m_YieldFpsLimiter;
        private bool m_Loaded;

        // Interleaved cascades vanilla capture
        private bool m_CapturedInterleavedCascades;
        private bool m_VanillaInterleavedCascades;

        // RenderingSystem vanilla captures
        private bool m_CapturedShadowBias;
        private int m_VanillaShadowBias;
        private bool m_CapturedLodCrossFade;
        private bool m_VanillaLodCrossFade;

        // Shader tier vanilla keyword capture
        private bool m_CapturedShaderKeywords;
        private bool m_VanillaTierHigh;
        private bool m_VanillaTierMed;
        private bool m_VanillaTierLow;
        private ShaderTierMode m_AppliedShaderTier = ShaderTierMode.Vanilla;

        // Upscaler swap fix tracking so live toggles re-apply DRS params once
        private bool m_LastUpscalerFixActive;

        // State-aware FPS limiter tracking
        private bool m_FpsLimiterApplied;
        private int m_LastAppliedTargetFps = -2;
        private int m_LastAppliedVSync = -1;

        // Cached ECS system references per world
        private World m_CachedWorld;
        private RenderingSystem m_RenderingSystem;
        private CameraUpdateSystem m_CameraUpdateSystem;
        private SimulationSystem m_SimulationSystem;
        private GameScreenUISystem m_GameScreenUISystem;

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            s_Instance = this;
            s_Disposing = false;
            s_CascadeSplitOverridden = false;

            m_YieldFpsLimiter = conflicts != null && conflicts.HasFpsLimiter;
            if (m_YieldFpsLimiter)
            {
                Mod.Log.Info("[Graphics] FPS_Limiter mod detected — yielding State-Aware FPS Limiter.");
            }

            // CascadeShadowSplitCount & MaxShadowDistance clamp on CameraUpdateSystem.UpdateShadowsCascades
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(CameraUpdateSystem),
                "UpdateShadowsCascades",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(UpdateShadowsCascadesPostfix)),
                tag: "CameraUpdateSystem.UpdateShadowsCascades");

            if (Phase10.Graphics || Phase13.ShadowCuts)
            {
                HarmonyGuard.PatchMethod(harmony, typeof(CameraUpdateSystem), "UpdateShadows",
                    postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(CapPhase10ShadowDistance)));
                HarmonyGuard.PatchMethod(harmony, typeof(RenderingSystem), nameof(RenderingSystem.GetShadowCullingData),
                    Type.EmptyTypes, postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(ApplyPhase10CasterThresholds)));
            }
            if (Phase10.Graphics) PatchVisualOptions(typeof(MotionBlurQualitySettings));
            Phase13Cuts.Register(harmony);

            // Fix vanilla 1.7.0f1 CAS / TAAU swap in AdaptiveDynamicResolutionScale.GetFilterFromUiEnum
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(AdaptiveDynamicResolutionScale),
                "GetFilterFromUiEnum",
                new Type[] { typeof(AdaptiveDynamicResolutionScale.DynResUpscaleFilter) },
                postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(GetFilterFromUiEnumPostfix)),
                tag: "AdaptiveDynamicResolutionScale.GetFilterFromUiEnum");

            // Track vanilla lodCrossFade updates when user changes CS2 Graphics Options live
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(LevelOfDetailQualitySettings),
                "Apply",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(LodQualitySettingsApplyPostfix)),
                tag: "LevelOfDetailQualitySettings.Apply");

            PatchVisualOptions(typeof(ShadowsQualitySettings));
            PatchVisualOptions(typeof(VolumetricsQualitySettings));

            void PatchVisualOptions(Type quality) =>
                HarmonyGuard.PatchMethod(harmony, quality, "Apply", Type.EmptyTypes,
                    prefix: AccessTools.Method(typeof(GraphicsTuningController), nameof(ReleaseVisualOptions)),
                    postfix: AccessTools.Method(typeof(GraphicsTuningController), nameof(RefreshVisualOptions)),
                    tag: quality.Name + ".Apply");
        }

        private static void ReleaseVisualOptions() => RuntimeOptions.ApplyVisualOptions(false, false);

        private static void RefreshVisualOptions()
        {
            var settings = Mod.Settings;
            if (s_Disposing || s_Instance?.m_Loaded != true || settings == null) return;
            RuntimeOptions.ApplyVisualOptions(settings.GraphicsActive && settings.ReduceSunShadowMap,
                settings.GraphicsActive && settings.ReduceFogBudget, Phase10GraphicsActive, Phase13Cuts.ShadowMaps);
        }

        public void OnGamePreload(OptimizerLifecycleSystem host)
        {
            m_Loaded = false;
            ReleaseVisualOptions();
            Phase13Cuts.SetScene(host, false);
            RefreshCachedSystems(host?.World);
        }

        public void OnGameLoaded(OptimizerLifecycleSystem host)
        {
            m_Loaded = true;
            Phase13Cuts.SetScene(host, true);
            RefreshCachedSystems(host?.World);
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings != null)
            {
                ApplySettings(host, settings);
            }
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            RefreshCachedSystems(host?.World);
            ApplySettings(host, settings);
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (m_YieldFpsLimiter || settings == null)
            {
                return;
            }

            RefreshCachedSystems(host?.World);
            UpdateFpsLimiter(host, settings);
        }

        public void OnDispose()
        {
            s_Disposing = true;

            try
            {
                ReleaseVisualOptions();
                RestoreInterleavedCascades();
                RestoreRenderingKnobs();
                RestoreCascadeSplitOverrideDirect();
                RestoreShaderKeywords();
                RestoreFpsLimiter();
                Phase13Cuts.ReapplyTerrain(disposing: true);

                if (m_LastUpscalerFixActive)
                {
                    m_LastUpscalerFixActive = false;
                    ReapplyDynamicResolutionIfActive();
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Graphics] Error restoring graphics settings during OnDispose: {ex.Message}");
            }
            finally
            {
                Phase13Cuts.SetScene(null, false);
                m_CachedWorld = null;
                m_RenderingSystem = null;
                m_CameraUpdateSystem = null;
                m_SimulationSystem = null;
                m_GameScreenUISystem = null;
                s_Instance = null;
            }
        }

        private void ApplySettings(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            bool active = settings.GraphicsActive;
            RefreshVisualOptions();
            Phase13Cuts.ReapplyTerrain();

            if (active)
            {
                ApplyInterleavedCascades(settings.EnableInterleavedShadowCascades);
                int shadowBias = Mathf.Clamp(settings.ShadowLodBias, OptimizedSkylinesSettings.MinShadowLodBias, 0)
                    + PerformanceDiagnosticsModule.ShadowBiasOffset;
                if (Phase10GraphicsActive) shadowBias = Math.Min(shadowBias, -6);
                ApplyRenderingKnobs(shadowBias, settings.DisableLodCrossFade);
            }
            else
            {
                RestoreInterleavedCascades();
                RestoreRenderingKnobs();
            }
            ApplyCascadeSplitOverrideResetIfNeeded(active, settings.CascadeShadowSplitCount);
            ApplyShaderQualityTier(active ? settings.ShaderQualityOverride : ShaderTierMode.Vanilla);

            bool upscalerFixNow = active && settings.FixUpscalerFilterSwap;
            if (upscalerFixNow != m_LastUpscalerFixActive)
            {
                m_LastUpscalerFixActive = upscalerFixNow;
                ReapplyDynamicResolutionIfActive();
            }

            if (!m_YieldFpsLimiter)
            {
                if (!active)
                {
                    RestoreFpsLimiter();
                }
                else
                {
                    UpdateFpsLimiter(host, settings);
                }
            }
        }

        // -----------------------------------------------------------------
        // Interleaved Shadow Cascades (LightingSystem.UseInterleavedCascades)
        // -----------------------------------------------------------------

        private void ApplyInterleavedCascades(bool enable)
        {
            if (!m_CapturedInterleavedCascades)
            {
                m_VanillaInterleavedCascades = LightingSystem.UseInterleavedCascades;
                m_CapturedInterleavedCascades = true;
            }

            bool desired = enable ? true : m_VanillaInterleavedCascades;
            if (LightingSystem.UseInterleavedCascades != desired)
            {
                LightingSystem.UseInterleavedCascades = desired;
            }
        }

        private void RestoreInterleavedCascades()
        {
            if (m_CapturedInterleavedCascades)
            {
                LightingSystem.UseInterleavedCascades = m_VanillaInterleavedCascades;
                m_CapturedInterleavedCascades = false;
            }
        }

        // -----------------------------------------------------------------
        // Shadow LOD Bias & LOD CrossFade (RenderingSystem)
        // -----------------------------------------------------------------

        private void ApplyRenderingKnobs(int shadowLodBias, bool disableLodCrossFade)
        {
            RenderingSystem rendering = m_RenderingSystem;
            if (rendering == null)
            {
                return;
            }

            if (!m_CapturedShadowBias)
            {
                m_VanillaShadowBias = rendering.shadowBias;
                m_CapturedShadowBias = true;
            }

            if (!m_CapturedLodCrossFade)
            {
                LevelOfDetailQualitySettings lodSettings = SharedSettings.instance?.graphics?.GetQualitySetting<LevelOfDetailQualitySettings>();
                m_VanillaLodCrossFade = lodSettings != null ? lodSettings.lodCrossFade : rendering.lodCrossFade;
                m_CapturedLodCrossFade = true;
            }

            int desiredBias = Mathf.Clamp(shadowLodBias, OptimizedSkylinesSettings.MinShadowLodBias, 0);
            if (rendering.shadowBias != desiredBias)
            {
                rendering.shadowBias = desiredBias;
            }

            bool desiredCrossFade = !disableLodCrossFade && m_VanillaLodCrossFade;
            if (rendering.lodCrossFade != desiredCrossFade)
            {
                rendering.lodCrossFade = desiredCrossFade;
            }
        }

        private void RestoreRenderingKnobs()
        {
            RenderingSystem rendering = m_RenderingSystem ?? World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<RenderingSystem>();
            if (rendering == null)
            {
                return;
            }

            if (m_CapturedShadowBias)
            {
                rendering.shadowBias = m_VanillaShadowBias;
                m_CapturedShadowBias = false;
            }

            if (m_CapturedLodCrossFade)
            {
                rendering.lodCrossFade = m_VanillaLodCrossFade;
                m_CapturedLodCrossFade = false;
            }
        }

        private static void LodQualitySettingsApplyPostfix(LevelOfDetailQualitySettings __instance)
        {
            GraphicsTuningController controller = s_Instance;
            if (controller == null || s_Disposing || __instance == null || !Mod.GraphicsActive)
            {
                return;
            }

            // Capture user's updated vanilla preference and re-enforce DisableLodCrossFade if enabled.
            controller.m_VanillaLodCrossFade = __instance.lodCrossFade;
            controller.m_CapturedLodCrossFade = true;

            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings.DisableLodCrossFade)
            {
                RenderingSystem rendering = controller.m_RenderingSystem ?? World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<RenderingSystem>();
                if (rendering != null)
                {
                    rendering.lodCrossFade = false;
                }
            }
        }

        // -----------------------------------------------------------------
        // Shadow Cascade Split Count & Max Shadow Distance (CameraUpdateSystem)
        // -----------------------------------------------------------------

        private static float SunLimit(float elevationY) =>
            1000f + 1000f * math.smoothstep(0.035f, 0.25f, elevationY);

        private static void CapPhase10ShadowDistance(CameraUpdateSystem __instance)
        {
            bool phase13 = Phase13Cuts.ShadowGeometry;
            bool phase10 = Phase10GraphicsActive;
            if (!phase10 && !phase13) return;
            var distance = __instance.shadowSettings?.maxShadowDistance;
            // Apply after either camera cascade path, which recomputes distance each update.
            if (distance == null || !distance.overrideState) return;
            float limit = 2000f;
            if (Phase10.Dawn)
            {
                var planet = __instance.World.GetExistingSystemManaged<PlanetarySystem>();
                if (planet != null)
                {
                    var sun = planet.SunLight;
                    if (sun.transform != null && sun.light != null && sun.light.enabled &&
                        sun.light.shadows != LightShadows.None && sun.light.intensity > 0f)
                    {
                        float y = -sun.transform.forward.y;
                        if (y > 0f && y < 0.25f) limit = SunLimit(y);
                    }
                }
            }
            float before = distance.value;
            if (phase10 && before > limit)
            {
                if (limit < 2000f) TrialWork.Add(43, 1);
                distance.Override(limit);
                RuntimeOptions.RecordPhase10Graphics();
            }
            if (phase13)
            {
                float max = Phase13.PresetControls ? Mod.Settings.MaxShadowDistance : Phase13Cuts.ShadowDistanceLimit;
                if (max > 0f && max < 14000f && distance.value > max) distance.Override(max);
                Phase13Cuts.Record(Phase13Cuts.Effect.Distance, before, distance.value);
            }
        }

        private static void ApplyPhase10CasterThresholds(ref float3 __result)
        {
            float height = __result.y;
            float area = __result.z;
            if (Phase10GraphicsActive && (height < 2f || area < 2f))
            {
                __result.y = Math.Max(2f, height);
                __result.z = Math.Max(2f, area);
                RuntimeOptions.RecordPhase10Graphics();
            }
            if (Phase13Cuts.ShadowGeometry)
            {
                // The stock caster test assumes 2048 texels per tile even after the atlas is resized.
                if (Phase13.PixelScale && __result.x == 2048f)
                {
                    __result.x = Phase13Cuts.ShadowMapLimit;
                    Phase13Cuts.Record(Phase13Cuts.Effect.CasterResolution, 2048, __result.x);
                }
                __result.y = Math.Max(Phase13Cuts.ShadowHeightFloor, __result.y);
                __result.z = Math.Max(Phase13Cuts.ShadowAreaFloor, __result.z);
                Phase13Cuts.Record(Phase13Cuts.Effect.CasterHeight, height, __result.y);
                Phase13Cuts.Record(Phase13Cuts.Effect.CasterArea, area, __result.z);
            }
        }

        private static void UpdateShadowsCascadesPostfix(CameraUpdateSystem __instance)
        {
            HDShadowSettings shadowSettings = __instance?.shadowSettings;
            if (shadowSettings == null)
            {
                return;
            }

            OptimizedSkylinesSettings settings = Mod.Settings;
            if (s_Disposing || !Mod.GraphicsActive || settings == null)
            {
                RestoreCascadeSplitOverride(shadowSettings);
                return;
            }

            int maxDist = settings.MaxShadowDistance;
            if (maxDist > 0 && maxDist < 14000)
            {
                if (shadowSettings.maxShadowDistance.value > maxDist)
                {
                    shadowSettings.maxShadowDistance.Override(maxDist);
                }
            }

            int splits = settings.CascadeShadowSplitCount;
            if (settings.TrimOuterShadows && splits == 4 && shadowSettings.cascadeShadowSplitCount.value == 4)
            {
                // The game rewrites all three normalized splits before this postfix on every update.
                float distance = shadowSettings.maxShadowDistance.value;
                float outerStart = shadowSettings.cascadeShadowSplit2.value * distance;
                float reduction = 0.25f * (distance - Mathf.Max(800f, outerStart));
                if (reduction > 0f)
                {
                    float scale = distance / (distance - reduction);
                    shadowSettings.maxShadowDistance.Override(distance - reduction);
                    shadowSettings.cascadeShadowSplit0.Override(shadowSettings.cascadeShadowSplit0.value * scale);
                    shadowSettings.cascadeShadowSplit1.Override(shadowSettings.cascadeShadowSplit1.value * scale);
                    shadowSettings.cascadeShadowSplit2.Override(shadowSettings.cascadeShadowSplit2.value * scale);
                    RuntimeOptions.RecordShadowReduction(reduction);
                }
            }
            if (splits >= 2 && splits < 4)
            {
                if (!shadowSettings.cascadeShadowSplitCount.overrideState ||
                    shadowSettings.cascadeShadowSplitCount.value != splits)
                {
                    shadowSettings.cascadeShadowSplitCount.Override(splits);
                }
                s_CascadeSplitOverridden = true;
            }
            else
            {
                RestoreCascadeSplitOverride(shadowSettings);
            }
        }

        private void ApplyCascadeSplitOverrideResetIfNeeded(bool modActive, int splitCount)
        {
            if (!modActive || splitCount >= 4)
            {
                RestoreCascadeSplitOverrideDirect();
            }
        }

        private void RestoreCascadeSplitOverrideDirect()
        {
            CameraUpdateSystem cameraSystem = m_CameraUpdateSystem ?? World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<CameraUpdateSystem>();
            HDShadowSettings shadowSettings = cameraSystem?.shadowSettings;
            if (shadowSettings != null)
            {
                RestoreCascadeSplitOverride(shadowSettings);
            }
            else
            {
                s_CascadeSplitOverridden = false;
            }
        }

        private static void RestoreCascadeSplitOverride(HDShadowSettings shadowSettings)
        {
            if (s_CascadeSplitOverridden && shadowSettings != null)
            {
                shadowSettings.cascadeShadowSplitCount.overrideState = false;
                shadowSettings.cascadeShadowSplitCount.value = 4;
                s_CascadeSplitOverridden = false;
            }
        }

        // -----------------------------------------------------------------
        // Global Shader Quality Tier Keywords (COLOSSAL_QUALITY_TIER_*)
        // -----------------------------------------------------------------

        private void ApplyShaderQualityTier(ShaderTierMode desiredTier)
        {
            if (desiredTier == ShaderTierMode.Vanilla)
            {
                RestoreShaderKeywords();
                return;
            }

            if (!m_CapturedShaderKeywords)
            {
                m_VanillaTierHigh = Shader.IsKeywordEnabled(kShaderTierHighKeyword);
                m_VanillaTierMed = Shader.IsKeywordEnabled(kShaderTierMedKeyword);
                m_VanillaTierLow = Shader.IsKeywordEnabled(kShaderTierLowKeyword);
                m_CapturedShaderKeywords = true;
            }

            if (m_AppliedShaderTier == desiredTier)
            {
                return;
            }

            SetShaderKeyword(kShaderTierHighKeyword, desiredTier == ShaderTierMode.High);
            SetShaderKeyword(kShaderTierMedKeyword, desiredTier == ShaderTierMode.Medium);
            SetShaderKeyword(kShaderTierLowKeyword, desiredTier == ShaderTierMode.Low);
            m_AppliedShaderTier = desiredTier;
        }

        private void RestoreShaderKeywords()
        {
            if (!m_CapturedShaderKeywords || m_AppliedShaderTier == ShaderTierMode.Vanilla)
            {
                return;
            }

            SetShaderKeyword(kShaderTierHighKeyword, m_VanillaTierHigh);
            SetShaderKeyword(kShaderTierMedKeyword, m_VanillaTierMed);
            SetShaderKeyword(kShaderTierLowKeyword, m_VanillaTierLow);
            m_AppliedShaderTier = ShaderTierMode.Vanilla;
        }

        private static void SetShaderKeyword(string keyword, bool enabled)
        {
            if (enabled)
            {
                Shader.EnableKeyword(keyword);
            }
            else
            {
                Shader.DisableKeyword(keyword);
            }
        }

        // -----------------------------------------------------------------
        // Upscaler CAS / TAAU Filter Swap Bug Fix
        // -----------------------------------------------------------------

        private static void GetFilterFromUiEnumPostfix(
            AdaptiveDynamicResolutionScale.DynResUpscaleFilter filter,
            ref DynamicResUpscaleFilter __result)
        {
            if (s_Disposing || !Mod.GraphicsActive || Mod.Settings == null || !Mod.Settings.FixUpscalerFilterSwap)
            {
                return;
            }

            if (filter == AdaptiveDynamicResolutionScale.DynResUpscaleFilter.ContrastAdaptiveSharpen)
            {
                __result = DynamicResUpscaleFilter.ContrastAdaptiveSharpen;
            }
            else if (filter == AdaptiveDynamicResolutionScale.DynResUpscaleFilter.TAAU)
            {
                __result = DynamicResUpscaleFilter.TAAU;
            }
        }

        private static void ReapplyDynamicResolutionIfActive()
        {
            try
            {
                Game.Settings.GraphicsSettings graphics = SharedSettings.instance?.graphics;
                if (graphics == null || graphics.isUpscalerActive)
                {
                    return;
                }

                DynamicResolutionScaleSettings drsSettings = graphics.GetQualitySetting<DynamicResolutionScaleSettings>();
                if (drsSettings != null && drsSettings.enabled)
                {
                    drsSettings.Apply();
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Graphics] Failed to re-apply DynamicResolutionScaleSettings: {ex.Message}");
            }
        }

        // -----------------------------------------------------------------
        // State-Aware FPS Limiter
        // -----------------------------------------------------------------

        private void UpdateFpsLimiter(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (!settings.GraphicsActive)
            {
                RestoreFpsLimiter();
                return;
            }

            bool inMenu = host == null ||
                          !host.IsInGameOrEditor ||
                          (m_GameScreenUISystem != null && m_GameScreenUISystem.isMenuActive);

            int desiredFps = -1;
            if (inMenu)
            {
                if (settings.LimitMenuFps)
                {
                    desiredFps = Mathf.Clamp(settings.MenuFpsLimit, 15, 240);
                }
            }
            else
            {
                bool isPaused = m_SimulationSystem != null && m_SimulationSystem.selectedSpeed <= 0f;
                if (isPaused)
                {
                    if (settings.LimitPausedFps)
                    {
                        desiredFps = Mathf.Clamp(settings.PausedFpsLimit, 15, 240);
                    }
                }
                else
                {
                    if (settings.LimitInGameFps)
                    {
                        desiredFps = Mathf.Clamp(settings.InGameFpsLimit, 20, 240);
                    }
                }
            }

            if (desiredFps > 0)
            {
                // Unity ignores Application.targetFrameRate while QualitySettings.vSyncCount > 0.
                const int desiredVSync = 0;

                if (m_LastAppliedVSync != desiredVSync || QualitySettings.vSyncCount != desiredVSync)
                {
                    QualitySettings.vSyncCount = desiredVSync;
                    m_LastAppliedVSync = desiredVSync;
                }

                if (m_LastAppliedTargetFps != desiredFps || Application.targetFrameRate != desiredFps)
                {
                    Application.targetFrameRate = desiredFps;
                    m_LastAppliedTargetFps = desiredFps;
                }

                m_FpsLimiterApplied = true;
            }
            else
            {
                RestoreFpsLimiter();
            }
        }

        private void RestoreFpsLimiter()
        {
            if (m_YieldFpsLimiter || !m_FpsLimiterApplied)
            {
                return;
            }

            int vanillaVSync = (SharedSettings.instance?.graphics?.vSync == true) ? 1 : 0;
            if (QualitySettings.vSyncCount != vanillaVSync)
            {
                QualitySettings.vSyncCount = vanillaVSync;
            }

            if (Application.targetFrameRate != -1)
            {
                Application.targetFrameRate = -1;
            }

            m_FpsLimiterApplied = false;
            m_LastAppliedVSync = -1;
            m_LastAppliedTargetFps = -2;
        }

        // -----------------------------------------------------------------
        // System Cache Helper
        // -----------------------------------------------------------------

        private void RefreshCachedSystems(World world)
        {
            if (world == null || !world.IsCreated)
            {
                return;
            }

            if (!ReferenceEquals(m_CachedWorld, world))
            {
                m_CachedWorld = world;
                m_RenderingSystem = null;
                m_CameraUpdateSystem = null;
                m_SimulationSystem = null;
                m_GameScreenUISystem = null;
            }

            if (m_RenderingSystem == null)
            {
                m_RenderingSystem = world.GetExistingSystemManaged<RenderingSystem>();
            }
            if (m_CameraUpdateSystem == null)
            {
                m_CameraUpdateSystem = world.GetExistingSystemManaged<CameraUpdateSystem>();
            }
            if (m_SimulationSystem == null)
            {
                m_SimulationSystem = world.GetExistingSystemManaged<SimulationSystem>();
            }
            if (m_GameScreenUISystem == null)
            {
                m_GameScreenUISystem = world.GetExistingSystemManaged<GameScreenUISystem>();
            }
        }
    }
}
