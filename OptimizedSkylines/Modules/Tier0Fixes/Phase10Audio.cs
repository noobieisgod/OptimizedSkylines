using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Game.Audio;
using Game.Effects;
using HarmonyLib;
using OptimizedSkylines.Core;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    internal static class Phase10Audio
    {
        internal static void Register(Harmony harmony)
        {
            if (!Phase10.Cadence) return;
            HarmonyGuard.PatchMethod(harmony, typeof(AudioManager), "SyncAudioSources", Type.EmptyTypes,
                transpiler: AccessTools.Method(typeof(Phase10Audio), nameof(RevisitAfterSwap)));
        }

        private static IEnumerable<CodeInstruction> RevisitAfterSwap(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var remove = AccessTools.Method(typeof(AudioManager), "RemoveAudio", new[] { typeof(SourceInfo), typeof(int) });
            var calls = Enumerable.Range(0, code.Count).Where(i => code[i].Calls(remove)).ToArray();
            if (calls.Length != 3 || calls[0] == 0 || calls[1] + 4 >= code.Count)
                throw new InvalidOperationException("Unsupported audio source cleanup.");

            int first = calls[0], second = calls[1], increment = second + 1;
            var branch = code[first + 1];
            if (!(code[first - 1].operand is LocalBuilder index) || !code[first - 1].IsLdloc() ||
                !code[second - 1].IsLdloc(index) || !code[increment].IsLdloc(index) ||
                code[increment + 1].opcode != OpCodes.Ldc_I4_1 || code[increment + 2].opcode != OpCodes.Add ||
                code[increment + 3].opcode != OpCodes.Stloc_S || !Equals(code[increment + 3].operand, index) ||
                (branch.opcode != OpCodes.Br_S && branch.opcode != OpCodes.Br) ||
                !(branch.operand is Label target) || !code[increment].labels.Contains(target))
                throw new InvalidOperationException("Unsupported audio source cleanup loop.");

            // RemoveAudio fills the freed slot with the last source. Inspect that source before advancing.
            foreach (int site in new[] { second, first })
                code.InsertRange(site + 1, new[]
                {
                    new CodeInstruction(OpCodes.Ldloc, index),
                    CodeInstruction.Call(typeof(Phase10Audio), nameof(CompensateForIncrement)),
                    new CodeInstruction(OpCodes.Stloc, index)
                });
            return code;
        }

        private static int CompensateForIncrement(int index) =>
            Mod.CpuActive && Phase10.Cadence ? index - 1 : index;
    }
}
