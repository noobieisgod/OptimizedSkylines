using System;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    /// <summary>
    /// Module 1 — Zero-trade-off vanilla 1.7.0f1 bug and waste fixes:
    /// Triggers/Chirps, Tutorials, UI Bindings, and Audio.
    /// </summary>
    public sealed class Tier0FixesModule : IOptimizationModule
    {
        public string Name => "Tier-0 Vanilla 1.7.0f1 Fixes";

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            TriggerChirpPatches.Register(harmony);
            TutorialPatches.Register(harmony);
            UIBindingPatches.Register(harmony);
            AudioPatches.Register(harmony);
            Phase10Audio.Register(harmony);
            if (Phase10.Audio || Phase10.School) Phase10Agents.Register(harmony);
        }

        public void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            TriggerChirpPatches.ResetState();
            TutorialPatches.OnGamePreload(host, purpose, mode);
            UIBindingPatches.ResetState();
            AudioPatches.OnGamePreload(host, purpose, mode);
        }

        public void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            TriggerChirpPatches.ResetState();
            TutorialPatches.OnGameLoaded(host, purpose, mode);
            UIBindingPatches.ResetState();
            AudioPatches.OnGameLoaded(host, purpose, mode);
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            TutorialPatches.OnSettingsApplied(host, settings);
            AudioPatches.OnSettingsApplied(settings);
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            TutorialPatches.OnLateUpdate(host, settings);
        }

        public void OnDispose()
        {
            TutorialPatches.OnDispose();
            TriggerChirpPatches.ResetState();
            UIBindingPatches.ResetState();
            AudioPatches.ResetState();
        }

        /// <summary>
        /// Safely compiles a zero-allocation Harmony FieldRef delegate after verifying field presence.
        /// Returns null and logs a warning if the field is missing or its type shifted.
        /// </summary>
        internal static AccessTools.FieldRef<TInstance, TField> CreateFieldRef<TInstance, TField>(
            string fieldName,
            string tag = null) where TInstance : class
        {
            string label = tag ?? $"{typeof(TInstance).Name}.{fieldName}";
            FieldInfo fi = HarmonyGuard.FindField(typeof(TInstance), fieldName, label);
            if (fi == null)
            {
                return null;
            }

            try
            {
                return AccessTools.FieldRefAccess<TInstance, TField>(fieldName);
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Reflect:{label}] Failed to bind FieldRef on {typeof(TInstance).FullName}.{fieldName}: {ex.Message}");
                return null;
            }
        }
    }
}
