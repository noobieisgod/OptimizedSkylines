using System;
using System.Collections.Generic;
using System.Reflection;
using Colossal.UI.Binding;
using Game.City;
using Game.Economy;
using Game.Simulation;
using Game.UI;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    /// <summary>
    /// Fixes vanilla 1.7.0f1 unthrottled UI bindings and per-frame allocations:
    /// - Caches ToolbarBottomUISystem.GetPopulationDelta() baseline keyed by CityStatisticsSystem.sampleCount.
    /// - Throttles ProductionCompanyUISystem.OnUpdate (~150ms, immediate on panel open / resource change).
    /// - Fixes LineVisualizerSection.OnProcess() unconditional m_Dirty = true every frame (throttles ~150ms
    ///   when running, skips redundant updates while paused unless selection or route changes).
    /// - Throttles BudgetUISystem, TaxationUISystem, ServiceBudgetUISystem, and LeisureDistrictEconomyUISystem
    ///   (~150ms, immediate on panel activation or user action).
    /// - Adds a 150ms minimum cooldown to InfoviewUISystemBase.OnUpdate when Modified bypasses UIUpdateState.
    /// </summary>
    internal static class UIBindingPatches
    {
        private static float ThrottleIntervalSeconds => 0.15f * PerformanceDiagnosticsModule.UiRefreshMultiplier;

        private sealed class InfoviewThrottleState
        {
            public bool WasActive;
            public float LastUpdateTime;
        }

        // ToolbarBottomUISystem
        private static AccessTools.FieldRef<ToolbarBottomUISystem, ICityStatisticsSystem> s_ToolbarStatsSystem;
        private static AccessTools.FieldRef<ToolbarBottomUISystem, CitySystem> s_ToolbarCitySystem;
        private static bool s_PopCacheValid;
        private static int s_CachedPopSampleCount = -1;
        private static bool s_CachedPopArrayEmpty;
        private static int s_CachedPopLerpedBaseline;

        // ProductionCompanyUISystem
        private static AccessTools.FieldRef<ProductionCompanyUISystem, RawValueBinding> s_ProdInfoBinding;
        private static AccessTools.FieldRef<ProductionCompanyUISystem, ValueBinding<int>> s_ProdIndWealthBinding;
        private static AccessTools.FieldRef<ProductionCompanyUISystem, ValueBinding<int>> s_ProdComWealthBinding;
        private static AccessTools.FieldRef<ProductionCompanyUISystem, Resource> s_ProdSelectedResource;
        private static bool s_ProdWasActive;
        private static Resource s_ProdLastResource = Resource.NoResource;
        private static float s_ProdLastUpdateTime;

        // LineVisualizerSection + SelectedInfoUISystem
        private static AccessTools.FieldRef<InfoSectionBase, bool> s_InfoSectionDirty;
        private static AccessTools.FieldRef<InfoSectionBase, SelectedInfoUISystem> s_InfoSectionHost;
        private static AccessTools.FieldRef<SelectedInfoUISystem, LineVisualizerSection> s_SelectedLineVisualizer;
        private static World s_SimWorldCache;
        private static SimulationSystem s_SimulationSystem;
        private static float s_LineVisLastUpdateTime;
        private static Entity s_LineVisLastEntity;
        private static Entity s_LineVisLastRoute;

        // BudgetUISystem
        private static AccessTools.FieldRef<BudgetUISystem, GetterValueBinding<int>> s_BudgetIncomeBinding;
        private static AccessTools.FieldRef<BudgetUISystem, GetterValueBinding<int>> s_BudgetExpenseBinding;
        private static AccessTools.FieldRef<BudgetUISystem, RawValueBinding> s_BudgetIncomeValuesBinding;
        private static AccessTools.FieldRef<BudgetUISystem, RawValueBinding> s_BudgetExpenseValuesBinding;
        private static bool s_BudgetWasActive;
        private static float s_BudgetLastUpdateTime;

        // TaxationUISystem
        private static AccessTools.FieldRef<TaxationUISystem, RawValueBinding> s_TaxAreaTypesBinding;
        private static AccessTools.FieldRef<TaxationUISystem, GetterValueBinding<int>> s_TaxIncomeBinding;
        private static AccessTools.FieldRef<TaxationUISystem, GetterValueBinding<int>> s_TaxEffectBinding;
        private static AccessTools.FieldRef<TaxationUISystem, GetterValueBinding<int>> s_TaxMinRateBinding;
        private static AccessTools.FieldRef<TaxationUISystem, GetterValueBinding<int>> s_TaxMaxRateBinding;
        private static bool s_TaxWasActive;
        private static bool s_TaxForceImmediate;
        private static float s_TaxLastUpdateTime;

        // ServiceBudgetUISystem (inherits UISystemBase.OnUpdate)
        private static AccessTools.FieldRef<UISystemBase, List<IUpdateBinding>> s_UISystemUpdateBindings;
        private static bool s_ServiceBudgetWasActive;
        private static bool s_ServiceBudgetForceImmediate;
        private static float s_ServiceBudgetLastUpdateTime;

        // LeisureDistrictEconomyUISystem
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, RawValueBinding> s_LeisureOverviewBinding;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, RawValueBinding> s_LeisureEconomyBinding;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, RawValueBinding> s_LeisureBalanceBinding;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, RawValueBinding> s_LeisureAppealBinding;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, EntityQuery> s_LeisurePolicyUpdatedQuery;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, SelectedInfoUISystem> s_LeisureInfoUI;
        private static AccessTools.FieldRef<LeisureDistrictEconomyUISystem, Entity> s_LeisureLastSelectedPark;
        private static bool s_LeisureWasActive;
        private static bool s_LeisureForceImmediate;
        private static float s_LeisureLastUpdateTime;

        // InfoviewUISystemBase
        private static Func<InfoviewUISystemBase, bool> s_InfoviewGetActive;
        private static AccessTools.FieldRef<InfoviewUISystemBase, bool> s_InfoviewClear;
        private static AccessTools.FieldRef<InfoviewUISystemBase, UIUpdateState> s_InfoviewUpdateState;
        private static AccessTools.FieldRef<UIUpdateState, bool> s_UIUpdateStateForce;
        private static readonly Dictionary<InfoviewUISystemBase, InfoviewThrottleState> s_InfoviewStates =
            new Dictionary<InfoviewUISystemBase, InfoviewThrottleState>(32);

        public static void Register(Harmony harmony)
        {
            RegisterToolbarPopulationCache(harmony);
            RegisterProductionCompanyThrottle(harmony);
            RegisterLineVisualizerFix(harmony);
            RegisterBudgetThrottle(harmony);
            RegisterTaxationThrottle(harmony);
            RegisterServiceBudgetThrottle(harmony);
            RegisterLeisureEconomyThrottle(harmony);
            RegisterInfoviewCooldown(harmony);
        }

        public static void ResetState()
        {
            s_PopCacheValid = false;
            s_CachedPopSampleCount = -1;
            s_CachedPopArrayEmpty = false;
            s_CachedPopLerpedBaseline = 0;

            s_ProdWasActive = false;
            s_ProdLastResource = Resource.NoResource;
            s_ProdLastUpdateTime = 0f;

            s_SimWorldCache = null;
            s_SimulationSystem = null;
            s_LineVisLastUpdateTime = 0f;
            s_LineVisLastEntity = Entity.Null;
            s_LineVisLastRoute = Entity.Null;

            s_BudgetWasActive = false;
            s_BudgetLastUpdateTime = 0f;

            s_TaxWasActive = false;
            s_TaxForceImmediate = false;
            s_TaxLastUpdateTime = 0f;

            s_ServiceBudgetWasActive = false;
            s_ServiceBudgetForceImmediate = false;
            s_ServiceBudgetLastUpdateTime = 0f;

            s_LeisureWasActive = false;
            s_LeisureForceImmediate = false;
            s_LeisureLastUpdateTime = 0f;

            s_InfoviewStates.Clear();
        }

        private static void RegisterToolbarPopulationCache(Harmony harmony)
        {
            s_ToolbarStatsSystem = Tier0FixesModule.CreateFieldRef<ToolbarBottomUISystem, ICityStatisticsSystem>("m_CityStatisticsSystem");
            s_ToolbarCitySystem = Tier0FixesModule.CreateFieldRef<ToolbarBottomUISystem, CitySystem>("m_CitySystem");

            if (s_ToolbarStatsSystem == null || s_ToolbarCitySystem == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(ToolbarBottomUISystem),
                "GetPopulationDelta",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(ToolbarBottom_GetPopulationDelta_Prefix)),
                tag: "ToolbarBottomUISystem.GetPopulationDelta");
        }

        private static void RegisterProductionCompanyThrottle(Harmony harmony)
        {
            s_ProdInfoBinding = Tier0FixesModule.CreateFieldRef<ProductionCompanyUISystem, RawValueBinding>("m_ProductionCompanyInfoBinding");
            s_ProdIndWealthBinding = Tier0FixesModule.CreateFieldRef<ProductionCompanyUISystem, ValueBinding<int>>("m_IndustrialCompanyWealthBinding");
            s_ProdComWealthBinding = Tier0FixesModule.CreateFieldRef<ProductionCompanyUISystem, ValueBinding<int>>("m_CommercialCompanyWealthBinding");
            s_ProdSelectedResource = Tier0FixesModule.CreateFieldRef<ProductionCompanyUISystem, Resource>("m_SelectedResource");

            if (s_ProdInfoBinding == null || s_ProdIndWealthBinding == null ||
                s_ProdComWealthBinding == null || s_ProdSelectedResource == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(ProductionCompanyUISystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(ProductionCompanyUI_OnUpdate_Prefix)),
                tag: "ProductionCompanyUISystem.OnUpdate");
        }

        private static void RegisterLineVisualizerFix(Harmony harmony)
        {
            s_InfoSectionDirty = Tier0FixesModule.CreateFieldRef<InfoSectionBase, bool>("m_Dirty");
            s_InfoSectionHost = Tier0FixesModule.CreateFieldRef<InfoSectionBase, SelectedInfoUISystem>("m_InfoUISystem");
            s_SelectedLineVisualizer = Tier0FixesModule.CreateFieldRef<SelectedInfoUISystem, LineVisualizerSection>("m_LineVisualizerSection");

            if (s_InfoSectionDirty == null || s_InfoSectionHost == null || s_SelectedLineVisualizer == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(LineVisualizerSection),
                "OnProcess",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(UIBindingPatches), nameof(LineVisualizer_OnProcess_Postfix)),
                tag: "LineVisualizerSection.OnProcess");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(SelectedInfoUISystem),
                "UpdateSections",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(SelectedInfoUI_UpdateSections_Prefix)),
                tag: "SelectedInfoUISystem.UpdateSections");
        }

        private static void RegisterBudgetThrottle(Harmony harmony)
        {
            s_BudgetIncomeBinding = Tier0FixesModule.CreateFieldRef<BudgetUISystem, GetterValueBinding<int>>("m_TotalIncomeBinding");
            s_BudgetExpenseBinding = Tier0FixesModule.CreateFieldRef<BudgetUISystem, GetterValueBinding<int>>("m_TotalExpensesBinding");
            s_BudgetIncomeValuesBinding = Tier0FixesModule.CreateFieldRef<BudgetUISystem, RawValueBinding>("m_IncomeValuesBinding");
            s_BudgetExpenseValuesBinding = Tier0FixesModule.CreateFieldRef<BudgetUISystem, RawValueBinding>("m_ExpenseValuesBinding");

            if (s_BudgetIncomeBinding == null || s_BudgetExpenseBinding == null ||
                s_BudgetIncomeValuesBinding == null || s_BudgetExpenseValuesBinding == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(BudgetUISystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(BudgetUI_OnUpdate_Prefix)),
                tag: "BudgetUISystem.OnUpdate");
        }

        private static void RegisterTaxationThrottle(Harmony harmony)
        {
            s_TaxAreaTypesBinding = Tier0FixesModule.CreateFieldRef<TaxationUISystem, RawValueBinding>("m_AreaTypes");
            s_TaxIncomeBinding = Tier0FixesModule.CreateFieldRef<TaxationUISystem, GetterValueBinding<int>>("m_TaxIncome");
            s_TaxEffectBinding = Tier0FixesModule.CreateFieldRef<TaxationUISystem, GetterValueBinding<int>>("m_TaxEffect");
            s_TaxMinRateBinding = Tier0FixesModule.CreateFieldRef<TaxationUISystem, GetterValueBinding<int>>("m_MinTaxRate");
            s_TaxMaxRateBinding = Tier0FixesModule.CreateFieldRef<TaxationUISystem, GetterValueBinding<int>>("m_MaxTaxRate");

            if (s_TaxAreaTypesBinding == null || s_TaxIncomeBinding == null ||
                s_TaxEffectBinding == null || s_TaxMinRateBinding == null || s_TaxMaxRateBinding == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(TaxationUISystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(TaxationUI_OnUpdate_Prefix)),
                tag: "TaxationUISystem.OnUpdate");

            MethodInfo forceTax = AccessTools.Method(typeof(UIBindingPatches), nameof(TaxationUI_UserAction_Postfix));
            HarmonyGuard.PatchMethod(harmony, typeof(TaxationUISystem), "SetTaxRate", new[] { typeof(int) }, postfix: forceTax, tag: "TaxationUISystem.SetTaxRate");
            HarmonyGuard.PatchMethod(harmony, typeof(TaxationUISystem), "SetAreaTaxRate", new[] { typeof(int), typeof(int) }, postfix: forceTax, tag: "TaxationUISystem.SetAreaTaxRate");
            HarmonyGuard.PatchMethod(harmony, typeof(TaxationUISystem), "SetResourceTaxRate", new[] { typeof(int), typeof(int), typeof(int) }, postfix: forceTax, tag: "TaxationUISystem.SetResourceTaxRate");
        }

        private static void RegisterServiceBudgetThrottle(Harmony harmony)
        {
            s_UISystemUpdateBindings = Tier0FixesModule.CreateFieldRef<UISystemBase, List<IUpdateBinding>>("m_UpdateBindings");
            if (s_UISystemUpdateBindings == null)
            {
                return;
            }

            // ServiceBudgetUISystem does not override OnUpdate(); it relies on UISystemBase.OnUpdate()
            // to update its RawValueBinding + RawMapBinding<Entity> every frame.
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(UISystemBase),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(UISystemBase_OnUpdate_ServiceBudget_Prefix)),
                tag: "ServiceBudgetUISystem.OnUpdate");

            MethodInfo forceService = AccessTools.Method(typeof(UIBindingPatches), nameof(ServiceBudgetUI_UserAction_Postfix));
            HarmonyGuard.PatchMethod(harmony, typeof(ServiceBudgetUISystem), "SetServiceBudget", new[] { typeof(Entity), typeof(int) }, postfix: forceService, tag: "ServiceBudgetUISystem.SetServiceBudget");
            HarmonyGuard.PatchMethod(harmony, typeof(ServiceBudgetUISystem), "SetServiceFee", new[] { typeof(PlayerResource), typeof(float) }, postfix: forceService, tag: "ServiceBudgetUISystem.SetServiceFee");
            HarmonyGuard.PatchMethod(harmony, typeof(ServiceBudgetUISystem), "ResetService", new[] { typeof(Entity) }, postfix: forceService, tag: "ServiceBudgetUISystem.ResetService");
        }

        private static void RegisterLeisureEconomyThrottle(Harmony harmony)
        {
            s_LeisureOverviewBinding = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, RawValueBinding>("m_ParkOverviewDatasBinding");
            s_LeisureEconomyBinding = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, RawValueBinding>("m_ParkEconomyDataBinding");
            s_LeisureBalanceBinding = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, RawValueBinding>("m_ParkBalanceDataBinding");
            s_LeisureAppealBinding = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, RawValueBinding>("m_ParkAppealDataBinding");
            s_LeisurePolicyUpdatedQuery = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, EntityQuery>("m_LeisureDistrictPoliciesUpdatedQuery");
            s_LeisureInfoUI = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, SelectedInfoUISystem>("m_InfoUISystem");
            s_LeisureLastSelectedPark = Tier0FixesModule.CreateFieldRef<LeisureDistrictEconomyUISystem, Entity>("m_LastSelectedPark");

            if (s_LeisureOverviewBinding == null || s_LeisureEconomyBinding == null ||
                s_LeisureBalanceBinding == null || s_LeisureAppealBinding == null ||
                s_LeisurePolicyUpdatedQuery == null || s_LeisureInfoUI == null ||
                s_LeisureLastSelectedPark == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(LeisureDistrictEconomyUISystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(LeisureEconomyUI_OnUpdate_Prefix)),
                tag: "LeisureDistrictEconomyUISystem.OnUpdate");

            MethodInfo forceLeisure = AccessTools.Method(typeof(UIBindingPatches), nameof(LeisureEconomyUI_UserAction_Postfix));
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnRenamePark", new[] { typeof(Entity), typeof(string) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnRenamePark");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnRandomizeParkName", new[] { typeof(Entity) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnRandomizeParkName");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnDeletePark", new[] { typeof(Entity), typeof(bool) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnDeletePark");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnSetTicketPrice", new[] { typeof(Entity), typeof(int) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnSetTicketPrice");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnSetStaffBudget", new[] { typeof(Entity), typeof(int) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnSetStaffBudget");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnSetMaintenanceBudget", new[] { typeof(Entity), typeof(int) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnSetMaintenanceBudget");
            HarmonyGuard.PatchMethod(harmony, typeof(LeisureDistrictEconomyUISystem), "OnSetParkStatus", new[] { typeof(Entity), typeof(bool) }, postfix: forceLeisure, tag: "LeisureDistrictEconomyUISystem.OnSetParkStatus");
        }

        private static void RegisterInfoviewCooldown(Harmony harmony)
        {
            s_InfoviewClear = Tier0FixesModule.CreateFieldRef<InfoviewUISystemBase, bool>("m_Clear");
            s_InfoviewUpdateState = Tier0FixesModule.CreateFieldRef<InfoviewUISystemBase, UIUpdateState>("m_UpdateState");
            s_UIUpdateStateForce = Tier0FixesModule.CreateFieldRef<UIUpdateState, bool>("m_ForceUpdate");

            MethodInfo activeGetter = AccessTools.PropertyGetter(typeof(InfoviewUISystemBase), "Active");
            if (activeGetter != null)
            {
                try
                {
                    s_InfoviewGetActive = (Func<InfoviewUISystemBase, bool>)Delegate.CreateDelegate(
                        typeof(Func<InfoviewUISystemBase, bool>),
                        activeGetter);
                }
                catch (Exception ex)
                {
                    Mod.Log.Warn($"[Reflect:InfoviewUISystemBase.Active] Failed to bind open delegate: {ex.Message}");
                    s_InfoviewGetActive = null;
                }
            }

            if (s_InfoviewGetActive == null || s_InfoviewClear == null ||
                s_InfoviewUpdateState == null || s_UIUpdateStateForce == null)
            {
                return;
            }

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(InfoviewUISystemBase),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(UIBindingPatches), nameof(InfoviewBase_OnUpdate_Prefix)),
                tag: "InfoviewUISystemBase.OnUpdate");
        }

        // -----------------------------------------------------------------
        // 1. ToolbarBottomUISystem.GetPopulationDelta cache
        // -----------------------------------------------------------------

        private static bool ToolbarBottom_GetPopulationDelta_Prefix(ToolbarBottomUISystem __instance, ref int __result)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixToolbarPopulationCache)
            {
                return true;
            }

            ICityStatisticsSystem statsSystem = s_ToolbarStatsSystem(__instance);
            CitySystem citySystem = s_ToolbarCitySystem(__instance);
            if (statsSystem == null || citySystem == null)
            {
                return true;
            }

            int currentPopulation = 0;
            Entity city = citySystem.City;
            EntityManager em = __instance.EntityManager;
            if (em.HasComponent<Population>(city))
            {
                currentPopulation = em.GetComponentData<Population>(city).m_Population;
            }

            int sampleCount = statsSystem.sampleCount;
            if (!s_PopCacheValid || sampleCount != s_CachedPopSampleCount)
            {
                NativeArray<int> data = statsSystem.GetStatisticDataArray(StatisticType.Population);
                try
                {
                    int len = data.Length;
                    if (len == 0)
                    {
                        s_CachedPopArrayEmpty = true;
                        s_CachedPopLerpedBaseline = 0;
                    }
                    else
                    {
                        int prev = len >= 2 ? data[len - 2] : 0;
                        int curr = data[len - 1];
                        float t = (float)(long)(statsSystem.GetSampleFrameIndex(sampleCount - 1) % 8192u) / 8192f;
                        s_CachedPopArrayEmpty = false;
                        s_CachedPopLerpedBaseline = Mathf.RoundToInt(math.lerp(prev, curr, t));
                    }

                    s_CachedPopSampleCount = sampleCount;
                    s_PopCacheValid = true;
                }
                finally
                {
                    if (data.IsCreated)
                    {
                        data.Dispose();
                    }
                }
            }

            __result = s_CachedPopArrayEmpty
                ? currentPopulation
                : (currentPopulation - s_CachedPopLerpedBaseline) * 32 / 24;
            return false;
        }

        // -----------------------------------------------------------------
        // 2. ProductionCompanyUISystem.OnUpdate throttle
        // -----------------------------------------------------------------

        private static bool ProductionCompanyUI_OnUpdate_Prefix(ProductionCompanyUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            RawValueBinding infoBinding = s_ProdInfoBinding(__instance);
            ValueBinding<int> indBinding = s_ProdIndWealthBinding(__instance);
            ValueBinding<int> comBinding = s_ProdComWealthBinding(__instance);

            bool anyActive =
                (infoBinding != null && infoBinding.active) ||
                (indBinding != null && indBinding.active) ||
                (comBinding != null && comBinding.active);

            if (!anyActive)
            {
                s_ProdWasActive = false;
                return false;
            }

            Resource selectedResource = s_ProdSelectedResource(__instance);
            float now = Time.realtimeSinceStartup;

            if (!s_ProdWasActive ||
                selectedResource != s_ProdLastResource ||
                now - s_ProdLastUpdateTime >= ThrottleIntervalSeconds)
            {
                s_ProdWasActive = true;
                s_ProdLastResource = selectedResource;
                s_ProdLastUpdateTime = now;
                return true;
            }

            return false;
        }

        // -----------------------------------------------------------------
        // 3. LineVisualizerSection unconditional m_Dirty fix
        // -----------------------------------------------------------------

        private static void LineVisualizer_OnProcess_Postfix(LineVisualizerSection __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return;
            }

            s_InfoSectionDirty(__instance) = false;
            s_LineVisLastUpdateTime = Time.realtimeSinceStartup;

            SelectedInfoUISystem infoUI = s_InfoSectionHost(__instance);
            if (infoUI != null)
            {
                s_LineVisLastEntity = infoUI.selectedEntity;
                s_LineVisLastRoute = infoUI.selectedRoute;
            }
        }

        private static void SelectedInfoUI_UpdateSections_Prefix(SelectedInfoUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return;
            }

            LineVisualizerSection lineVis = s_SelectedLineVisualizer(__instance);
            if (lineVis == null || !lineVis.visible)
            {
                return;
            }

            Entity selectedEntity = __instance.selectedEntity;
            Entity selectedRoute = __instance.selectedRoute;

            if (selectedEntity != s_LineVisLastEntity || selectedRoute != s_LineVisLastRoute)
            {
                lineVis.RequestUpdate();
                return;
            }

            World world = __instance.World;
            if (s_SimWorldCache != world || s_SimulationSystem == null)
            {
                s_SimWorldCache = world;
                s_SimulationSystem = world != null ? world.GetExistingSystemManaged<SimulationSystem>() : null;
            }

            // While paused, skip redundant per-frame VisibilityJob/UpdateJob refreshes;
            // edits still trigger SetBindingsDirty() via the Updated component.
            if (s_SimulationSystem != null && s_SimulationSystem.selectedSpeed <= 0f)
            {
                return;
            }

            if (Time.realtimeSinceStartup - s_LineVisLastUpdateTime >= ThrottleIntervalSeconds)
            {
                lineVis.RequestUpdate();
            }
        }

        // -----------------------------------------------------------------
        // 4. BudgetUISystem.OnUpdate throttle
        // -----------------------------------------------------------------

        private static bool BudgetUI_OnUpdate_Prefix(BudgetUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            GetterValueBinding<int> income = s_BudgetIncomeBinding(__instance);
            GetterValueBinding<int> expense = s_BudgetExpenseBinding(__instance);
            RawValueBinding incomeValues = s_BudgetIncomeValuesBinding(__instance);
            RawValueBinding expenseValues = s_BudgetExpenseValuesBinding(__instance);

            bool anyActive =
                (income != null && income.active) ||
                (expense != null && expense.active) ||
                (incomeValues != null && incomeValues.active) ||
                (expenseValues != null && expenseValues.active);

            if (!anyActive)
            {
                s_BudgetWasActive = false;
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (!s_BudgetWasActive || now - s_BudgetLastUpdateTime >= ThrottleIntervalSeconds)
            {
                s_BudgetWasActive = true;
                s_BudgetLastUpdateTime = now;
                return true;
            }

            return false;
        }

        // -----------------------------------------------------------------
        // 5. TaxationUISystem.OnUpdate throttle
        // -----------------------------------------------------------------

        private static bool TaxationUI_OnUpdate_Prefix(TaxationUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            RawValueBinding areaTypes = s_TaxAreaTypesBinding(__instance);
            GetterValueBinding<int> taxIncome = s_TaxIncomeBinding(__instance);
            GetterValueBinding<int> taxEffect = s_TaxEffectBinding(__instance);
            GetterValueBinding<int> minRate = s_TaxMinRateBinding(__instance);
            GetterValueBinding<int> maxRate = s_TaxMaxRateBinding(__instance);

            bool anyActive =
                (areaTypes != null && areaTypes.active) ||
                (taxIncome != null && taxIncome.active) ||
                (taxEffect != null && taxEffect.active) ||
                (minRate != null && minRate.active) ||
                (maxRate != null && maxRate.active);

            if (!anyActive)
            {
                s_TaxWasActive = false;
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (!s_TaxWasActive || s_TaxForceImmediate || now - s_TaxLastUpdateTime >= ThrottleIntervalSeconds)
            {
                s_TaxWasActive = true;
                s_TaxForceImmediate = false;
                s_TaxLastUpdateTime = now;
                return true;
            }

            return false;
        }

        private static void TaxationUI_UserAction_Postfix()
        {
            s_TaxForceImmediate = true;
        }

        // -----------------------------------------------------------------
        // 6. ServiceBudgetUISystem.OnUpdate throttle (via UISystemBase.OnUpdate)
        // -----------------------------------------------------------------

        private static bool UISystemBase_OnUpdate_ServiceBudget_Prefix(UISystemBase __instance)
        {
            if (!(__instance is ServiceBudgetUISystem))
            {
                return true;
            }

            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            List<IUpdateBinding> updateBindings = s_UISystemUpdateBindings(__instance);
            bool foundRawBinding = false;
            bool anyActive = false;
            if (updateBindings != null)
            {
                for (int i = 0; i < updateBindings.Count; i++)
                {
                    if (updateBindings[i] is RawValueBinding raw)
                    {
                        foundRawBinding = true;
                        if (raw.active)
                        {
                            anyActive = true;
                            break;
                        }
                    }
                }
            }

            // If bindings layout ever changes, fall back to active=true so we only throttle, never starve.
            if (foundRawBinding && !anyActive)
            {
                s_ServiceBudgetWasActive = false;
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (!s_ServiceBudgetWasActive || s_ServiceBudgetForceImmediate || now - s_ServiceBudgetLastUpdateTime >= ThrottleIntervalSeconds)
            {
                s_ServiceBudgetWasActive = true;
                s_ServiceBudgetForceImmediate = false;
                s_ServiceBudgetLastUpdateTime = now;
                return true;
            }

            return false;
        }

        private static void ServiceBudgetUI_UserAction_Postfix()
        {
            s_ServiceBudgetForceImmediate = true;
        }

        // -----------------------------------------------------------------
        // 7. LeisureDistrictEconomyUISystem.OnUpdate throttle
        // -----------------------------------------------------------------

        private static bool LeisureEconomyUI_OnUpdate_Prefix(LeisureDistrictEconomyUISystem __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            RawValueBinding overview = s_LeisureOverviewBinding(__instance);
            RawValueBinding economy = s_LeisureEconomyBinding(__instance);
            RawValueBinding balance = s_LeisureBalanceBinding(__instance);
            RawValueBinding appeal = s_LeisureAppealBinding(__instance);

            bool anyActive =
                (overview != null && overview.active) ||
                (economy != null && economy.active) ||
                (balance != null && balance.active) ||
                (appeal != null && appeal.active);

            bool hasPolicyUpdate = !s_LeisurePolicyUpdatedQuery(__instance).IsEmptyIgnoreFilter;

            if (!anyActive)
            {
                s_LeisureWasActive = false;
                return hasPolicyUpdate;
            }

            SelectedInfoUISystem infoUI = s_LeisureInfoUI(__instance);
            bool parkSelectionChanged = infoUI != null && infoUI.selectedPark != s_LeisureLastSelectedPark(__instance);

            float now = Time.realtimeSinceStartup;
            if (!s_LeisureWasActive ||
                hasPolicyUpdate ||
                parkSelectionChanged ||
                s_LeisureForceImmediate ||
                now - s_LeisureLastUpdateTime >= ThrottleIntervalSeconds)
            {
                s_LeisureWasActive = true;
                s_LeisureForceImmediate = false;
                s_LeisureLastUpdateTime = now;
                return true;
            }

            return false;
        }

        private static void LeisureEconomyUI_UserAction_Postfix()
        {
            s_LeisureForceImmediate = true;
        }

        // -----------------------------------------------------------------
        // 8. InfoviewUISystemBase.OnUpdate minimum cooldown
        // -----------------------------------------------------------------

        private static bool InfoviewBase_OnUpdate_Prefix(InfoviewUISystemBase __instance)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixUIUnthrottledBindings)
            {
                return true;
            }

            bool active = s_InfoviewGetActive(__instance);
            if (!s_InfoviewStates.TryGetValue(__instance, out InfoviewThrottleState state))
            {
                state = new InfoviewThrottleState();
                s_InfoviewStates[__instance] = state;
            }

            if (!active)
            {
                state.WasActive = false;
                return true;
            }

            bool needsClear = s_InfoviewClear(__instance);
            UIUpdateState updateState = s_InfoviewUpdateState(__instance);
            bool forceUpdate = updateState != null && s_UIUpdateStateForce(updateState);

            float now = Time.realtimeSinceStartup;
            if (!state.WasActive || needsClear || forceUpdate || now - state.LastUpdateTime >= ThrottleIntervalSeconds)
            {
                state.WasActive = true;
                state.LastUpdateTime = now;
                return true;
            }

            return false;
        }
    }
}
