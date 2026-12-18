using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.IO.AssetDatabase;
using Game;
using Game.Rendering;
using Game.Settings;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static partial class Phase13Cuts
    {
        internal const int ShadowMapLimit = 1024;
        internal const float ShadowDistanceLimit = 1500f;
        internal const float ShadowHeightFloor = 4f;
        internal const float ShadowAreaFloor = 8f;

        internal enum Effect { SunMap, MoonMap, Distance, CasterHeight, CasterArea, ShadowLod, CloudPrimary, CloudLight, Motion, Terrain, Fog, CasterResolution }

        private static World s_World;
        private static CameraUpdateSystem s_Camera;
        private static PhotoModeRenderSystem s_PhotoMode;
        private static bool s_Loaded;
        private static bool s_TerrainEnabled;
        private static bool s_TerrainCutLoaded;
        private static int s_Reported;
        private static Fog s_Filtered;
        private static HDCamera s_CloudCamera;
        private static CookieParameters s_Cookie;
        private static Light s_CloudLight;
        private static Quaternion s_CloudRotation;
        private static Vector4 s_CloudShape;
        private static int s_CookieFrame = -1;

        internal static bool ShadowMaps => s_Loaded && s_World != null && Mod.GraphicsActive && Phase13.ShadowCuts &&
            SharedSettings.instance?.graphics?.GetQualitySetting<ShadowsQualitySettings>()?.enabled == true;

        internal static bool ShadowGeometry => ShadowMaps && s_PhotoMode?.Enabled == false;

        internal static void Register(Harmony harmony)
        {
            if (Phase13.Headers && Phase13.Compatible) RegisterHeaders(harmony);
            if (Phase13.Sky && Phase13.Compatible && HarmonyGuard.PatchMethod(harmony, typeof(HDRenderPipeline),
                "UpdateVolumetricClouds", transpiler: AccessTools.Method(typeof(Phase13Cuts), nameof(InjectCloudWind))))
                Patch(typeof(HDRenderPipeline), "RenderVolumetricClouds", nameof(InjectSkyCull));
            if (Phase13.CloudCookie && Phase13.Compatible)
                HarmonyGuard.PatchMethod(harmony, typeof(HDRenderPipeline), "RenderVolumetricCloudsShadows",
                    prefix: AccessTools.Method(typeof(Phase13Cuts), nameof(ReuseCookie)),
                    postfix: AccessTools.Method(typeof(Phase13Cuts), nameof(SaveCookie)));
            if (Phase13.Depth && Phase13.Compatible)
                HarmonyGuard.PatchMethod(harmony, typeof(HDCamera), "Update",
                    prefix: AccessTools.Method(typeof(Phase13Cuts), nameof(CompareDepth)));
            if (Phase13.Fog)
                HarmonyGuard.PatchMethod(harmony, typeof(HDCamera), "Update",
                    prefix: AccessTools.Method(typeof(Phase13Cuts), nameof(BeforeCamera)),
                    postfix: AccessTools.Method(typeof(Phase13Cuts), nameof(ResolveFog)));
            if (Phase13.ShadowCuts)
                Patch(typeof(BatchDataSystem), "OnUpdate", nameof(InjectShadowLod));
            if (Phase13.OtherCuts)
            {
                Patch(typeof(HDRenderPipeline), "UpdateShaderVariableslClouds", nameof(InjectCloudSteps));
                Patch(typeof(HDRenderPipeline), "PrepareMotionBlurPassData", nameof(InjectMotionSamples));
                Patch(typeof(TerrainMaterialSystem), "LoadTexture", nameof(InjectTerrainLoad));
            }

            void Patch(Type type, string method, string transpiler) => HarmonyGuard.PatchMethod(harmony, type, method,
                transpiler: AccessTools.Method(typeof(Phase13Cuts), transpiler));
        }

        internal static void SetScene(OptimizerLifecycleSystem host, bool loaded)
        {
            s_HiddenCamera = null;
            s_HiddenFrame = -1;
            s_CookieFrame = -1;
            s_CloudCamera = null;
            s_Cookie = default;
            s_CloudLight = null;
            RestoreFog();
            s_World = Phase13.TrackScene && host?.CurrentGameMode == GameMode.Game ? host.World : null;
            s_Loaded = loaded && s_World != null;
            s_Camera = s_Loaded ? s_World.GetExistingSystemManaged<CameraUpdateSystem>() : null;
            s_PhotoMode = s_Loaded ? s_World.GetExistingSystemManaged<PhotoModeRenderSystem>() : null;
            if (loaded) return;
            s_Reported = 0;
            s_TerrainCutLoaded = false;
            s_TerrainEnabled = s_World != null && Mod.GraphicsActive && Phase13.OtherCuts;
        }

        internal static void ReapplyTerrain(bool disposing = false)
        {
            if (disposing || !Mod.GraphicsActive) RestoreFog();
            bool enabled = !disposing && s_World != null && Mod.GraphicsActive && Phase13.OtherCuts;
            if (enabled != s_TerrainEnabled && s_Loaded && s_World?.IsCreated == true)
            {
                s_TerrainEnabled = enabled;
                if (enabled || s_TerrainCutLoaded)
                {
                    s_TerrainCutLoaded = false;
                    s_World.GetExistingSystemManaged<TerrainMaterialSystem>()?.ApplyRenderSettings();
                }
            }
        }

        // The cookie and its world position must travel together. Any other view invalidates the texture.
        private static bool ReuseCookie(HDRenderPipeline __instance, HDCamera hdCamera,
            ref CookieParameters __result, out bool __state)
        {
            __state = false;
            int prior = s_CookieFrame;
            s_CookieFrame = -1;
            if (!Phase13.CloudCookie || !s_Loaded || !Mod.GraphicsActive || s_PhotoMode?.Enabled != false ||
                hdCamera?.camera == null || hdCamera.camera != s_Camera?.activeCamera ||
                hdCamera.camera.cameraType != CameraType.Game || hdCamera.camera.targetTexture != null) return true;
            var light = __instance.GetMainLight();
            var clouds = hdCamera.volumeStack.GetComponent<VolumetricClouds>();
            if (light == null || clouds == null || !clouds.enable.value || !clouds.shadows.value) return true;
            var shape = new Vector4(clouds.shadowDistance.value, clouds.shadowPlaneHeightOffset.value,
                (int)clouds.shadowResolution.value, clouds.shadowOpacity.value);
            var rotation = light.transform.rotation;
            var position = hdCamera.mainViewConstants.worldSpaceCameraPos;
            position.y = shape.y;
            TrialWork.Add(124, 1);
            if (ReferenceEquals(hdCamera, s_CloudCamera) && s_CloudLight == light && s_CloudShape.Equals(shape) &&
                s_Cookie.texture is RenderTexture texture && texture != null && texture.IsCreated() &&
                CookieSafe(prior, Time.frameCount, (position - s_Cookie.position).sqrMagnitude,
                    Mathf.Min(s_Cookie.size.x, s_Cookie.size.y), Quaternion.Angle(rotation, s_CloudRotation)))
            {
                __result = s_Cookie;
                TrialWork.Add(125, 1);
                return false;
            }
            s_CloudCamera = hdCamera;
            s_CloudLight = light;
            s_CloudRotation = rotation;
            s_CloudShape = shape;
            __state = true;
            return true;
        }

        private static bool CookieSafe(int previous, int frame, float movementSquared, float width, float degrees) =>
            previous >= 0 && frame - previous == 1 && width >= 100f && movementSquared <= width * width * .000004f &&
            degrees <= .08f;

        private static void SaveCookie(bool __state, CookieParameters __result)
        {
            if (!__state || __result.texture == null) return;
            s_Cookie = __result;
            s_CookieFrame = Time.frameCount;
        }

        private static void RestoreFog()
        {
            if (s_Filtered != null && !s_Filtered.denoisingMode.overrideState &&
                s_Filtered.denoisingMode.value == FogDenoisingMode.Reprojection)
                s_Filtered.denoisingMode.value = FogDenoisingMode.Gaussian;
            s_Filtered = null;
        }

        // Benchmark only. The argument is a per-camera value, never the asset's saved settings.
        private static void CompareDepth(HDCamera __instance, ref FrameSettings currentFrameSettings)
        {
            if (!s_Loaded || !Mod.GraphicsActive || !Phase13.Depth || s_PhotoMode?.Enabled != false ||
                __instance.camera == null || __instance.camera != s_Camera?.activeCamera ||
                __instance.camera.cameraType != CameraType.Game || currentFrameSettings.litShaderMode != LitShaderMode.Deferred) return;
            const FrameSettingsField bit = FrameSettingsField.DepthPrepassWithDeferredRendering;
            currentFrameSettings.SetEnabled(bit, !currentFrameSettings.IsEnabled(bit));
            TrialWork.Add(140, 1);
        }

        private static void BeforeCamera(HDCamera __instance)
        {
            if (s_Filtered != null && __instance.volumeStack?.GetComponent<Fog>() == s_Filtered) RestoreFog();
        }

        private static bool UseHistory(FogDenoisingMode configured, FogDenoisingMode resolved, bool overridden, bool supported) =>
            configured == FogDenoisingMode.Reprojection && resolved == FogDenoisingMode.Gaussian && !overridden && supported;

        // Apply the omitted PC preset value to this camera's resolved stack only.
        private static void ResolveFog(HDCamera __instance)
        {
            if (!s_Loaded || !Mod.GraphicsActive || !Phase13.Fog || s_PhotoMode?.Enabled != false ||
                __instance.camera == null || __instance.camera != s_Camera?.activeCamera ||
                __instance.camera.cameraType != CameraType.Game || s_Filtered != null) return;
            var settings = SharedSettings.instance?.graphics?.GetQualitySetting<VolumetricsQualitySettings>();
            var fog = __instance.volumeStack?.GetComponent<Fog>();
            if (settings?.enabled != true || fog == null || !fog.enabled.value || !fog.enableVolumetricFog.value ||
                !__instance.frameSettings.IsEnabled(FrameSettingsField.Volumetrics) ||
                !UseHistory(settings.denoisingMode, fog.denoisingMode.value, fog.denoisingMode.overrideState,
                    __instance.frameSettings.IsEnabled(FrameSettingsField.ReprojectionForVolumetrics))) return;
            s_Filtered = fog;
            fog.denoisingMode.value = FogDenoisingMode.Reprojection;
            Record(Effect.Fog, (int)FogDenoisingMode.Gaussian, (int)fog.denoisingMode.value);
        }

        private static IEnumerable<CodeInstruction> InjectShadowLod(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var store = Store(code, "BatchLodJob", "m_ShadowBias");
            if (!code[code.IndexOf(store) - 1].Calls(AccessTools.PropertyGetter(typeof(RenderingSystem), "shadowBias")))
                throw new InvalidOperationException("Unexpected batch shadow LOD source.");
            code.Insert(code.IndexOf(store), CapCall(nameof(ShadowLod)).MoveLabelsFrom(store).MoveBlocksFrom(store));
            return code;
        }

        private static IEnumerable<CodeInstruction> InjectCloudSteps(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var primary = Store(code, "ShaderVariablesClouds", "_NumPrimarySteps");
            var light = Store(code, "ShaderVariablesClouds", "_NumLightSteps");
            CapCameraValue(code, primary, 2, nameof(CloudPrimary));
            CapCameraValue(code, light, 2, nameof(CloudLight));
            return code;
        }

        private static IEnumerable<CodeInstruction> InjectMotionSamples(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var getter = AccessTools.PropertyGetter(typeof(MotionBlur), nameof(MotionBlur.sampleCount));
            int index = code.IndexOf(code.Single(op => op.Calls(getter)));
            CapCameraValue(code, code[index + 1], 4, nameof(MotionSamples));
            return code;
        }

        private static CodeInstruction Store(List<CodeInstruction> code, string type, string member) =>
            code.Single(op => op.opcode == OpCodes.Stfld && op.operand is FieldInfo field &&
                field.Name == member && field.DeclaringType.Name == type);

        private static CodeInstruction CapCall(string name) =>
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Phase13Cuts), name));

        private static void CapCameraValue(List<CodeInstruction> code, CodeInstruction before, byte cameraArg, string name)
        {
            var loadCamera = new CodeInstruction(OpCodes.Ldarg_S, cameraArg);
            code.InsertRange(code.IndexOf(before), new[] { loadCamera.MoveLabelsFrom(before).MoveBlocksFrom(before), CapCall(name) });
        }

        private static IEnumerable<CodeInstruction> InjectTerrainLoad(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var load = AccessTools.Method(typeof(TextureAsset), nameof(TextureAsset.Load), new[] { typeof(int) });
            var call = code.Single(op => op.Calls(load));
            call.opcode = OpCodes.Call;
            call.operand = AccessTools.Method(typeof(Phase13Cuts), nameof(LoadTerrainTexture));
            return code;
        }

        private static int ShadowLod(int bias)
        {
            if (!ShadowGeometry) return bias;
            int effective = Phase13.PresetControls ? bias : Math.Min(bias, -12);
            Record(Effect.ShadowLod, bias, effective);
            return effective;
        }

        private static int CloudPrimary(int steps, HDCamera camera) => CapCameraSteps(Effect.CloudPrimary, steps, 32, camera);
        private static int CloudLight(int steps, HDCamera camera) => CapCameraSteps(Effect.CloudLight, steps, 3, camera);
        private static int MotionSamples(int samples, HDCamera camera) => CapCameraSteps(Effect.Motion, samples, 6, camera);

        private static int CapCameraSteps(Effect effect, int value, int limit, HDCamera camera)
        {
            if (!s_Loaded || !Phase13.OtherCuts || !Mod.GraphicsActive || s_PhotoMode?.Enabled != false ||
                camera?.camera == null || camera.camera != s_Camera?.activeCamera) return value;
            int effective = Math.Min(value, limit);
            Record(effect, value, effective);
            return effective;
        }

        private static int TerrainBias(int bias) => bias >= 0 && bias < 3 ? bias + 1 : bias;

        private static Texture LoadTerrainTexture(TextureAsset asset, int bias)
        {
            if (!s_TerrainEnabled || !Phase13.OtherCuts || !Mod.GraphicsActive) return asset.Load(bias);
            bool cached = asset.isObjectLoaded || asset.isDataLoaded;
            int effective = cached ? bias : TerrainBias(bias);
            Texture texture = asset.Load(effective);
            bool applied = effective != bias && texture != null;
            s_TerrainCutLoaded |= applied;
            if (texture != null && First(Effect.Terrain, applied))
                Mod.Log.Info($"[Phase13Cuts] effect=Terrain before={bias} effective={effective} cached={cached} width={texture.width} height={texture.height}");
            return texture;
        }

        internal static void Record(Effect effect, float before, float effective)
        {
            if (First(effect, before != effective))
                Mod.Log.Info(FormattableString.Invariant($"[Phase13Cuts] effect={effect} before={before} effective={effective}"));
        }

        private static bool First(Effect effect, bool changed)
        {
            int mask = 1 << ((int)effect * 2 + (changed ? 1 : 0));
            if ((s_Reported & mask) != 0) return false;
            s_Reported |= mask;
            return true;
        }
    }
}
