using System;
using Colossal.Serialization.Entities;
using Game;
using Game.Pathfind;
using Game.Rendering;
using Game.Settings;
using Game.Simulation;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using UnityEngine;

namespace OptimizedSkylines.Modules.Diagnostics
{
    internal sealed class PerformanceDiagnosticsModule : IOptimizationModule
    {
        private const string Waiting = "Waiting for a performance sample in a loaded city.";
        private const string Off = "Performance profiling is off.";

        private readonly FrameTiming[] m_Timings = new FrameTiming[8];
        private SimulationSystem m_Simulation;
        private PathfindResultSystem m_Pathfinding;
        private RenderingSystem m_Rendering;
        private GameScreenUISystem m_GameScreen;
        private ConflictDetector m_Conflicts;
        private bool m_Profiling;
        private bool m_LogNextSample;
        private double m_WindowStart = -1;
        private int m_StartFrame;
        private uint m_StartTick;
        private TickTiming m_TickTiming;
        private float m_SelectedSpeed;
        private TuningChannel m_Graphics;
        private TuningChannel m_Ui;
        private TuningChannel m_Demand;
        private float? m_LastLod;
        private float m_BaseLod;

        internal static string Snapshot { get; private set; } = Off;
        internal static int ShadowBiasOffset { get; private set; }
        internal static int UiRefreshMultiplier { get; private set; } = 1;
        internal static int DemandLevel { get; private set; }

        public string Name => "Performance Diagnostics";

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts) => m_Conflicts = conflicts;

        public void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode) => OnDispose();

        public void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            if (mode.IsGame())
            {
                m_Simulation = host.World.GetExistingSystemManaged<SimulationSystem>();
                m_Pathfinding = host.World.GetExistingSystemManaged<PathfindResultSystem>();
                m_Rendering = host.World.GetExistingSystemManaged<RenderingSystem>();
                m_GameScreen = host.World.GetExistingSystemManaged<GameScreenUISystem>();
            }
        }

        public void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            bool requested = settings.Enabled && (settings.EnablePerformanceProfiler ||
                (settings.EnableAdaptiveTuning && (settings.CpuActive || settings.GraphicsActive)));
            bool profile = requested && m_Simulation != null;
            if (m_Profiling != profile)
            {
                m_Profiling = profile;
                m_WindowStart = -1;
                if (profile)
                {
                    EcsUpdateSampler.Enable();
                }
                else
                {
                    EcsUpdateSampler.Disable();
                }
            }
            if (!profile || !settings.EnableAdaptiveTuning)
            {
                ResetTuning(host);
            }
            else if (!settings.CpuActive || !settings.GraphicsActive)
            {
                if (!settings.GraphicsActive) m_Graphics = default;
                if (!settings.CpuActive) m_Ui = m_Demand = default;
                ApplyTuning(host);
            }
            if (m_WindowStart < 0)
            {
                Snapshot = requested ? Waiting : Off;
            }
        }

        public void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (!m_Profiling)
            {
                return;
            }

            float selectedSpeed = m_Simulation.selectedSpeed;
            bool canTune = settings.EnableAdaptiveTuning && selectedSpeed > 0 && Application.isFocused &&
                m_GameScreen?.isMenuActive != true;
            if (!canTune)
            {
                ResetTuning(host);
            }
            if (!Application.isFocused)
            {
                m_WindowStart = -1;
                Snapshot = Waiting;
                return;
            }

            if (FrameTimingManager.IsFeatureEnabled())
            {
                FrameTimingManager.CaptureFrameTimings();
            }
            double now = Time.realtimeSinceStartupAsDouble;
            int frame = Time.frameCount;
            uint tick = m_Simulation.frameIndex;
            if (m_WindowStart < 0 || selectedSpeed != m_SelectedSpeed)
            {
                // A speed change would mix requested tick rates inside a sample.
                m_LogNextSample = true;
                m_Graphics.Update(false, false, 0, 3);
                m_Ui.Update(false, false, 0, 2);
                m_Demand.Update(false, false, 0, 2);
                m_TickTiming.Reset(tick);
                StartWindow(now, frame, tick, selectedSpeed);
                return;
            }
            m_TickTiming.Observe(tick, 1000.0 * m_Simulation.frameDuration);
            double seconds = now - m_WindowStart;
            if (seconds < 0.5 || frame == m_StartFrame)
            {
                return;
            }

            double ticksPerSecond = unchecked(tick - m_StartTick) / seconds;
            double requestedTicks = 60.0 * selectedSpeed;
            uint deadline = m_Pathfinding?.pendingSimulationFrame ?? uint.MaxValue;
            var sample = new PerformanceSample
            {
                FrameMs = 1000 * seconds / (frame - m_StartFrame),
                BudgetMs = 1000 / EffectiveTargetFps(settings.AdaptiveTargetFps),
                TickMs = m_TickTiming.TakeMean(),
                RequestedTicksPerSecond = requestedTicks,
                SimulationRatio = requestedTicks > 0 ? ticksPerSecond / requestedTicks : 0,
                UiMs = EcsUpdateSampler.UiMs,
                PathfindSlack = deadline == uint.MaxValue ? int.MaxValue : Math.Max(0, unchecked((int)(deadline - tick - 1)))
            };
            ReadFrameTimings(ref sample);
            Bottleneck bottleneck = TuningPolicy.Classify(sample);
            var previousLevels = (m_Graphics.Level, m_Ui.Level, m_Demand.Level);
            if (canTune)
            {
                UpdateTuning(host, settings, sample, bottleneck, seconds);
            }
            UpdateSnapshot(sample, bottleneck, ticksPerSecond, selectedSpeed, canTune);
            if (settings.VerboseLogging && (m_LogNextSample || previousLevels != (m_Graphics.Level, m_Ui.Level, m_Demand.Level)))
            {
                Mod.Log.Info($"[Diagnostics] Speed {selectedSpeed:F1}x, adaptive enabled={settings.EnableAdaptiveTuning}, eligible={canTune}\n{Snapshot}");
            }
            m_LogNextSample = false;
            StartWindow(now, frame, tick, selectedSpeed);
        }

        public void OnDispose()
        {
            m_Profiling = false;
            EcsUpdateSampler.Disable();
            ResetTuning(null);
            m_WindowStart = -1;
            m_Simulation = null;
            m_Pathfinding = null;
            m_Rendering = null;
            m_GameScreen = null;
            Snapshot = Off;
        }

        private void StartWindow(double now, int frame, uint tick, float selectedSpeed)
        {
            m_WindowStart = now;
            m_StartFrame = frame;
            m_StartTick = tick;
            m_SelectedSpeed = selectedSpeed;
            if (EcsUpdateSampler.IsInstalled)
            {
                EcsUpdateSampler.BeginFrame(frame + 1);
            }
        }

        private static double EffectiveTargetFps(int configured)
        {
            double target = Math.Max(20, Math.Min(120, configured));
            int vSync = QualitySettings.vSyncCount;
            if (vSync > 0)
            {
                double refresh = Screen.currentResolution.refreshRateRatio.value;
                return refresh > 0 ? Math.Min(target, refresh / vSync) : target;
            }
            return Application.targetFrameRate > 0 ? Math.Min(target, Application.targetFrameRate) : target;
        }

        private void ReadFrameTimings(ref PerformanceSample sample)
        {
            if (!FrameTimingManager.IsFeatureEnabled())
            {
                return;
            }
            uint count = FrameTimingManager.GetLatestTimings((uint)m_Timings.Length, m_Timings);
            int valid = 0;
            for (int i = 0; i < count; i++)
            {
                FrameTiming timing = m_Timings[i];
                double main = timing.cpuMainThreadFrameTime - timing.cpuMainThreadPresentWaitTime;
                if (!(main > 0 && timing.cpuRenderThreadFrameTime > 0 && timing.gpuFrameTime > 0) ||
                    double.IsInfinity(main + timing.cpuRenderThreadFrameTime + timing.gpuFrameTime))
                {
                    continue;
                }
                sample.MainMs += main;
                sample.RenderMs += timing.cpuRenderThreadFrameTime;
                sample.GpuMs += timing.gpuFrameTime;
                valid++;
            }
            if (valid > 0)
            {
                sample.MainMs /= valid;
                sample.RenderMs /= valid;
                sample.GpuMs /= valid;
            }
        }

        private void UpdateTuning(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings,
            in PerformanceSample sample, Bottleneck bottleneck, double seconds)
        {
            DynamicResolutionScaleSettings drs = SharedSettings.instance?.graphics?.GetQualitySetting<DynamicResolutionScaleSettings>();
            bool graphicsAvailable = settings.GraphicsActive && m_Rendering != null && m_Conflicts?.HasLumina != true && !(drs?.enabled == true && drs.isAdaptive);
            bool demandAvailable = settings.CpuActive && m_Conflicts?.HasMapExtOrEconomyEx != true;
            int maxDemand = !demandAvailable || (int)settings.DemandCountingCadence >= 128
                ? 0 : (int)settings.DemandCountingCadence >= 64 ? 1 : 2;

            bool headroom = TuningPolicy.HasHeadroom(sample);
            m_Graphics.Update(bottleneck == Bottleneck.Gpu, headroom, seconds, graphicsAvailable ? 3 : 0);
            m_Ui.Update(bottleneck == Bottleneck.Ui, headroom, seconds, settings.CpuActive && settings.FixUIUnthrottledBindings ? 2 : 0);
            m_Demand.Update(bottleneck == Bottleneck.SimulationWorkers, headroom, seconds, maxDemand);
            ApplyTuning(host);
        }

        private void ResetTuning(OptimizerLifecycleSystem host)
        {
            m_Graphics = default;
            m_Ui = default;
            m_Demand = default;
            ApplyTuning(host);
        }

        private void ApplyTuning(OptimizerLifecycleSystem host)
        {
            int newShadowOffset = -2 * m_Graphics.Level;
            if (newShadowOffset != ShadowBiasOffset || m_Demand.Level != DemandLevel)
            {
                ShadowBiasOffset = newShadowOffset;
                DemandLevel = m_Demand.Level;
                host?.MarkSettingsDirty();
            }
            UiRefreshMultiplier = 1 + m_Ui.Level;

            if (m_Rendering == null || (!m_LastLod.HasValue && m_Graphics.Level == 0))
            {
                return;
            }
            float currentLod = m_Rendering.levelOfDetail;
            if (currentLod != m_LastLod)
            {
                m_BaseLod = currentLod;
            }
            if (m_Graphics.Level == 0)
            {
                m_Rendering.levelOfDetail = m_BaseLod;
                m_LastLod = null;
                return;
            }
            float lod = Math.Min(m_BaseLod, Math.Max(0.1f, m_BaseLod * (1 - 0.1f * m_Graphics.Level)));
            m_Rendering.levelOfDetail = lod;
            m_LastLod = lod;
        }

        private void UpdateSnapshot(in PerformanceSample sample, Bottleneck bottleneck, double ticksPerSecond, float selectedSpeed, bool canTune)
        {
            string label = bottleneck switch
            {
                Bottleneck.Gpu => "GPU",
                Bottleneck.MainThread => "Main thread",
                Bottleneck.Ui => "UI updates",
                Bottleneck.Pathfinding => "Pathfinding",
                Bottleneck.SimulationWorkers => "Simulation workload",
                Bottleneck.WithinBudget => "Within budget",
                _ => "Uncertain"
            };
            string timings = sample.GpuMs > 0
                ? $"Main {sample.MainMs:F1} ms, render {sample.RenderMs:F1} ms, GPU {sample.GpuMs:F1} ms"
                : "CPU and GPU frame timings unavailable";
            string simulation = selectedSpeed > 0
                ? $"Simulation {ticksPerSecond:F1}/{sample.RequestedTicksPerSecond:F0} ticks/s ({sample.SimulationRatio:P0}), " +
                    $"smoothed {m_Simulation.smoothSpeed / selectedSpeed:P0}, tick work {sample.TickMs:F2} ms"
                : "Simulation paused";
            string slack = sample.PathfindSlack == int.MaxValue ? "no pending deadline" : $"{sample.PathfindSlack} ticks of slack";
            string top = EcsUpdateSampler.TopSystems();
            string tuner = canTune ? $"graphics {m_Graphics.Level}, UI {m_Ui.Level}, demand {m_Demand.Level}" : "inactive";
            string ui = EcsUpdateSampler.IsInstalled ? $"UI ECS {sample.UiMs:F1} ms" : "ECS sampling unavailable";
            Snapshot = $"{label} | {1000 / sample.FrameMs:F1} FPS, {sample.FrameMs:F1} ms (target {1000 / sample.BudgetMs:F0} FPS)\n" +
                $"{timings} | {ui}\n{simulation}\nPathfinding {slack} | Adaptive tuning {tuner}\n" +
                $"Top ECS systems (sampled CPU frame)\n{(string.IsNullOrEmpty(top) ? "No sample" : top)}";
        }
    }
}
