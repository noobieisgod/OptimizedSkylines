using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Agents;
using Game.Citizens;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static class SetupJobPatches
    {
        private static PathfindSetupSystem s_LastLeisureSystem;
        private static uint s_LastLeisureRefresh;
        private static Setup<CitizenPathfindSetup> s_FindHome;
        private static Setup<CitizenPathfindSetup> s_JobSeeker;
        private static Setup<ResourcePathfindSetup> s_ResourceSeller;
        private static LeisureSetup s_Leisure;
        private static Setup<CitizenPathfindSetup> s_School;

        private delegate JobHandle Setup<T>(ref T setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data, JobHandle dependencies);
        private delegate JobHandle LeisureSetup(ref CitizenPathfindSetup setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data,
            NativeArray<int> rejections, NativeArray<int> perRequest, NativeArray<int> noTarget, JobHandle dependencies);

        public static void Register(Harmony harmony, ConflictDetector conflicts)
        {
            if (conflicts.HasMapExtOrEconomyEx || conflicts.HasTrafficSimulationAdjuster)
            {
                return;
            }

            // The unused quality field was verified only on this Game.dll.
            if ((RuntimeOptions.Current == Trial.VacancyOnly || Phase10.Agents) &&
                typeof(HouseholdFindPropertySystem).Module.ModuleVersionId == new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d"))
                HarmonyGuard.PatchMethod(harmony, typeof(HouseholdFindPropertySystem), "OnUpdate",
                    transpiler: AccessTools.Method(typeof(SetupJobPatches), nameof(ReplacePreparation)));
            HarmonyGuard.PatchMethod(harmony, typeof(PathfindSetupSystem), "FindTargets",
                parameterTypes: new[] { typeof(SetupTargetType), typeof(PathfindSetupSystem.SetupData).MakeByRefType() },
                transpiler: AccessTools.Method(typeof(SetupJobPatches), nameof(RedirectSetupCalls)));
        }

        public static void Reset()
        {
            s_LastLeisureSystem = null;
        }

        private static IEnumerable<CodeInstruction> RedirectSetupCalls(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            // Redirect from the class caller. Mono's struct return-buffer ABI is unsafe to detour on the setup structs.
            s_FindHome = ReplaceSchedule<Setup<CitizenPathfindSetup>>(code, typeof(CitizenPathfindSetup), nameof(SetupFindHome), "SetupFindHomeJob");
            s_JobSeeker = ReplaceSchedule<Setup<CitizenPathfindSetup>>(code, typeof(CitizenPathfindSetup), nameof(SetupJobSeekerTo), "SetupJobSeekerToJob");
            s_ResourceSeller = ReplaceSchedule<Setup<ResourcePathfindSetup>>(code, typeof(ResourcePathfindSetup), nameof(SetupResourceSeller), "SetupResourceSellerJob");
            s_Leisure = ReplaceSchedule<LeisureSetup>(code, typeof(CitizenPathfindSetup), nameof(SetupLeisureTarget), "BuildInboundVisitorCacheJob");
            if (RuntimeOptions.Current == Trial.SchoolCapacity)
                s_School = ReplaceSchedule<Setup<CitizenPathfindSetup>>(code, typeof(CitizenPathfindSetup),
                    nameof(SetupSchoolSeekerTo), "SetupSchoolSeekerToJob");
            return code;
        }

        private static TDelegate ReplaceSchedule<TDelegate>(List<CodeInstruction> code, Type setup, string name, string jobName)
            where TDelegate : Delegate
        {
            var original = AccessTools.Method(setup, name);
            CodeInstruction call = code.Single(instruction => instruction.Calls(original));
            Type[] parameters = new[] { setup.MakeByRefType() }.Concat(original.GetParameters().Select(p => p.ParameterType)).ToArray();
            var copy = new DynamicMethod("Optimized" + name, typeof(JobHandle), parameters, typeof(SetupJobPatches), true);
            ILGenerator il = copy.GetILGenerator();
            List<CodeInstruction> body = ReadBody(original, il);
            CodeInstruction schedule = body.Single(instruction => instruction.operand is MethodInfo method &&
                method.IsGenericMethod && method.GetGenericArguments()[0].Name == jobName);
            Type vanilla = ((MethodInfo)schedule.operand).GetGenericArguments()[0];
            MethodInfo replacement;
            if (jobName == "BuildInboundVisitorCacheJob")
            {
                if (RuntimeOptions.Current == Trial.LeisureGather)
                {
                    var gather = body.Single(c => c.operand is MethodInfo m && m.DeclaringType == typeof(EntityQuery) &&
                        m.Name == nameof(EntityQuery.ToArchetypeChunkListAsync) && m.GetParameters().Length == 2);
                    var dispose = body.Single(c => c.operand is MethodInfo m && m.DeclaringType == typeof(NativeList<ArchetypeChunk>) &&
                        m.Name == "Dispose" && m.GetParameters().Length == 1);
                    var system = new CodeInstruction(OpCodes.Ldarg_1);
                    gather.MoveLabelsTo(system);
                    body.Insert(body.IndexOf(gather), system);
                    gather.opcode = dispose.opcode = OpCodes.Call;
                    gather.operand = AccessTools.Method(typeof(SetupJobPatches), nameof(GatherTravelers));
                    dispose.operand = AccessTools.Method(typeof(SetupJobPatches), nameof(DisposeTravelers));
                }
                var loadSystem = new CodeInstruction(OpCodes.Ldarg_1);
                schedule.MoveLabelsTo(loadSystem);
                body.Insert(body.IndexOf(schedule), loadSystem);
                replacement = AccessTools.Method(typeof(SetupJobPatches), nameof(ScheduleInbound)).MakeGenericMethod(vanilla);
            }
            else
            {
                Type optimized = typeof(SetupJobPatches).Assembly.GetType(typeof(SetupJobPatches).Namespace + "." + jobName, throwOnError: true);
                Type bridge = typeof(JobBridge<,>).MakeGenericType(vanilla, optimized);
                AccessTools.Method(bridge, "Bind").Invoke(null, null);
                replacement = AccessTools.Method(bridge, "Schedule");
            }
            schedule.operand = replacement;
            foreach (CodeInstruction instruction in body)
            {
                EmitInstruction(il, instruction);
            }
            TDelegate dispatch = (TDelegate)copy.CreateDelegate(typeof(TDelegate));
            call.operand = AccessTools.Method(typeof(SetupJobPatches), name);
            return dispatch;
        }

        private static List<CodeInstruction> ReadBody(MethodBase original, ILGenerator il)
        {
            // The public Harmony reader shifts arguments for detours with a hidden return buffer.
            Type copier = typeof(Harmony).Assembly.GetType("HarmonyLib.MethodCopier", throwOnError: true);
            ConstructorInfo constructor = AccessTools.Constructor(copier, new[] { typeof(MethodBase), typeof(ILGenerator), typeof(LocalBuilder[]) });
            object reader = constructor.Invoke(new object[] { original, il, null });
            MethodInfo finalize = copier.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return (List<CodeInstruction>)finalize.Invoke(reader, new object[] { null, null, false });
        }

        private static void EmitInstruction(ILGenerator il, CodeInstruction instruction)
        {
            if (instruction.blocks.Count != 0)
            {
                throw new InvalidOperationException("The pathfind scheduler now contains an exception block.");
            }
            foreach (Label label in instruction.labels)
            {
                il.MarkLabel(label);
            }
            OpCode opcode = instruction.opcode;
            switch (instruction.operand)
            {
                case null: il.Emit(opcode); break;
                case MethodInfo method: il.Emit(opcode, method); break;
                case FieldInfo field: il.Emit(opcode, field); break;
                case ConstructorInfo constructor: il.Emit(opcode, constructor); break;
                case Type type: il.Emit(opcode, type); break;
                case LocalBuilder local: il.Emit(opcode, local); break;
                case Label label: il.Emit(opcode, label); break;
                case Label[] labels: il.Emit(opcode, labels); break;
                case sbyte number: il.Emit(opcode, number); break;
                case byte number: il.Emit(opcode, number); break;
                case short number: il.Emit(opcode, number); break;
                case int number: il.Emit(opcode, number); break;
                case long number: il.Emit(opcode, number); break;
                case float number: il.Emit(opcode, number); break;
                case double number: il.Emit(opcode, number); break;
                case string value: il.Emit(opcode, value); break;
                default: throw new InvalidOperationException($"Unsupported pathfind scheduler instruction {instruction}.");
            }
        }

        private static JobHandle SetupFindHome(ref CitizenPathfindSetup setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data, JobHandle deps)
        {
            if (!Mod.CpuActive)
                return setup.SetupFindHome(system, data, deps);
            Trial trial = RuntimeOptions.Current;
            if (trial == Trial.HouseholdTraits || (data.Length > 1 && (trial == Trial.HousingSnapshot || trial == Trial.HousingEligibility)))
                RuntimeOptions.TrialApplied = true;
            return s_FindHome(ref setup, system, data, deps);
        }

        private static JobHandle SetupJobSeekerTo(ref CitizenPathfindSetup setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data, JobHandle deps)
        {
            if (!Mod.CpuActive || !(Mod.Settings.LimitPathfindCandidates || Mod.Settings.ReuseVacancies))
                return setup.SetupJobSeekerTo(system, data, deps);
            Trial trial = RuntimeOptions.Current;
            if ((trial == Trial.SparseVacancies && data.Length > 1) || (trial == Trial.EmployerBands && data.Length >= 5))
                RuntimeOptions.TrialApplied = true;
            return s_JobSeeker(ref setup, system, data, deps);
        }

        private static JobHandle SetupResourceSeller(ref ResourcePathfindSetup setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data, JobHandle deps)
        {
            if (!Mod.CpuActive)
                return setup.SetupResourceSeller(system, data, deps);
            Trial trial = RuntimeOptions.Current;
            if (trial == Trial.EarlyCargo || trial == Trial.TradeLookup || trial == Trial.BuyerConstants ||
                trial == Trial.OnlineMinimum || trial == Trial.SellerTypes ||
                (data.Length > 1 && (trial == Trial.SellerProfiles || trial == Trial.ImportMasks ||
                    trial == Trial.RetailPricing || trial == Trial.TwoStock || trial == Trial.SellerOutput || trial == Trial.SellerTradeCost)))
                RuntimeOptions.TrialApplied = true;
            return s_ResourceSeller(ref setup, system, data, deps);
        }

        private static JobHandle SetupLeisureTarget(ref CitizenPathfindSetup setup, PathfindSetupSystem system, PathfindSetupSystem.SetupData data,
            NativeArray<int> rejections, NativeArray<int> perRequest, NativeArray<int> noTarget, JobHandle deps) =>
            Mod.CpuActive && Mod.Settings.LimitPathfindCandidates
                ? s_Leisure(ref setup, system, data, rejections, perRequest, noTarget, deps)
                : setup.SetupLeisureTarget(system, data, rejections, perRequest, noTarget, deps);

        private static JobHandle SetupSchoolSeekerTo(ref CitizenPathfindSetup setup, PathfindSetupSystem system,
            PathfindSetupSystem.SetupData data, JobHandle deps)
        {
            if (!Mod.CpuActive || data.Length < 2)
                return setup.SetupSchoolSeekerTo(system, data, deps);
            RuntimeOptions.TrialApplied = true;
            return s_School(ref setup, system, data, deps);
        }

        private static bool Fresh(PathfindSetupSystem system, uint frame) =>
            s_LastLeisureSystem == system && unchecked(frame - s_LastLeisureRefresh) < 16;

        private static NativeList<ArchetypeChunk> GatherTravelers(ref EntityQuery query, AllocatorManager.AllocatorHandle allocator,
            out JobHandle dependency, PathfindSetupSystem system)
        {
            if (!Fresh(system, system.World.GetExistingSystemManaged<SimulationSystem>().frameIndex))
                return query.ToArchetypeChunkListAsync(allocator, out dependency);
            // The original CombineDependencies still joins inputDeps and the previous cache writer.
            RuntimeOptions.TrialApplied = true;
            dependency = default;
            return default;
        }

        private static JobHandle DisposeTravelers(ref NativeList<ArchetypeChunk> list, JobHandle dependency) =>
            list.IsCreated ? list.Dispose(dependency) : dependency;

        private static JobHandle ScheduleInbound<T>(T job, JobHandle dependencies, PathfindSetupSystem system) where T : struct, IJob
        {
            uint frame = system.World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
            if (Fresh(system, frame))
            {
                // Incoming dependencies already include the previous inbound cache writer.
                return dependencies;
            }

            JobHandle handle = job.Schedule(dependencies);
            s_LastLeisureSystem = system;
            s_LastLeisureRefresh = frame;
            return handle;
        }

        private static IEnumerable<CodeInstruction> ReplacePreparation(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(c => c.operand is MethodInfo m && m.DeclaringType == typeof(JobChunkExtensions)
                && m.Name == "ScheduleParallel" && m.GetParameters().Length == 3
                && m.GetGenericArguments()[0].Name == "PreparePropertyJob");
            var vanilla = ((MethodInfo)call.operand).GetGenericArguments()[0];
            var bridge = typeof(JobBridge<,>).MakeGenericType(vanilla, typeof(VacancyJob));
            AccessTools.Method(bridge, "Bind").Invoke(null, null);
            var instance = new CodeInstruction(OpCodes.Ldarg_0);
            call.MoveLabelsTo(instance);
            code.Insert(code.IndexOf(call), instance);
            call.operand = AccessTools.Method(bridge, "ScheduleVacancies");
            return code;
        }

        private static class JobBridge<TVanilla, TOptimized>
            where TVanilla : struct, IJobChunk
            where TOptimized : struct, IJobChunk
        {
            public static void Bind() => JobInputs<TVanilla, TOptimized>.Bind();

            public static JobHandle ScheduleVacancies(TVanilla job, EntityQuery query, JobHandle dependencies,
                HouseholdFindPropertySystem system)
            {
                if (Mod.CpuActive && Phase10.Agents && !query.HasFilter())
                {
                    // Build(system) caches the query and gives it the system's lifetime.
                    using var builder = new EntityQueryBuilder(Allocator.Temp);
                    var seekers = builder.WithAll<HouseholdCitizen, PropertySeeker, PathInformations>().Build(system);
                    TrialWork.Add(34, 1);
                    if (seekers.IsEmptyIgnoreFilter) return dependencies;
                    // Serial insertion avoids duplicate endpoints racing for the last map slot.
                    return new HousingResultsJob
                    {
                        Vacancies = JobInputs<TVanilla, VacancyJob>.Copy(job, 0, false, Trial.None),
                        Available = query.GetEntityQueryMask(),
                        Paths = system.GetBufferTypeHandle<PathInformations>(true),
                        Seekers = system.GetComponentTypeHandle<PropertySeeker>(true)
                    }.Schedule(seekers, dependencies);
                }
                if (!Mod.CpuActive || RuntimeOptions.Current != Trial.VacancyOnly)
                    return job.ScheduleParallel(query, dependencies);
                RuntimeOptions.TrialApplied = true;
                return JobInputs<TVanilla, TOptimized>.Copy(job, 0, false, Trial.None).ScheduleParallel(query, dependencies);
            }

            public static JobHandle Schedule(TVanilla job, EntityQuery query, JobHandle dependencies)
            {
                int limit = Mod.Settings.LimitPathfindCandidates ? CandidateShortlist.Capacity : 0;
                bool reuse = typeof(TOptimized) == typeof(SetupJobSeekerToJob) ? Mod.Settings.ReuseVacancies
                    : typeof(TOptimized) == typeof(SetupFindHomeJob) ? Mod.Settings.ReuseHousingInputs
                    : Mod.Settings.ReuseSellerStock;
                Trial trial = RuntimeOptions.Current == Trial.CombinedPack ? Trial.SimulationPack : RuntimeOptions.Current;
                if (Phase10.Economy) trial = Trial.P10Economy;
                reuse |= (typeof(TOptimized) == typeof(SetupJobSeekerToJob) && (trial == Trial.VacancyCache || trial == Trial.JobVacancies || trial == Trial.EmployerPack))
                    || (typeof(TOptimized) == typeof(SetupFindHomeJob) && trial == Trial.HousingCache)
                    || (typeof(TOptimized) == typeof(SetupResourceSellerJob) && (trial == Trial.SellerCache || trial == Trial.SearchBundle));
                if (trial == Trial.ShortlistRanks && limit > 0 && typeof(TOptimized) != typeof(SetupSchoolSeekerToJob))
                    RuntimeOptions.TrialApplied = true;
                return JobInputs<TVanilla, TOptimized>.Copy(job, limit, reuse, trial).ScheduleParallel(query, dependencies);
            }
        }
    }
}
