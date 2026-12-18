using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using Game.UI.Localization;
using OptimizedSkylines.Modules.Diagnostics;

namespace OptimizedSkylines.Settings
{
    public enum DemandCadenceMode
    {
        Vanilla16 = 16,
        Balanced64 = 64,
        Performance128 = 128
    }

    public enum CellMapThrottleMode
    {
        Vanilla1x = 1,
        Balanced2x = 2,
        Aggressive4x = 4
    }

    public enum PathfindWorkerMode
    {
        Vanilla50Percent = 0,
        Balanced75Percent = 1,
        MaxMinusOne = 2,
        ReserveWorkers = 3
    }

    // Zero preserves the original behavior of an existing SmoothJobSearch opt-in.
    public enum JobSpreadMode
    {
        AllSpeeds32, OnlyAtOne32, AllSpeeds24, AdaptiveAtOne, OnlyAtOne48
    }

    public enum ShaderTierMode
    {
        Vanilla = 0,
        High = 1,
        Medium = 2,
        Low = 3
    }

    [FileLocation("ModsSettings/OptimizedSkylines/OptimizedSkylines")]
    [SettingsUITabOrder(GeneralTab, FixesTab, SimulationTab, GraphicsTab)]
    [SettingsUIGroupOrder(
        PresetsGroup, GeneralGroup, StatusGroup, DiagnosticsGroup,
        TriggerUiFixesGroup, AudioSimFixesGroup,
        CadenceGroup, PathfindingGroup,
        ComputeGroup, ShadowsGroup, FpsLimiterGroup)]
    [SettingsUIShowGroupName(
        PresetsGroup, GeneralGroup, StatusGroup, DiagnosticsGroup,
        TriggerUiFixesGroup, AudioSimFixesGroup,
        CadenceGroup, PathfindingGroup,
        ComputeGroup, ShadowsGroup, FpsLimiterGroup)]
    public sealed class OptimizedSkylinesSettings : ModSetting
    {
        public const string GeneralTab = "General";
        public const string FixesTab = "Fixes";
        public const string SimulationTab = "Simulation";
        public const string GraphicsTab = "Graphics";

        public const string PresetsGroup = "Presets";
        public const string GeneralGroup = "General";
        public const string StatusGroup = "Status";
        public const string DiagnosticsGroup = "Diagnostics";
        public const string TriggerUiFixesGroup = "TriggerUiFixes";
        public const string AudioSimFixesGroup = "AudioSimFixes";
        public const string CadenceGroup = "Cadence";
        public const string PathfindingGroup = "Pathfinding";
        public const string ComputeGroup = "Compute";
        public const string ShadowsGroup = "Shadows";
        public const string FpsLimiterGroup = "FpsLimiter";

        public OptimizedSkylinesSettings(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        // -----------------------------------------------------------------
        // GENERAL TAB — Presets & Global Controls
        // -----------------------------------------------------------------

        [SettingsUIButton]
        [SettingsUIButtonGroup("PresetButtons")]
        [SettingsUISection(GeneralTab, PresetsGroup)]
        public bool ApplyRecommendedButton
        {
            set
            {
                ApplyRecommendedPreset();
                ApplyAndSave();
            }
        }

        [SettingsUIButton]
        [SettingsUIButtonGroup("PresetButtons")]
        [SettingsUISection(GeneralTab, PresetsGroup)]
        public bool ApplySafePresetButton
        {
            set
            {
                ApplySafePreset();
                ApplyAndSave();
            }
        }

        [SettingsUIButton]
        [SettingsUIButtonGroup("PresetButtons")]
        [SettingsUISection(GeneralTab, PresetsGroup)]
        public bool ApplyBalancedPresetButton
        {
            set
            {
                ApplyBalancedPreset();
                ApplyAndSave();
            }
        }

        [SettingsUIButton]
        [SettingsUIButtonGroup("PresetButtons")]
        [SettingsUISection(GeneralTab, PresetsGroup)]
        public bool ApplyPerformancePresetButton
        {
            set
            {
                ApplyPerformancePreset();
                ApplyAndSave();
            }
        }

        [SettingsUIButton]
        [SettingsUIButtonGroup("PresetButtons")]
        [SettingsUISection(GeneralTab, PresetsGroup)]
        public bool ApplyMegacityPresetButton
        {
            set
            {
                ApplyMegacityPreset();
                ApplyAndSave();
            }
        }

        [SettingsUISection(GeneralTab, GeneralGroup)]
        public bool Enabled { get; set; }

        [SettingsUISection(GeneralTab, GeneralGroup)]
        public bool CpuOptimizations { get; set; }

        [SettingsUISection(GeneralTab, GeneralGroup)]
        public bool GpuOptimizations { get; set; }

        internal bool CpuActive => Enabled && CpuOptimizations;
        internal bool GraphicsActive => Enabled && GpuOptimizations;

        [SettingsUISection(GeneralTab, GeneralGroup)]
        public bool VerboseLogging { get; set; }

        [SettingsUIButton]
        [SettingsUISection(GeneralTab, GeneralGroup)]
        public bool ResetDefaultsButton
        {
            set
            {
                SetDefaults();
                ApplyRecommendedPreset();
                ApplyAndSave();
            }
        }

        [SettingsUISection(GeneralTab, StatusGroup)]
        public string ActivePresetLabel => Phase13Recommended ? Phase13.Suspended ?? Phase13.Status :
            Phase13.Suspended == null ? ActivePresetName : ActivePresetName + " (restart required)";

        [SettingsUISection(GeneralTab, StatusGroup)]
        public string DetectedConflictsDisplay => Mod.Conflicts?.SummaryText ?? "Not scanned";

        [SettingsUISection(GeneralTab, StatusGroup)]
        public string VersionDisplay => Mod.VersionString;

        [SettingsUISection(GeneralTab, DiagnosticsGroup)]
        public bool EnablePerformanceProfiler { get; set; }

        [SettingsUISection(GeneralTab, DiagnosticsGroup)]
        public bool EnableAdaptiveTuning { get; set; }

        [SettingsUISlider(min = 20f, max = 120f, step = 5f, unit = Unit.kInteger)]
        [SettingsUISection(GeneralTab, DiagnosticsGroup)]
        public int AdaptiveTargetFps { get; set; }

        [SettingsUISection(GeneralTab, DiagnosticsGroup)]
        [SettingsUIMultilineText]
        [SettingsUIDisplayName(typeof(OptimizedSkylinesSettings), nameof(GetPerformanceSnapshot))]
        public string PerformanceSnapshot => PerformanceDiagnosticsModule.Snapshot;
        public LocalizedString GetPerformanceSnapshot() => LocalizedString.Value(PerformanceSnapshot);

        [SettingsUIButton]
        [SettingsUISection(GeneralTab, DiagnosticsGroup)]
        public bool LogPerformanceSnapshot
        {
            set => Mod.Log.Info(PerformanceDiagnosticsModule.Snapshot);
        }

        [SettingsUIHidden]
        public string ActivePresetName { get; set; } = "Balanced";

        [SettingsUIHidden]
        public bool Phase13Recommended { get; set; }

        // -----------------------------------------------------------------
        // FIXES TAB — Zero-Trade-Off Vanilla 1.7.0f1 Bug & Waste Fixes
        // -----------------------------------------------------------------

        [SettingsUISection(FixesTab, TriggerUiFixesGroup)]
        public bool FixTriggerAndChirpWaste { get; set; }

        [SettingsUISection(FixesTab, TriggerUiFixesGroup)]
        public bool FixTutorialOverhead { get; set; }

        [SettingsUISection(FixesTab, TriggerUiFixesGroup)]
        public bool FixToolbarPopulationCache { get; set; }

        [SettingsUISection(FixesTab, TriggerUiFixesGroup)]
        public bool FixUIUnthrottledBindings { get; set; }

        [SettingsUISection(FixesTab, AudioSimFixesGroup)]
        public bool FixAudioOverhead { get; set; }

        [SettingsUISection(FixesTab, AudioSimFixesGroup)]
        public bool DisableDeadNetUpkeepSystem { get; set; }

        [SettingsUISection(FixesTab, AudioSimFixesGroup)]
        public bool FixVirtualRideSyncSpike { get; set; }

        [SettingsUISection(FixesTab, AudioSimFixesGroup)]
        public bool FixServiceAndUtilityFeeBugs { get; set; }

        [SettingsUISection(FixesTab, AudioSimFixesGroup)]
        public bool FixUpscalerFilterSwap { get; set; }

        // -----------------------------------------------------------------
        // SIMULATION TAB — CPU Cadence & Pathfinding
        // -----------------------------------------------------------------

        [SettingsUISection(SimulationTab, CadenceGroup)]
        public DemandCadenceMode DemandCountingCadence { get; set; }

        [SettingsUISection(SimulationTab, CadenceGroup)]
        public bool ThrottleCosmeticSurfaces { get; set; }

        [SettingsUISection(SimulationTab, CadenceGroup)]
        public bool ThrottleRedundantSweeps { get; set; }

        [SettingsUISection(SimulationTab, CadenceGroup)]
        public CellMapThrottleMode SlowCellMapThrottle { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool SpreadPathfindQueues { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public PathfindWorkerMode PathfindWorkers { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool SmoothJobSearch { get; set; }

        // Wait for registration on a classic startup. Isolated presets have their own spread and budget.
        internal bool CanSmoothJobSearch => SmoothJobSearch && (!Phase13Recommended || Phase13.PresetControls);

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public JobSpreadMode JobSearchMode { get; set; }

        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public bool ReduceSunShadowMap { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool ReduceFogBudget { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool EnablePathfindMaxCostCeiling { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool LimitPathfindCandidates { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool ReuseVacancies { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool ReuseHousingInputs { get; set; }

        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public bool ReuseSellerStock { get; set; }

        [SettingsUISection(SimulationTab, CadenceGroup)]
        public bool FilterEconomicJobs { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool DispatchPrepareEarly { get; set; }

        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public bool TrimOuterShadows { get; set; }

        [SettingsUISlider(min = 128f, max = 1280f, step = 64f, unit = Unit.kInteger)]
        [SettingsUISection(SimulationTab, PathfindingGroup)]
        public int HomelessSeekerCap { get; set; }

        // -----------------------------------------------------------------
        // GRAPHICS TAB — GPU Compute, Shadows & FPS Limiter
        // -----------------------------------------------------------------

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool PauseFreezeWaterCompute { get; set; }

        [SettingsUISlider(min = 1f, max = 4f, step = 1f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public int UnpausedWaterThrottle { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool DirtyGateTerrainDownsample { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool GateSnowComputeInDryWeather { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool CacheTwilightLutBlend { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool PauseGateWaterQueries { get; set; }

        [SettingsUISection(GraphicsTab, ComputeGroup)]
        public bool OptimizeAnimationDetail { get; set; }

        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public bool EnableInterleavedShadowCascades { get; set; }

        internal const int MinShadowLodBias = -18;

        [SettingsUISlider(min = MinShadowLodBias, max = 0f, step = 1f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public int ShadowLodBias { get; set; }

        [SettingsUISlider(min = 2f, max = 4f, step = 1f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public int CascadeShadowSplitCount { get; set; }

        [SettingsUISlider(min = 1000f, max = 14000f, step = 500f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public int MaxShadowDistance { get; set; }

        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public bool DisableLodCrossFade { get; set; }

        [SettingsUISection(GraphicsTab, ShadowsGroup)]
        public ShaderTierMode ShaderQualityOverride { get; set; }

        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        public bool LimitMenuFps { get; set; }

        [SettingsUISlider(min = 15f, max = 240f, step = 5f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        [SettingsUIDisableByCondition(typeof(OptimizedSkylinesSettings), nameof(IsMenuFpsDisabled))]
        public int MenuFpsLimit { get; set; }
        public bool IsMenuFpsDisabled() => !LimitMenuFps;

        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        public bool LimitPausedFps { get; set; }

        [SettingsUISlider(min = 15f, max = 240f, step = 5f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        [SettingsUIDisableByCondition(typeof(OptimizedSkylinesSettings), nameof(IsPausedFpsDisabled))]
        public int PausedFpsLimit { get; set; }
        public bool IsPausedFpsDisabled() => !LimitPausedFps;

        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        public bool LimitInGameFps { get; set; }

        [SettingsUISlider(min = 20f, max = 240f, step = 5f, unit = Unit.kInteger)]
        [SettingsUISection(GraphicsTab, FpsLimiterGroup)]
        [SettingsUIDisableByCondition(typeof(OptimizedSkylinesSettings), nameof(IsInGameFpsDisabled))]
        public int InGameFpsLimit { get; set; }
        public bool IsInGameFpsDisabled() => !LimitInGameFps;

        // -----------------------------------------------------------------
        // Presets & Lifecycle
        // -----------------------------------------------------------------

        public override void SetDefaults()
        {
            Enabled = true;
            CpuOptimizations = GpuOptimizations = true;
            VerboseLogging = false;
            EnablePerformanceProfiler = false;
            EnableAdaptiveTuning = false;
            AdaptiveTargetFps = 45;
            ApplyBalancedPreset();
        }

        public void ApplySafePreset()
        {
            LimitPathfindCandidates = false;
            OptimizeAnimationDetail = false;
            ActivePresetName = "Safe Fixes Only";
            EnableAllZeroTradeOffFixes();

            DemandCountingCadence = DemandCadenceMode.Vanilla16;
            ThrottleCosmeticSurfaces = false;
            ThrottleRedundantSweeps = true;
            SlowCellMapThrottle = CellMapThrottleMode.Vanilla1x;

            SpreadPathfindQueues = true;
            PathfindWorkers = PathfindWorkerMode.Vanilla50Percent;
            EnablePathfindMaxCostCeiling = true;
            HomelessSeekerCap = 1280;

            PauseFreezeWaterCompute = true;
            UnpausedWaterThrottle = 1;
            DirtyGateTerrainDownsample = true;
            GateSnowComputeInDryWeather = true;
            CacheTwilightLutBlend = true;
            PauseGateWaterQueries = true;

            EnableInterleavedShadowCascades = false;
            ShadowLodBias = 0;
            CascadeShadowSplitCount = 4;
            MaxShadowDistance = 14000;
            DisableLodCrossFade = false;
            ShaderQualityOverride = ShaderTierMode.Vanilla;

            LimitMenuFps = true;
            MenuFpsLimit = 60;
            LimitPausedFps = false;
            PausedFpsLimit = 30;
            LimitInGameFps = false;
            InGameFpsLimit = 60;
        }

        public void ApplyBalancedPreset()
        {
            LimitPathfindCandidates = false;
            OptimizeAnimationDetail = true;
            ActivePresetName = "Balanced";
            EnableAllZeroTradeOffFixes();

            DemandCountingCadence = DemandCadenceMode.Balanced64;
            ThrottleCosmeticSurfaces = true;
            ThrottleRedundantSweeps = true;
            SlowCellMapThrottle = CellMapThrottleMode.Balanced2x;

            SpreadPathfindQueues = true;
            PathfindWorkers = PathfindWorkerMode.Vanilla50Percent;
            EnablePathfindMaxCostCeiling = true;
            HomelessSeekerCap = 512;

            PauseFreezeWaterCompute = true;
            UnpausedWaterThrottle = 1;
            DirtyGateTerrainDownsample = true;
            GateSnowComputeInDryWeather = true;
            CacheTwilightLutBlend = true;
            PauseGateWaterQueries = true;

            EnableInterleavedShadowCascades = false;
            ShadowLodBias = -1;
            CascadeShadowSplitCount = 4;
            MaxShadowDistance = 6000;
            DisableLodCrossFade = false;
            ShaderQualityOverride = ShaderTierMode.Vanilla;

            LimitMenuFps = true;
            MenuFpsLimit = 60;
            LimitPausedFps = false;
            PausedFpsLimit = 30;
            LimitInGameFps = false;
            InGameFpsLimit = 60;
        }

        public void ApplyPerformancePreset()
        {
            LimitPathfindCandidates = true;
            OptimizeAnimationDetail = true;
            ActivePresetName = "Performance";
            EnableAllZeroTradeOffFixes();

            DemandCountingCadence = DemandCadenceMode.Performance128;
            ThrottleCosmeticSurfaces = true;
            ThrottleRedundantSweeps = true;
            SlowCellMapThrottle = CellMapThrottleMode.Balanced2x;

            SpreadPathfindQueues = true;
            PathfindWorkers = PathfindWorkerMode.Vanilla50Percent;
            EnablePathfindMaxCostCeiling = true;
            HomelessSeekerCap = 384;

            PauseFreezeWaterCompute = true;
            UnpausedWaterThrottle = 2;
            DirtyGateTerrainDownsample = true;
            GateSnowComputeInDryWeather = true;
            CacheTwilightLutBlend = true;
            PauseGateWaterQueries = true;

            EnableInterleavedShadowCascades = false;
            ShadowLodBias = -2;
            CascadeShadowSplitCount = 4;
            MaxShadowDistance = 4000;
            DisableLodCrossFade = true;
            ShaderQualityOverride = ShaderTierMode.Vanilla;

            LimitMenuFps = true;
            MenuFpsLimit = 30;
            LimitPausedFps = true;
            PausedFpsLimit = 30;
            LimitInGameFps = false;
            InGameFpsLimit = 60;
        }

        internal void ApplyRecommendedPreset()
        {
            ApplyPerformancePreset();
            ApplyCitySettings(recommended: true);
            Phase13Recommended = true;
            ActivePresetName = "Recommended";
            LimitMenuFps = LimitPausedFps = LimitInGameFps = false;
        }

        internal void ApplyCitySettings(bool recommended = false)
        {
            DisableLodCrossFade = false;
            LimitPathfindCandidates = false;
            EnablePathfindMaxCostCeiling = false;
            HomelessSeekerCap = 1280;
            UnpausedWaterThrottle = 1;
            DemandCountingCadence = DemandCadenceMode.Vanilla16;
            SlowCellMapThrottle = CellMapThrottleMode.Vanilla1x;
            ThrottleRedundantSweeps = false;
            if (recommended)
            {
                ShadowLodBias = -12;
                MaxShadowDistance = 1500;
                SmoothJobSearch = true;
                JobSearchMode = JobSpreadMode.OnlyAtOne48;
            }
        }

        public void ApplyMegacityPreset()
        {
            LimitPathfindCandidates = true;
            OptimizeAnimationDetail = true;
            ActivePresetName = "Megacity (Max Throughput)";
            EnableAllZeroTradeOffFixes();

            DemandCountingCadence = DemandCadenceMode.Performance128;
            ThrottleCosmeticSurfaces = true;
            ThrottleRedundantSweeps = true;
            SlowCellMapThrottle = CellMapThrottleMode.Aggressive4x;

            SpreadPathfindQueues = true;
            PathfindWorkers = PathfindWorkerMode.Balanced75Percent;
            EnablePathfindMaxCostCeiling = true;
            HomelessSeekerCap = 256;

            PauseFreezeWaterCompute = true;
            UnpausedWaterThrottle = 3;
            DirtyGateTerrainDownsample = true;
            GateSnowComputeInDryWeather = true;
            CacheTwilightLutBlend = true;
            PauseGateWaterQueries = true;

            EnableInterleavedShadowCascades = false;
            ShadowLodBias = -3;
            CascadeShadowSplitCount = 3;
            MaxShadowDistance = 2500;
            DisableLodCrossFade = true;
            ShaderQualityOverride = ShaderTierMode.Medium;

            LimitMenuFps = true;
            MenuFpsLimit = 30;
            LimitPausedFps = true;
            PausedFpsLimit = 30;
            LimitInGameFps = true;
            InGameFpsLimit = 45;
        }

        private void EnableAllZeroTradeOffFixes()
        {
            Phase13Recommended = false;
            // Opt-in until the matched performance and simulation checks are complete.
            ReuseVacancies = false;
            SmoothJobSearch = false;
            JobSearchMode = JobSpreadMode.AllSpeeds32;
            ReduceSunShadowMap = false;
            ReduceFogBudget = false;
            ReuseHousingInputs = false;
            ReuseSellerStock = false;
            FilterEconomicJobs = false;
            DispatchPrepareEarly = false;
            TrimOuterShadows = false;
            FixTriggerAndChirpWaste = true;
            FixTutorialOverhead = true;
            FixToolbarPopulationCache = true;
            FixUIUnthrottledBindings = true;
            FixAudioOverhead = true;
            DisableDeadNetUpkeepSystem = true;
            FixVirtualRideSyncSpike = true;
            FixServiceAndUtilityFeeBugs = true;
            FixUpscalerFilterSwap = true;
        }

        public override void Apply()
        {
            base.Apply();
            Mod.LifecycleSystem?.MarkSettingsDirty();
        }
    }
}
