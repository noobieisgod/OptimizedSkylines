#if CSII_TOOLCHAIN
using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static partial class DirectionalAtlas
    {
        private static readonly Vector4[] s_Spheres = new Vector4[MaxCascades];
        private static AccessTools.FieldRef<object, ShadowSplitData> s_RequestSplit;
        private static Vector3 s_Eye;
        private static bool s_Gliding;
        private static Action<object, Vector3> s_SetDelta;
        private static MethodInfo s_ReadSphere, s_WriteSphere;

        private static void BindGlide(Type manager, Type request)
        {
            s_RequestSplit = AccessTools.FieldRefAccess<ShadowSplitData>(request, "splitData");
            Type data = AccessTools.Field(request, "cachedShadowData").FieldType;
            s_SetDelta = (Action<object, Vector3>)AccessTools.Method(typeof(DirectionalAtlas), nameof(DeltaWriter))
                .MakeGenericMethod(data).Invoke(null, new object[] { request });
            s_ReadSphere = AccessTools.Method(manager, "GetCascadeSphereAtIndex", new[] { typeof(int) });
            s_WriteSphere = AccessTools.Method(manager, "UpdateCascade", new[] { typeof(int), typeof(Vector4), typeof(float) });
            if (s_ReadSphere?.ReturnType != typeof(Vector4) || s_WriteSphere == null)
                throw new InvalidOperationException("Incompatible cascade history.");
        }

        private static Action<object, Vector3> DeltaWriter<T>(Type request) where T : struct
        {
            var data = AccessTools.FieldRefAccess<T>(request, "cachedShadowData");
            var delta = AccessTools.StructFieldRefAccess<T, Vector3>("cacheTranslationDelta");
            return (r, d) => delta(ref data(r)) = d;
        }

        private static void SaveGlide(IList requests, HDCamera camera)
        {
            s_Eye = camera.mainViewConstants.worldSpaceCameraPos;
            for (int i = 0; i < requests.Count; i++) s_Spheres[i] = s_RequestSplit(requests[i]).cullingSphere;
        }

        // CameraUpdateSystem continuously adjusts blend widths with pitch. MoveOrigin restores the held widths.
        private static bool NearBorders(Vector4 previous, Vector4 current) =>
            (current - previous).sqrMagnitude <= .004f * .004f;

        // Hold the entire world-space selection and atlas together for one frame, never mix light bases.
        private static bool NearSplit(Vector4 previous, Vector4 current, float width)
        {
            if (!(width >= 512 && previous.w > 0 && current.w > 0)) return false;
            float drift = ((Vector3)(current - previous)).magnitude + Mathf.Abs(current.w - previous.w);
            return drift <= Mathf.Min(4f, 8f * previous.w / width);
        }

        private static bool CanGlide(object manager, IList requests, HDCamera camera, Matrix4x4 projection, Vector4 splits)
        {
            TrialWork.Add(130, 1);
            Vector3 eye = camera.mainViewConstants.worldSpaceCameraPos;
            if (requests.Count != MaxCascades || (eye - s_Eye).sqrMagnitude > 9f ||
                Mathf.Abs(s_Projection.m00 - projection.m00) > .002f ||
                Mathf.Abs(s_Projection.m11 - projection.m11) > .002f ||
                Mathf.Abs(s_Splits.w - splits.w) > 4f || camera.camera.orthographic) return false;
            for (int i = 0; i < requests.Count; i++)
                if (!NearSplit(s_Spheres[i], s_RequestSplit(requests[i]).cullingSphere, s_Viewports[i].width)) return false;
            // The cache translation supplied by HDRP applies only to camera-relative shadow maps.
            Vector4 actual = (Vector4)s_ReadSphere.Invoke(manager, new object[] { 0 });
            Vector3 expected = (Vector3)s_RequestSplit(requests[0]).cullingSphere - eye;
            return ((Vector3)actual - expected).sqrMagnitude < .0001f;
        }

        private static void MoveOrigin(object manager, IList requests, Vector3 eye)
        {
            Vector3 delta = eye - s_Eye;
            for (int i = 0; i < requests.Count; i++)
            {
                Vector4 sphere = s_Spheres[i] - (Vector4)eye;
                s_WriteSphere.Invoke(manager, new object[] { i, sphere, s_Borders[i] });
                s_SetDelta(requests[i], delta);
            }
        }
    }
}
#endif
