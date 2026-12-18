using System.Collections.Generic;
using Colossal;

namespace OptimizedSkylines.Settings
{
    internal sealed class SettingsLocale : IDictionarySource
    {
        private readonly OptimizedSkylinesSettings m_Setting;

        private readonly bool m_TraditionalChinese;

        public SettingsLocale(OptimizedSkylinesSettings setting, bool traditionalChinese = false)
        {
            m_Setting = setting;
            m_TraditionalChinese = traditionalChinese;
        }

        private string T(string english, string traditional) => m_TraditionalChinese ? traditional : english;

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), Mod.ModName },
                { "OptimizedSkylines.title", T("Optimized Skylines", "天際線效能最佳化") },
                { "OptimizedSkylines.cpu", T("CPU optimizations", "CPU 最佳化") },
                { "OptimizedSkylines.gpu", T("GPU optimizations", "GPU 最佳化") },
                { "OptimizedSkylines.cpuHint", T("Simulation, pathfinding, audio and UI", "模擬、路徑搜尋、音效與介面") },
                { "OptimizedSkylines.gpuHint", T("Rendering, animation and FPS limits", "渲染、動畫與幀率限制") },
                { "OptimizedSkylines.off", T("Off", "關閉") },
                { "OptimizedSkylines.on", T("On", "開啟") },
                { "OptimizedSkylines.disabled", T("Enable the mod in Options to use these controls.", "請先在選項中啟用本模組。") },
                { "OptimizedSkylines.close", T("Close", "關閉") },

                // Tabs
                { m_Setting.GetOptionTabLocaleID(OptimizedSkylinesSettings.GeneralTab), T("General", "一般") },
                { m_Setting.GetOptionTabLocaleID(OptimizedSkylinesSettings.FixesTab), T("Bug Fixes", "錯誤修正") },
                { m_Setting.GetOptionTabLocaleID(OptimizedSkylinesSettings.SimulationTab), T("Simulation & Pathfinding", "模擬與路徑搜尋") },
                { m_Setting.GetOptionTabLocaleID(OptimizedSkylinesSettings.GraphicsTab), T("Graphics & FPS", "畫面與幀率") },

                // Groups
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.PresetsGroup), T("One-Click Presets", "快速套用預設") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.DiagnosticsGroup), T("Performance Diagnostics", "效能診斷") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.GeneralGroup), T("Master Controls", "基本設定") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.StatusGroup), T("Diagnostics & Compatibility", "狀態與相容性") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.TriggerUiFixesGroup), T("Triggers, Tutorials & UI Fixes", "觸發事件、教學與介面") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.AudioSimFixesGroup), T("Audio, Engine & Simulation Fixes", "音效、引擎與模擬") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.CadenceGroup), T("Simulation updates", "模擬更新頻率") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.PathfindingGroup), T("Pathfinding", "路徑搜尋與負載分配") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.ComputeGroup), T("GPU work", "GPU 運算") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.ShadowsGroup), T("Shadows and rendering", "陰影與渲染") },
                { m_Setting.GetOptionGroupLocaleID(OptimizedSkylinesSettings.FpsLimiterGroup), T("Frame limits", "幀率限制") },

                // General tab
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ApplyRecommendedButton)), T("Recommended", "推薦") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ApplyRecommendedButton)), T("The default for new installs. Reduces distant shadows, skips offscreen clouds and checks nearby jobs first. Commuting can change. Restart after switching presets.", "降低陰影細節，略過視野外的雲，優先搜尋附近職缺。通勤模式可能改變。切換預設後請重新啟動遊戲。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ApplySafePresetButton)), T("Safe Fixes", "保守修正") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ApplySafePresetButton)), T("Includes bug fixes, fee corrections, and pause-time compute savings.", "修正程式錯誤和費用計算，並減少暫停時的運算。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ApplyBalancedPresetButton)), T("Balanced", "平衡") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ApplyBalancedPresetButton)), T("Reduces selected demand update rates and shadow detail. Uses the normal pathfinding worker limit.", "降低部分需求的更新頻率和陰影細節，維持原版路徑搜尋執行緒上限。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ApplyPerformancePresetButton)), T("Performance", "效能") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ApplyPerformancePresetButton)), T("Limits destination candidates, lowers shadow detail and uses half-rate water updates. Can change city outcomes.", "限制目的地候選數，降低陰影細節，並將水流更新頻率減半。可能影響城市發展。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ApplyMegacityPresetButton)), T("Megacity", "超大型城市") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ApplyMegacityPresetButton)), T("Uses more pathfinding workers, slower grid updates, three shadow cascades, Medium shaders and a 45 FPS cap. Can make rendering slower.", "增加路徑搜尋執行緒，降低網格更新頻率，使用三層陰影與中等著色器品質，遊戲中上限為 45 FPS。") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.Enabled)), T("Enable Optimized Skylines Performance Mod", "啟用 Optimized Skylines Performance Mod") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.CpuOptimizations)), T("CPU optimizations", "CPU 最佳化") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.CpuOptimizations)), T("Apply simulation, pathfinding, audio and interface changes. Turning this off keeps your individual settings.", "套用模擬、路徑搜尋、音效與介面調整。關閉時會保留各項設定。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.GpuOptimizations)), T("GPU optimizations", "GPU 最佳化") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.GpuOptimizations)), T("Apply rendering, animation and frame rate controls. Turning this off keeps your individual settings.", "套用渲染、動畫與幀率控制。關閉時會保留各項設定。") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.Enabled)), T("Master switch to enable or temporarily bypass all runtime optimizations.", "控制執行中的最佳化功能。切換預設後請重新啟動遊戲。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.VerboseLogging)), T("Verbose Diagnostic Logging", "詳細診斷紀錄") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.VerboseLogging)), T("Logs every applied patch, cadence change, and conflict yield to Logs/OptimizedSkylines.log.", "將修正、更新頻率和相容性處理寫入 Logs/OptimizedSkylines.log。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ResetDefaultsButton)), T("Reset to Recommended", "還原推薦設定") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ResetDefaultsButton)), T("Restores the fresh-install settings. Restart the game to reload all optimizations.", "還原首次安裝的設定。請重新啟動遊戲以載入所有最佳化功能。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ActivePresetLabel)), T("Preset and status", "最近套用的預設") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.EnablePerformanceProfiler)), T("Performance Profiler", "效能分析") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.EnablePerformanceProfiler)), T("Samples frame timing, delivered simulation ticks, and the most expensive ECS updates in the current city.", "記錄每幀耗時、模擬進度和耗時最長的系統。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.EnableAdaptiveTuning)), T("Adaptive Tuning", "自動調整") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.EnableAdaptiveTuning)), T("Adjusts detail, UI refresh, or demand cadence when a measured bottleneck persists. Also enables sampling.", "持續偵測到瓶頸時，自動調整細節、介面或需求更新頻率。開啟後也會啟用分析。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.AdaptiveTargetFps)), T("Adaptive FPS Target", "目標幀率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.AdaptiveTargetFps)), T("Frame budget for diagnostics and tuning. The game frame limiter or VSync can lower the effective target.", "用於診斷和自動調整。垂直同步或幀率上限可能降低實際目標。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.PerformanceSnapshot)), T("Latest Performance Sample", "最近的效能樣本") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.LogPerformanceSnapshot)), T("Log Performance Sample", "記錄效能樣本") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.LogPerformanceSnapshot)), T("Writes the latest sample to OptimizedSkylines.log.", "將最近的樣本寫入 OptimizedSkylines.log。") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ActivePresetLabel)), T("The most recently selected one-click preset.", "最近選擇的預設與啟用狀態。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DetectedConflictsDisplay)), T("Related mods", "偵測到的相關模組") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DetectedConflictsDisplay)), T("Detected at startup. Recommended suspends itself if it detects a known conflict.", "啟動時偵測到的相關模組。若功能衝突，推薦預設可能暫停啟用。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.VersionDisplay)), T("Mod Version", "模組版本") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.VersionDisplay)), T("Installed version of Optimized Skylines Performance Mod.", "目前安裝的 Optimized Skylines Performance Mod 版本。") },

                // Fixes tab
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixTriggerAndChirpWaste)), T("Reduce trigger and Chirper stalls", "減少事件與啾啾造成的卡頓") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixTriggerAndChirpWaste)), T("Fixes missing early-return in TriggerSystem and stops CreateChirpSystem, NotificationTriggerSystem, RadioTagSystem, and LifePathEventSystem from copying all citizens/icons on empty frames.", "當沒有待處理的事件或訊息時，略過不必要的掃描。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixTutorialOverhead)), T("Avoid repeated tutorial updates", "修正教學重複儲存") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixTutorialOverhead)), T("Fixes GameTutorialsUISystem's runaway per-frame Cohtml serialization bug and disables idle tutorial ECS systems whenever tutorials are turned off.", "避免反覆寫入教學狀態，關閉教學時減少閒置運算。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixToolbarPopulationCache)), T("Cache Toolbar Population Delta", "快取工具列人口變化") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixToolbarPopulationCache)), T("Caches ToolbarBottomUISystem's population delta until CityStatisticsSystem records a new sample (once per 8,192 ticks) instead of copying full city history every frame.", "只在城市統計資料更新時重新計算人口變化。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixUIUnthrottledBindings)), T("Reduce panel refresh frequency", "降低介面更新頻率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixUIUnthrottledBindings)), T("Throttles ProductionCompanyUISystem, LineVisualizerSection, Budget/Taxation/ServiceBudget/LeisureDistrictEconomy panels, and infoview Modified bypass spikes.", "減少生產、預算、稅收與服務面板的重複更新。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixAudioOverhead)), T("Reduce audio updates", "調整天氣音效與音訊更新") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixAudioOverhead)), T("Enforces WeatherAudioSystem's ignored 16-frame interval, throttles AudioGroupingSystem & SFXCullingSystem, and skips AudioManager sync when muted.", "減少天氣、音效與廣播的重複運算。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DisableDeadNetUpkeepSystem)), T("Disable Dead NetUpkeepSystem", "停用閒置的路網維護系統") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DisableDeadNetUpkeepSystem)), T("Disables vanilla NetUpkeepSystem, which iterates net edges and discards its local result.", "停用原版中沒有實際作用的 NetUpkeepSystem。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixVirtualRideSyncSpike)), T("Reduce amusement ride stalls", "減少遊樂設施同步等待") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixVirtualRideSyncSpike)), T("Prevents VirtualAmusementRideCartSpawnSystem from pushing empty pathfind queues and stalling on RW buffers every 16 frames when rides already have live carts.", "沒有載具要產生時，略過主執行緒等待和空白路徑請求。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixServiceAndUtilityFeeBugs)), T("Correct service and utility fees", "修正服務與公用事業費用") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixServiceAndUtilityFeeBugs)), T("Charges eligible garbage facilities instead of destroyed ones. Also avoids redundant service fee synchronization.", "修正垃圾處理設施的計費條件，避免多餘的同步等待。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FixUpscalerFilterSwap)), T("Fix Swapped CAS / TAAU Dynamic Resolution Filters", "修正 CAS 與 TAAU 對應") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FixUpscalerFilterSwap)), T("Fixes vanilla AdaptiveDynamicResolutionScale mapping ContrastAdaptiveSharpen to TAAU and vice versa.", "修正原版動態解析度將 CAS 與 TAAU 對調的問題。") },

                // Simulation tab
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DemandCountingCadence)), T("Demand & City-Count System Interval", "需求與城市統計更新間隔") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DemandCountingCadence)), T("Slows selected demand and counting systems. Workplace and household updates retain their normal schedules. Demand can react later.", "降低部分需求和統計的更新頻率。職缺與家庭統計維持原速。需求反應可能延遲。") },
                { m_Setting.GetEnumValueLocaleID(DemandCadenceMode.Vanilla16), T("Vanilla (16 ticks)", "原版（16 刻）") },
                { m_Setting.GetEnumValueLocaleID(DemandCadenceMode.Balanced64), T("Balanced (64 ticks)", "平衡（64 刻）") },
                { m_Setting.GetEnumValueLocaleID(DemandCadenceMode.Performance128), T("Performance (128 ticks)", "效能（128 刻）") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ThrottleCosmeticSurfaces)), T("Reduce Dirt Update Frequency", "降低髒污更新頻率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ThrottleCosmeticSurfaces)), T("Reduces dirt updates from every 256 to every 1024 ticks. Wetness and snow accumulation continue at the game rate.", "每 1,024 刻更新一次髒污。潮濕與積雪維持原速。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ThrottleRedundantSweeps)), T("Reduce repeated city scans", "減少重複掃描") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ThrottleRedundantSweeps)), T("Updates telecom efficiency, street lights and city inventory less frequently.", "降低電信效率、路燈與城市庫存的更新頻率。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.SlowCellMapThrottle)), T("Grid and Modifier Update Interval", "網格與修正值更新間隔") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.SlowCellMapThrottle)), T("Reduces update frequency for selected coverage, population, density and modifier systems. Wind simulation keeps its normal rate.", "降低部分服務涵蓋、人口、密度與修正值的更新頻率。風力模擬維持原速。") },
                { m_Setting.GetEnumValueLocaleID(CellMapThrottleMode.Vanilla1x), T("Vanilla (1x)", "原版（1 倍）") },
                { m_Setting.GetEnumValueLocaleID(CellMapThrottleMode.Balanced2x), T("Balanced (2x)", "平衡（2 倍）") },
                { m_Setting.GetEnumValueLocaleID(CellMapThrottleMode.Aggressive4x), T("Aggressive (4x)", "積極（4 倍）") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.SpreadPathfindQueues)), T("Spread pathfinding requests", "分散路徑搜尋請求") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.SpreadPathfindQueues)), T("Distributes bursts of requests across multiple frames to reduce spikes in CPU work.", "將集中送出的請求分散到多個畫面更新，減少瞬間負載。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.PathfindWorkers)), T("Pathfinding Worker Thread Allocation", "路徑搜尋執行緒") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.PathfindWorkers)), T("Sets the normal pathfinding worker limit. Lower limits may leave more capacity for rendering but slow route completion. High-priority work can exceed this limit.", "降低上限可保留更多資源給渲染，但路徑搜尋可能變慢。高優先度工作可超出上限。") },
                { m_Setting.GetEnumValueLocaleID(PathfindWorkerMode.ReserveWorkers), T("Reserve capacity (37.5% workers, experimental)", "保留資源（37.5%，實驗性）") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.SmoothJobSearch)), T("Spread job searches", "分散求職搜尋") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.SmoothJobSearch)), T("Turn off to use the original 16 ticks. A wider spread can delay search results.", "關閉時使用原版的 16 刻。較長的間隔可能延後求職結果。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.JobSearchMode)), T("Job Search Spread Mode", "求職搜尋模式") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.JobSearchMode)), T("Recommended spreads requests across 48 ticks at 1× and allows 64 ticks for routing after the final release. Adaptive adjusts to bursts at 1×.", "推薦設定在 1 倍速下分散到 48 刻，最晚送出後保留 64 刻供路徑運算。") },
                { m_Setting.GetEnumValueLocaleID(JobSpreadMode.AllSpeeds32), T("32 ticks at all speeds", "所有速度均為 32 刻") },
                { m_Setting.GetEnumValueLocaleID(JobSpreadMode.OnlyAtOne32), T("32 ticks at 1× only", "僅 1 倍速使用 32 刻") },
                { m_Setting.GetEnumValueLocaleID(JobSpreadMode.AllSpeeds24), T("24 ticks at all speeds", "所有速度均為 24 刻") },
                { m_Setting.GetEnumValueLocaleID(JobSpreadMode.AdaptiveAtOne), T("Adaptive 16–32 ticks at 1× only", "僅 1 倍速自動調整為 16 至 32 刻") },
                { m_Setting.GetEnumValueLocaleID(JobSpreadMode.OnlyAtOne48), T("48 ticks at 1× only", "僅 1 倍速使用 48 刻") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ReduceSunShadowMap)), T("Reduce Sun Shadow Resolution (Experimental)", "降低太陽陰影解析度（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ReduceSunShadowMap)), T("Reduces 4096 sun shadows to 2048. Fine shadows may soften. Recommended applies its own lower cap.", "將 4096 降至 2048。細小陰影可能變模糊或閃爍。推薦設定另有較低上限。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ReduceFogBudget)), T("Reduce Fog Budget (Experimental)", "減少霧氣運算（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ReduceFogBudget)), T("Reduces the runtime volumetric fog budget by 10%. Fog can lose detail.", "降低體積霧的運算預算，可能減少霧氣細節。") },
                { m_Setting.GetEnumValueLocaleID(PathfindWorkerMode.Vanilla50Percent), T("Vanilla (50% workers)", "原版（50%）") },
                { m_Setting.GetEnumValueLocaleID(PathfindWorkerMode.Balanced75Percent), T("Balanced (75% workers)", "平衡（75%）") },
                { m_Setting.GetEnumValueLocaleID(PathfindWorkerMode.MaxMinusOne), T("Maximum (All minus 1 worker)", "最大（保留一個執行緒）") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.EnablePathfindMaxCostCeiling)), T("Finite Pathfind Max-Cost Safety Ceiling", "限制路徑搜尋成本") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.EnablePathfindMaxCostCeiling)), T("Caps eligible unbounded searches at 100,000 cost. This can exclude routes that would otherwise succeed.", "限制原本無上限的部分搜尋，可能影響遠距目的地。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.HomelessSeekerCap)), T("Homeless Property-Seeker Cap per Update", "每次更新尋找住處的人數上限") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.HomelessSeekerCap)), T("Caps HouseholdFindPropertySystem homeless pathfind seekers per 16-tick update (vanilla: 1280).", "限制每 16 刻尋找住處的無家者人數。原版上限為 1,280。") },

                // Graphics tab
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.PauseFreezeWaterCompute)), T("Freeze Water GPU Compute While Paused", "暫停時凍結水流運算") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.PauseFreezeWaterCompute)), T("Stops WaterSystem from running full 2048x2048 GPU water simulation passes, AsyncGPUReadbacks, and per-frame array allocations while the game is paused.", "暫停時略過水流模擬及資料讀回。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.UnpausedWaterThrottle)), T("Unpaused Water Compute Frame Divider", "水流更新間隔") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.UnpausedWaterThrottle)), T("Runs the water solver once every N eligible render frames. Values above 1 can affect water depth, pollution and pumping.", "每隔指定幀數執行水流運算。數值越大，水流反應越慢。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DirtyGateTerrainDownsample)), T("Dirty-Gate Terrain Heightmap Downsample", "減少地形高度圖運算") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DirtyGateTerrainDownsample)), T("Skips redundant per-frame 1024x1024 TerrainSystem.DownSampleHeightMap compute dispatches when terrain has not changed.", "地形沒有變化時略過重複的降採樣。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.GateSnowComputeInDryWeather)), T("Skip Snow GPU Compute in Warm Dry Weather", "溫暖乾燥時略過積雪運算") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.GateSnowComputeInDryWeather)), T("Skips SnowSystem's 1024x1024 AddSnow & backdrop compute dispatches during warm dry weather (after melt/dry cooldown) or when visual snow is off.", "天氣條件允許時，略過不必要的積雪與融雪運算。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.CacheTwilightLutBlend)), T("Cache Twilight Sky LUT Blend Compute", "快取晨昏天空色彩") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.CacheTwilightLutBlend)), T("Skips redundant 32x32x32 LightingSystem.BlendLUT GPU dispatches when time-of-day LUT blend inputs haven't changed.", "混合權重未變時重用光照查詢表。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.PauseGateWaterQueries)), T("Pause-Gate Watercraft Height Compute Queries", "暫停時略過船舶高度查詢") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.PauseGateWaterQueries)), T("Skips WaterRenderSystem GPU boat-height queries and readbacks while the game is paused.", "暫停時減少 GPU 水面高度查詢。") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.EnableInterleavedShadowCascades)), T("Enable Interleaved Shadow Cascades (Experimental / Static Camera)", "交錯更新陰影（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.EnableInterleavedShadowCascades)), T("Opt-in: enables CS2's 16-frame interleaved shadow cascade cache (LightingSystem.UseInterleavedCascades). Saves GPU on stationary cameras, but can add shadow-atlas copy overhead during fast camera panning.", "分批更新陰影。移動鏡頭時可能降低效能。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ShadowLodBias)), T("Shadow-Only LOD Bias", "陰影細節偏差") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.LimitPathfindCandidates)), T("Limit Pathfind Candidates", "限制目的地候選數") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ReuseVacancies)), T("Reuse Job Vacancies (Experimental)", "重用職缺資料（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ReuseVacancies)), T("Share employer vacancy calculations across job seekers in the same batch.", "同批次求職搜尋共用雇主的職缺資料。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ReuseHousingInputs)), T("Reuse Housing Availability (Experimental)", "重用住宅空缺資料（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ReuseHousingInputs)), T("Check building occupancy once per batch of households. Each household still scores homes individually.", "同批次只檢查一次住宅入住率。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ReuseSellerStock)), T("Reuse Seller Stock (Experimental)", "重用商家庫存（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ReuseSellerStock)), T("Reuse stock and incoming truck calculations for repeated requests for the same resource.", "同批次共用庫存和運送中的貨物資料。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.FilterEconomicJobs)), T("Filter Economic Jobs (Experimental)", "篩選經濟運算（實驗性）") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DispatchPrepareEarly)), T("Start Render Jobs Early (Experimental)", "提早排程渲染工作（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DispatchPrepareEarly)), T("Release queued jobs to worker threads after scheduling bone and light preparation. May increase scheduling overhead.", "提早將渲染工作送交執行緒。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.TrimOuterShadows)), T("Shorten Distant Shadows (Experimental)", "縮短遠處陰影（實驗性）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.TrimOuterShadows)), T("Reduce the reach of the outermost shadow cascade beyond 800 m. Requires four cascades.", "縮短 800 公尺外最遠層的陰影。需要四層陰影。") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.FilterEconomicJobs)), T("Schedule household, wage and rent work for the current simulation bucket only.", "按更新批次安排家庭、薪資和租金運算。") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.LimitPathfindCandidates)), T("Shortlists homes, employers, and sellers within each group of entities and briefly reuses inbound leisure counts. This can change destination selection.", "縮小住宅、雇主與商家候選清單，可能改變目的地。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.OptimizeAnimationDetail)), T("Optimize Animation Detail", "調整動畫細節") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.OptimizeAnimationDetail)), T("Reduces distant facial and vehicle bone updates and reuses paused animation poses when possible.", "減少遠處臉部和車輛的骨架動畫。") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ShadowLodBias)), T("Reduces shadow caster mesh detail. Zero uses vanilla detail. Every -6 shifts the shadow LOD by one step, up to three steps at -18.", "零使用原版細節。每減少 6 降低一級，最多降低三級。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.CascadeShadowSplitCount)), T("Shadow Cascade Count", "陰影層數") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.CascadeShadowSplitCount)), T("Overrides HDRP cascade shadow splits (4 = vanilla PC, 3 = significant GPU savings, 2 = console low).", "設定陰影分層。較少層數可能降低細節。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.MaxShadowDistance)), T("Maximum Shadow Distance (m)", "最大陰影距離（公尺）") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.MaxShadowDistance)), T("Limits how far shadows are drawn. Distant objects may look brighter.", "限制陰影繪製距離。遠處物件可能變亮。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.DisableLodCrossFade)), T("Disable Dual-Mesh LOD Cross-Fade", "停用細節層級淡化過渡") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.DisableLodCrossFade)), T("Disables RenderingSystem.lodCrossFade so transitioning objects don't render both old and new LOD meshes simultaneously.", "避免同時繪製兩個模型。切換細節時可能較明顯。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.ShaderQualityOverride)), T("Global Shader Quality Tier", "全域著色器品質") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.ShaderQualityOverride)), T("Unlocks the console shader quality keyword (COLOSSAL_QUALITY_TIER_HIGH/MED/LOW) on PC.", "覆寫著色器品質，可能影響材質與光照。") },
                { m_Setting.GetEnumValueLocaleID(ShaderTierMode.Vanilla), T("Vanilla (High)", "原版（高）") },
                { m_Setting.GetEnumValueLocaleID(ShaderTierMode.High), T("High", "高") },
                { m_Setting.GetEnumValueLocaleID(ShaderTierMode.Medium), T("Medium", "中") },
                { m_Setting.GetEnumValueLocaleID(ShaderTierMode.Low), T("Low", "低") },

                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.LimitMenuFps)), T("Limit Main Menu FPS", "限制主選單幀率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.LimitMenuFps)), T("Caps framerate on the Main Menu and pause screen to reduce GPU power and heat.", "限制選單畫面的幀率。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.MenuFpsLimit)), T("Main Menu FPS Cap", "主選單幀率上限") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.MenuFpsLimit)), T("Target maximum FPS while in menus.", "主選單每秒最多繪製的幀數。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.LimitPausedFps)), T("Limit Paused City FPS", "限制城市暫停時的幀率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.LimitPausedFps)), T("Caps framerate while your city is paused.", "在城市暫停時限制幀率。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.PausedFpsLimit)), T("Paused City FPS Cap", "暫停幀率上限") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.PausedFpsLimit)), T("Target maximum FPS while simulation is paused.", "暫停時每秒最多繪製的幀數。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.LimitInGameFps)), T("Limit Active Simulation FPS", "限制模擬中的幀率") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.LimitInGameFps)), T("Caps in-game render FPS so main-thread CPU headroom goes toward simulation speed in CPU-bound cities.", "限制模擬時的渲染幀率，可保留部分處理器資源。") },
                { m_Setting.GetOptionLabelLocaleID(nameof(OptimizedSkylinesSettings.InGameFpsLimit)), T("Active Simulation FPS Cap", "模擬幀率上限") },
                { m_Setting.GetOptionDescLocaleID(nameof(OptimizedSkylinesSettings.InGameFpsLimit)), T("Target maximum FPS while simulation is running.", "模擬時每秒最多繪製的幀數。") }
            };
        }

        public void Unload()
        {
        }
    }
}
