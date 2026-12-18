using Colossal.Serialization.Entities;
using Game;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Entities;

namespace OptimizedSkylines.Modules.Simulation
{
    /// <summary>
    /// Module 2A: CPU simulation cadence throttling, dead-system disabling,
    /// and verified CS2 1.7.0f1 sync/bug fixes.
    /// Re-applies all states on preload, load, and settings changes to defend against
    /// CS2's reload resurrection behavior, and restores exact vanilla state on disable/dispose.
    /// </summary>
    public sealed class SimulationOptimizationModule : IOptimizationModule
    {
        public string Name => "Simulation Cadence & Fixes";

        private readonly CadenceThrottleManager m_CadenceManager;
        private readonly DeadSystemDisabler m_DeadSystemDisabler;
        private World m_LastWorld;

        public SimulationOptimizationModule()
        {
            m_CadenceManager = new CadenceThrottleManager();
            m_DeadSystemDisabler = new DeadSystemDisabler(m_CadenceManager);
        }

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            m_CadenceManager.RegisterPatches(harmony, conflicts);
            m_DeadSystemDisabler.RegisterPatches(harmony);
            UpdateFrameFilters.Register(harmony);
#if CSII_TOOLCHAIN
            SimulationTrials.Register(harmony);
            if (Phase12.Fields && !conflicts.HasMapExtOrEconomyEx) FieldTrials.Register(harmony);
            if (Phase10.Cadence) Phase10Cadence.Register(harmony);
            if (Phase10.Flow && !conflicts.HasMapExtOrEconomyEx) FlowVisuals.Register(harmony);
            if (Phase10.Aquifer && !conflicts.HasMapExtOrEconomyEx) Aquifer.Register(harmony);
#endif
        }

        public void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            m_LastWorld = host.World;
            m_CadenceManager.ResetTransientCaches();
            m_DeadSystemDisabler.ResetTransientCaches();
            ApplyAll(host.World, Mod.Settings);
        }

        public void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            m_LastWorld = host.World;
            m_CadenceManager.ResetTransientCaches();
            m_DeadSystemDisabler.ResetTransientCaches();
            ApplyAll(host.World, Mod.Settings);
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            m_LastWorld = host.World;
            ApplyAll(host.World, settings);
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            // All simulation optimizations are event-driven (UpdateSystem schedules & Harmony hooks).
        }

        public void OnDispose()
        {
            World world = m_LastWorld ?? World.DefaultGameObjectInjectionWorld;
            m_DeadSystemDisabler.RestoreAll(world);
            m_CadenceManager.RestoreAll(world);
            m_LastWorld = null;
        }

        private void ApplyAll(World world, OptimizedSkylinesSettings settings)
        {
            if (world == null)
            {
                return;
            }

            m_CadenceManager.ApplySettings(world, settings);
            m_DeadSystemDisabler.ApplySettings(world, settings);
        }
    }
}
