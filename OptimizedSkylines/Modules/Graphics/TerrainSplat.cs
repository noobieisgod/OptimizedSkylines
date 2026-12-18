#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.Mathematics;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Jobs;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class TerrainSplat
    {
        internal static void Register(Harmony harmony) =>
            HarmonyGuard.PatchMethod(harmony, typeof(TerrainMaterialSystem), "GatherLots", new[] { typeof(Bounds2) },
                transpiler: AccessTools.Method(typeof(TerrainSplat), nameof(InlineSingleCell)));

        private static IEnumerable<CodeInstruction> InlineSingleCell(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m &&
                m.DeclaringType == typeof(IJobParallelForExtensions) && m.Name == "Schedule" &&
                m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(RoadsideLotGatherJob));
            int index = code.IndexOf(call);
            if (index + 3 >= code.Count || code[index + 1].opcode != OpCodes.Stloc_S ||
                code[index + 2].opcode != OpCodes.Ldloca_S || code[index + 1].operand != code[index + 2].operand ||
                !code[index + 3].Calls(AccessTools.Method(typeof(JobHandle), nameof(JobHandle.Complete))))
                throw new InvalidOperationException("Roadside gather no longer completes immediately");
            call.operand = AccessTools.Method(typeof(TerrainSplat), nameof(Gather));
            return code;
        }

        private static JobHandle Gather(RoadsideLotGatherJob job, int cells, int batch, JobHandle dependency)
        {
            if (cells != 1 || !Phase10.Terrain || !Mod.GraphicsActive)
                return job.Schedule(cells, batch, dependency);

            // The regular 1/32 by 1/32 tile has no parallel work. Keep Unity's job context for the queue writer.
            dependency.Complete();
            job.Run(cells);
            TrialWork.Add(35, 1);
            return default;
        }
    }
}
#endif
