using System;
using System.Collections.Generic;
using Game.Triggers;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    /// <summary>
    /// Fixes vanilla 1.7.0f1 per-frame waste in TriggerSystem, CreateChirpSystem,
    /// NotificationTriggerSystem, LifePathEventSystem, and RadioTagSystem.
    /// All patches preserve NativeContainer ownership and JobHandle dependencies.
    /// </summary>
    internal static class TriggerChirpPatches
    {
        private const int kMaxRadioTagDeferFrames = 4;

        // TriggerSystem field refs
        private static AccessTools.FieldRef<TriggerSystem, List<NativeQueue<TriggerAction>>> s_TriggerQueues;
        private static AccessTools.FieldRef<TriggerSystem, JobHandle> s_TriggerDependencies;
        private static AccessTools.FieldRef<TriggerSystem, DateTime> s_TriggerLastTimedEventTime;
        private static AccessTools.FieldRef<TriggerSystem, TimeSpan> s_TriggerTimedEventInterval;

        // CreateChirpSystem field refs
        private static AccessTools.FieldRef<CreateChirpSystem, NativeQueue<ChirpCreationData>> s_ChirpQueue;
        private static AccessTools.FieldRef<CreateChirpSystem, JobHandle> s_ChirpWriteDependencies;

        // NotificationTriggerSystem field refs
        private static AccessTools.FieldRef<NotificationTriggerSystem, EntityQuery> s_NotifCreatedQuery;
        private static AccessTools.FieldRef<NotificationTriggerSystem, EntityQuery> s_NotifDeletedQuery;

        // LifePathEventSystem field refs
        private static AccessTools.FieldRef<LifePathEventSystem, EntityQuery> s_LifePathFollowedQuery;
        private static AccessTools.FieldRef<LifePathEventSystem, EntityQuery> s_LifePathDeletedFollowedQuery;
        private static AccessTools.FieldRef<LifePathEventSystem, NativeQueue<LifePathEventCreationData>> s_LifePathQueue;
        private static AccessTools.FieldRef<LifePathEventSystem, JobHandle> s_LifePathWriteDependencies;

        // RadioTagSystem field refs
        private static AccessTools.FieldRef<RadioTagSystem, NativeQueue<RadioTag>> s_RadioInputQueue;
        private static AccessTools.FieldRef<RadioTagSystem, NativeQueue<RadioTag>> s_RadioEmergencyInputQueue;
        private static AccessTools.FieldRef<RadioTagSystem, JobHandle> s_RadioInputDependencies;
        private static AccessTools.FieldRef<RadioTagSystem, JobHandle> s_RadioEmergencyInputDependencies;
        private static AccessTools.FieldRef<RadioTagSystem, JobHandle> s_RadioEmergencyDependencies;

        private static int s_RadioTagDeferCount;

        public static void Register(Harmony harmony)
        {
            RegisterTriggerSystem(harmony);
            RegisterCreateChirpSystem(harmony);
            RegisterNotificationTriggerSystem(harmony);
            RegisterLifePathEventSystem(harmony);
            RegisterRadioTagSystem(harmony);
        }

        public static void ResetState()
        {
            s_RadioTagDeferCount = 0;
        }

        private static void RegisterTriggerSystem(Harmony harmony)
        {
            s_TriggerQueues = Tier0FixesModule.CreateFieldRef<TriggerSystem, List<NativeQueue<TriggerAction>>>("m_Queues");
            s_TriggerDependencies = Tier0FixesModule.CreateFieldRef<TriggerSystem, JobHandle>("m_Dependencies");
            s_TriggerLastTimedEventTime = Tier0FixesModule.CreateFieldRef<TriggerSystem, DateTime>("m_LastTimedEventTime");
            s_TriggerTimedEventInterval = Tier0FixesModule.CreateFieldRef<TriggerSystem, TimeSpan>("m_TimedEventInterval");

            if (s_TriggerQueues == null || s_TriggerDependencies == null ||
                s_TriggerLastTimedEventTime == null || s_TriggerTimedEventInterval == null)
            {
                Mod.Log.Warn("[Patch:TriggerSystem.OnUpdate] Required fields missing; skipping patch.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TriggerSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TriggerChirpPatches), nameof(TriggerSystem_OnUpdate_Prefix)),
                tag: "TriggerSystem.OnUpdate");
        }

        private static void RegisterCreateChirpSystem(Harmony harmony)
        {
            s_ChirpQueue = Tier0FixesModule.CreateFieldRef<CreateChirpSystem, NativeQueue<ChirpCreationData>>("m_Queue");
            s_ChirpWriteDependencies = Tier0FixesModule.CreateFieldRef<CreateChirpSystem, JobHandle>("m_WriteDependencies");

            if (s_ChirpQueue == null || s_ChirpWriteDependencies == null)
            {
                Mod.Log.Warn("[Patch:CreateChirpSystem.OnUpdate] Required fields missing; skipping patch.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(CreateChirpSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TriggerChirpPatches), nameof(CreateChirpSystem_OnUpdate_Prefix)),
                tag: "CreateChirpSystem.OnUpdate");
        }

        private static void RegisterNotificationTriggerSystem(Harmony harmony)
        {
            s_NotifCreatedQuery = Tier0FixesModule.CreateFieldRef<NotificationTriggerSystem, EntityQuery>("m_CreatedNotificationsQuery");
            s_NotifDeletedQuery = Tier0FixesModule.CreateFieldRef<NotificationTriggerSystem, EntityQuery>("m_DeletedNotificationsQuery");

            if (s_NotifCreatedQuery == null || s_NotifDeletedQuery == null)
            {
                Mod.Log.Warn("[Patch:NotificationTriggerSystem.OnUpdate] Required fields missing; skipping patch.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(NotificationTriggerSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TriggerChirpPatches), nameof(NotificationTriggerSystem_OnUpdate_Prefix)),
                tag: "NotificationTriggerSystem.OnUpdate");
        }

        private static void RegisterLifePathEventSystem(Harmony harmony)
        {
            s_LifePathFollowedQuery = Tier0FixesModule.CreateFieldRef<LifePathEventSystem, EntityQuery>("m_FollowedQuery");
            s_LifePathDeletedFollowedQuery = Tier0FixesModule.CreateFieldRef<LifePathEventSystem, EntityQuery>("m_DeletedFollowedQuery");
            s_LifePathQueue = Tier0FixesModule.CreateFieldRef<LifePathEventSystem, NativeQueue<LifePathEventCreationData>>("m_Queue");
            s_LifePathWriteDependencies = Tier0FixesModule.CreateFieldRef<LifePathEventSystem, JobHandle>("m_WriteDependencies");

            if (s_LifePathFollowedQuery == null || s_LifePathDeletedFollowedQuery == null ||
                s_LifePathQueue == null || s_LifePathWriteDependencies == null)
            {
                Mod.Log.Warn("[Patch:LifePathEventSystem.OnUpdate] Required fields missing; skipping patch.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(LifePathEventSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TriggerChirpPatches), nameof(LifePathEventSystem_OnUpdate_Prefix)),
                tag: "LifePathEventSystem.OnUpdate");
        }

        private static void RegisterRadioTagSystem(Harmony harmony)
        {
            s_RadioInputQueue = Tier0FixesModule.CreateFieldRef<RadioTagSystem, NativeQueue<RadioTag>>("m_InputQueue");
            s_RadioEmergencyInputQueue = Tier0FixesModule.CreateFieldRef<RadioTagSystem, NativeQueue<RadioTag>>("m_EmergencyInputQueue");
            s_RadioInputDependencies = Tier0FixesModule.CreateFieldRef<RadioTagSystem, JobHandle>("m_InputDependencies");
            s_RadioEmergencyInputDependencies = Tier0FixesModule.CreateFieldRef<RadioTagSystem, JobHandle>("m_EmergencyInputDependencies");
            s_RadioEmergencyDependencies = Tier0FixesModule.CreateFieldRef<RadioTagSystem, JobHandle>("m_EmergencyDependencies");

            if (s_RadioInputQueue == null || s_RadioEmergencyInputQueue == null ||
                s_RadioInputDependencies == null || s_RadioEmergencyInputDependencies == null ||
                s_RadioEmergencyDependencies == null)
            {
                Mod.Log.Warn("[Patch:RadioTagSystem.OnUpdate] Required fields missing; skipping patch.");
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(RadioTagSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TriggerChirpPatches), nameof(RadioTagSystem_OnUpdate_Prefix)),
                tag: "RadioTagSystem.OnUpdate");
        }

        /// <summary>
        /// Vanilla 1.7.0f1 TriggerSystem.OnUpdate disposes empty queues when num == 0 but is missing 'return;',
        /// falling through to allocate a 0-length TempJob NativeArray, grab 5 downstream queues, read Camera.main,
        /// and schedule an empty TriggerActionJob every frame.
        /// </summary>
        private static bool TriggerSystem_OnUpdate_Prefix(TriggerSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTriggerAndChirpWaste)
            {
                return true;
            }

            List<NativeQueue<TriggerAction>> queues = s_TriggerQueues(__instance);
            if (queues == null)
            {
                return true;
            }

            ref JobHandle deps = ref s_TriggerDependencies(__instance);
            deps.Complete();

            int totalActions = 0;
            int queueCount = queues.Count;
            for (int i = 0; i < queueCount; i++)
            {
                totalActions += queues[i].Count;
            }

            if (totalActions != 0)
            {
                return true;
            }

            // Preserve the vanilla 15-minute timed traffic-average / telemetry refresh cleanly.
            if (DateTime.Now - s_TriggerLastTimedEventTime(__instance) >= s_TriggerTimedEventInterval(__instance))
            {
                return true;
            }

            for (int i = 0; i < queueCount; i++)
            {
                NativeQueue<TriggerAction> queue = queues[i];
                if (queue.IsCreated)
                {
                    queue.Dispose();
                }
            }
            queues.Clear();
            return false;
        }

        /// <summary>
        /// Vanilla CreateChirpSystem.OnUpdate allocates recentChirps, copies all citizen archetype chunks
        /// via ToArchetypeChunkListAsync, queries CityStatisticsSystem 5x, and schedules CollectRecentChirpsJob
        /// + CreateChirpJob every frame even when m_Queue is empty.
        /// Only checks m_Queue when m_WriteDependencies is already completed so we never stall the main thread
        /// or violate Unity NativeContainer safety.
        /// </summary>
        private static bool CreateChirpSystem_OnUpdate_Prefix(CreateChirpSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTriggerAndChirpWaste)
            {
                return true;
            }

            ref JobHandle writeDeps = ref s_ChirpWriteDependencies(__instance);
            if (!writeDeps.IsCompleted)
            {
                return true;
            }

            writeDeps.Complete();
            ref NativeQueue<ChirpCreationData> queue = ref s_ChirpQueue(__instance);
            if (queue.IsCreated && queue.IsEmpty())
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Vanilla NotificationTriggerSystem.OnUpdate allocates 5 TempJob NativeArrays (including all active
        /// notification icons in the city) and a TriggerSystem action buffer every frame even when no
        /// notifications were created or deleted.
        /// </summary>
        private static bool NotificationTriggerSystem_OnUpdate_Prefix(NotificationTriggerSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTriggerAndChirpWaste)
            {
                return true;
            }

            ref EntityQuery createdQuery = ref s_NotifCreatedQuery(__instance);
            ref EntityQuery deletedQuery = ref s_NotifDeletedQuery(__instance);
            if (createdQuery.IsEmptyIgnoreFilter && deletedQuery.IsEmptyIgnoreFilter)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Vanilla LifePathEventSystem.OnUpdate schedules CleanupLifePathEntriesJob and CreateLifePathEventJob
        /// (and grabs CreateChirpSystem's queue) every frame even when no followed citizens exist and m_Queue is empty.
        /// When m_DeletedFollowedQuery is empty and writers are done:
        /// - skips completely if m_Queue is empty;
        /// - clears m_Queue and skips if no citizens are followed and debug life-path chirps are disabled.
        /// </summary>
        private static bool LifePathEventSystem_OnUpdate_Prefix(LifePathEventSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTriggerAndChirpWaste)
            {
                return true;
            }

            if (!s_LifePathDeletedFollowedQuery(__instance).IsEmptyIgnoreFilter)
            {
                return true;
            }

            ref JobHandle writeDeps = ref s_LifePathWriteDependencies(__instance);
            if (!writeDeps.IsCompleted)
            {
                return true;
            }

            writeDeps.Complete();
            ref NativeQueue<LifePathEventCreationData> queue = ref s_LifePathQueue(__instance);
            if (!queue.IsCreated)
            {
                return true;
            }

            if (queue.IsEmpty())
            {
                return false;
            }

            if (s_LifePathFollowedQuery(__instance).IsEmptyIgnoreFilter && !__instance.m_DebugLifePathChirps)
            {
                queue.Clear();
                return false;
            }

            return true;
        }

        /// <summary>
        /// RadioTagSystem runs immediately after TriggerSystem in ModificationEnd and calls .Complete()
        /// on all 3 JobHandles on the main thread. When handles are already complete and both persistent
        /// input queues are empty, skip immediately; if a writer job is still in-flight, defer up to
        /// kMaxRadioTagDeferFrames so TriggerActionJob completes asynchronously without stalling the main thread.
        /// </summary>
        private static bool RadioTagSystem_OnUpdate_Prefix(RadioTagSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTriggerAndChirpWaste)
            {
                s_RadioTagDeferCount = 0;
                return true;
            }

            ref JobHandle inputDeps = ref s_RadioInputDependencies(__instance);
            ref JobHandle emergencyInputDeps = ref s_RadioEmergencyInputDependencies(__instance);
            ref JobHandle emergencyDeps = ref s_RadioEmergencyDependencies(__instance);

            if (inputDeps.IsCompleted && emergencyInputDeps.IsCompleted && emergencyDeps.IsCompleted)
            {
                s_RadioTagDeferCount = 0;
                inputDeps.Complete();
                emergencyInputDeps.Complete();
                emergencyDeps.Complete();

                ref NativeQueue<RadioTag> inputQueue = ref s_RadioInputQueue(__instance);
                ref NativeQueue<RadioTag> emergencyInputQueue = ref s_RadioEmergencyInputQueue(__instance);
                if (inputQueue.IsCreated && emergencyInputQueue.IsCreated &&
                    inputQueue.IsEmpty() && emergencyInputQueue.IsEmpty())
                {
                    return false;
                }

                return true;
            }

            if (s_RadioTagDeferCount < kMaxRadioTagDeferFrames)
            {
                s_RadioTagDeferCount++;
                return false;
            }

            s_RadioTagDeferCount = 0;
            return true;
        }
    }
}
