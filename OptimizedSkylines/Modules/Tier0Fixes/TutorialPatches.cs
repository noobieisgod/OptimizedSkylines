using System;
using Colossal.Serialization.Entities;
using Game;
using Game.SceneFlow;
using Game.Settings;
using Game.Tutorials;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    /// <summary>
    /// Fixes vanilla 1.7.0f1 tutorial overhead:
    /// 1. GameTutorialsUISystem.OnUpdate bug where m_WasEnabled is never updated after toggling tutorials,
    ///    causing full category + tutorial map re-serialization every frame.
    /// 2. TutorialSystem.FindNextTutorial() allocating TempJob NativeArrays every frame when !tutorialEnabled.
    /// 3. Disables idle TutorialActivationSystem (8 sub-systems), TutorialDeactivationSystem (4 sub-systems),
    ///    and TutorialTriggerSystem (8 sub-systems) when tutorials are off and no Advisor tutorial is active,
    ///    after allowing ClearTutorialLocks() to complete, and immediately restores them on Advisor/settings change.
    /// </summary>
    internal static class TutorialPatches
    {
        private const int kClearLocksGraceFrameCount = 3;

        // TutorialsUISystem (base of GameTutorialsUISystem) field refs
        private static AccessTools.FieldRef<TutorialsUISystem, bool> s_WasEnabledField;
        private static AccessTools.FieldRef<TutorialsUISystem, ITutorialSystem> s_TutorialSystemField;

        // TutorialEventActivationSystem queue field refs (drained safely while TutorialActivationSystem is disabled)
        private static AccessTools.FieldRef<TutorialEventActivationSystem, NativeQueue<Entity>> s_EventActivationQueue;
        private static AccessTools.FieldRef<TutorialEventActivationSystem, JobHandle> s_EventActivationDeps;

        // Cached ECS system references
        private static World s_CachedWorld;
        private static TutorialSystem s_TutorialSystem;
        private static TutorialActivationSystem s_ActivationSystem;
        private static TutorialDeactivationSystem s_DeactivationSystem;
        private static TutorialTriggerSystem s_TriggerSystem;
        private static TutorialEventActivationSystem s_EventActivationSystem;

        private static bool s_SubsystemsDisabled;
        private static bool s_LastKnownTutorialEnabled = true;
        private static int s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;

        public static void Register(Harmony harmony)
        {
            s_WasEnabledField = Tier0FixesModule.CreateFieldRef<TutorialsUISystem, bool>("m_WasEnabled");
            s_TutorialSystemField = Tier0FixesModule.CreateFieldRef<TutorialsUISystem, ITutorialSystem>("m_TutorialSystem");

            s_EventActivationQueue = Tier0FixesModule.CreateFieldRef<TutorialEventActivationSystem, NativeQueue<Entity>>("m_ActivationQueue");
            s_EventActivationDeps = Tier0FixesModule.CreateFieldRef<TutorialEventActivationSystem, JobHandle>("m_InputDependencies");

            if (s_WasEnabledField != null && s_TutorialSystemField != null)
            {
                HarmonyGuard.PatchMethod(
                    harmony,
                    typeof(GameTutorialsUISystem),
                    "OnUpdate",
                    Type.EmptyTypes,
                    postfix: AccessTools.Method(typeof(TutorialPatches), nameof(GameTutorialsUISystem_OnUpdate_Postfix)),
                    tag: "GameTutorialsUISystem.OnUpdate");
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TutorialSystem),
                "FindNextTutorial",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TutorialPatches), nameof(TutorialSystem_FindNextTutorial_Prefix)),
                tag: "TutorialSystem.FindNextTutorial");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TutorialSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(TutorialPatches), nameof(TutorialSystem_OnUpdate_Prefix)),
                tag: "TutorialSystem.OnUpdate");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TutorialSystem),
                "ForceTutorial",
                new[] { typeof(Entity), typeof(Entity), typeof(bool) },
                postfix: AccessTools.Method(typeof(TutorialPatches), nameof(TutorialSystem_ForceTutorial_Postfix)),
                tag: "TutorialSystem.ForceTutorial");
        }

        public static void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            EnsureSystemRefs(host?.World);

            // Restore before preload finishes so editor/new-game transitions always start from clean state.
            if (s_SubsystemsDisabled)
            {
                RestoreSubsystems(mode);
            }

            s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;
            s_LastKnownTutorialEnabled = SharedSettings.instance?.gameplay?.showTutorials ?? true;
        }

        public static void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            EnsureSystemRefs(host?.World);
            s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;
            s_LastKnownTutorialEnabled = SharedSettings.instance?.gameplay?.showTutorials ?? true;

            // Defend against CS2 reload resurrection; actual disabling waits until ClearTutorialLocks grace completes.
            if (Mod.Settings != null)
            {
                EvaluateSubsystemGating(host, Mod.Settings);
            }
        }

        public static void OnSettingsApplied(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            EnsureSystemRefs(host?.World);
            EvaluateSubsystemGating(host, settings);
        }

        public static void OnLateUpdate(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            EnsureSystemRefs(host?.World);
            EvaluateSubsystemGating(host, settings);
        }

        public static void OnDispose()
        {
            if (s_SubsystemsDisabled)
            {
                GameMode mode = GameManager.instance != null ? GameManager.instance.gameMode : GameMode.Other;
                RestoreSubsystems(mode);
            }

            s_CachedWorld = null;
            s_TutorialSystem = null;
            s_ActivationSystem = null;
            s_DeactivationSystem = null;
            s_TriggerSystem = null;
            s_EventActivationSystem = null;
            s_SubsystemsDisabled = false;
            s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;
        }

        private static void EnsureSystemRefs(World world)
        {
            if (world == null || !world.IsCreated)
            {
                world = World.DefaultGameObjectInjectionWorld;
            }

            if (world == null || !world.IsCreated)
            {
                return;
            }

            if (s_CachedWorld == world && s_TutorialSystem != null)
            {
                return;
            }

            s_CachedWorld = world;
            s_TutorialSystem = world.GetExistingSystemManaged<TutorialSystem>();
            s_ActivationSystem = world.GetExistingSystemManaged<TutorialActivationSystem>();
            s_DeactivationSystem = world.GetExistingSystemManaged<TutorialDeactivationSystem>();
            s_TriggerSystem = world.GetExistingSystemManaged<TutorialTriggerSystem>();
            s_EventActivationSystem = world.GetExistingSystemManaged<TutorialEventActivationSystem>();
        }

        private static void EvaluateSubsystemGating(OptimizerLifecycleSystem host, OptimizedSkylinesSettings settings)
        {
            if (host == null || settings == null)
            {
                return;
            }

            GameMode mode = host.CurrentGameMode;
            bool gameplayTutorialsEnabled = SharedSettings.instance?.gameplay?.showTutorials ?? true;

            if (s_LastKnownTutorialEnabled && !gameplayTutorialsEnabled)
            {
                s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;
            }
            s_LastKnownTutorialEnabled = gameplayTutorialsEnabled;

            bool shouldDisable =
                Mod.CpuActive &&
                settings.FixTutorialOverhead &&
                mode == GameMode.Game &&
                !gameplayTutorialsEnabled &&
                s_ClearLocksGraceFrames <= 0 &&
                s_TutorialSystem != null &&
                s_TutorialSystem.mode == TutorialMode.Default &&
                s_TutorialSystem.activeTutorial == Entity.Null &&
                s_TutorialSystem.activeTutorialList == Entity.Null;

            if (shouldDisable)
            {
                // Enforce Enabled = false even if CS2 reload resurrection re-enabled any of these systems.
                if (s_ActivationSystem != null && s_ActivationSystem.Enabled)
                {
                    s_ActivationSystem.Enabled = false;
                }
                if (s_DeactivationSystem != null && s_DeactivationSystem.Enabled)
                {
                    s_DeactivationSystem.Enabled = false;
                }
                if (s_TriggerSystem != null && s_TriggerSystem.Enabled)
                {
                    s_TriggerSystem.Enabled = false;
                }

                s_SubsystemsDisabled = true;
                DrainEventActivationQueueSafely();
            }
            else if (s_SubsystemsDisabled)
            {
                RestoreSubsystems(mode);
            }
        }

        private static void RestoreSubsystems(GameMode mode)
        {
            bool isGame = mode.IsGame();
            bool isGameOrEditor = isGame || mode.IsEditor();

            if (s_ActivationSystem != null)
            {
                s_ActivationSystem.Enabled = isGameOrEditor;
            }
            if (s_DeactivationSystem != null)
            {
                s_DeactivationSystem.Enabled = isGame;
            }
            if (s_TriggerSystem != null)
            {
                s_TriggerSystem.Enabled = isGame;
            }

            s_SubsystemsDisabled = false;
        }

        /// <summary>
        /// TriggerSystem can still enqueue tutorial activation events into TutorialEventActivationSystem's
        /// persistent m_ActivationQueue while TutorialActivationSystem is disabled. Drain it cleanly when
        /// writers are already complete so memory never grows unboundedly.
        /// </summary>
        private static void DrainEventActivationQueueSafely()
        {
            if (s_EventActivationSystem == null || s_EventActivationQueue == null || s_EventActivationDeps == null)
            {
                return;
            }

            ref JobHandle deps = ref s_EventActivationDeps(s_EventActivationSystem);
            if (!deps.IsCompleted)
            {
                return;
            }

            deps.Complete();
            ref NativeQueue<Entity> queue = ref s_EventActivationQueue(s_EventActivationSystem);
            if (queue.IsCreated && !queue.IsEmpty())
            {
                queue.Clear();
            }
        }

        /// <summary>
        /// Fixes vanilla bug in GameTutorialsUISystem.OnUpdate where m_WasEnabled is compared to
        /// m_TutorialSystem.tutorialEnabled every frame but never updated, forcing full JSON rebuilds forever.
        /// </summary>
        private static void GameTutorialsUISystem_OnUpdate_Postfix(GameTutorialsUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTutorialOverhead)
            {
                return;
            }

            ITutorialSystem tutorialSystem = s_TutorialSystemField(__instance);
            if (tutorialSystem != null)
            {
                s_WasEnabledField(__instance) = tutorialSystem.tutorialEnabled;
            }
        }

        /// <summary>
        /// Prevents TutorialSystem.FindNextTutorial() from allocating TempJob arrays every frame
        /// via TutorialsUISystem's m_TutorialPendingBinding when tutorials are disabled.
        /// </summary>
        private static bool TutorialSystem_FindNextTutorial_Prefix(TutorialSystem __instance, ref Entity __result)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTutorialOverhead)
            {
                return true;
            }

            if (!__instance.tutorialEnabled)
            {
                __result = Entity.Null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Allows ClearTutorialLocks() to run for a short grace window after load or disabling tutorials,
        /// then skips redundant per-frame ClearTutorialLocks() / UnlockMapTiles() sweeps while idle.
        /// </summary>
        private static bool TutorialSystem_OnUpdate_Prefix(TutorialSystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixTutorialOverhead)
            {
                return true;
            }

            bool enabled = __instance.tutorialEnabled;
            if (s_LastKnownTutorialEnabled && !enabled)
            {
                s_ClearLocksGraceFrames = kClearLocksGraceFrameCount;
            }
            s_LastKnownTutorialEnabled = enabled;

            if (enabled ||
                __instance.mode != TutorialMode.Default ||
                __instance.activeTutorial != Entity.Null ||
                __instance.activeTutorialList != Entity.Null)
            {
                return true;
            }

            if (s_ClearLocksGraceFrames > 0)
            {
                s_ClearLocksGraceFrames--;
                return true;
            }

            return false;
        }

        /// <summary>
        /// If the player opens an Advisor tutorial manually while tutorials are disabled,
        /// immediately re-enable the tutorial ECS subsystems on the same frame so triggers respond at once.
        /// </summary>
        private static void TutorialSystem_ForceTutorial_Postfix(Entity tutorial)
        {
            if (tutorial != Entity.Null && s_SubsystemsDisabled)
            {
                GameMode mode = GameManager.instance != null ? GameManager.instance.gameMode : GameMode.Game;
                RestoreSubsystems(mode);
            }
        }
    }
}
