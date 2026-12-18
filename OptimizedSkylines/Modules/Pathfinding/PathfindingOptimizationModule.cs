using Colossal.Serialization.Entities;
using Game;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Entities;

namespace OptimizedSkylines.Modules.Pathfinding
{
    /// <summary>
    /// Module 2B: Pathfinding queue smoothing, worker thread scaling,
    /// unbounded-cost safety ceiling, and homeless property-seeker capping.
    /// </summary>
    public sealed class PathfindingOptimizationModule : IOptimizationModule
    {
        public string Name => "Pathfinding Smoothing & Throughput";

        private readonly PathfindPatches m_Patches = new PathfindPatches();
        private World m_LastWorld;

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            m_Patches.RegisterPatches(harmony, conflicts);
#if CSII_TOOLCHAIN
            SetupJobPatches.Register(harmony, conflicts);
            SearchFunnel.Register(harmony, conflicts);
#endif
        }

        public void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            m_LastWorld = host.World;
            SetupJobPatches.Reset();
            m_Patches.ApplySettings(host.World, Mod.Settings);
        }

        public void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            m_LastWorld = host.World;
            SetupJobPatches.Reset();
            m_Patches.ApplySettings(host.World, Mod.Settings);
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            m_LastWorld = host.World;
            if (!settings.CpuActive) SetupJobPatches.Reset();
            m_Patches.ApplySettings(host.World, settings);
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            m_Patches.UpdateSpread();
        }

        public void OnDispose()
        {
            SetupJobPatches.Reset();
            World world = m_LastWorld ?? World.DefaultGameObjectInjectionWorld;
            m_Patches.RestoreAll(world);
            m_LastWorld = null;
        }
    }
}
