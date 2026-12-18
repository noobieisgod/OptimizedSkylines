using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.IO.AssetDatabase;
using HarmonyLib;
using OptimizedSkylines.Core;
using UnityEngine;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static partial class Phase13Cuts
    {
        private static string s_ContentRoot;
        [ThreadStatic] private static byte[] s_PrefixBytes;

        private static void RegisterHeaders(Harmony harmony)
        {
            if (typeof(GeometryAsset).Module.ModuleVersionId != new Guid("e73e6451-5a58-40f2-9ad0-a2a1e979e49d") ||
                Application.platform != RuntimePlatform.WindowsPlayer) return;
            s_ContentRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "Content")) + Path.DirectorySeparatorChar;
            HarmonyGuard.PatchMethod(harmony, typeof(GeometryAsset), "LoadingHeaderAsync",
                transpiler: AccessTools.Method(typeof(Phase13Cuts), nameof(InjectHeaderRead)));
        }

        // Bypass the immediately completed eight-byte read only. Keep both stock validation
        // blocks and the actual asynchronous read, including the lifetime of its handle.
        private static IEnumerable<CodeInstruction> InjectHeaderRead(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var count = AccessTools.Field(typeof(GeometryAsset.Data), nameof(GeometryAsset.Data.meshCount));
            int start = code.FindIndex(i => i.LoadsField(count, byAddress: true)) - 1;
            int resume = code.FindIndex(start + 2, i => i.LoadsField(count)) - 1;
            if (start < 1 || resume - start != 41 || !code[start].IsLdarg(1) || !code[resume].IsLdarg(1) ||
                !code[start + 17].LoadsConstant(8) || (code[start + 29].operand as MethodInfo)?.Name != "Read" ||
                (code[start + 35].operand as MethodInfo)?.Name != "Complete" ||
                (code[start + 37].operand as MethodInfo)?.Name != "Dispose" || !code[resume + 2].LoadsConstant(1))
                throw new InvalidOperationException("Unrecognized geometry prefix read.");
            var validated = generator.DefineLabel();
            code[resume].labels.Add(validated);
            code.InsertRange(start, new[] {
                new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[start]), new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(Phase13Cuts), nameof(ReadPrefix)), new CodeInstruction(OpCodes.Brtrue, validated)
            });
            return code;
        }

        private static bool ReadPrefix(AsyncReadDescriptor desc, ref GeometryAsset.Data data)
        {
            if (!s_Loaded || !Mod.GraphicsActive || !Phase13.Headers) return false;
            TrialWork.Add(145, 1);
            if (!ReadPackedPrefix(s_ContentRoot, desc, ref data)) return false;
            TrialWork.Add(146, 1);
            return true;
        }

        private static bool ReadPackedPrefix(string root, AsyncReadDescriptor desc, ref GeometryAsset.Data data)
        {
            if (!desc.packaged || desc.offset < 0 || desc.size < 10 || string.IsNullOrEmpty(desc.path) ||
                !desc.path.EndsWith(".cok", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                string path = Path.GetFullPath(desc.path);
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
                var bytes = s_PrefixBytes ??= new byte[8];
                // The async reader loads the payload. Avoid buffering it again for this prefix.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bytes.Length, FileOptions.RandomAccess))
                {
                    if (desc.offset > stream.Length - desc.size) return false;
                    stream.Position = desc.offset + 2;
                    if (stream.Read(bytes, 0, 8) != 8) return false;
                }
                data.meshCount = BitConverter.ToInt32(bytes, 0);
                data.fileFlags = BitConverter.ToUInt32(bytes, 4);
                return true;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or
                NotSupportedException or System.Security.SecurityException) { return false; }
        }
    }
}
