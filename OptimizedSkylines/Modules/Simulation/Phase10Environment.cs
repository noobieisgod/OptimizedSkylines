#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.Collections;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    // Called only by the MVID-guarded cadence registration.
    internal static class Phase10Environment
    {
        [ThreadStatic] private static uint2[] s_Tiles;

        internal static void Register(Harmony harmony)
        {
            MethodInfo Hook(string name) => AccessTools.Method(typeof(Phase10Environment), name);
            HarmonyGuard.PatchMethod(harmony, typeof(WindSimulationSystem), "OnUpdate", Type.EmptyTypes,
                transpiler: Hook(nameof(Wind)));
            HarmonyGuard.PatchMethod(harmony, typeof(NoisePollutionSystem), "OnUpdate", Type.EmptyTypes,
                transpiler: Hook(nameof(Noise)));
            Type helper = typeof(WaterSystem).Assembly.GetType("Game.Simulation.ActiveWaterTilesHelper");
            HarmonyGuard.PatchMethod(harmony, helper, "UpdateActiveIndices", new[] { typeof(bool) },
                transpiler: Hook(nameof(Tiles)));
            if (Mod.Conflicts?.HasMapExtOrEconomyEx == true) return;
            HarmonyGuard.PatchMethod(harmony, typeof(ElectricityFlowSystem), "FlowPhase", Type.EmptyTypes,
                prefix: Hook(nameof(Electricity)));
            HarmonyGuard.PatchMethod(harmony, typeof(WaterPipeFlowSystem), "FlowPhase", Type.EmptyTypes,
                prefix: Hook(nameof(Pipes)));
        }

        private static bool Active => Phase10.Cadence && Mod.CpuActive;

        private static IEnumerable<CodeInstruction> Tiles(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var array = code.Single(i => i.opcode == OpCodes.Newarr && Equals(i.operand, typeof(uint2)));
            array.opcode = OpCodes.Call;
            array.operand = AccessTools.Method(typeof(Phase10Environment), nameof(TileScratch));
            return code;
        }

        // The helper submits to ComputeBuffer.SetData synchronously and never
        // retains the array. Preserve the zero tail when fewer tiles are active.
        private static uint2[] TileScratch(int length)
        {
            if (!Active) return new uint2[length];
            if (s_Tiles == null || s_Tiles.Length != length) return s_Tiles = new uint2[length];
            Array.Clear(s_Tiles, 0, length);
            TrialWork.Add(31, 1);
            return s_Tiles;
        }

        private static IEnumerable<CodeInstruction> Noise(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var swap = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                m.DeclaringType == typeof(IJobParallelForExtensions) && m.Name == "Schedule" &&
                m.GetGenericArguments()[0].Name == "NoisePollutionSwapJob");
            int index = code.IndexOf(swap);
            if (index < 2 || code[index - 2].opcode != OpCodes.Ldc_I4_4)
                throw new InvalidOperationException("Noise swap batch argument changed");
            var batch = code[index - 2];
            batch.opcode = OpCodes.Call;
            batch.operand = AccessTools.Method(typeof(Phase10Environment), nameof(NoiseBatch));
            return code;
        }

        private static int NoiseBatch()
        {
            if (!Active) return 4;
            TrialWork.Add(30, 1);
            return 128;
        }

        private static IEnumerable<CodeInstruction> Wind(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var schedule = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                m.DeclaringType == typeof(IJobForExtensions) && m.Name == "ScheduleParallel" &&
                m.GetGenericArguments()[0].Name == "UpdateWindVelocityJob" && m.GetParameters().Length == 4);
            Type job = ((MethodInfo)schedule.operand).GetGenericArguments()[0];
            AccessTools.Method(typeof(JobInputs<,>).MakeGenericType(job, typeof(WindColumns)), "Bind").Invoke(null, null);
            schedule.operand = AccessTools.Method(typeof(Phase10Environment), nameof(ScheduleWind)).MakeGenericMethod(job);
            return code;
        }

        private static JobHandle ScheduleWind<T>(T job, int length, int batch, JobHandle deps) where T : struct, IJobFor
        {
            int3 size = WindSimulationSystem.kResolution;
            if (!Active || length != size.x * size.y * size.z)
                return job.ScheduleParallel(length, batch, deps);
            var columns = JobInputs<T, WindColumns>.Copy(job, 0, false, Trial.None);
            TrialWork.Add(29, 1);
            return columns.ScheduleParallel(size.x * size.y, 16, deps);
        }

        // Never force pending work to finish. Complete transfers ownership only
        // after IsCompleted. Both solvers must still run their final reset tick.
        private static bool Electricity(SimulationSystem ___m_SimulationSystem, ref JobHandle ___m_DataDependency,
            NativeReference<ElectricityFlowJob.State> ___m_FlowJobState)
        {
            if (!Active || ___m_SimulationSystem.frameIndex % 128 >= 125 || !___m_DataDependency.IsCompleted)
                return true;
            ___m_DataDependency.Complete();
            var state = ___m_FlowJobState.Value;
            if (state.m_Error || state.m_Phase != ElectricityFlowJob.Phase.Complete) return true;
            TrialWork.Add(32, 1);
            return false;
        }

        private static bool Pipes(SimulationSystem ___m_SimulationSystem, ref JobHandle ___m_DataDependency,
            ref WaterPipeFlowJob.Data ___m_FreshData, ref WaterPipeFlowJob.Data ___m_SewageData)
        {
            if (!Active || ___m_SimulationSystem.frameIndex % 128 == 61 || !___m_DataDependency.IsCompleted)
                return true;
            ___m_DataDependency.Complete();
            var fresh = ___m_FreshData.m_State.Value;
            var sewage = ___m_SewageData.m_State.Value;
            if (fresh.m_Error || sewage.m_Error || fresh.m_Phase != WaterPipeFlowJob.Phase.Complete ||
                sewage.m_Phase != WaterPipeFlowJob.Phase.Complete) return true;
            TrialWork.Add(33, 1);
            return false;
        }
    }

#pragma warning disable CS0649 // JobInputs binds all fields at the game's scheduling call.
    [BurstCompile]
    internal struct WindColumns : IJobFor
    {
        [NativeDisableParallelForRestriction] public NativeArray<WindSimulationSystem.WindCell> m_Cells;
        [ReadOnly] public TerrainHeightData m_TerrainHeightData;
        [ReadOnly] public WaterSurfaceData<SurfaceWater> m_WaterSurfaceData;
        public float2 m_TerrainRange;

        private float Height(int index) => WaterUtils.SampleHeight(ref m_WaterSurfaceData,
            ref m_TerrainHeightData, WindSimulationSystem.GetCellCenter(index));

        public void Execute(int column)
        {
            int3 size = WindSimulationSystem.kResolution;
            if (column % size.x == size.x - 1 || column / size.x == size.y - 1) return;
            // Both samplers use XZ only. Each worker owns its column's velocities.
            // Neighboring workers only read pressure, written by the separate pressure job.
            float ground = Height(column);
            float north = Height(column + size.x);
            float east = Height(column + 1);
            float step = 65535f / (m_TerrainHeightData.scale.y * size.z);
            int plane = size.x * size.y;
            for (int z = 0, i = column; z < size.z - 1; z++, i += plane)
            {
                float y = math.lerp(m_TerrainRange.x, m_TerrainRange.y, (z + 0.5f) / size.z);
                float xBlock = math.saturate((0.5f * (step + ground + east) - y) / step);
                float yBlock = math.saturate((0.5f * (step + ground + north) - y) / step);
                ref WindSimulationSystem.WindCell cell = ref m_Cells.ElementAt(i);
                float3 velocity = cell.m_Velocities;
                velocity.x *= math.lerp(WindSimulationSystem.kAirSlowdown, WindSimulationSystem.kTerrainSlowdown, xBlock);
                velocity.y *= math.lerp(WindSimulationSystem.kAirSlowdown, WindSimulationSystem.kTerrainSlowdown, yBlock);
                velocity.z *= WindSimulationSystem.kVerticalSlowdown;
                float factor = WindSimulationSystem.kChangeFactor;
                velocity.x += factor * (1f - xBlock) * (cell.m_Pressure - m_Cells.ElementAt(i + 1).m_Pressure);
                velocity.y += factor * (1f - yBlock) * (cell.m_Pressure - m_Cells.ElementAt(i + size.x).m_Pressure);
                velocity.z += factor * (cell.m_Pressure - m_Cells.ElementAt(i + plane).m_Pressure);
                cell.m_Velocities = velocity;
            }
        }
    }
#pragma warning restore CS0649
}
#endif
