#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Rendering;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class ReceiverShadows
    {
        // The stock 32-bit partial-group intersection supports arbitrary packet offsets.
        private const int MaxPlanes = 32;
        private const int MaxSplits = 4;

        internal static void Register(Harmony harmony)
        {
            if (typeof(BatchManagerSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(BatchManagerSystem), "OnPerformCulling",
                new[] { typeof(BatchRendererGroup), typeof(BatchCullingContext), typeof(BatchCullingOutput), typeof(IntPtr) },
                transpiler: AccessTools.Method(typeof(ReceiverShadows), nameof(Inject)));
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m &&
                m.DeclaringType == typeof(IJobExtensions) && m.Name == "Schedule" && m.IsGenericMethod &&
                m.GetGenericArguments()[0].Name == "CullingPlanesJob");
            Type job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (job.DeclaringType != typeof(BatchManagerSystem) ||
                AccessTools.Field(job, "m_CullingPlanes")?.FieldType != typeof(NativeArray<Plane>) ||
                AccessTools.Field(job, "m_CullingSplits")?.FieldType != typeof(NativeArray<CullingSplit>))
                throw new InvalidOperationException("Unexpected directional culling job layout.");
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(call));
            call.operand = typeof(Hook<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static class Hook<T> where T : struct, IJob
        {
            private static readonly AccessTools.StructFieldRef<T, NativeArray<Plane>> Planes =
                AccessTools.StructFieldRefAccess<T, NativeArray<Plane>>("m_CullingPlanes");
            private static readonly AccessTools.StructFieldRef<T, NativeArray<CullingSplit>> Splits =
                AccessTools.StructFieldRefAccess<T, NativeArray<CullingSplit>>("m_CullingSplits");

            public static unsafe JobHandle Schedule(T job, JobHandle dependency, BatchCullingContext context)
            {
                TrialWork.Add(85, 1);
                int splitCount = context.cullingSplits.Length;
                // A cached cascade can be reused for a different camera footprint.
                if (!Phase12.Receivers || !Mod.GraphicsActive || LightingSystem.UseInterleavedCascades ||
                    !Eligible(context.viewType, context.projectionType, splitCount))
                    return job.Schedule(dependency);

                TrialWork.Add(81, 1);
                Plane* packed = stackalloc Plane[MaxSplits * MaxPlanes];
                CullingSplit* splits = stackalloc CullingSplit[MaxSplits];
                if (!Collect(context, packed, splits, out int receiverPlanes, out int spherePlanes))
                    return job.Schedule(dependency);

                int planeCount = 0;
                for (int i = 0; i < splitCount; i++) planeCount += splits[i].cullingPlaneCount;

                NativeArray<Plane> planes = default;
                NativeArray<CullingSplit> splitData = default;
                JobHandle ready = dependency;
                try
                {
                    planes = new NativeArray<Plane>(planeCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                    splitData = new NativeArray<CullingSplit>(splitCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                    int offset = 0;
                    for (int i = 0; i < splitCount; i++)
                    {
                        CullingSplit split = splits[i];
                        split.cullingPlaneOffset = offset;
                        splitData[i] = split;
                        for (int j = 0; j < split.cullingPlaneCount; j++) planes[offset++] = packed[i * MaxPlanes + j];
                    }

                    Planes(ref job) = planes;
                    Splits(ref job) = splitData;
                    ready = job.Schedule(dependency);
                }
                finally
                {
                    if (planes.IsCreated) planes.Dispose(ready);
                    if (splitData.IsCreated) splitData.Dispose(ready);
                }

                TrialWork.Add(82, 1);
                TrialWork.Add(83, receiverPlanes);
                TrialWork.Add(84, spherePlanes);
                return ready;
            }
        }

        private static bool Eligible(BatchCullingViewType view, BatchCullingProjectionType projection, int splitCount) =>
            view == BatchCullingViewType.Light && projection == BatchCullingProjectionType.Orthographic &&
            splitCount >= 2 && splitCount <= MaxSplits;

        private static bool ValidRange(int start, int count, int length) =>
            start >= 0 && count >= 0 && count <= length && start <= length - count;

        private static unsafe bool Collect(BatchCullingContext context, Plane* packed, CullingSplit* splits,
            out int receiverPlanes, out int spherePlanes)
        {
            receiverPlanes = 0;
            spherePlanes = 0;
            int length = context.cullingPlanes.Length;
            int splitCount = context.cullingSplits.Length;
            int receiverCount = context.receiverPlaneCount;
            if (receiverCount < 0 || (receiverCount > 0 && !ValidRange(context.receiverPlaneOffset, receiverCount, length)))
                return false;

            Matrix4x4 light = context.localToWorldMatrix;
            float3 forward = math.normalizesafe(new float3(light.m02, light.m12, light.m22));
            if (!math.all(math.isfinite(forward)) || math.lengthsq(forward) < .99f) return false;

            Plane* unique = stackalloc Plane[MaxPlanes];
            int uniqueCount = 0;
            float maxRadius = 0f;
            for (int i = 0; i < splitCount; i++)
            {
                CullingSplit split = context.cullingSplits[i];
                if (split.cullingPlaneCount > MaxPlanes ||
                    !ValidRange(split.cullingPlaneOffset, split.cullingPlaneCount, length)) return false;
                splits[i] = split;
                if (math.isfinite(split.sphereRadius)) maxRadius = math.max(maxRadius, split.sphereRadius);
                for (int j = 0; j < split.cullingPlaneCount; j++)
                {
                    Plane plane = context.cullingPlanes[split.cullingPlaneOffset + j];
                    if (!math.all(math.isfinite((float3)plane.normal)) || !math.isfinite(plane.distance) ||
                        !Remember(plane, unique, ref uniqueCount)) return false;
                    packed[i * MaxPlanes + j] = plane;
                }
            }

            // shortcut: the margin is a sampling allowance, measure live penumbrae before promoting.
            float guard = Guard(maxRadius);
            for (int j = 0; j < receiverCount; j++)
            {
                if (!TryReceiverPlane(context.cullingPlanes[context.receiverPlaneOffset + j], forward, guard, out Plane plane))
                    continue;
                for (int i = 0; i < splitCount; i++)
                    if (Append(plane, packed + i * MaxPlanes, ref splits[i].cullingPlaneCount, unique, ref uniqueCount)) receiverPlanes++;
            }

            float3 right = math.normalizesafe(math.cross(new float3(light.m01, light.m11, light.m21), forward));
            if (!math.all(math.isfinite(right)) || math.lengthsq(right) < .99f) return receiverPlanes > 0;
            float3 up = math.cross(forward, right);
            for (int i = 0; i < splitCount; i++)
            {
                CullingSplit split = splits[i];
                CullingSplit previous = i == 0 ? split : splits[i - 1];
                if (!ValidSphere(split) || !ValidSphere(previous)) continue;
                for (int side = 0; side < 4; side++)
                {
                    float3 diagonal = ((side & 1) == 0 ? right : -right) + ((side & 2) == 0 ? up : -up);
                    Plane plane = SpherePlane(diagonal, forward, split, previous);
                    if (Append(plane, packed + i * MaxPlanes, ref splits[i].cullingPlaneCount, unique, ref uniqueCount)) spherePlanes++;
                }
            }
            return receiverPlanes + spherePlanes > 0;
        }

        private static bool TryReceiverPlane(Plane plane, float3 forward, float guard, out Plane result)
        {
            result = plane;
            float length = math.length((float3)plane.normal);
            if (!math.isfinite(length) || length <= 0f || math.dot((float3)plane.normal, forward) >= -1e-5f * length)
                return false;
            result.distance += guard * length;
            return math.isfinite(result.distance);
        }

        private static bool ValidSphere(CullingSplit split) =>
            math.all(math.isfinite((float3)split.sphereCenter)) && math.isfinite(split.sphereRadius) && split.sphereRadius > 0f;

        private static float Guard(float radius) => math.max(1f, radius * .0625f);

        private static Plane SpherePlane(float3 diagonal, float3 forward, CullingSplit split, CullingSplit previous)
        {
            // A slight tilt keeps the half-space open toward upstream casters despite rounding.
            float3 normal = math.normalize(diagonal - .0001f * forward);
            // HDRP can blend into this split from receivers in the preceding split.
            float current = split.sphereRadius - math.dot(normal, (float3)split.sphereCenter);
            float blend = previous.sphereRadius - math.dot(normal, (float3)previous.sphereCenter);
            return new Plane { normal = normal, distance = math.max(current, blend) + Guard(math.max(split.sphereRadius, previous.sphereRadius)) };
        }

        private static unsafe bool Append(Plane plane, Plane* slice, ref int count, Plane* unique, ref int uniqueCount)
        {
            if (count == MaxPlanes || !math.isfinite(plane.distance)) return false;
            for (int i = 0; i < count; i++)
                if (math.all((float3)slice[i].normal == (float3)plane.normal) && slice[i].distance <= plane.distance)
                    return false;
            if (!Remember(plane, unique, ref uniqueCount)) return false;
            slice[count++] = plane;
            return true;
        }

        private static unsafe bool Remember(Plane plane, Plane* unique, ref int count)
        {
            for (int i = 0; i < count; i++)
                if (math.all((float3)unique[i].normal == (float3)plane.normal) && unique[i].distance == plane.distance)
                    return true;
            if (count == MaxPlanes) return false;
            unique[count++] = plane;
            return true;
        }
    }
}
#endif
