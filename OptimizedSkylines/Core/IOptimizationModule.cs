using Colossal.Serialization.Entities;
using Game;
using HarmonyLib;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines.Core
{
    /// <summary>
    /// Contract implemented by each optimization module so patches, reload guards,
    /// settings updates, and per-frame hooks stay isolated and conflict-aware.
    /// </summary>
    public interface IOptimizationModule
    {
        string Name { get; }

        /// <summary>Register Harmony patches for this module (called once during Mod.OnLoad).</summary>
        void RegisterPatches(Harmony harmony, ConflictDetector conflicts);

        /// <summary>Called on every OnGamePreload (resets transient caches, re-applies disabled states).</summary>
        void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode);

        /// <summary>Called on every OnGameLoadingComplete (defends against CS2 reload system resurrection).</summary>
        void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode);

        /// <summary>Called whenever the user changes or applies mod settings.</summary>
        void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings);

        /// <summary>Called from OptimizerLifecycleSystem.OnUpdate (LateUpdate phase).</summary>
        void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings);

        /// <summary>Called during Mod.OnDispose to restore engine globals cleanly.</summary>
        void OnDispose();
    }
}
