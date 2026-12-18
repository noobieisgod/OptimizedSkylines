using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OptimizedSkylines.Core;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class WaterRendering
    {
        private sealed class WaveHistory<T> where T : unmanaged
        {
            internal static readonly ConditionalWeakTable<RenderTexture, WaveHistory<T>> Textures = new();
            internal RenderTexture Spectrum;
            internal bool Flow;
            internal bool Valid;
            internal int Frame;
            internal T Inputs;
        }

        private static class WaveClock<T> where T : unmanaged
        {
            internal static readonly AccessTools.StructFieldRef<T, float> Simulation =
                AccessTools.StructFieldRefAccess<T, float>("_SimulationTime");
            internal static readonly AccessTools.StructFieldRef<T, float> Delta =
                AccessTools.StructFieldRefAccess<T, float>("_DeltaTime");
        }

        internal static void Register(Harmony harmony)
        {
            var pipeline = typeof(HDRenderPipeline);
            var shaderVariables = pipeline.Assembly.GetType("UnityEngine.Rendering.HighDefinition.ShaderVariablesWater");
            HarmonyGuard.PatchMethod(harmony, pipeline, "RenderWaterGBuffer",
                transpiler: AccessTools.Method(typeof(WaterRendering), nameof(FixSsrHeight)));
            if (shaderVariables != null)
                HarmonyGuard.PatchMethod(harmony, pipeline, "UpdateGPUWaterSimulation",
                    new[] { typeof(CommandBuffer), typeof(WaterSurface), typeof(bool), typeof(bool), shaderVariables },
                    transpiler: AccessTools.Method(typeof(WaterRendering), nameof(ReuseWaveDispatches)));
        }

        private static IEnumerable<CodeInstruction> FixSsrHeight(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var actualWidth = AccessTools.PropertyGetter(typeof(HDCamera), "actualWidth");
            var viewCount = AccessTools.PropertyGetter(typeof(HDCamera), "viewCount");
            int store = Enumerable.Range(5, code.Count - 8).Single(i => code[i].opcode == OpCodes.Stfld &&
                code[i].operand is FieldInfo field && field.Name == "height" && field.DeclaringType.Name == "WaterRenderingSSRData");
            if (!code[store - 5].Calls(actualWidth) || !code[store - 1].Calls(actualWidth) || !code[store + 3].Calls(viewCount))
                throw new InvalidOperationException("Unexpected water SSR dimensions.");

            var duplicateCamera = new CodeInstruction(OpCodes.Dup);
            code[store - 1].MoveLabelsTo(duplicateCamera);
            code[store - 1].MoveBlocksTo(duplicateCamera);
            code[store - 1].opcode = OpCodes.Call;
            code[store - 1].operand = AccessTools.Method(typeof(WaterRendering), nameof(SsrHeight));
            code.InsertRange(store - 1, new[] { duplicateCamera, new CodeInstruction(OpCodes.Callvirt, viewCount) });
            return code;
        }

        private static int SsrHeight(HDCamera camera, int views)
        {
            if (!Mod.GraphicsActive || !Phase12.WaterView)
                return camera.actualWidth;

            int height = camera.actualHeight;
            TrialWork.Add(105, 1);
            TrialWork.Add(106, GroupsSaved(camera.actualWidth, height, views));
            return height;
        }

        private static int GroupsSaved(int width, int height, int views)
        {
            int columns = (width + 7) / 8;
            return columns * Math.Max(0, columns - (height + 7) / 8) * views;
        }

        private static IEnumerable<CodeInstruction> ReuseWaveDispatches(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator, MethodBase original)
        {
            var code = instructions.ToList();
            int dispersion = ShaderInput(code, "_H0Buffer", "m_EvaluateDispersionKernel");
            int foam = ShaderInput(code, "_WaterDisplacementBuffer", "m_EvaluateNormalsFoamKernel");
            var dispatch = AccessTools.Method(typeof(CommandBuffer), nameof(CommandBuffer.DispatchCompute),
                new[] { typeof(ComputeShader), typeof(int), typeof(int), typeof(int), typeof(int) });
            var kernels = Enumerable.Range(dispersion, foam - dispersion).Where(i => code[i].Calls(dispatch))
                .Select(i => (code[i - 4].operand as FieldInfo ?? code[i - 5].operand as FieldInfo)?.Name);
            if (!kernels.SequenceEqual(new[] { "m_EvaluateDispersionKernel", "m_RowPassTi_Kernel", "m_ColPassTi_Kernel" }) ||
                !code[foam - 1].Calls(dispatch))
                throw new InvalidOperationException("Unexpected water wave dispatch sequence.");

            var simulation = AccessTools.Field(typeof(WaterSurface), "simulation");
            var gpu = AccessTools.Field(simulation.FieldType, "gpuBuffers");
            var spectrum = AccessTools.Field(gpu.FieldType, "phillipsSpectrumBuffer");
            var displacement = AccessTools.Field(gpu.FieldType, "displacementBuffer");
            var flow = AccessTools.Field(typeof(WaterSurface), "waterFlow");
            var variables = original.GetParameters()[4].ParameterType;
            var delta = AccessTools.Field(variables, "_DeltaTime");
            var reuse = AccessTools.Method(typeof(WaterRendering), nameof(ReuseWave)).MakeGenericMethod(variables);
            Label evaluateFoam = generator.DefineLabel();
            code[foam].labels.Add(evaluateFoam);

            var check = new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldfld, simulation),
                new CodeInstruction(OpCodes.Ldfld, gpu), new CodeInstruction(OpCodes.Ldfld, spectrum),
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldfld, simulation),
                new CodeInstruction(OpCodes.Ldfld, gpu), new CodeInstruction(OpCodes.Ldfld, displacement),
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldfld, flow),
                new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)5), new CodeInstruction(OpCodes.Ldfld, delta),
                new CodeInstruction(OpCodes.Ldarga_S, (byte)5), new CodeInstruction(OpCodes.Call, reuse),
                new CodeInstruction(OpCodes.Brtrue, evaluateFoam)
            };
            code[dispersion].MoveLabelsTo(check[0]);
            code[dispersion].MoveBlocksTo(check[0]);
            code.InsertRange(dispersion, check);
            return code;
        }

        private static int ShaderInput(List<CodeInstruction> code, string input, string kernel)
        {
            int field = Enumerable.Range(5, code.Count - 5).Single(i => code[i].opcode == OpCodes.Ldsfld &&
                code[i].operand is FieldInfo value && value.Name == input);
            if (code[field - 5].opcode != OpCodes.Ldarg_1 || code[field - 1].operand is not FieldInfo kernelField ||
                kernelField.Name != kernel)
                throw new InvalidOperationException("Unexpected water shader input.");
            return field - 5;
        }

        private static bool ReuseWave<T>(RTHandle spectrum, RTHandle displacement, bool flow, bool spectrumInvalid,
            bool historyValid, float delta, in T inputs) where T : unmanaged
        {
            if (!Mod.GraphicsActive || !Phase12.WaterView)
                return false;

            var result = displacement?.rt;
            var source = spectrum?.rt;
            bool moving = delta > 0 && delta <= 1f / 60f && Phase13.LiveWaves && Phase13Cuts.ShadowGeometry &&
                Time.unscaledDeltaTime <= 1f / 60f;
            if (result != null && source != null && !spectrumInvalid && historyValid && (delta == 0f || moving) &&
                result.IsCreated() && source.IsCreated())
            {
                var saved = WaveHistory<T>.Textures.GetValue(result, _ => new WaveHistory<T>());
                int frame = Time.frameCount;
                if (moving) TrialWork.Add(128, 1);
                bool reuse = saved.Valid && saved.Frame == frame - 1 && ReferenceEquals(saved.Spectrum, source) &&
                    saved.Flow == flow && (moving ? ConsecutiveWave(saved.Inputs, inputs) : SameInputs(saved.Inputs, inputs));
                saved.Frame = frame;
                if (reuse)
                {
                    if (moving)
                    {
                        saved.Valid = false;
                        TrialWork.Add(129, 1);
                    }
                    TrialWork.Add(108, 1);
                    return true;
                }

                saved.Valid = true;
                saved.Spectrum = source;
                saved.Flow = flow;
                saved.Inputs = inputs;
            }
            else if (result != null && WaveHistory<T>.Textures.TryGetValue(result, out var saved))
                saved.Valid = false;

            TrialWork.Add(107, 1);
            return false;
        }

        // Only the surface displacement FFT may lag by a single high-rate frame. Foam and flow still run.
        private static bool ConsecutiveWave<T>(T previous, T current) where T : unmanaged
        {
            float elapsed = WaveClock<T>.Simulation(ref current) - WaveClock<T>.Simulation(ref previous);
            float delta = WaveClock<T>.Delta(ref current);
            if (!(elapsed > 0f && elapsed <= .017f && delta > 0f && delta <= 1f / 60f &&
                Math.Abs(elapsed - delta) < .001f)) return false;
            WaveClock<T>.Simulation(ref previous) = WaveClock<T>.Simulation(ref current);
            WaveClock<T>.Delta(ref previous) = delta;
            return SameInputs(previous, current);
        }

        private static unsafe bool SameInputs<T>(T previous, T current) where T : unmanaged
        {
            // Include every constant in the stock shader buffer, including future uses within these kernels.
            byte* a = (byte*)&previous;
            byte* b = (byte*)&current;
            for (int i = 0; i < sizeof(T); i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
