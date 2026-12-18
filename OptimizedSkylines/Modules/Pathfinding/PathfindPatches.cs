using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Game.Pathfind;
using OptimizedSkylines.Modules.Diagnostics;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;

namespace OptimizedSkylines.Modules.Pathfinding
{
    /// <summary>
    /// Harmony patches and runtime knobs for CS2 1.7.0f1 pathfinding smoothing and throughput:
    /// <list type="bullet">
    ///   <item><see cref="PathfindSetupSystem.GetQueue(object, int, int)"/>: spreads unspread (<c>spreadFrames == 0</c>)
    ///         high-burst callers across multiple frames while respecting vanilla and companion-mod spreads.</item>
    ///   <item><see cref="PathfindQueueSystem"/> (<c>m_MaxThreadCount</c>): scales pathfind worker thread allocation
    ///         relative to vanilla's 50% cap, applied both at <c>OnCreate</c> and live when settings change.</item>
    ///   <item><c>PathfindQueueSystem.Enqueue</c>: enforces a generous finite <c>m_MaxCost</c> safety ceiling
    ///         (<c>100000f</c>) on unbounded (<c>m_MaxCost &lt;= 0f</c>) non-special pathfind requests.</item>
    ///   <item><see cref="HouseholdFindPropertySystem.kMaxProcessHomelessHouseholdPerUpdate"/>: adjusts the static
    ///         readonly seeker cap (yielding when MapExt2/EconomyEX is present) and restores <c>1280</c> on disable/dispose.</item>
    /// </list>
    /// </summary>
    public sealed class PathfindPatches
    {
        private const float MaxCostSafetyCeiling = 100000f;
        private const int VanillaHomelessSeekerCap = 1280;

        private readonly struct QueueSpreadConfig
        {
            public static readonly QueueSpreadConfig None = new QueueSpreadConfig(0, 0);

            public readonly int SpreadFrames;
            public readonly int MinDelayFrames;

            public QueueSpreadConfig(int spreadFrames, int minDelayFrames)
            {
                SpreadFrames = spreadFrames;
                MinDelayFrames = minDelayFrames;
            }
        }

        // Per-caller-Type cache for zero-allocation hot-path lookups in PathfindSetupSystem.GetQueue.
        private static readonly Dictionary<Type, QueueSpreadConfig> s_SpreadCache =
            new Dictionary<Type, QueueSpreadConfig>(64);

        private static FieldInfo s_MaxThreadCountField;
        private static FieldInfo s_HomelessCapField;
        private static bool s_HomelessCapWritable;
        private static bool s_LoggedHomelessCapLiteral;

        private ConflictDetector m_Conflicts;
        private bool m_LoggedMapExtHomelessYield;
        private bool m_ModifiedHomelessCap;
        private static int s_JobRequests;
        private static SpreadPolicy s_Adaptive;
        private static bool s_TrackJobs;
        private SimulationSystem m_Simulation;
        private PathfindResultSystem m_Results;

        public void UpdateSpread()
        {
            if (!s_TrackJobs) return;
            uint deadline = m_Results.pendingSimulationFrame;
            uint tick = m_Simulation.frameIndex;
            int slack = deadline == uint.MaxValue ? -1 : (int)Math.Max(0L, (long)deadline - tick - 1);
            s_Adaptive.Observe(s_JobRequests, slack, m_Simulation.selectedSpeed == 1f);
            s_JobRequests = 0;
        }

        private void ResetSpread()
        {
            s_TrackJobs = false;
            m_Simulation = null;
            m_Results = null;
            s_JobRequests = 0;
            s_Adaptive = default;
        }

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            m_Conflicts = conflicts;
            s_SpreadCache.Clear();

            // 1. PathfindSetupSystem.GetQueue(object system, int maxDelayFrames, int spreadFrames = 0)
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(PathfindSetupSystem),
                "GetQueue",
                parameterTypes: new[] { typeof(object), typeof(int), typeof(int) },
                prefix: AccessTools.Method(typeof(PathfindPatches), nameof(GetQueuePrefix)),
                tag: "Pathfinding.SpreadQueues");

            if (Phase13.JobClock && Phase13.Compatible && !conflicts.HasTrafficSimulationAdjuster && !conflicts.HasMapExtOrEconomyEx)
                HarmonyGuard.PatchMethod(harmony, typeof(PathfindSetupSystem), "OnUpdate",
                    transpiler: AccessTools.Method(typeof(PathfindPatches), nameof(InsertJobClock)));

            // 2. PathfindQueueSystem.m_MaxThreadCount (OnCreate postfix + live updates)
            s_MaxThreadCountField = HarmonyGuard.FindField(
                typeof(PathfindQueueSystem),
                "m_MaxThreadCount",
                "PathfindQueueSystem.m_MaxThreadCount");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(PathfindQueueSystem),
                "OnCreate",
                postfix: AccessTools.Method(typeof(PathfindPatches), nameof(PathfindQueueOnCreatePostfix)),
                tag: "Pathfinding.WorkerThreadCount");

            // 3. PathfindQueueSystem.Enqueue(PathfindAction, ...) overloads for m_MaxCost safety ceiling
            MethodInfo enqueuePrefix = AccessTools.Method(typeof(PathfindPatches), nameof(EnqueuePathfindPrefix));

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(PathfindQueueSystem),
                "Enqueue",
                parameterTypes: new[]
                {
                    typeof(PathfindAction),
                    typeof(Entity),
                    typeof(JobHandle),
                    typeof(uint),
                    typeof(object),
                    typeof(bool)
                },
                prefix: enqueuePrefix,
                tag: "Pathfinding.MaxCostCeiling.Standard");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(PathfindQueueSystem),
                "Enqueue",
                parameterTypes: new[]
                {
                    typeof(PathfindAction),
                    typeof(Entity),
                    typeof(JobHandle),
                    typeof(uint),
                    typeof(object),
                    typeof(PathEventData),
                    typeof(bool)
                },
                prefix: enqueuePrefix,
                tag: "Pathfinding.MaxCostCeiling.Event");

            // 4. HouseholdFindPropertySystem.kMaxProcessHomelessHouseholdPerUpdate (public static readonly int = 1280)
            s_HomelessCapField = HarmonyGuard.FindField(
                typeof(HouseholdFindPropertySystem),
                "kMaxProcessHomelessHouseholdPerUpdate",
                "HouseholdFindPropertySystem.kMaxProcessHomelessHouseholdPerUpdate");

            if (s_HomelessCapField != null)
            {
                s_HomelessCapWritable = !s_HomelessCapField.IsLiteral && s_HomelessCapField.FieldType == typeof(int);
                if (!s_HomelessCapWritable && !s_LoggedHomelessCapLiteral)
                {
                    s_LoggedHomelessCapLiteral = true;
                    Mod.Log.Warn("[Pathfinding] kMaxProcessHomelessHouseholdPerUpdate is compile-time const or non-int; skipping cleanly.");
                }
            }
        }

        public void ApplySettings(World world, OptimizedSkylinesSettings settings)
        {
            ResetSpread();
            if (world != null && world.IsCreated && settings != null && settings.CpuActive &&
                (RuntimeOptions.Current == Trial.AdaptiveSpread ||
                 (settings.CanSmoothJobSearch && settings.JobSearchMode == JobSpreadMode.AdaptiveAtOne)))
            {
                m_Simulation = world.GetExistingSystemManaged<SimulationSystem>();
                m_Results = world.GetExistingSystemManaged<PathfindResultSystem>();
                s_TrackJobs = m_Simulation != null && m_Results != null;
            }
            ApplyWorkerCount(world, settings);
            ApplyHomelessSeekerCap(settings);
        }

        public void RestoreAll(World world)
        {
            ResetSpread();
            ApplyWorkerCount(world, null);
            RestoreHomelessSeekerCap();
            s_SpreadCache.Clear();
        }

        private static void ApplyWorkerCount(World world, OptimizedSkylinesSettings settings)
        {
            if (world == null || s_MaxThreadCountField == null)
            {
                return;
            }

            PathfindQueueSystem queueSystem = world.GetExistingSystemManaged<PathfindQueueSystem>();
            if (queueSystem != null)
            {
                ApplyWorkerCountToInstance(queueSystem, settings);
            }
        }

        private static void ApplyWorkerCountToInstance(PathfindQueueSystem queueSystem, OptimizedSkylinesSettings settings)
        {
            if (queueSystem == null || s_MaxThreadCountField == null)
            {
                return;
            }

            try
            {
                PathfindWorkerMode mode = (settings != null && settings.CpuActive)
                    ? settings.PathfindWorkers
                    : PathfindWorkerMode.Vanilla50Percent;

                int workerCount = JobsUtility.JobWorkerCount;
                int targetThreads = ComputeThreadCount(workerCount, mode);
                int currentThreads = (int)s_MaxThreadCountField.GetValue(queueSystem);

                if (currentThreads != targetThreads)
                {
                    s_MaxThreadCountField.SetValue(queueSystem, targetThreads);
                    if (Mod.Settings?.VerboseLogging == true)
                    {
                        Mod.Log.Info(
                            $"[Pathfinding] PathfindQueueSystem.m_MaxThreadCount = {targetThreads} " +
                            $"(JobWorkerCount={workerCount}, Mode={mode}).");
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Pathfinding] Failed to update m_MaxThreadCount: {ex.Message}");
            }
        }

        private static int ComputeThreadCount(int workerCount, PathfindWorkerMode mode)
        {
            switch (mode)
            {
                case PathfindWorkerMode.ReserveWorkers:
                    return Math.Max(1, workerCount * 3 / 8);
                case PathfindWorkerMode.Balanced75Percent:
                    return Math.Max(1, Math.Min(workerCount - 1, (int)(workerCount * 0.75f)));

                case PathfindWorkerMode.MaxMinusOne:
                    return Math.Max(1, workerCount - 1);

                case PathfindWorkerMode.Vanilla50Percent:
                default:
                    return Math.Max(1, workerCount / 2);
            }
        }

        private void ApplyHomelessSeekerCap(OptimizedSkylinesSettings settings)
        {
            if (m_Conflicts != null && m_Conflicts.HasMapExtOrEconomyEx)
            {
                if (!m_LoggedMapExtHomelessYield)
                {
                    m_LoggedMapExtHomelessYield = true;
                    Mod.Log.Info("[Pathfinding] MapExt2/EconomyEX detected — yielding HomelessSeekerCap.");
                }
                return;
            }

            if (!s_HomelessCapWritable || s_HomelessCapField == null)
            {
                return;
            }

            bool active = settings != null && settings.CpuActive;
            int targetCap = active
                ? Math.Max(128, Math.Min(VanillaHomelessSeekerCap, settings.HomelessSeekerCap))
                : VanillaHomelessSeekerCap;

            if (!active && !m_ModifiedHomelessCap)
            {
                return;
            }

            try
            {
                int current = (int)s_HomelessCapField.GetValue(null);
                if (current != targetCap)
                {
                    s_HomelessCapField.SetValue(null, targetCap);
                    if (Mod.Settings?.VerboseLogging == true)
                    {
                        Mod.Log.Info($"[Pathfinding] HouseholdFindPropertySystem.kMaxProcessHomelessHouseholdPerUpdate = {targetCap}.");
                    }
                }
                m_ModifiedHomelessCap = targetCap != VanillaHomelessSeekerCap;
            }
            catch (Exception ex)
            {
                s_HomelessCapWritable = false;
                Mod.Log.Warn($"[Pathfinding] Could not set kMaxProcessHomelessHouseholdPerUpdate cleanly: {ex.Message}");
            }
        }

        private void RestoreHomelessSeekerCap()
        {
            if (!m_ModifiedHomelessCap || !s_HomelessCapWritable || s_HomelessCapField == null)
            {
                return;
            }

            try
            {
                s_HomelessCapField.SetValue(null, VanillaHomelessSeekerCap);
                m_ModifiedHomelessCap = false;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Pathfinding] Failed to restore kMaxProcessHomelessHouseholdPerUpdate: {ex.Message}");
            }
        }

        private static QueueSpreadConfig ResolveSpreadConfig(Type callerType)
        {
            if (s_SpreadCache.TryGetValue(callerType, out QueueSpreadConfig cached))
            {
                return cached;
            }

            string name = callerType.Name;
            QueueSpreadConfig config;

            switch (name)
            {
                case "LeisureSystem":
                case "FindSchoolSystem":
                case "TouristFindTargetSystem":
                case "ResourceExporterSystem":
                case "StorageTransferSystem":
                    config = new QueueSpreadConfig(8, 0);
                    break;

                case "PersonalCarAISystem":
                case "ResidentAISystem":
                case "DeliveryTruckAISystem":
                case "GoodsDeliveryDispatchSystem":
                    config = new QueueSpreadConfig(4, 0);
                    break;

                default:
                    if (name.EndsWith("DispatchSystem", StringComparison.Ordinal) ||
                        name.EndsWith("AISystem", StringComparison.Ordinal))
                    {
                        config = new QueueSpreadConfig(4, 0);
                    }
                    else
                    {
                        config = QueueSpreadConfig.None;
                    }
                    break;
            }

            s_SpreadCache[callerType] = config;
            return config;
        }

        private static bool IsUnboundedTargetType(SetupTargetType targetType)
        {
            return targetType == SetupTargetType.OutsideConnection ||
                   targetType == SetupTargetType.RouteWaypoints ||
                   targetType == SetupTargetType.RandomTraffic;
        }

        // -----------------------------------------------------------------
        // Harmony Hooks (zero allocations on hot paths)
        // -----------------------------------------------------------------

        /// <summary>
        /// Verified against CS2 1.7.0f1:
        /// <c>PathfindSetupSystem.GetQueue(object system, int maxDelayFrames, int spreadFrames = 0)</c>.
        /// Explicit trials target known stock deadlines only.
        /// </summary>
        private static void GetQueuePrefix(object system, ref int maxDelayFrames, ref int spreadFrames)
        {
            ApplyQueueSpread(system, ref maxDelayFrames, ref spreadFrames, Mod.Settings);
            OptimizedSkylines.Modules.Simulation.CityTrials.Adjust(system, ref maxDelayFrames, spreadFrames);
        }

        // The release fraction uses elapsed render time. SimulationSystem advances at most two ticks at 1×.
        private static IEnumerable<CodeInstruction> InsertJobClock(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int spread = code.FindLastIndex(i => i.operand is FieldInfo field && field.Name == "m_SpreadFrame");
            if (spread < 5 || !code[spread - 1].IsLdloc() || !code[spread - 2].IsStloc() ||
                !code[spread - 3].LoadsConstant(1f) || code[spread - 5].opcode != OpCodes.Mul ||
                code[spread + 2].operand is not FieldInfo simulation || simulation.FieldType != typeof(SimulationSystem))
                throw new InvalidOperationException("Unknown queue pacing IL.");
            var owner = AccessTools.Field(((FieldInfo)code[spread].operand).DeclaringType, "m_System");
            if (owner?.FieldType != typeof(object)) throw new InvalidOperationException("Unknown queue owner.");
            // Insert after the elapsed estimate, before the branch over the paused fallback.
            code.InsertRange(spread - 4, new[] { code[spread - 1].Clone(), new CodeInstruction(OpCodes.Ldfld, owner),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, simulation),
                CodeInstruction.Call(typeof(PathfindPatches), nameof(JobClock)) });
            return code;
        }

        private static float JobClock(float elapsed, object owner, SimulationSystem simulation)
        {
            if (owner is not FindJobSystem || !Mod.CpuActive || !Phase13.JobClock ||
                !Mod.Settings.CanSmoothJobSearch || simulation.selectedSpeed != 1f) return elapsed;
            TrialWork.Add(132, 1);
            if (!(elapsed > 2f)) return elapsed;
            TrialWork.Add(133, 1);
            return 2f;
        }

        // Stock grants 64 ticks between the last scheduled release and the deadline.
        // Completed jobs are still delivered immediately. Never extend across the sentinel.
        private static int JobDeadline(uint tick, int spread, float speed) =>
            speed == 1f && (spread == 32 || spread == 48) && tick < uint.MaxValue - 64 - spread ? spread + 64 : 80;

        private static void ApplyQueueSpread(object system, ref int maxDelayFrames, ref int spreadFrames,
            OptimizedSkylinesSettings settings)
        {
            if (settings == null || !settings.CpuActive || system == null) return;

            Trial trial = RuntimeOptions.Current;
            if (spreadFrames == 16 && maxDelayFrames == 80)
            {
                if (system is FindJobSystem job)
                {
                    if (trial == Trial.JobSpread24) spreadFrames = 24;
                    else if (trial == Trial.JobSpread32) spreadFrames = 32;
                    else if (trial == Trial.JobSpreadAtOne || trial == Trial.JobVacancies || trial == Trial.CombinedPack ||
                             trial == Trial.JobLegacyWorkplaces || trial == Trial.AdaptiveSpread || (Phase10.Spread && !Phase13.PresetControls))
                    {
                        if (job.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed == 1f)
                            spreadFrames = trial == Trial.AdaptiveSpread ? s_Adaptive.Width : 32;
                    }
                    else if (settings.CanSmoothJobSearch)
                    {
                        switch (settings.JobSearchMode)
                        {
                            case JobSpreadMode.AllSpeeds32: spreadFrames = 32; break;
                            case JobSpreadMode.AllSpeeds24: spreadFrames = 24; break;
                            case JobSpreadMode.OnlyAtOne48:
                                if (job.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed == 1f) spreadFrames = 48;
                                break;
                            case JobSpreadMode.OnlyAtOne32:
                            case JobSpreadMode.AdaptiveAtOne:
                                if (job.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed == 1f)
                                    spreadFrames = settings.JobSearchMode == JobSpreadMode.AdaptiveAtOne ? s_Adaptive.Width : 32;
                                break;
                        }
                    }
                    if (Phase13.Wide && spreadFrames == 32) spreadFrames = 48;
                    if (Phase13.RoutingBudget && spreadFrames > 16)
                    {
                        var simulation = job.World.GetExistingSystemManaged<SimulationSystem>();
                        maxDelayFrames = JobDeadline(simulation.frameIndex, spreadFrames, simulation.selectedSpeed);
                        if (maxDelayFrames > 80) TrialWork.Add(138, 1);
                    }
                    RuntimeOptions.JobIssued(maxDelayFrames);
                    RuntimeOptions.RecordSpread(spreadFrames);
                    return;
                }
                if (system is ResourceBuyerSystem)
                {
                    if (trial == Trial.BuyerSpread8) spreadFrames = 8;
                    if (trial == Trial.BuyerSpread24) spreadFrames = 24;
                }
                else if (system is TripNeededSystem && trial == Trial.TripSpread8) spreadFrames = 8;
                if (spreadFrames != 16) RuntimeOptions.TrialApplied = true;
                return;
            }
            if (spreadFrames != 0 || !settings.SpreadPathfindQueues)
            {
                return;
            }

            QueueSpreadConfig config = ResolveSpreadConfig(system.GetType());
            if (config.SpreadFrames > 0)
            {
                spreadFrames = config.SpreadFrames;
                if (maxDelayFrames < config.MinDelayFrames)
                {
                    maxDelayFrames = config.MinDelayFrames;
                }
            }
        }

        private static void PathfindQueueOnCreatePostfix(PathfindQueueSystem __instance)
        {
            ApplyWorkerCountToInstance(__instance, Mod.Settings);
        }

        /// <summary>
        /// Verified against CS2 1.7.0f1:
        /// <c>PathfindQueueSystem.Enqueue(PathfindAction action, Entity owner, JobHandle dependencies, uint resultFrame, object system, [PathEventData eventData,] bool highPriority = false)</c>.
        /// In <c>PathfindJobs.PathfindExecutor.AddTargets</c> (L399), <c>m_MaxCost == 0f</c> maps to
        /// <c>float.MaxValue</c>. Clamping ordinary non-stable, non-priority requests to <c>100000f</c>
        /// prevents unreachable agents from exhausting the entire city pathfinding graph.
        /// </summary>
        private static void EnqueuePathfindPrefix(PathfindAction action, JobHandle dependencies, bool highPriority, object system)
        {
            if (s_TrackJobs && system is FindJobSystem) s_JobRequests++;
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings == null || !settings.CpuActive || !settings.EnablePathfindMaxCostCeiling)
            {
                return;
            }

            if (highPriority || !dependencies.IsCompleted || !action.m_Data.IsCreated)
            {
                return;
            }

            ref PathfindActionData data = ref action.data;
            if (data.m_Parameters.m_MaxCost > 0f)
            {
                return;
            }

            if ((data.m_Parameters.m_PathfindFlags & (PathfindFlags.Stable | PathfindFlags.SkipPathfind)) != 0)
            {
                return;
            }

            if (IsUnboundedTargetType(data.m_OriginType) || IsUnboundedTargetType(data.m_DestinationType))
            {
                return;
            }

            data.m_Parameters.m_MaxCost = MaxCostSafetyCeiling;
            if (RuntimeOptions.Detailed) RuntimeOptions.RecordCostClamp();
        }
    }
}
