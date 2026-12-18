using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace OptimizedSkylines.Core
{
    // Bind once while patching. Copy only matching fields, leaving the vanilla scheduler's
    // allocations, handles and lifetime management in place.
    internal static class JobInputs<TVanilla, TOptimized>
        where TVanilla : struct
        where TOptimized : struct
    {
        public static Func<TVanilla, int, bool, Trial, TOptimized> Copy;

        public static void Bind()
        {
            var copy = new DynamicMethod("CopySetupJob", typeof(TOptimized), new[] { typeof(TVanilla), typeof(int), typeof(bool), typeof(Trial) }, typeof(HarmonyGuard), true);
            ILGenerator il = copy.GetILGenerator();
            LocalBuilder result = il.DeclareLocal(typeof(TOptimized));
            il.Emit(OpCodes.Ldloca, result);
            il.Emit(OpCodes.Initobj, typeof(TOptimized));
            foreach (FieldInfo field in typeof(TOptimized).GetFields())
            {
                il.Emit(OpCodes.Ldloca, result);
                if (field.Name == "CandidateLimit")
                {
                    il.Emit(OpCodes.Ldarg_1);
                }
                else if (field.Name == "ReuseInputs")
                {
                    il.Emit(OpCodes.Ldarg_2);
                }
                else if (field.Name == "Experiment")
                {
                    il.Emit(OpCodes.Ldarg_3);
                }
                else
                {
                    FieldInfo source = AccessTools.Field(typeof(TVanilla), field.Name);
                    if (source == null || source.FieldType != field.FieldType)
                    {
                        throw new InvalidOperationException($"Input {typeof(TVanilla).Name}.{field.Name} changed.");
                    }
                    il.Emit(OpCodes.Ldarga_S, (byte)0);
                    il.Emit(OpCodes.Ldfld, source);
                }
                il.Emit(OpCodes.Stfld, field);
            }
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            Copy = (Func<TVanilla, int, bool, Trial, TOptimized>)copy.CreateDelegate(typeof(Func<TVanilla, int, bool, Trial, TOptimized>));
        }
    }
}
