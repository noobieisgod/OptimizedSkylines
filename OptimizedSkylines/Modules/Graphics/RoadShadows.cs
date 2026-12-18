#if CSII_TOOLCHAIN
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Prefabs;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using UnityEngine.Rendering;
using General = Game.Prefabs.CompositionFlags.General;
using Side = Game.Prefabs.CompositionFlags.Side;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class RoadShadows
    {
        internal static void Register(Harmony harmony) =>
            HarmonyGuard.PatchMethod(harmony, typeof(ManagedBatchSystem), "CreateBatch",
                transpiler: AccessTools.Method(typeof(RoadShadows), nameof(Inject)));

        // Use the mesh already loaded by CreateBatch, before it combines the group and batch flags.
        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var reads = code.Where(i => i.operand is MethodInfo m && m.Name == "GetComponentData" &&
                m.ReturnType == typeof(NetCompositionMeshData)).ToArray();
            var modes = code.Select(i => i.operand).OfType<LocalBuilder>()
                .Where(l => l.LocalType == typeof(ShadowCastingMode)).Distinct().ToArray();
            if (reads.Length != 1 || modes.Length != 1) return code;
            code.InsertRange(code.IndexOf(reads[0]) + 1, new[] {
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Ldloca, modes[0]),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RoadShadows), nameof(Adjust)))
            });
            return code;
        }

        private static bool Flat(NetCompositionMeshData mesh)
        {
            const General allowed = General.Edge | General.Invert | General.Flip | General.Pavement |
                General.Gravel | General.Lighting | General.MedianBreak | General.Crosswalk |
                General.RemoveTrafficLights | General.StyleBreak;
            const Side sides = Side.Sidewalk | Side.WideSidewalk | Side.ParkingSpaces | Side.PrimaryLane |
                Side.SecondaryLane | Side.TertiaryLane | Side.QuaternaryLane | Side.ForbidLeftTurn |
                Side.ForbidRightTurn | Side.ForbidStraight | Side.ZonesDisabled;
            var flags = mesh.m_Flags;
            return (flags.m_General & General.Edge) != 0 && (flags.m_General & ~allowed) == 0 &&
                ((flags.m_Left | flags.m_Right) & ~sides) == 0 &&
                (mesh.m_State & MeshFlags.Default) == 0 && mesh.m_DefaultLayers == MeshLayer.Default &&
                mesh.m_HeightRange.min >= -0.5f && mesh.m_HeightRange.max <= 0.5f &&
                mesh.m_HeightRange.min <= mesh.m_HeightRange.max;
        }

        private static void Adjust(NetCompositionMeshData mesh, ref ShadowCastingMode mode)
        {
            if (!Mod.GraphicsActive || mode != ShadowCastingMode.On || !Flat(mesh)) return;
            mode = ShadowCastingMode.Off;
            TrialWork.Add(36, 1);
        }
    }
}
#endif
