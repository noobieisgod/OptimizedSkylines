using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static partial class Phase13Cuts
    {
        private static HDCamera s_HiddenCamera;
        private static int s_HiddenFrame = -1;

        // Keep updating wind for the directional cookie. Never mark a skipped color history as valid.
        private static IEnumerable<CodeInstruction> InjectCloudWind(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var test = code.Single(i => i.operand is MethodInfo m && m.Name == "EvaluateVolumetricCloudsHistoryValidity");
            code.InsertRange(code.IndexOf(test) + 1, new[] {
                new CodeInstruction(OpCodes.Ldarg_1), CapCall(nameof(ContinueWind))
            });
            return code;
        }

        private static bool ContinueWind(bool valid, HDCamera camera) => valid ||
            (s_HiddenFrame >= 0 && Time.frameCount == s_HiddenFrame + 1 && ReferenceEquals(camera, s_HiddenCamera) &&
             Mod.GraphicsActive && Phase13.Sky && s_Loaded && s_PhotoMode?.Enabled == false);

        // Branch to HDRP's existing white texture / false return after its CPU update.
        private static IEnumerable<CodeInstruction> InjectSkyCull(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            int tick = code.IndexOf(code.Single(i => i.operand is MethodInfo m && m.Name == "UpdateVolumetricClouds"));
            int skip = code.FindIndex(i => i.opcode == OpCodes.Ldarg_S && Convert.ToInt32(i.operand) == 9);
            if (skip < 0 || tick <= skip + 5 || code[skip + 1].opcode != OpCodes.Ldarg_1 ||
                code[skip + 3].operand is not MethodInfo getter || getter.Name != "get_whiteTextureXR" ||
                code[skip + 4].opcode != OpCodes.Stobj || code[skip + 5].opcode != OpCodes.Ldc_I4_0)
                throw new InvalidOperationException("Unknown HDRP cloud fallback.");
            Label empty = generator.DefineLabel();
            code[skip].labels.Add(empty);
            code.InsertRange(tick + 1, new[] { new CodeInstruction(OpCodes.Ldarg_2),
                CapCall(nameof(BelowCloudLayer)), new CodeInstruction(OpCodes.Brtrue, empty) });
            return code;
        }

        private static bool BelowCloudLayer(HDCamera hd)
        {
            var camera = hd.camera;
            if (!Mod.GraphicsActive || !Phase13.Sky || !s_Loaded || s_PhotoMode?.Enabled != false ||
                camera == null || camera != s_Camera?.activeCamera || camera.cameraType != CameraType.Game ||
                camera.stereoEnabled || camera.orthographic || camera.targetTexture != null) return false;
            var clouds = hd.volumeStack.GetComponent<VolumetricClouds>();
            if (clouds == null) return false;
            TrialWork.Add(126, 1);
            Vector3 position = hd.mainViewConstants.worldSpaceCameraPos;
            float highest = -1f;
            for (int corner = 0; corner < 4; ++corner)
            {
                var ray = camera.ViewportPointToRay(new Vector3(corner & 1, corner >> 1, 0));
                if (!(ray.direction.y < -.02f)) return false;
                highest = Mathf.Max(highest, ray.direction.y);
            }
            if (!MissesShell(position, highest, camera.farClipPlane, clouds.earthCurvature.value,
                clouds.bottomAltitude.value, clouds.altitudeRange.value)) return false;
            s_HiddenCamera = hd;
            s_HiddenFrame = Time.frameCount;
            TrialWork.Add(127, 1);
            return true;
        }

        // Squared radius along a ray is convex. Bound both ends for camera-relative and planet-space rays.
        private static bool MissesShell(Vector3 eye, float highestY, float far, float curvature, float bottom, float thickness)
        {
            if (!(highestY < -.02f && highestY >= -1 && far > 0 && curvature >= 0 && curvature <= 1 &&
                bottom > 32 && thickness > 0 && eye.y >= 0 && eye.y < bottom - 16)) return false;
            double radius = 6378100d * (1 - .975d * curvature);
            double top = bottom + (double)thickness;
            double length = Math.Max(far, Math.Sqrt(top * (2 * radius + top)));
            double horizontal = Math.Sqrt((double)eye.x * eye.x + (double)eye.z * eye.z);
            double start = horizontal * horizontal + (radius + eye.y) * (radius + eye.y);
            double end = start + length * (length + 2 * (horizontal + radius * (highestY + .01)));
            double inner = radius + bottom - 16;
            return Math.Max(start, end) < inner * inner;
        }
    }
}
