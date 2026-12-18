#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using UnityEngine;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class FlowVisuals
    {
        private static Texture s_Output;
        private static int s_Frame;

        internal static void Register(Harmony harmony)
        {
            if (typeof(WaterSimulation).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(WaterSimulation), nameof(WaterSimulation.DepthStep),
                transpiler: AccessTools.Method(typeof(FlowVisuals), nameof(Inject)));
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var getter = AccessTools.PropertyGetter(typeof(WaterSystem), nameof(WaterSystem.FlowMapNumDownscale));
            int i = code.FindIndex(c => c.Calls(getter));
            // Only substitute the visual branch condition after the depth dispatch, never a texture index.
            if (i < 3 || i + 2 >= code.Count || !(code[i - 3].operand is MethodInfo m) ||
                m.Name != "DispatchCompute" || code[i + 1].opcode != OpCodes.Ldc_I4_0 ||
                code[i + 2].opcode != OpCodes.Ble) return code;
            code[i].opcode = OpCodes.Call;
            code[i].operand = AccessTools.Method(typeof(FlowVisuals), nameof(VisualLevels));
            return code;
        }

        private static bool Reuse(int levels, bool sameTexture, int elapsed) =>
            levels == 3 && sameTexture && elapsed > 0 && elapsed < 4;

        private static int VisualLevels(WaterSystem water)
        {
            int levels = water.FlowMapNumDownscale;
            if (!Mod.CpuActive || !Phase10.Flow || levels != 3 || water.IsNewMap || water.SeaLevelChanged ||
                water.WaterSimSpeed != 1 || water.World.GetExistingSystemManaged<SimulationSystem>()?.selectedSpeed is not > 0f)
            {
                s_Output = null;
                return levels;
            }
            int frame = UnityEngine.Time.frameCount;
            var output = water.FlowTextureUpdated;
            if (output != null && Reuse(levels, ReferenceEquals(output, s_Output), frame - s_Frame))
            {
                TrialWork.Add(38, 1);
                return 0;
            }
            s_Output = output;
            s_Frame = frame;
            return levels;
        }
    }
}
#endif
