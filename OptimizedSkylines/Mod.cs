using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Modules.Graphics;
using OptimizedSkylines.Modules.Pathfinding;
using OptimizedSkylines.Modules.Simulation;
using OptimizedSkylines.Modules.Tier0Fixes;
using OptimizedSkylines.Settings;
using Unity.Entities;

namespace OptimizedSkylines
{
    public sealed class Mod : IMod
    {
        public const string ModName = "Optimized Skylines Performance Mod";
        public const string HarmonyId = "com.optimizedskylines.mod";

        public static string VersionString { get; } =
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.0";

        public static ILog Log { get; } = LogManager
            .GetLogger(nameof(OptimizedSkylines))
            .SetShowsErrorsInUI(false);

        public static OptimizedSkylinesSettings Settings { get; private set; }
        public static ConflictDetector Conflicts { get; private set; }
        public static UpdateSystem GameUpdateSystem { get; private set; }
        public static OptimizerLifecycleSystem LifecycleSystem { get; private set; }

        public static bool IsActive => Settings != null && Settings.Enabled && Phase13.Suspended == null;
        internal static bool CpuActive => IsActive && Settings.CpuOptimizations;
        internal static bool GraphicsActive => IsActive && Settings.GpuOptimizations;

        private Harmony m_Harmony;
        private List<IOptimizationModule> m_Modules;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info($"Loading {ModName} v{VersionString}...");

            m_Modules = new List<IOptimizationModule>();
            GameUpdateSystem = updateSystem;
            Conflicts = new ConflictDetector();
            Conflicts.ScanLoadedAssemblies();

            Settings = new OptimizedSkylinesSettings(this);
            Settings.RegisterInOptionsUI();
            RegisterLocalesSafe(Settings);
            // A legacy file can omit every Balanced field. Preserve the serializer's comparison defaults.
            string settingsPath = Path.Combine(Colossal.PSI.Environment.EnvPath.kUserDataPath,
                "ModsSettings", nameof(OptimizedSkylines), nameof(OptimizedSkylines) + ".coc");
            bool fresh = !File.Exists(settingsPath) && !Array.Exists(Environment.GetCommandLineArgs(), a => a == "--benchmark");
            AssetDatabase.global.LoadSettings(nameof(OptimizedSkylines), Settings, new OptimizedSkylinesSettings(this));
            if (fresh) Settings.ApplyRecommendedPreset();
            if (!Phase13.Start(Settings, Conflicts)) return;

            BuildModuleList();

            m_Harmony = new Harmony(HarmonyId);
#if CSII_TOOLCHAIN
            UltraTrials.Apply(m_Harmony);
            EventTrials.Register(m_Harmony);
            RouteTrials.Register(m_Harmony);
            if (Phase12.Trade) LocalTrade.Register(m_Harmony);
            if (Phase12.Housing) HousingExchange.Register(m_Harmony);
            if (Phase12.Leisure) LocalLeisure.Register(m_Harmony);
            if (Phase12.Homes && typeof(GameSystemBase).Module.ModuleVersionId == new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d"))
                updateSystem.UpdateAt<HouseholdDetailSystem>(SystemUpdatePhase.GameSimulation);
#endif
            for (int i = 0; i < m_Modules.Count; i++)
            {
                try
                {
                    m_Modules[i].RegisterPatches(m_Harmony, Conflicts);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Module '{m_Modules[i].Name}' failed during RegisterPatches.");
                }
            }

            updateSystem.UpdateAt<OptimizerLifecycleSystem>(SystemUpdatePhase.LateUpdate);
            updateSystem.UpdateAt<PerformanceMenuSystem>(SystemUpdatePhase.UIUpdate);
            LifecycleSystem = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<OptimizerLifecycleSystem>();
            LifecycleSystem?.SetModules(m_Modules);

            Log.Info($"{ModName} v{VersionString} loaded with {m_Modules.Count} optimization modules.");
        }

        public void OnDispose()
        {
            Log.Info($"Disposing {ModName}...");

#if CSII_TOOLCHAIN
            if (Phase12.Leisure) LocalLeisure.Dispose();
            if (Phase12.Homes && World.DefaultGameObjectInjectionWorld is World world && world.IsCreated)
                world.GetExistingSystemManaged<HouseholdDetailSystem>()?.StopDetail();
#endif
            RuntimeOptions.EndQuality();
            if (m_Modules != null)
            {
                for (int i = 0; i < m_Modules.Count; i++)
                {
                    try
                    {
                        m_Modules[i].OnDispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Module '{m_Modules[i].Name}' failed during OnDispose: {ex.Message}");
                    }
                }
                m_Modules.Clear();
            }

            if (m_Harmony != null)
            {
                try
                {
                    m_Harmony.UnpatchAll(HarmonyId);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Harmony unpatch failed: {ex.Message}");
                }
                m_Harmony = null;
            }

            if (LifecycleSystem != null)
            {
                LifecycleSystem.Enabled = false;
                LifecycleSystem.SetModules(null);
                LifecycleSystem = null;
            }

            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }

            GameUpdateSystem = null;
            Phase13.Stop();
        }

        private void BuildModuleList()
        {
            if (m_Modules == null)
            {
                m_Modules = new List<IOptimizationModule>();
            }
            m_Modules.Clear();
            // Reset adaptive overrides before the graphics and simulation modules read them.
            m_Modules.Add(new PerformanceDiagnosticsModule());
            m_Modules.Add(new Tier0FixesModule());
            m_Modules.Add(new SimulationOptimizationModule());
            m_Modules.Add(new PathfindingOptimizationModule());
            m_Modules.Add(new GraphicsOptimizationModule());
        }

        private static void RegisterLocalesSafe(OptimizedSkylinesSettings settings)
        {
            var localizationManager = GameManager.instance?.localizationManager;
            if (localizationManager == null)
            {
                return;
            }

            var enSource = new SettingsLocale(settings);
            try
            {
                localizationManager.AddSource("en-US", enSource);
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to add en-US locale source: {ex.Message}");
            }

            // Fall back to English where no translation is available.
            try
            {
                foreach (string localeId in localizationManager.GetSupportedLocales())
                {
                    if (localeId == "en-US")
                    {
                        continue;
                    }
                    try
                    {
                        localizationManager.AddSource(localeId, string.Equals(localeId, "zh-HANT", StringComparison.OrdinalIgnoreCase)
                            ? new SettingsLocale(settings, traditionalChinese: true) : enSource);
                    }
                    catch
                    {
                        // Localization dictionary may be mutated concurrently during startup; ignore non-fatal races.
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to enumerate supported locales: {ex.Message}");
            }
        }
    }
}
