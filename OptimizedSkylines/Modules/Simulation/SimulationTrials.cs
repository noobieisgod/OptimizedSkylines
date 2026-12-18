#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Companies;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class SimulationTrials
    {
        internal static void Register(Harmony harmony)
        {
            if (RuntimeOptions.Current == Trial.None || typeof(FindJobSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            Type system = RuntimeOptions.Current switch
            {
                Trial.WorkplaceTotals => typeof(FindJobSystem),
                _ when Phase12.Fields && Mod.Conflicts?.HasMapExtOrEconomyEx != true => typeof(GroundWaterPollutionSystem),
                Trial.GroundWaterSkip or Trial.GroundWaterParallel => typeof(GroundWaterPollutionSystem),
                Trial.AirScratch or Trial.AirParallel => typeof(AirPollutionSystem),
                Trial.SpawnIndex or Trial.SpawnExit or Trial.SpawnBundle or Trial.SimulationPack or Trial.CombinedPack => typeof(CommercialSpawnSystem),
                Trial.StationConnection => typeof(TransportStationAISystem),
                _ => null
            };
            if (system != null) HarmonyGuard.PatchMethod(harmony, system, "OnUpdate",
                transpiler: AccessTools.Method(typeof(SimulationTrials), nameof(Redirect)));
        }

        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            if (original.DeclaringType == typeof(FindJobSystem))
            {
                // Replace only the gather and five-counter job. The result still feeds the
                // existing CombineDependencies and the seeker job, including on empty queries.
                int start = code.FindIndex(i => i.opcode == OpCodes.Initobj &&
                    i.operand is Type t && t.Name == "CalculateFreeWorkplaceJob") - 1;
                int end = code.FindIndex(i => i.operand is MethodInfo m && m.Name == "Schedule" &&
                    m.IsGenericMethod && m.GetGenericArguments()[0].Name == "CalculateFreeWorkplaceJob");
                if (start < 0 || end - start != 22 || code[start + 4].opcode != OpCodes.Ldflda ||
                    (code[start + 4].operand as FieldInfo)?.Name != "m_FreeQuery" ||
                    (code[start + 11].operand as MethodInfo)?.Name != "ToComponentDataListAsync" ||
                    (code[start + 15].operand as FieldInfo)?.Name != "m_FreeCache" ||
                    (code[end - 2].operand as MethodInfo)?.Name != "get_Dependency" ||
                    code.Skip(start + 1).Take(end - start).Any(i => i.labels.Count != 0 || i.blocks.Count != 0))
                    throw new InvalidOperationException("FindJobSystem vacancy collection changed");
                var load = new CodeInstruction(OpCodes.Ldarg_0);
                code[start].MoveLabelsTo(load);
                code[start].MoveBlocksTo(load);
                var replacement = new[] { load, new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Ldfld, code[start + 4].operand),
                    code[start + 14], code[start + 15], code[end - 3], code[end - 2],
                    CodeInstruction.Call(typeof(SimulationTrials), nameof(Count)) };
                code.RemoveRange(start, end - start + 1);
                code.InsertRange(start, replacement);
                return code;
            }

            var (job, target, wrapper) = RuntimeOptions.Current switch
            {
                _ when original.DeclaringType == typeof(GroundWaterPollutionSystem) =>
                    ("PolluteGroundWaterJob", typeof(WaterCells), nameof(Water)),
                Trial.AirScratch or Trial.AirParallel =>
                    ("AirPollutionMoveJob", typeof(AirCells), nameof(Air)),
                Trial.SpawnIndex or Trial.SpawnExit or Trial.SpawnBundle or Trial.SimulationPack or Trial.CombinedPack =>
                    ("SpawnCompanyJob", typeof(CommercialSpawns), nameof(Spawn)),
                Trial.StationConnection =>
                    ("TransportStationTickJob", typeof(StationTick), nameof(Station)),
                _ => throw new InvalidOperationException()
            };
            bool chunk = target == typeof(StationTick);
            var call = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                m.DeclaringType == (chunk ? typeof(JobChunkExtensions) : typeof(IJobExtensions)) &&
                m.Name == (chunk ? "ScheduleParallel" : "Schedule") && m.GetParameters().Length == (chunk ? 3 : 2) &&
                m.GetGenericArguments()[0].Name == job);
            Type source = ((MethodInfo)call.operand).GetGenericArguments()[0];
            var inputs = typeof(JobInputs<,>).MakeGenericType(source, target);
            AccessTools.Method(inputs, "Bind").Invoke(null, null);
            call.operand = AccessTools.Method(typeof(SimulationTrials), wrapper).MakeGenericMethod(source);
            return code;
        }

        private static JobHandle Water<T>(T job, JobHandle deps) where T : struct, IJob
        {
            if (!Mod.CpuActive) return job.Schedule(deps);
            RuntimeOptions.TrialApplied = true;
            var cells = JobInputs<T, WaterCells>.Copy(job, 0, false, RuntimeOptions.Current);
            if (Phase12.Fields)
            {
                if (cells.m_GroundWaterMap.Length != 65536 || cells.m_PollutionMap.Length != 65536 ||
                    CellMapSystem<GroundPollution>.kMapSize != 14336 || CellMapSystem<GroundWater>.kMapSize != 14336 ||
                    GroundWaterSystem.kTextureSize != 256 || GroundPollutionSystem.kTextureSize != 256)
                    return job.Schedule(deps);
                return new FieldPollution { Cells = cells }.Schedule(deps);
            }
            return RuntimeOptions.Current == Trial.GroundWaterParallel
                ? cells.Schedule(cells.m_GroundWaterMap.Length, 256, deps)
                : new WaterScan { Cells = cells }.Schedule(deps);
        }

        private static JobHandle Air<T>(T job, JobHandle deps) where T : struct, IJob
        {
            if (!Mod.CpuActive) return job.Schedule(deps);
            RuntimeOptions.TrialApplied = true;
            return JobInputs<T, AirCells>.Copy(job, 0, false, Trial.None)
                .ScheduleMove(deps, RuntimeOptions.Current == Trial.AirParallel);
        }

        private static JobHandle Spawn<T>(T job, JobHandle deps) where T : struct, IJob
        {
            if (!Mod.CpuActive) return job.Schedule(deps);
            Trial trial = RuntimeOptions.Current == Trial.CombinedPack ? Trial.SimulationPack : RuntimeOptions.Current;
            if (trial != Trial.SimulationPack) RuntimeOptions.TrialApplied = true;
            return JobInputs<T, CommercialSpawns>.Copy(job, 0, false, trial).Schedule(deps);
        }

        private static JobHandle Station<T>(T job, EntityQuery query, JobHandle deps) where T : struct, IJobChunk
        {
            if (!Mod.CpuActive) return job.ScheduleParallel(query, deps);
            RuntimeOptions.TrialApplied = true;
            return JobInputs<T, StationTick>.Copy(job, 0, false, Trial.None).ScheduleParallel(query, deps);
        }

        private static JobHandle Count(FindJobSystem system, EntityQuery query, NativeArray<int> totals, JobHandle deps)
        {
            RuntimeOptions.TrialApplied = true;
            var clear = new ClearTotals { Totals = totals }.Schedule(deps);
            return new WorkplaceTotals
            {
                Free = system.GetComponentTypeHandle<FreeWorkplaces>(true),
                Totals = totals
            }.Schedule(query, JobHandle.CombineDependencies(clear, query.GetDependency()));
        }

        [BurstCompile]
        private struct ClearTotals : IJob
        {
            public NativeArray<int> Totals;
            public void Execute()
            {
                for (int i = 0; i < Totals.Length; i++) Totals[i] = 0;
            }
        }

        [BurstCompile]
        private struct WorkplaceTotals : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<FreeWorkplaces> Free;
            public NativeArray<int> Totals;

            public void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
            {
                var values = chunk.GetNativeArray(ref Free);
                int a = 0, b = 0, c = 0, d = 0, e = 0;
                var it = new ChunkEntityEnumerator(masked, mask, chunk.Count);
                while (it.NextEntityIndex(out int i))
                {
                    FreeWorkplaces v = values[i];
                    a += v.m_Uneducated;
                    b += v.m_PoorlyEducated;
                    c += v.m_Educated;
                    d += v.m_WellEducated;
                    e += v.m_HighlyEducated;
                }
                Totals[0] += a;
                Totals[1] += b;
                Totals[2] += c;
                Totals[3] += d;
                Totals[4] += e;
            }
        }
    }
}
#endif
