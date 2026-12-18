#if CSII_TOOLCHAIN
using System;
using System.Collections;
using System.Reflection;
using Game;
using Game.Rendering;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering.RenderGraphModule;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static partial class DirectionalAtlas
    {
        private const int MaxCascades = 4;
        private const float MaxLightStepSquared = 3.0461742e-8f; // 0.02 degrees in quaternion chord length squared.
        private static readonly Guid HdrpModule = new Guid("53610c5a-8f66-4353-9eff-5bb43216fe97");
        private static readonly object[] s_Requests = new object[MaxCascades];
        private static readonly Rect[] s_Viewports = new Rect[MaxCascades];
        private static readonly Vector2[] s_Biases = new Vector2[MaxCascades];

        private static AccessTools.FieldRef<object, object> s_CascadeAtlas;
        private static AccessTools.FieldRef<object, IList> s_AtlasRequests, s_PassRequests;
        private static AccessTools.FieldRef<object, TextureHandle> s_Output, s_PassOutput;
        private static AccessTools.FieldRef<object, LightingDebugSettings> s_Debug;
        private static AccessTools.FieldRef<object, Rect> s_Viewport;
        private static AccessTools.FieldRef<object, int> s_MapType, s_Blur, s_LightIndex;
        private static AccessTools.FieldRef<object, float> s_NormalBias, s_SlopeBias;
        private static AccessTools.FieldRef<object, bool> s_Shared, s_Mixed, s_UseCached, s_TerrainPrepass;
        private static FieldInfo s_TerrainCount, s_CascadeData;
        private static MethodInfo s_Prepare;
        private static int s_DirectionalMapType;
        private static bool s_Ready;

        private static object s_Manager, s_Atlas, s_LastCascades;
        private static IList s_RequestList;
        private static RenderGraph s_Graph;
        private static HDCamera s_Camera;
        private static World s_World;
        private static Light s_Sun;
        private static Texture s_Heightmap;
        private static TextureHandle s_Texture;
        private static Matrix4x4 s_View, s_Projection;
        private static Vector4 s_Splits, s_Borders;
        private static Quaternion s_LightRotation;
        private static float s_NearOffset;
        private static int s_Count, s_CameraMask, s_SunMask, s_ProposedFrame = -1, s_RenderedFrame = -1;
        private static bool s_Seed, s_Reuse, s_Stencil;

        private sealed class TerrainPassData
        {
            public HDRenderPipeline pipeline;
        }

        internal static void Register(Harmony harmony)
        {
            s_Ready = false;
            Assembly assembly = typeof(HDRenderPipeline).Assembly;
            if (assembly.ManifestModule.ModuleVersionId != HdrpModule ||
                typeof(TerrainSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            try
            {
                const string ns = "UnityEngine.Rendering.HighDefinition.";
                Type manager = assembly.GetType(ns + "HDShadowManager", true);
                Type atlas = assembly.GetType(ns + "HDShadowAtlas", true);
                Type request = assembly.GetType(ns + "HDShadowRequest", true);
                Type pass = AccessTools.Inner(atlas, "RenderShadowMapsPassData");
                Type callback = AccessTools.Inner(atlas, "<>c__DisplayClass49_0");
                s_CascadeAtlas = AccessTools.FieldRefAccess<object>(manager, "m_CascadeAtlas");
                s_AtlasRequests = AccessTools.FieldRefAccess<IList>(atlas, "m_ShadowRequests");
                s_PassRequests = AccessTools.FieldRefAccess<IList>(pass, "shadowRequests");
                s_Output = AccessTools.FieldRefAccess<TextureHandle>(atlas, "m_Output");
                s_PassOutput = AccessTools.FieldRefAccess<TextureHandle>(pass, "atlasTexture");
                s_Debug = AccessTools.FieldRefAccess<LightingDebugSettings>(atlas, "m_LightingDebugSettings");
                s_Viewport = AccessTools.FieldRefAccess<Rect>(request, "dynamicAtlasViewport");
                s_MapType = AccessTools.FieldRefAccess<int>(request, "shadowMapType");
                s_Blur = AccessTools.FieldRefAccess<int>(atlas, "m_BlurAlgorithm");
                s_LightIndex = AccessTools.FieldRefAccess<int>(request, "lightIndex");
                s_NormalBias = AccessTools.FieldRefAccess<float>(request, "normalBias");
                s_SlopeBias = AccessTools.FieldRefAccess<float>(request, "slopeBias");
                s_Shared = AccessTools.FieldRefAccess<bool>(atlas, "m_UseSharedTexture");
                s_Mixed = AccessTools.FieldRefAccess<bool>(request, "isMixedCached");
                s_UseCached = AccessTools.FieldRefAccess<bool>(request, "shouldUseCachedShadowData");
                s_TerrainPrepass = AccessTools.FieldRefAccess<bool>(typeof(HDRenderPipeline), "m_TerrainPrepassNeeded");
                s_TerrainCount = AccessTools.Field(typeof(TerrainSurface), "instanceCount");
                s_CascadeData = AccessTools.Field(manager, "m_DirectionalShadowData");
                s_DirectionalMapType = Convert.ToInt32(Enum.Parse(AccessTools.Field(request, "shadowMapType").FieldType, "CascadedDirectional"));
                s_Prepare = AccessTools.Method(manager, "PrepareGPUShadowDatas", new[] { typeof(CullingResults), typeof(HDCamera) });
                if (Phase13.Glide) BindGlide(manager, request);
                Type own = typeof(DirectionalAtlas);
                Type global = assembly.GetType(ns + "ShaderVariablesGlobal", true);
                s_Ready = s_Prepare != null && s_TerrainCount != null && s_CascadeData != null &&
                    HarmonyGuard.PatchMethod(harmony, typeof(TerrainSystem), "CullForCascades",
                        new[] { typeof(float4), typeof(bool), typeof(bool), typeof(bool), typeof(bool) },
                        postfix: AccessTools.Method(own, nameof(TerrainChanged))) &&
                    HarmonyGuard.PatchMethod(harmony, callback, "<RenderShadowMaps>b__0",
                    new[] { pass, typeof(RenderGraphContext) }, postfix: AccessTools.Method(own, nameof(Rendered))) &&
                    HarmonyGuard.PatchMethod(harmony, atlas, "RenderShadows", new[] { typeof(RenderGraph), typeof(CullingResults),
                        global.MakeByRefType(), typeof(HDCamera), typeof(string), typeof(HDRenderPipeline) },
                        prefix: AccessTools.Method(own, nameof(Render))) &&
                    HarmonyGuard.PatchMethod(harmony, manager, s_Prepare.Name, new[] { typeof(CullingResults), typeof(HDCamera) },
                        prefix: AccessTools.Method(own, nameof(Prepare)), postfix: AccessTools.Method(own, nameof(FinishPrepare)));
            }
            catch (Exception exception)
            {
                Mod.Log.Warn($"Directional atlas trial disabled: {exception.GetBaseException().Message}");
            }
        }

        // The road/area stencil can change independently of the height map.
        private static void TerrainChanged(bool roadsChanged, bool clipAreasChanged)
        {
            if (roadsChanged || clipAreasChanged) s_RenderedFrame = -1;
        }

        internal static void Reset()
        {
            s_ProposedFrame = s_RenderedFrame = -1;
            s_Seed = s_Reuse = false;
            s_Manager = s_Atlas = s_LastCascades = null;
            s_RequestList = null;
            s_Graph = null;
            s_Camera = null;
            s_World = null;
            s_Sun = null;
            s_Heightmap = null;
            s_Gliding = false;
            Array.Clear(s_Requests, 0, MaxCascades);
        }

        private static void Prepare(object __instance, CullingResults cullResults, HDCamera camera, out object __state)
        {
            __state = null;
            if (!s_Ready || !Phase12.Atlas || !Mod.GraphicsActive) return;
            object atlas = s_CascadeAtlas(__instance);
            if (atlas == null) return;
            IList requests = s_AtlasRequests(atlas);
            if (requests.Count == 0) return;
            TrialWork.Add(101, 1);
            int previousFrame = s_RenderedFrame;
            s_RenderedFrame = -1;
            s_Seed = s_Reuse = false;

            World world = World.DefaultGameObjectInjectionWorld;
            Camera view = camera.camera;
            if (Phase12.Receivers || LightingSystem.UseInterleavedCascades || !s_Shared(atlas) || s_Blur(atlas) != 0 ||
                s_Debug(atlas) == null || s_Debug(atlas).clearShadowAtlas || view == null || view.cameraType != CameraType.Game ||
                view.stereoEnabled || view.targetTexture != null || world == null || !world.IsCreated ||
                GameManager.instance == null || GameManager.instance.gameMode != GameMode.Game ||
                world.GetExistingSystemManaged<CameraUpdateSystem>()?.activeCamera != view ||
                !(world.GetExistingSystemManaged<ToolSystem>()?.activeTool is DefaultToolSystem)) return;

            TerrainSystem terrain = world.GetExistingSystemManaged<TerrainSystem>();
            if (terrain == null || terrain.NewMap || terrain.heightMapRenderRequired) return;
            HDShadowSettings settings = camera.volumeStack.GetComponent<HDShadowSettings>();
            int count = requests.Count;
            if (settings == null || count < 2 || count > MaxCascades || count != settings.cascadeShadowSplitCount.value) return;
            int lightIndex = s_LightIndex(requests[0]);
            var lights = cullResults.visibleLights;
            if ((uint)lightIndex >= (uint)lights.Length) return;
            Light sun = lights[lightIndex].light;
            PlanetarySystem planetary = world.GetExistingSystemManaged<PlanetarySystem>();
            if (sun == null || planetary == null || sun != planetary.SunLight.light ||
                planetary.SunLight.additionalData.shadowUpdateMode != ShadowUpdateMode.EveryFrame || sun.transform.forward.y >= -.25f) return;

            int frame = Time.frameCount;
            Matrix4x4 viewMatrix = view.worldToCameraMatrix;
            Matrix4x4 projection = view.nonJitteredProjectionMatrix;
            float[] split = settings.cascadeShadowSplits;
            float[] border = settings.cascadeShadowBorders;
            var splits = new Vector4(split[0], split[1], split[2], settings.maxShadowDistance.value);
            var borders = new Vector4(border[0], border[1], border[2], border[3]);
            Quaternion rotation = sun.transform.rotation;
            s_Gliding = false;
            bool reuse = ConsecutiveFrame(previousFrame, frame) && s_LastCascades != null &&
                ReferenceEquals(s_Atlas, atlas) && ReferenceEquals(s_Camera, camera) &&
                ReferenceEquals(s_World, world) && s_Sun == sun && s_Count == count && s_Heightmap == terrain.heightmap &&
                s_Stencil == terrain.TerrainShadowUseStencilClip && s_Texture.Equals(s_Output(atlas)) &&
                (s_Borders.Equals(borders) || Phase13.Orbit && NearBorders(s_Borders, borders)) &&
                s_NearOffset == QualitySettings.shadowNearPlaneOffset &&
                s_CameraMask == view.cullingMask && s_SunMask == sun.cullingMask && SmallLightStep(s_LightRotation, rotation);
            for (int i = 0; i < count; i++)
            {
                object request = requests[i];
                if (s_MapType(request) != s_DirectionalMapType || s_Mixed(request) || s_UseCached(request) ||
                    s_LightIndex(request) != lightIndex) return;
                reuse &= ReferenceEquals(s_Requests[i], request) && s_Viewports[i].Equals(s_Viewport(request)) &&
                    s_Biases[i].Equals(Bias(request));
            }
            TrialWork.Add(102, 1);
            if (reuse && !(s_View.Equals(viewMatrix) && s_Projection.Equals(projection) && s_Splits.Equals(splits) && s_Borders.Equals(borders)))
            {
                reuse = Phase13.Glide && CanGlide(__instance, requests, camera, projection, splits);
                s_Gliding = reuse;
            }
            s_ProposedFrame = frame;
            s_Manager = __instance;
            s_Atlas = atlas;
            s_RequestList = requests;
            s_Camera = camera;
            s_Reuse = reuse;
            s_Seed = !reuse;
            if (reuse)
            {
                // Keep the last cascade selection and projections paired with the held depth.
                __state = s_CascadeData.GetValue(__instance);
                if (s_Gliding) MoveOrigin(__instance, requests, camera.mainViewConstants.worldSpaceCameraPos);
                else s_CascadeData.SetValue(__instance, s_LastCascades);
                foreach (object request in requests) s_UseCached(request) = true;
                return;
            }

            s_World = world;
            s_Sun = sun;
            s_Heightmap = terrain.heightmap;
            s_Stencil = terrain.TerrainShadowUseStencilClip;
            s_Count = count;
            s_View = viewMatrix;
            if (Phase13.Glide) SaveGlide(requests, camera);
            s_Projection = projection;
            s_Splits = splits;
            s_Borders = borders;
            s_LightRotation = rotation;
            s_NearOffset = QualitySettings.shadowNearPlaneOffset;
            s_CameraMask = view.cullingMask;
            s_SunMask = sun.cullingMask;
            for (int i = 0; i < count; i++)
            {
                s_Requests[i] = requests[i];
                s_Viewports[i] = s_Viewport(requests[i]);
                s_Biases[i] = Bias(requests[i]);
            }
        }

        private static void FinishPrepare(object __instance, object __state)
        {
            if (__state == null) return;
            s_CascadeData.SetValue(__instance, __state);
            foreach (object request in s_AtlasRequests(s_CascadeAtlas(__instance)))
            {
                s_UseCached(request) = false;
                if (s_Gliding) s_SetDelta(request, Vector3.zero);
            }
        }

        private static bool SmallLightStep(Quaternion previous, Quaternion current)
        {
            float sign = Quaternion.Dot(previous, current) < 0f ? -1f : 1f;
            var delta = new Vector4(previous.x - sign * current.x, previous.y - sign * current.y,
                previous.z - sign * current.z, previous.w - sign * current.w);
            return delta.sqrMagnitude <= MaxLightStepSquared;
        }

        private static bool ConsecutiveFrame(int rendered, int current) => rendered >= 0 && current > rendered && current - rendered == 1;

        private static Vector2 Bias(object request) => new Vector2(s_NormalBias(request), math.asfloat(math.asuint(s_SlopeBias(request)) & 0xffff0000u));

        private static bool Render(object __instance, RenderGraph renderGraph, CullingResults cullResults,
            HDCamera camera, HDRenderPipeline pipeline, ref TextureHandle __result)
        {
            if (!s_Ready || !ReferenceEquals(__instance, s_Atlas) || !ReferenceEquals(camera, s_Camera) ||
                s_ProposedFrame != Time.frameCount) return true;
            if (s_Seed) s_Graph = renderGraph;
            if (!s_Reuse) return true;
            s_Reuse = false;
            if (!ReferenceEquals(renderGraph, s_Graph) || !Mod.GraphicsActive || !s_Shared(__instance) ||
                s_Debug(__instance).clearShadowAtlas || !s_Texture.IsValid() || !s_Texture.Equals(s_Output(__instance)))
            {
                s_Prepare.Invoke(s_Manager, new object[] { cullResults, camera });
                s_Graph = renderGraph;
                return true;
            }

            // Keep the terrain prepass signal at the original execution point without issuing a draw.
            if (pipeline != null && (int)s_TerrainCount.GetValue(null) != 0 &&
                camera.volumeStack.GetComponent<TerrainRendering>()?.enable.value == true)
            {
                using RenderGraphBuilder builder = renderGraph.AddRenderPass<TerrainPassData>("Retain terrain prepass", out var data);
                data.pipeline = pipeline;
                builder.ReadTexture(s_Texture);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc<TerrainPassData>((parameters, _) => s_TerrainPrepass(parameters.pipeline) = true);
            }
            __result = s_Texture;
            TrialWork.Add(103, 1);
            TrialWork.Add(104, s_Count);
            if (s_Gliding) TrialWork.Add(131, 1);
            return false;
        }

        private static void Rendered(object __0, HDCamera ___camera)
        {
            if (!s_Ready || !s_Seed || s_ProposedFrame != Time.frameCount || !ReferenceEquals(___camera, s_Camera) ||
                !ReferenceEquals(s_PassRequests(__0), s_RequestList)) return;
            s_Seed = false;
            s_Texture = s_PassOutput(__0);
            if (!s_Texture.IsValid() || !s_Texture.Equals(s_Output(s_Atlas))) return;
            s_LastCascades = s_CascadeData.GetValue(s_Manager);
            s_RenderedFrame = s_ProposedFrame;
        }
    }
}
#endif
