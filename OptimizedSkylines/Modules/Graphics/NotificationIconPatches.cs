using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Notifications;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Modules.Tier0Fixes;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class NotificationIconPatches
    {
        private static AccessTools.FieldRef<NotificationIconBufferSystem, IconClusterSystem> s_Clusters;
        private static AccessTools.FieldRef<IconClusterSystem, JobHandle> s_ClusterWriter;
        private static AccessTools.FieldRef<NotificationIconBufferSystem, EntityQuery> s_Unclustered;
        private static AccessTools.FieldRef<NotificationIconBufferSystem, NativeList<NotificationIconBufferSystem.InstanceData>> s_Instances;
        private static NotificationIconBufferSystem s_Buffer;
        private static Camera s_Camera;
        private static Matrix4x4 s_View;
        private static Matrix4x4 s_Projection;
        private static JobHandle s_LastWriter;
        private static int s_OrderVersion;
        private static int s_LastBuild;
        private static int s_ReusedFrame = -1;
        private static readonly Plane[] s_Planes = new Plane[6];

        public static void Register(Harmony harmony)
        {
            s_Clusters = Tier0FixesModule.CreateFieldRef<NotificationIconBufferSystem, IconClusterSystem>("m_IconClusterSystem");
            s_ClusterWriter = Tier0FixesModule.CreateFieldRef<IconClusterSystem, JobHandle>("m_ClusterWriteDeps");
            s_Unclustered = Tier0FixesModule.CreateFieldRef<NotificationIconBufferSystem, EntityQuery>("m_IconQuery");
            s_Instances = Tier0FixesModule.CreateFieldRef<NotificationIconBufferSystem, NativeList<NotificationIconBufferSystem.InstanceData>>("m_InstanceData");

            MethodInfo transpiler = null;
#if CSII_TOOLCHAIN
            transpiler = s_Instances == null ? null : AccessTools.Method(typeof(NotificationIconPatches), nameof(ReplaceSort));
#endif
            HarmonyGuard.PatchMethod(harmony, typeof(NotificationIconBufferSystem), "OnUpdate",
                prefix: AccessTools.Method(typeof(NotificationIconPatches), nameof(BeforeBuild)),
                postfix: AccessTools.Method(typeof(NotificationIconPatches), nameof(AfterBuild)),
                transpiler: transpiler);
            HarmonyGuard.PatchMethod(harmony, typeof(NotificationIconRenderSystem), "OnUpdate",
                prefix: AccessTools.Method(typeof(NotificationIconPatches), nameof(BeforeUpload)));
        }

        public static void Reset()
        {
            s_Buffer = null;
            s_Camera = null;
            s_ReusedFrame = -1;
        }

        private static bool BeforeBuild(NotificationIconBufferSystem __instance, out bool __state)
        {
            __state = false;
            s_ReusedFrame = -1;
            if (!Mod.GraphicsActive)
            {
                Reset();
                return true;
            }
            if (__instance.World.GetExistingSystemManaged<RenderingSystem>().hideOverlay)
            {
                Reset();
                return false;
            }

            Camera camera = Camera.main;
            ToolSystem tools = __instance.World.GetExistingSystemManaged<ToolSystem>();
            if (camera == null || Camera.allCamerasCount != 1 || tools.activeInfoview != null || !(tools.activeTool is DefaultToolSystem) ||
                __instance.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed != 0f ||
                s_Clusters == null || s_ClusterWriter == null || s_Unclustered == null || s_Instances == null ||
                !s_Unclustered(__instance).IsEmptyIgnoreFilter)
            {
                Reset();
                return true;
            }

            int frame = Time.frameCount;
            Matrix4x4 view = camera.worldToCameraMatrix;
            Matrix4x4 projection = camera.projectionMatrix;
            int orderVersion = __instance.EntityManager.EntityOrderVersion;
            if (s_Buffer == __instance && s_Camera == camera && s_View.Equals(view) && s_Projection.Equals(projection) &&
                s_OrderVersion == orderVersion && s_LastWriter.Equals(s_ClusterWriter(s_Clusters(__instance))) &&
                frame - s_LastBuild < 8)
            {
                // shortcut: refresh every eight frames for paused cluster inputs owned by other rendering systems, use their change versions for longer caching.
                s_ReusedFrame = frame;
                return false;
            }

            s_Buffer = __instance;
            s_Camera = camera;
            s_View = view;
            s_Projection = projection;
            s_OrderVersion = orderVersion;
            s_LastBuild = frame;
            __state = true;
            return true;
        }

        private static void AfterBuild(NotificationIconBufferSystem __instance, bool __state, bool __runOriginal)
        {
            if (__state && __runOriginal && s_Instances(__instance).IsCreated)
            {
                s_LastWriter = s_ClusterWriter(s_Clusters(__instance));
            }
            else if (__state)
            {
                Reset();
            }
        }

        private static bool BeforeUpload(NotificationIconRenderSystem __instance)
        {
            return !Mod.GraphicsActive || s_ReusedFrame != Time.frameCount || s_Buffer?.World != __instance.World;
        }

        private static IEnumerable<CodeInstruction> ReplaceSort(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            CodeInstruction call = code.Single(instruction => instruction.operand is MethodInfo method &&
                method.DeclaringType == typeof(IJobExtensions) && method.IsGenericMethod &&
                method.GetGenericArguments()[0].Name == "NotificationIconSortJob");
            Type sortJob = ((MethodInfo)call.operand).GetGenericArguments()[0];
            var loadSystem = new CodeInstruction(OpCodes.Ldarg_0);
            call.MoveLabelsTo(loadSystem);
            call.MoveBlocksTo(loadSystem);
            code.Insert(code.IndexOf(call), loadSystem);
            call.operand = AccessTools.Method(typeof(NotificationIconPatches), nameof(ScheduleCullAndSort)).MakeGenericMethod(sortJob);
            return code;
        }

        private static JobHandle ScheduleCullAndSort<T>(T vanilla, JobHandle dependsOn, NotificationIconBufferSystem system)
            where T : struct, IJob
        {
            Camera camera = Camera.main;
            if (!Mod.GraphicsActive || camera == null || camera.orthographic || Camera.allCamerasCount != 1 ||
                !system.World.GetExistingSystemManaged<ToolSystem>().actionMode.IsGame())
            {
                return vanilla.Schedule(dependsOn);
            }

            GeometryUtility.CalculateFrustumPlanes(camera, s_Planes);
            var job = new CullAndSort { Instances = s_Instances(system), CameraPosition = camera.transform.position };
            job.LazyRadius = RuntimeOptions.Current == Trial.IconRadius;
            if (job.LazyRadius) RuntimeOptions.TrialApplied = true;
            foreach (Plane plane in s_Planes)
            {
                job.Planes.Add(new float4(plane.normal, plane.distance));
            }
            return job.Schedule(dependsOn);
        }

        [BurstCompile]
        private struct CullAndSort : IJob
        {
            public NativeList<NotificationIconBufferSystem.InstanceData> Instances;
            public float3 CameraPosition;
            public FixedList128Bytes<float4> Planes;
            public bool LazyRadius;

            private float Margin(NotificationIconBufferSystem.InstanceData icon) =>
                1f + 4f * IconClusterSystem.IconCluster.CalculateRadius(math.abs(icon.m_Params.x),
                    math.distance(icon.m_Position, CameraPosition));

            public void Execute()
            {
                int kept = 0;
                for (int i = 0; i < Instances.Length; i++)
                {
                    var icon = Instances[i];
                    float margin = LazyRadius ? 0f : Margin(icon);
                    bool visible = true;
                    foreach (float4 plane in Planes)
                    {
                        float d = math.dot(plane.xyz, icon.m_Position) + plane.w;
                        if (margin == 0f && d < 0f) margin = Margin(icon);
                        if (d < -margin)
                        {
                            visible = false;
                            break;
                        }
                    }
                    if (visible)
                    {
                        if (!LazyRadius || kept != i) Instances[kept] = icon;
                        kept++;
                    }
                }
                Instances.ResizeUninitialized(kept);
                if (kept >= 2)
                {
                    Instances.Sort();
                }
            }
        }
    }
}
