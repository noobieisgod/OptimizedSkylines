#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class FieldTrials
    {
        private const int Batch = 8;
        private static bool Active => Phase12.Fields && Mod.CpuActive;

        internal static void Register(Harmony harmony)
        {
            if (!Phase12.Fields || typeof(GroundWaterSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            Aquifer.Register(harmony);
            MethodInfo Hook(string name) => AccessTools.Method(typeof(FieldTrials), name);
            HarmonyGuard.PatchMethod(harmony, typeof(ElectricityFlowSystem), "FlowPhase", Type.EmptyTypes,
                prefix: Hook(nameof(Electric)), transpiler: Hook(nameof(Budget)));
            if (HarmonyGuard.PatchMethod(harmony, typeof(WaterPipeFlowSystem), "ScheduleFlowJob",
                    transpiler: Hook(nameof(Budget))))
                HarmonyGuard.PatchMethod(harmony, typeof(WaterPipeFlowSystem), "FlowPhase", Type.EmptyTypes,
                    prefix: Hook(nameof(Pipes)));
        }

        private static IEnumerable<CodeInstruction> Budget(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var write = code.Single(i => i.opcode == OpCodes.Stfld && i.operand is FieldInfo f &&
                (f.DeclaringType == typeof(ElectricityFlowJob) || f.DeclaringType == typeof(WaterPipeFlowJob)) &&
                f.Name == "m_FrameCount");
            int index = code.IndexOf(write) - 1;
            if (index < 0 || code[index].opcode != OpCodes.Ldc_I4_1)
                throw new InvalidOperationException("Unexpected utility time slice");
            code[index].opcode = OpCodes.Call;
            code[index].operand = AccessTools.Method(typeof(FieldTrials), nameof(Slices));
            return code;
        }

        private static int Slices() => Active ? Batch : 1;
        private static bool Electric(SimulationSystem ___m_SimulationSystem) =>
            !Active || Due(___m_SimulationSystem.frameIndex, false) || Saved(68);
        private static bool Pipes(SimulationSystem ___m_SimulationSystem) =>
            !Active || Due(___m_SimulationSystem.frameIndex, true) || Saved(69);

        // The final tick drains remaining work and resets solver state. Stagger the
        // two services so their larger step budgets don't hit the same tick.
        private static bool Due(uint frame, bool pipes)
        {
            uint tick = frame % 128;
            return pipes ? tick == 61 || tick % Batch == 4 : tick == 125 || tick % Batch == 2;
        }

        private static bool Saved(int slot)
        {
            TrialWork.Add(slot, 1);
            return false;
        }
    }

    [BurstCompile]
    internal struct FieldPollution : IJob
    {
        public WaterCells Cells;

        // Both 256² grids span 14336 units. The game samples at exactly half a
        // cell in each axis and uses zero for missing east and north samples.
        private int Sample(int i)
        {
            var map = Cells.m_PollutionMap;
            bool east = (i & 255) != 255;
            int sum = map[i].m_Pollution;
            if (east) sum += map[i+1].m_Pollution;
            if (i + 256 < map.Length)
            {
                sum += map[i+256].m_Pollution;
                if (east) sum += map[i+257].m_Pollution;
            }
            return (int)math.round(sum * 0.25f) / 200;
        }

        public void Execute()
        {
            for (int i = 0; i < Cells.m_GroundWaterMap.Length; i++)
            {
                GroundWater water = Cells.m_GroundWaterMap[i];
                if (water.m_Polluted == water.m_Amount) continue;
                int addition = Sample(i);
                if (addition <= 0) continue;
                water.m_Polluted = (short)math.min((int)water.m_Amount, water.m_Polluted + addition);
                Cells.m_GroundWaterMap[i] = water;
            }
        }
    }
}
#endif
