using Colossal.Serialization.Entities;
using Game;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines.Modules.Graphics
{
    /// <summary>
    /// Module 3: GPU Compute Gating, Hidden Shadow/Rendering Knobs, Upscaler Fix,
    /// and State-Aware FPS Limiter.
    /// </summary>
    public sealed class GraphicsOptimizationModule : IOptimizationModule
    {
        private readonly GraphicsTuningController m_TuningController = new GraphicsTuningController();

        public string Name => "Graphics & GPU Compute";

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            ComputeGatingPatches.RegisterPatches(harmony, conflicts);
            NotificationIconPatches.Register(harmony);
#if CSII_TOOLCHAIN
            AnimationPatches.Register(harmony);
            if (Phase12.Frames) FrameTrials.Register(harmony);
            if (Phase12.Receivers) ReceiverShadows.Register(harmony);
            if (Phase12.Atlas) DirectionalAtlas.Register(harmony);
            if (Phase12.WaterView) WaterRendering.Register(harmony);
            if (Phase12.Occlusion) FacadeOcclusion.Register(harmony);
            if (Phase13.ModelTiers) ModelTiers.Register(harmony);
            if (Phase13.OutlineCulling) OutlineCulling.Register(harmony);
            RenderTrials.Register(harmony);
            SceneTrials.Register(harmony);
            if (Phase10.Compact) CompactUploads.Register(harmony);
            if (Phase10.Roads) RoadShadows.Register(harmony);
            if (Phase10.Terrain) TerrainSplat.Register(harmony);
            if (Phase10.Lights) BuildingLights.Register(harmony);
            if (Phase10.Population) PedestrianVisibility.Register(harmony);
            HarmonyGuard.PatchMethod(harmony, typeof(Game.Rendering.ProceduralUploadSystem.Prepare), "OnUpdate",
                postfix: AccessTools.Method(typeof(GraphicsOptimizationModule), nameof(DispatchPreparedJobs)),
                tag: "ProceduralUploadSystem.Prepare.OnUpdate");
#endif
            m_TuningController.RegisterPatches(harmony, conflicts);
        }

        private static void DispatchPreparedJobs()
        {
            // Let workers start before the intervening render systems. Upload still completes its dependency.
            if (Mod.GraphicsActive && Mod.Settings.DispatchPrepareEarly)
                Unity.Jobs.JobHandle.ScheduleBatchedJobs();
        }

        public void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            ComputeGatingPatches.ResetTransientState();
            NotificationIconPatches.Reset();
            AnimationPatches.Reset();
#if CSII_TOOLCHAIN
            if (Phase12.Frames) FrameTrials.Reset();
            DirectionalAtlas.Reset();
            if (Phase12.Occlusion) FacadeOcclusion.Clear();
            CompactUploads.Clear();
            BuildingLights.Clear();
#endif
            m_TuningController.OnGamePreload(host);
        }

        public void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            ComputeGatingPatches.ResetTransientState();
            NotificationIconPatches.Reset();
            AnimationPatches.Reset();
#if CSII_TOOLCHAIN
            if (Phase12.Frames) FrameTrials.Reset();
            DirectionalAtlas.Reset();
#endif
            m_TuningController.OnGameLoaded(host);
#if CSII_TOOLCHAIN
            BuildingLights.Prepare(host.World);
#endif
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (!settings.GraphicsActive)
            {
                ComputeGatingPatches.ResetTransientState();
                NotificationIconPatches.Reset();
                AnimationPatches.Reset();
            }
#if CSII_TOOLCHAIN
            DirectionalAtlas.Reset();
#endif
            m_TuningController.OnSettingsApplied(host, settings);
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            m_TuningController.OnLateUpdate(host, settings);
        }

        public void OnDispose()
        {
            ComputeGatingPatches.OnDispose();
            NotificationIconPatches.Reset();
            AnimationPatches.Reset();
#if CSII_TOOLCHAIN
            if (Phase12.Frames) FrameTrials.Reset();
            DirectionalAtlas.Reset();
            if (Phase12.Occlusion) FacadeOcclusion.Clear();
            CompactUploads.Clear();
            BuildingLights.Clear();
#endif
            m_TuningController.OnDispose();
        }
    }
}
