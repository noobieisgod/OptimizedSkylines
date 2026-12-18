using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.Rendering;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Settings;
using Unity.Entities;
using UnityEngine;

namespace OptimizedSkylines.Modules.Simulation
{
    /// <summary>
    /// Manages reflection-backed <see cref="UpdateSystem"/> interval/offset throttling
    /// (with lossless vanilla snapshotting and restoration) plus lightweight Harmony
    /// sweep-aligned gates for
    /// <see cref="TelecomEfficiencySystem"/>, and <see cref="StreetLightSystem"/>.
    /// </summary>
    public sealed class CadenceThrottleManager
    {
        private const int MaxThrottledInterval = 65536;
        private const int StreetLightBrightnessDeltaThreshold = 8;

        private struct SystemScheduleSnapshot
        {
            public int Interval;
            public int Offset;
            public int ResetInterval;
        }

        private readonly struct DemandSystemEntry
        {
            public readonly Type SystemType;
            public readonly int ScaledOffset;

            public DemandSystemEntry(Type systemType, int scaledOffset)
            {
                SystemType = systemType;
                ScaledOffset = scaledOffset;
            }
        }

        // Workplace availability and household flags are simulation inputs. Keep their original schedules.
        // *Demand systems run right after on staggered frames (12, 14, 16).
        // All offsets are < 64 (and < 128) so relative ordering is preserved.
        private static readonly DemandSystemEntry[] s_DemandGroup =
        {
            new DemandSystemEntry(typeof(CountStudyPositionsSystem), 0),
            new DemandSystemEntry(typeof(CountCompanyDataSystem), 4),
            new DemandSystemEntry(typeof(CountResidentialPropertySystem), 8),
            new DemandSystemEntry(typeof(CommercialDemandSystem), 12),
            new DemandSystemEntry(typeof(IndustrialDemandSystem), 14),
            new DemandSystemEntry(typeof(ResidentialDemandSystem), 16)
        };

        // Wind pressure and velocity evolve each update. Keep the wind systems on their original schedules.
        private static readonly Type[] s_SlowCellMapSystems =
        {
            typeof(TelecomCoverageSystem),
            typeof(AvailabilityInfoToGridSystem),
            typeof(PopulationToGridSystem),
            typeof(TerrainAttractivenessSystem),
            typeof(NetEdgeDensitySystem),
            typeof(LocalEffectUpdateSystem),
            typeof(CityModifierUpdateSystem)
        };

        // UpdateSystem reflection handles (verified against CS2 1.7.0f1 Game.UpdateSystem).
        private static FieldInfo s_SystemsField;
        private static FieldInfo s_RefMapField;
        private static FieldInfo s_IsDirtyField;
        private static FieldInfo s_DataPhaseField;
        private static FieldInfo s_DataIntervalField;
        private static FieldInfo s_DataOffsetField;
        private static FieldInfo s_DataResetIntervalField;
        private static FieldInfo s_DataSystemField;
        private static bool s_ReflectionInitialized;
        private static bool s_ReflectionReady;

        // Cached runtime state for Harmony prefixes (zero allocations on hot paths).
        private static SimulationSystem s_SimulationSystem;
        private static LightingSystem s_LightingSystem;
        private static int s_LastBrightness = -1;
        private static uint s_StreetLightSweepUntilFrame;

        private readonly Dictionary<Type, SystemScheduleSnapshot> m_VanillaSnapshots =
            new Dictionary<Type, SystemScheduleSnapshot>(32);

        private ConflictDetector m_Conflicts;
        private bool m_LoggedMapExtDemandYield;

        public void RegisterPatches(Harmony harmony, ConflictDetector conflicts)
        {
            m_Conflicts = conflicts;
            EnsureReflection();

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TelecomEfficiencySystem),
                "OnUpdate",
                prefix: AccessTools.Method(typeof(CadenceThrottleManager), nameof(TelecomEfficiencyOnUpdatePrefix)),
                tag: "Simulation.TelecomEfficiencySweepGate");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(StreetLightSystem),
                "OnUpdate",
                prefix: AccessTools.Method(typeof(CadenceThrottleManager), nameof(StreetLightOnUpdatePrefix)),
                tag: "Simulation.StreetLightSweepGate");
        }

        public void ResetTransientCaches()
        {
            s_SimulationSystem = null;
            s_LightingSystem = null;
            s_LastBrightness = -1;
            s_StreetLightSweepUntilFrame = 0u;
        }

        public void ApplySettings(World world, OptimizedSkylinesSettings settings)
        {
            UpdateSystem updateSystem = ResolveUpdateSystem(world);
            if (updateSystem == null || !EnsureReflection())
            {
                return;
            }

            if (settings == null || !settings.CpuActive)
            {
                RestoreAll(updateSystem);
                ResetTransientCaches();
                return;
            }

            bool dirty = false;
            int demandInterval = TuningPolicy.DemandInterval((int)settings.DemandCountingCadence, PerformanceDiagnosticsModule.DemandLevel);

            // 1. Demand & Counting group (yields if MapExt2/EconomyEX is present).
            if (m_Conflicts != null && m_Conflicts.HasMapExtOrEconomyEx)
            {
                if (!m_LoggedMapExtDemandYield)
                {
                    m_LoggedMapExtDemandYield = true;
                    Mod.Log.Info("[Simulation] MapExt2/EconomyEX detected — yielding Demand/Counting cadence throttling.");
                }
            }
            else
            {
                if (demandInterval <= 16)
                {
                    for (int i = 0; i < s_DemandGroup.Length; i++)
                    {
                        dirty |= RestoreSystem(updateSystem, s_DemandGroup[i].SystemType);
                    }
                }
                else if (IsPowerOfTwo(demandInterval))
                {
                    for (int i = 0; i < s_DemandGroup.Length; i++)
                    {
                        DemandSystemEntry entry = s_DemandGroup[i];
                        int offset = entry.ScaledOffset < demandInterval ? entry.ScaledOffset : (entry.ScaledOffset & (demandInterval - 1));
                        dirty |= SetSystemSchedule(updateSystem, entry.SystemType, demandInterval, offset);
                    }
                }
            }

            // Benchmark-only reversals isolate the cost of restoring these schedules.
            int changedSchedules = 0;
            Trial trial = RuntimeOptions.Current;
            if (m_Conflicts == null || !m_Conflicts.HasMapExtOrEconomyEx)
            {
                if ((trial == Trial.LegacyWorkplaces || trial == Trial.JobLegacyWorkplaces || trial == Trial.LegacyPack)
                    && SetSystemSchedule(updateSystem, typeof(CountWorkplacesSystem), 128, 2))
                    changedSchedules |= 1;
                if ((trial == Trial.LegacyHouseholds || trial == Trial.LegacyPack)
                    && SetSystemSchedule(updateSystem, typeof(CountHouseholdDataSystem), 128, 6))
                    changedSchedules |= 2;
            }
            if (trial == Trial.LegacyWind || trial == Trial.LegacyPack)
            {
                foreach (Type type in new[] { typeof(WindSimulationSystem), typeof(WindSystem) })
                    if (TryGetVanillaSnapshot(updateSystem, type, out var schedule) &&
                        SetSystemSchedule(updateSystem, type, ScalePowerOfTwoInterval(schedule.Interval, 2,
                            MaxThrottledInterval), keepOrNormalizeOffset: true))
                        changedSchedules |= type == typeof(WindSimulationSystem) ? 4 : 8;
            }
            RuntimeOptions.ScheduleMask |= changedSchedules;
            if (changedSchedules != 0) dirty = RuntimeOptions.ScheduleChanged = true;

            // WetnessSystem also advances serialized snow. Dry weather alone cannot prove convergence.
            if (settings.ThrottleCosmeticSurfaces)
                dirty |= SetSystemSchedule(updateSystem, typeof(DirtynessSystem), 1024, keepOrNormalizeOffset: true);
            else
                dirty |= RestoreSystem(updateSystem, typeof(DirtynessSystem));

            // 3. Redundant Sweeps (CountCityStoredResourceSystem: 2048 -> 8192).
            // TelecomEfficiencySystem and StreetLightSystem keep their vanilla UpdateFrame
            // intervals and are gated cleanly via Harmony prefixes below.
            if (settings.ThrottleRedundantSweeps)
            {
                dirty |= SetSystemSchedule(updateSystem, typeof(CountCityStoredResourceSystem), 8192, keepOrNormalizeOffset: true);
            }
            else
            {
                dirty |= RestoreSystem(updateSystem, typeof(CountCityStoredResourceSystem));
                s_LastBrightness = -1;
                s_StreetLightSweepUntilFrame = 0u;
            }

            // 4. Slow CellMap & Modifier systems (1x / 2x / 4x multiplier, capped <= 65536).
            int cellMapMultiplier = (int)settings.SlowCellMapThrottle;
            if (cellMapMultiplier <= 1)
            {
                for (int i = 0; i < s_SlowCellMapSystems.Length; i++)
                {
                    dirty |= RestoreSystem(updateSystem, s_SlowCellMapSystems[i]);
                }
            }
            else
            {
                for (int i = 0; i < s_SlowCellMapSystems.Length; i++)
                {
                    Type systemType = s_SlowCellMapSystems[i];
                    if (TryGetVanillaSnapshot(updateSystem, systemType, out SystemScheduleSnapshot snapshot))
                    {
                        int scaled = ScalePowerOfTwoInterval(snapshot.Interval, cellMapMultiplier, MaxThrottledInterval);
                        dirty |= SetSystemSchedule(updateSystem, systemType, scaled, keepOrNormalizeOffset: true);
                    }
                }
            }

            if (dirty)
            {
                MarkUpdateSystemDirty(updateSystem);
                if (settings.VerboseLogging)
                {
                    Mod.Log.Info(
                        $"[Simulation] Applied cadence settings: Demand={demandInterval}, " +
                        $"CosmeticSurfaces={settings.ThrottleCosmeticSurfaces}, " +
                        $"RedundantSweeps={settings.ThrottleRedundantSweeps}, " +
                        $"SlowCellMaps={settings.SlowCellMapThrottle}.");
                }
            }
        }

        /// <summary>
        /// Allows companion helpers (e.g., <see cref="DeadSystemDisabler"/>) to adjust a single
        /// GameSimulation system's interval with automatic vanilla snapshotting and restoration.
        /// </summary>
        public void SetManagedInterval(World world, Type systemType, int targetInterval, int? explicitOffset = null)
        {
            UpdateSystem updateSystem = ResolveUpdateSystem(world);
            if (updateSystem == null || !EnsureReflection() || !IsPowerOfTwo(targetInterval))
            {
                return;
            }

            bool dirty = explicitOffset.HasValue
                ? SetSystemSchedule(updateSystem, systemType, targetInterval, explicitOffset.Value)
                : SetSystemSchedule(updateSystem, systemType, targetInterval, keepOrNormalizeOffset: true);

            if (dirty)
            {
                MarkUpdateSystemDirty(updateSystem);
            }
        }

        /// <summary>
        /// Restores a single system to its snapshotted vanilla interval/offset.
        /// </summary>
        public void RestoreManagedInterval(World world, Type systemType)
        {
            UpdateSystem updateSystem = ResolveUpdateSystem(world);
            if (updateSystem == null || !EnsureReflection())
            {
                return;
            }

            if (RestoreSystem(updateSystem, systemType))
            {
                MarkUpdateSystemDirty(updateSystem);
            }
        }

        public void RestoreAll(World world)
        {
            UpdateSystem updateSystem = ResolveUpdateSystem(world);
            if (updateSystem != null && EnsureReflection())
            {
                RestoreAll(updateSystem);
            }
            ResetTransientCaches();
        }

        private void RestoreAll(UpdateSystem updateSystem)
        {
            if (m_VanillaSnapshots.Count == 0)
            {
                return;
            }

            bool dirty = false;
            foreach (KeyValuePair<Type, SystemScheduleSnapshot> kvp in m_VanillaSnapshots)
            {
                dirty |= ApplyRawSchedule(updateSystem, kvp.Key, kvp.Value.Interval, kvp.Value.Offset, kvp.Value.ResetInterval);
            }

            if (dirty)
            {
                MarkUpdateSystemDirty(updateSystem);
            }
        }

        private bool RestoreSystem(UpdateSystem updateSystem, Type systemType)
        {
            if (!m_VanillaSnapshots.TryGetValue(systemType, out SystemScheduleSnapshot snapshot))
            {
                return false;
            }

            return ApplyRawSchedule(updateSystem, systemType, snapshot.Interval, snapshot.Offset, snapshot.ResetInterval);
        }

        private bool SetSystemSchedule(UpdateSystem updateSystem, Type systemType, int newInterval, int explicitOffset)
        {
            if (!TryGetVanillaSnapshot(updateSystem, systemType, out SystemScheduleSnapshot snapshot))
            {
                return false;
            }

            int clampedOffset = explicitOffset >= 0 ? (explicitOffset & (newInterval - 1)) : -1;
            int resetInterval = snapshot.ResetInterval == int.MaxValue ? int.MaxValue : newInterval;
            return ApplyRawSchedule(updateSystem, systemType, newInterval, clampedOffset, resetInterval);
        }

        private bool SetSystemSchedule(UpdateSystem updateSystem, Type systemType, int newInterval, bool keepOrNormalizeOffset)
        {
            if (!TryGetVanillaSnapshot(updateSystem, systemType, out SystemScheduleSnapshot snapshot))
            {
                return false;
            }

            int newOffset = snapshot.Offset;
            if (keepOrNormalizeOffset && newOffset >= 0)
            {
                newOffset &= (newInterval - 1);
            }

            int resetInterval = snapshot.ResetInterval == int.MaxValue ? int.MaxValue : newInterval;
            return ApplyRawSchedule(updateSystem, systemType, newInterval, newOffset, resetInterval);
        }

        private bool TryGetVanillaSnapshot(UpdateSystem updateSystem, Type systemType, out SystemScheduleSnapshot snapshot)
        {
            if (m_VanillaSnapshots.TryGetValue(systemType, out snapshot))
            {
                return true;
            }

            if (TryReadGameSimulationSchedule(updateSystem, systemType, out snapshot))
            {
                m_VanillaSnapshots[systemType] = snapshot;
                return true;
            }

            return false;
        }

        private static bool TryReadGameSimulationSchedule(UpdateSystem updateSystem, Type systemType, out SystemScheduleSnapshot snapshot)
        {
            IList systems = s_SystemsField.GetValue(updateSystem) as IList;
            if (TryFindInSystemDataList(systems, systemType, out int index))
            {
                object entry = systems[index];
                snapshot = new SystemScheduleSnapshot
                {
                    Interval = (int)s_DataIntervalField.GetValue(entry),
                    Offset = (int)s_DataOffsetField.GetValue(entry),
                    ResetInterval = (int)s_DataResetIntervalField.GetValue(entry)
                };
                return true;
            }

            if (s_RefMapField != null && s_RefMapField.GetValue(updateSystem) is IDictionary refMap)
            {
                foreach (DictionaryEntry kvp in refMap)
                {
                    if (kvp.Value is IList refList && TryFindInSystemDataList(refList, systemType, out int refIndex))
                    {
                        object entry = refList[refIndex];
                        snapshot = new SystemScheduleSnapshot
                        {
                            Interval = (int)s_DataIntervalField.GetValue(entry),
                            Offset = (int)s_DataOffsetField.GetValue(entry),
                            ResetInterval = (int)s_DataResetIntervalField.GetValue(entry)
                        };
                        return true;
                    }
                }
            }

            snapshot = default;
            return false;
        }

        private static bool ApplyRawSchedule(UpdateSystem updateSystem, Type systemType, int interval, int offset, int resetInterval)
        {
            bool changed = false;

            IList systems = s_SystemsField.GetValue(updateSystem) as IList;
            changed |= UpdateInSystemDataList(systems, systemType, interval, offset, resetInterval);

            if (!changed && s_RefMapField != null && s_RefMapField.GetValue(updateSystem) is IDictionary refMap)
            {
                foreach (DictionaryEntry kvp in refMap)
                {
                    if (kvp.Value is IList refList)
                    {
                        changed |= UpdateInSystemDataList(refList, systemType, interval, offset, resetInterval);
                    }
                }
            }

            return changed;
        }

        private static bool TryFindInSystemDataList(IList list, Type systemType, out int foundIndex)
        {
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    object entry = list[i];
                    if (entry == null)
                    {
                        continue;
                    }

                    SystemUpdatePhase phase = (SystemUpdatePhase)s_DataPhaseField.GetValue(entry);
                    if (phase != SystemUpdatePhase.GameSimulation)
                    {
                        continue;
                    }

                    object sys = s_DataSystemField.GetValue(entry);
                    if (sys != null && sys.GetType() == systemType)
                    {
                        foundIndex = i;
                        return true;
                    }
                }
            }

            foundIndex = -1;
            return false;
        }

        private static bool UpdateInSystemDataList(IList list, Type systemType, int interval, int offset, int resetInterval)
        {
            if (list == null)
            {
                return false;
            }

            bool modified = false;
            for (int i = 0; i < list.Count; i++)
            {
                object entry = list[i];
                if (entry == null)
                {
                    continue;
                }

                SystemUpdatePhase phase = (SystemUpdatePhase)s_DataPhaseField.GetValue(entry);
                if (phase != SystemUpdatePhase.GameSimulation)
                {
                    continue;
                }

                object sys = s_DataSystemField.GetValue(entry);
                if (sys == null || sys.GetType() != systemType)
                {
                    continue;
                }

                int currentInterval = (int)s_DataIntervalField.GetValue(entry);
                int currentOffset = (int)s_DataOffsetField.GetValue(entry);
                int currentReset = (int)s_DataResetIntervalField.GetValue(entry);

                if (currentInterval == interval && currentOffset == offset && currentReset == resetInterval)
                {
                    continue;
                }

                s_DataIntervalField.SetValue(entry, interval);
                s_DataOffsetField.SetValue(entry, offset);
                s_DataResetIntervalField.SetValue(entry, resetInterval);
                list[i] = entry;
                modified = true;
            }

            return modified;
        }

        private static void MarkUpdateSystemDirty(UpdateSystem updateSystem)
        {
            s_IsDirtyField.SetValue(updateSystem, true);
        }

        private static UpdateSystem ResolveUpdateSystem(World world)
        {
            if (Mod.GameUpdateSystem != null)
            {
                return Mod.GameUpdateSystem;
            }

            return world?.GetExistingSystemManaged<UpdateSystem>();
        }

        private static bool EnsureReflection()
        {
            if (s_ReflectionInitialized)
            {
                return s_ReflectionReady;
            }

            s_ReflectionInitialized = true;
            try
            {
                Type updateSystemType = typeof(UpdateSystem);
                s_SystemsField = HarmonyGuard.FindField(updateSystemType, "m_Systems", "UpdateSystem.m_Systems");
                s_RefMapField = HarmonyGuard.FindField(updateSystemType, "m_RefMap", "UpdateSystem.m_RefMap");
                s_IsDirtyField = HarmonyGuard.FindField(updateSystemType, "m_IsDirty", "UpdateSystem.m_IsDirty");

                Type systemDataType = updateSystemType.GetNestedType("SystemData", BindingFlags.NonPublic);
                if (systemDataType == null)
                {
                    Mod.Log.Warn("[Reflect:UpdateSystem.SystemData] Nested struct 'SystemData' not found.");
                    s_ReflectionReady = false;
                    return false;
                }

                s_DataPhaseField = HarmonyGuard.FindField(systemDataType, "m_Phase", "SystemData.m_Phase");
                s_DataIntervalField = HarmonyGuard.FindField(systemDataType, "m_Interval", "SystemData.m_Interval");
                s_DataOffsetField = HarmonyGuard.FindField(systemDataType, "m_Offset", "SystemData.m_Offset");
                s_DataResetIntervalField = HarmonyGuard.FindField(systemDataType, "m_ResetInterval", "SystemData.m_ResetInterval");
                s_DataSystemField = HarmonyGuard.FindField(systemDataType, "m_System", "SystemData.m_System");

                s_ReflectionReady =
                    s_SystemsField != null &&
                    s_IsDirtyField != null &&
                    s_DataPhaseField != null &&
                    s_DataIntervalField != null &&
                    s_DataOffsetField != null &&
                    s_DataResetIntervalField != null &&
                    s_DataSystemField != null;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Simulation] Failed to initialize UpdateSystem reflection: {ex.Message}");
                s_ReflectionReady = false;
            }

            return s_ReflectionReady;
        }

        private static bool IsPowerOfTwo(int value)
        {
            return value > 0 && (value & (value - 1)) == 0;
        }

        private static int ScalePowerOfTwoInterval(int baseInterval, int multiplier, int maxInterval)
        {
            long candidate = (long)baseInterval * multiplier;
            if (candidate >= maxInterval)
            {
                return maxInterval;
            }

            int result = (int)candidate;
            if (IsPowerOfTwo(result))
            {
                return result;
            }

            // Round up to nearest safe power of two, capped at maxInterval.
            int pow2 = 1;
            while (pow2 < result && pow2 < maxInterval)
            {
                pow2 <<= 1;
            }
            return pow2;
        }

        // -----------------------------------------------------------------
        // Harmony Prefixes (zero-allocation hot paths)
        // -----------------------------------------------------------------

        /// <summary>
        /// Preserves <see cref="TelecomEfficiencySystem"/>'s 16-bucket <c>UpdateFrame</c>
        /// partitioning (interval 32 -> full sweep every 512 frames) while allowing one
        /// complete 512-frame sweep per 4096 frames to align with <see cref="TelecomCoverageSystem"/>.
        /// </summary>
        private static bool TelecomEfficiencyOnUpdatePrefix(TelecomEfficiencySystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings == null || !settings.CpuActive || !settings.ThrottleRedundantSweeps)
            {
                return true;
            }

            SimulationSystem sim = s_SimulationSystem;
            if (sim == null)
            {
                sim = __instance.World?.GetExistingSystemManaged<SimulationSystem>();
                s_SimulationSystem = sim;
                if (sim == null)
                {
                    return true;
                }
            }

            return (sim.frameIndex & 4095u) < 512u;
        }

        /// <summary>
        /// Preserves <see cref="StreetLightSystem"/>'s 16-bucket <c>UpdateFrame</c>
        /// partitioning (interval 16 -> full sweep every 256 frames) while running one
        /// complete 256-frame sweep every 1024 frames, PLUS immediately triggering a full
        /// 256-frame sweep whenever <see cref="LightingSystem.dayLightBrightness"/> shifts.
        /// </summary>
        private static bool StreetLightOnUpdatePrefix(StreetLightSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings == null || !settings.CpuActive || !settings.ThrottleRedundantSweeps)
            {
                return true;
            }

            SimulationSystem sim = s_SimulationSystem;
            if (sim == null)
            {
                sim = __instance.World?.GetExistingSystemManaged<SimulationSystem>();
                s_SimulationSystem = sim;
                if (sim == null)
                {
                    return true;
                }
            }

            LightingSystem lighting = s_LightingSystem;
            if (lighting == null)
            {
                lighting = __instance.World?.GetExistingSystemManaged<LightingSystem>();
                s_LightingSystem = lighting;
                if (lighting == null)
                {
                    return true;
                }
            }

            uint frameIndex = sim.frameIndex;
            int brightness = Mathf.RoundToInt(lighting.dayLightBrightness * 1000f);

            if (s_LastBrightness < 0 || Math.Abs(brightness - s_LastBrightness) >= StreetLightBrightnessDeltaThreshold)
            {
                s_LastBrightness = brightness;
                s_StreetLightSweepUntilFrame = frameIndex + 256u;
                return true;
            }

            if ((int)(s_StreetLightSweepUntilFrame - frameIndex) > 0)
            {
                return true;
            }

            if ((frameIndex & 1023u) < 256u)
            {
                s_LastBrightness = brightness;
                return true;
            }

            return false;
        }
    }
}
