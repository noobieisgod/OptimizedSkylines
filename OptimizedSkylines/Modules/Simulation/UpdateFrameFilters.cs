using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Simulation;
using OptimizedSkylines.Modules.Diagnostics;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class UpdateFrameFilters
    {
        private static Type s_TrialSystem;

        public static void Register(Harmony harmony)
        {
            // Only the 1.7.0f1 job guards and shared-component queries have been audited.
            if (typeof(CommercialAISystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d"))
            {
                Mod.Log.Warn("[Simulation] Unknown Game assembly, leaving UpdateFrame schedules untouched.");
                return;
            }
            MethodInfo transpiler = AccessTools.Method(typeof(UpdateFrameFilters), nameof(FilterSchedules));
            s_TrialSystem = RuntimeOptions.Current switch
            {
                Trial.FilterWealth => typeof(WealthStatisticsSystem),
                Trial.FilterCommercial => typeof(CommercialAISystem),
                Trial.FilterIndustrial => typeof(IndustrialAISystem),
                Trial.FilterBuying => typeof(BuyingCompanySystem),
                Trial.FilterDeath => typeof(DeathCheckSystem),
                Trial.FilterBirth => typeof(BirthSystem),
                Trial.FilterWater => typeof(AdjustWaterConsumptionSystem),
                Trial.FilterElectricity => typeof(AdjustElectricityConsumptionSystem),
                Trial.FilterHealth => typeof(HealthProblemSystem),
                Trial.FilterAttraction => typeof(AttractionSystem),
                Trial.FilterCityServiceStatistics => typeof(CityServiceStatisticsSystem),
                Trial.FilterCompanyDividend => typeof(CompanyDividendSystem),
                Trial.FilterCompanyStatistics => typeof(CompanyStatisticsSystem),
                Trial.FilterCrimeCheck => typeof(CrimeCheckSystem),
                Trial.FilterCrimeEffect => typeof(CrimeEffectSystem),
                Trial.FilterDivorce => typeof(DivorceSystem),
                Trial.FilterExtractorAI => typeof(ExtractorAISystem),
                Trial.FilterExtractorCompany => typeof(ExtractorCompanySystem),
                Trial.FilterLodgingProvider => typeof(LodgingProviderSystem),
                Trial.FilterObjectCollision => typeof(ObjectCollisionSystem),
                Trial.FilterPropertyRenterRemove => typeof(PropertyRenterRemoveSystem),
                Trial.FilterRentAdjust => typeof(RentAdjustSystem),
                Trial.FilterServiceCompany => typeof(ServiceCompanySystem),
                Trial.FilterTouristHouseholdBehavior => typeof(TouristHouseholdBehaviorSystem),
                _ => null
            };
            if (s_TrialSystem != null) HarmonyGuard.PatchMethod(harmony, s_TrialSystem, "OnUpdate", transpiler: transpiler);
            foreach (Type system in new[]
            {
                typeof(TelecomEfficiencySystem), typeof(BuildingEfficiencySystem),
                typeof(ProcessingCompanySystem), typeof(UtilityFeeSystem), typeof(PersonalCarOwnerSystem),
                typeof(HouseholdBehaviorSystem), typeof(PayWageSystem), typeof(PropertyRenterSystem)
            })
            {
                HarmonyGuard.PatchMethod(harmony, system, "OnUpdate", transpiler: transpiler);
            }
        }

        private static IEnumerable<CodeInstruction> FilterSchedules(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            List<CodeInstruction> code = instructions.ToList();
            var schedules = new List<(int Index, MethodInfo Method, CodeInstruction Bucket)>();
            Type system = original.DeclaringType;
            bool economic = system == typeof(HouseholdBehaviorSystem) || system == typeof(PayWageSystem) || system == typeof(PropertyRenterSystem);
            string methodName = system == s_TrialSystem ? nameof(ScheduleTrial) :
                economic ? nameof(ScheduleEconomic) : nameof(ScheduleFiltered);
            MethodInfo filtered = AccessTools.Method(typeof(UpdateFrameFilters), methodName);
            for (int i = 0; i < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo method) || method.DeclaringType != typeof(JobChunkExtensions) ||
                    method.Name != nameof(JobChunkExtensions.ScheduleParallel) || method.GetParameters().Length != 3)
                {
                    continue;
                }

                Type job = method.GetGenericArguments()[0];
                FieldInfo bucket = AccessTools.Field(job, "m_UpdateFrameIndex");
                int store = code.FindLastIndex(i - 1, instruction => instruction.opcode == OpCodes.Stfld && Equals(instruction.operand, bucket));
                if (store < 1 || !code[store - 1].IsLdloc())
                {
                    throw new InvalidOperationException($"UpdateFrame bucket load was not found in {job.Name}.");
                }
                schedules.Add((i, filtered.MakeGenericMethod(job), new CodeInstruction(code[store - 1].opcode, code[store - 1].operand)));
            }

            int expected = system == typeof(WealthStatisticsSystem) ? 3 : system == typeof(UtilityFeeSystem) ? 2 : 1;
            if (schedules.Count != expected)
            {
                throw new InvalidOperationException($"Expected {expected} UpdateFrame schedules, found {schedules.Count}.");
            }

            for (int i = schedules.Count - 1; i >= 0; i--)
            {
                var schedule = schedules[i];
                code[schedule.Index].MoveLabelsTo(schedule.Bucket);
                code[schedule.Index].MoveBlocksTo(schedule.Bucket);
                code.Insert(schedule.Index, schedule.Bucket);
                code[schedule.Index + 1].operand = schedule.Method;
            }
            return code;
        }

        private static JobHandle ScheduleTrial<T>(T job, EntityQuery query, JobHandle dependencies, uint bucket)
            where T : struct, IJobChunk
        {
            if (Mod.CpuActive && !query.HasFilter()) RuntimeOptions.TrialApplied = true;
            return ScheduleFiltered(job, query, dependencies, bucket);
        }

        private static JobHandle ScheduleEconomic<T>(T job, EntityQuery query, JobHandle dependencies, uint bucket)
            where T : struct, IJobChunk
        {
            return Mod.CpuActive && Mod.Settings.FilterEconomicJobs
                ? ScheduleFiltered(job, query, dependencies, bucket)
                : job.ScheduleParallel(query, dependencies);
        }

        private static JobHandle ScheduleFiltered<T>(T job, EntityQuery query, JobHandle dependencies, uint bucket)
            where T : struct, IJobChunk
        {
            if (!Mod.CpuActive || query.HasFilter())
            {
                return job.ScheduleParallel(query, dependencies);
            }

            query.SetSharedComponentFilter(new UpdateFrame(bucket));
            try
            {
                return job.ScheduleParallel(query, dependencies);
            }
            finally
            {
                query.ResetFilter();
            }
        }
    }
}
