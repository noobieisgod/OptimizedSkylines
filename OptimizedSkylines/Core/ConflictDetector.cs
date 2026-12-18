using System;
using System.Collections.Generic;
using System.Linq;

namespace OptimizedSkylines.Core
{
    /// <summary>
    /// Detects other loaded CS2 optimization mods at startup so Optimized Skylines
    /// automatically yields overlapping patches instead of double-patching or fighting.
    /// </summary>
    public sealed class ConflictDetector
    {
        public bool HasMapExtOrEconomyEx { get; private set; }
        public bool HasFpsLimiter { get; private set; }
        public bool HasTrafficSimulationAdjuster { get; private set; }
        public bool HasLiteBooster { get; private set; }
        public bool HasCitizenEntityCleaner { get; private set; }
        public bool HasLumina { get; private set; }
        internal bool HasBroadOptimizer { get; private set; }

        public IReadOnlyList<string> DetectedModNames => m_DetectedModNames;
        private readonly List<string> m_DetectedModNames = new List<string>();

        public string SummaryText => m_DetectedModNames.Count == 0
            ? "None detected"
            : string.Join(", ", m_DetectedModNames);

        public void ScanLoadedAssemblies()
        {
            m_DetectedModNames.Clear();
            HasMapExtOrEconomyEx = false;
            HasFpsLimiter = false;
            HasTrafficSimulationAdjuster = false;
            HasLiteBooster = false;
            HasCitizenEntityCleaner = false;
            HasLumina = false;
            HasBroadOptimizer = false;

            try
            {
                var assemblyNames = AppDomain.CurrentDomain
                    .GetAssemblies()
                    .Select(a => a.GetName().Name)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToList();

                // The game registers all enabled assets before calling each mod's OnLoad in turn.
                try
                {
                    var manager = Game.SceneFlow.GameManager.instance?.modManager;
                    if (manager != null)
                        assemblyNames.AddRange(manager.Where(m => m.asset.isRequired && m.asset.isMod)
                            .Select(m => m.name).Where(n => !string.IsNullOrEmpty(n)));
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn($"[ConflictDetector] Using loaded assemblies only. {ex.Message}");
                }

                foreach (string fullName in assemblyNames)
                {
                    string name = fullName.Split(',')[0].Trim();
                    if (IsBroadOptimizer(name))
                    {
                        HasBroadOptimizer = true;
                        AddOnce(name);
                    }
                    else if (name.IndexOf("MapExt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("EconomyEX", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        HasMapExtOrEconomyEx = true;
                        AddOnce("MapExt2/EconomyEX");
                    }
                    else if (name.Equals("FPS_Limiter", StringComparison.OrdinalIgnoreCase))
                    {
                        HasFpsLimiter = true;
                        AddOnce("FPS_Limiter");
                    }
                    else if (name.Equals("TrafficSimulationAdjuster", StringComparison.OrdinalIgnoreCase))
                    {
                        HasTrafficSimulationAdjuster = true;
                        AddOnce("TrafficSimulationAdjuster");
                    }
                    else if (name.IndexOf("LiteBooster", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        HasLiteBooster = true;
                        AddOnce("CS2LiteBooster");
                    }
                    else if (name.IndexOf("CitizenEntityCleaner", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             name.Equals("CitizenCleaner", StringComparison.OrdinalIgnoreCase))
                    {
                        HasCitizenEntityCleaner = true;
                        AddOnce("CitizenEntityCleaner");
                    }
                    else if (name.IndexOf("Lumina", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        HasLumina = true;
                        AddOnce("Lumina");
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[ConflictDetector] Assembly scan failed: {ex.Message}");
            }

            if (m_DetectedModNames.Count > 0)
            {
                Mod.Log.Info($"[ConflictDetector] Detected companion/overlapping mods: {SummaryText}. Overlapping hooks will automatically yield.");
            }
        }

        private static bool IsBroadOptimizer(string name) =>
            name.Equals("BigCityPerformance", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("UltraPerformanceMod", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("CS2PerformanceSuite", StringComparison.OrdinalIgnoreCase);

        private void AddOnce(string label)
        {
            if (!m_DetectedModNames.Contains(label))
            {
                m_DetectedModNames.Add(label);
            }
        }
    }
}
