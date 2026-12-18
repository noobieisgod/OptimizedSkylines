using System;
using System.Reflection;
using Game.Buildings;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Collections;
using Unity.Entities;

namespace OptimizedSkylines.Modules.Simulation
{
    /// <summary>
    /// Handles verified zero-trade-off CS2 1.7.0f1 simulation waste &amp; bug fixes:
    /// <list type="bullet">
    ///   <item><see cref="NetUpkeepSystem"/>: dead system whose Burst job sums upkeep into a discarded local variable.</item>
    ///   <item><see cref="VirtualAmusementRideCartSpawnSystem"/>: avoids unconditional <c>BuildReleaseContext()</c> +
    ///         <c>PathfindSetupSystem.GetQueue(this, 64)</c> + RW <c>AmusementRideSeat</c> main-thread sync every 16 frames
    ///         when all virtual rides already have live carts, and scales its recovery check from 16 to 256 frames.</item>
    ///   <item><see cref="UtilityFeeSystem"/>: fixes <c>m_GarbageFacilityQuery</c> which erroneously required
    ///         <c>ComponentType.ReadOnly&lt;Destroyed&gt;()</c> instead of <c>ComponentType.Exclude&lt;Destroyed&gt;()</c>.</item>
    /// </list>
    /// Note on <see cref="ServiceFeeSystem"/>: verified in CS2 1.7.0f1 that <c>OnUpdate</c> (interval 2048)
    /// calls <c>m_CollectedFeeGroup.ToEntityArray(Allocator.TempJob)</c> after scheduling <c>FeeToCityJob</c>,
    /// causing a sync point once every ~34 seconds. Because <c>PayFeeJob</c>, <c>FeeToCityJob</c>,
    /// <c>TriggerJob</c>, and <c>TypeHandle</c> are private Burst-compiled structs, patching <c>ServiceFeeSystem.OnUpdate</c>
    /// would require a brittle IL transpiler or non-Burst fallback for negligible gain and is intentionally omitted.
    /// </summary>
    public sealed class DeadSystemDisabler
    {
        private const int VirtualRideRecoveryInterval = 256;
        private const int VirtualRideVanillaOffset = 13;

        private readonly CadenceThrottleManager m_CadenceManager;

        // VirtualAmusementRideCartSpawnSystem reflection & cached query (zero alloc on hot path).
        private static FieldInfo s_RideBuildingQueryField;
        private static VirtualAmusementRideCartSpawnSystem s_CachedRideSystem;
        private static EntityQuery s_CachedRideQuery;
        private static bool s_HasCachedRideQuery;

        // UtilityFeeSystem reflection & lossless vanilla/fixed query swap state.
        private static FieldInfo s_UtilityGarbageQueryField;
        private static MethodInfo s_GetEntityQueryMethod;
        private static UtilityFeeSystem s_TrackedUtilityFeeSystem;
        private static EntityQuery s_OriginalGarbageFacilityQuery;
        private static EntityQuery s_FixedGarbageFacilityQuery;
        private static bool s_HasUtilityFeeQueries;
        private static bool s_UtilityFeeQueryFixed;

        private bool m_DisabledNetUpkeep;

        public DeadSystemDisabler(CadenceThrottleManager cadenceManager)
        {
            m_CadenceManager = cadenceManager;
        }

        public void RegisterPatches(Harmony harmony)
        {
            s_RideBuildingQueryField = HarmonyGuard.FindField(
                typeof(VirtualAmusementRideCartSpawnSystem),
                "m_BuildingQuery",
                "VirtualRide.m_BuildingQuery");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(VirtualAmusementRideCartSpawnSystem),
                "OnUpdate",
                prefix: AccessTools.Method(typeof(DeadSystemDisabler), nameof(VirtualRideOnUpdatePrefix)),
                tag: "Simulation.VirtualRideSyncFix");

            s_UtilityGarbageQueryField = HarmonyGuard.FindField(
                typeof(UtilityFeeSystem),
                "m_GarbageFacilityQuery",
                "UtilityFeeSystem.m_GarbageFacilityQuery");

            s_GetEntityQueryMethod = AccessTools.Method(
                typeof(UtilityFeeSystem),
                "GetEntityQuery",
                new[] { typeof(ComponentType[]) });

            if (s_GetEntityQueryMethod == null)
            {
                Mod.Log.Warn("[Reflect:UtilityFeeSystem] ComponentSystemBase.GetEntityQuery(ComponentType[]) not found.");
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(UtilityFeeSystem),
                "OnCreate",
                postfix: AccessTools.Method(typeof(DeadSystemDisabler), nameof(UtilityFeeOnCreatePostfix)),
                tag: "Simulation.UtilityFeeDestroyedQueryFix");
        }

        public void ResetTransientCaches()
        {
            s_CachedRideSystem = null;
            s_HasCachedRideQuery = false;
        }

        public void ApplySettings(World world, OptimizedSkylinesSettings settings)
        {
            if (world == null)
            {
                return;
            }

            bool active = settings != null && settings.CpuActive;

            // 1. Dead NetUpkeepSystem.
            ApplyNetUpkeepState(world, active && settings.DisableDeadNetUpkeepSystem);

            // 2. VirtualAmusementRideCartSpawnSystem cadence (16 -> 256) + prefix guard.
            if (active && settings.FixVirtualRideSyncSpike)
            {
                m_CadenceManager.SetManagedInterval(
                    world,
                    typeof(VirtualAmusementRideCartSpawnSystem),
                    VirtualRideRecoveryInterval,
                    VirtualRideVanillaOffset);
            }
            else
            {
                m_CadenceManager.RestoreManagedInterval(world, typeof(VirtualAmusementRideCartSpawnSystem));
            }

            // 3. UtilityFeeSystem m_GarbageFacilityQuery ReadOnly<Destroyed> -> Exclude<Destroyed>.
            ApplyUtilityFeeFix(world, active && settings.FixServiceAndUtilityFeeBugs);
        }

        public void RestoreAll(World world)
        {
            if (world != null)
            {
                ApplyNetUpkeepState(world, disable: false);
                m_CadenceManager.RestoreManagedInterval(world, typeof(VirtualAmusementRideCartSpawnSystem));
                ApplyUtilityFeeFix(world, applyFix: false);
            }

            ResetTransientCaches();
            s_TrackedUtilityFeeSystem = null;
            s_HasUtilityFeeQueries = false;
            s_UtilityFeeQueryFixed = false;
        }

        private void ApplyNetUpkeepState(World world, bool disable)
        {
            NetUpkeepSystem netUpkeep = world.GetExistingSystemManaged<NetUpkeepSystem>();
            if (netUpkeep == null)
            {
                return;
            }

            if (disable)
            {
                if (netUpkeep.Enabled)
                {
                    netUpkeep.Enabled = false;
                    if (Mod.Settings?.VerboseLogging == true)
                    {
                        Mod.Log.Info("[Simulation] Disabled dead NetUpkeepSystem.");
                    }
                }
                m_DisabledNetUpkeep = true;
            }
            else if (m_DisabledNetUpkeep)
            {
                netUpkeep.Enabled = true;
                m_DisabledNetUpkeep = false;
                if (Mod.Settings?.VerboseLogging == true)
                {
                    Mod.Log.Info("[Simulation] Re-enabled NetUpkeepSystem.");
                }
            }
        }

        private static void ApplyUtilityFeeFix(World world, bool applyFix)
        {
            UtilityFeeSystem utilityFeeSystem = world.GetExistingSystemManaged<UtilityFeeSystem>();
            if (utilityFeeSystem == null)
            {
                return;
            }

            ApplyUtilityFeeFixToInstance(utilityFeeSystem, applyFix);
        }

        private static void ApplyUtilityFeeFixToInstance(UtilityFeeSystem system, bool applyFix)
        {
            if (system == null || s_UtilityGarbageQueryField == null || s_GetEntityQueryMethod == null)
            {
                return;
            }

            try
            {
                if (!ReferenceEquals(s_TrackedUtilityFeeSystem, system))
                {
                    s_TrackedUtilityFeeSystem = system;
                    s_HasUtilityFeeQueries = false;
                    s_UtilityFeeQueryFixed = false;
                }

                if (!s_HasUtilityFeeQueries)
                {
                    if (!applyFix)
                    {
                        return;
                    }

                    s_OriginalGarbageFacilityQuery = (EntityQuery)s_UtilityGarbageQueryField.GetValue(system);

                    // Exact vanilla UtilityFeeSystem.OnCreate (L473) query with Destroyed corrected from ReadOnly -> Exclude.
                    ComponentType[] fixedTypes =
                    {
                        ComponentType.ReadOnly<Game.Buildings.GarbageFacility>(),
                        ComponentType.Exclude<Game.Objects.OutsideConnection>(),
                        ComponentType.Exclude<Deleted>(),
                        ComponentType.Exclude<Destroyed>(),
                        ComponentType.Exclude<Temp>()
                    };

                    s_FixedGarbageFacilityQuery = (EntityQuery)s_GetEntityQueryMethod.Invoke(system, new object[] { fixedTypes });
                    s_HasUtilityFeeQueries = true;
                }

                if (applyFix && !s_UtilityFeeQueryFixed)
                {
                    s_UtilityGarbageQueryField.SetValue(system, s_FixedGarbageFacilityQuery);
                    s_UtilityFeeQueryFixed = true;
                    if (Mod.Settings?.VerboseLogging == true)
                    {
                        Mod.Log.Info("[Simulation] Applied UtilityFeeSystem.m_GarbageFacilityQuery Exclude<Destroyed> fix.");
                    }
                }
                else if (!applyFix && s_UtilityFeeQueryFixed)
                {
                    s_UtilityGarbageQueryField.SetValue(system, s_OriginalGarbageFacilityQuery);
                    s_UtilityFeeQueryFixed = false;
                    if (Mod.Settings?.VerboseLogging == true)
                    {
                        Mod.Log.Info("[Simulation] Restored vanilla UtilityFeeSystem.m_GarbageFacilityQuery.");
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Simulation] UtilityFeeSystem query fix failed cleanly: {ex.Message}");
            }
        }

        // -----------------------------------------------------------------
        // Harmony Hooks
        // -----------------------------------------------------------------

        /// <summary>
        /// Fast read-only pre-check for <see cref="VirtualAmusementRideCartSpawnSystem.OnUpdate"/>.
        /// If every virtual amusement ride building already has a live cart, skips vanilla OnUpdate
        /// completely so it never calls <c>BuildReleaseContext()</c>, <c>PathfindSetupSystem.GetQueue(this, 64)</c>,
        /// or RW <c>AmusementRideSeat</c> lookups. Falls through to vanilla untouched whenever any ride needs a cart.
        /// </summary>
        private static bool VirtualRideOnUpdatePrefix(VirtualAmusementRideCartSpawnSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings == null || !settings.CpuActive || !settings.FixVirtualRideSyncSpike || s_RideBuildingQueryField == null)
            {
                return true;
            }

            if (!s_HasCachedRideQuery || !ReferenceEquals(s_CachedRideSystem, __instance))
            {
                s_CachedRideQuery = (EntityQuery)s_RideBuildingQueryField.GetValue(__instance);
                s_CachedRideSystem = __instance;
                s_HasCachedRideQuery = true;
            }

            EntityManager em = __instance.EntityManager;
            using (NativeArray<Entity> buildings = s_CachedRideQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < buildings.Length; i++)
                {
                    Entity building = buildings[i];
                    if (!em.HasComponent<AmusementRideSeat>(building))
                    {
                        return true;
                    }

                    DynamicBuffer<AmusementRideSeat> seats = em.GetBuffer<AmusementRideSeat>(building, true);
                    if (seats.Length == 0 || !em.Exists(seats[0].m_Cart))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void UtilityFeeOnCreatePostfix(UtilityFeeSystem __instance)
        {
            OptimizedSkylinesSettings settings = Mod.Settings;
            if (settings != null && settings.CpuActive && settings.FixServiceAndUtilityFeeBugs)
            {
                ApplyUtilityFeeFixToInstance(__instance, applyFix: true);
            }
        }
    }
}
