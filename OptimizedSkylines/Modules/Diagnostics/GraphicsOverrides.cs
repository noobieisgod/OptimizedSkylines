using System;
using System.Reflection;
using System.Threading;
using Game.Settings;
using OptimizedSkylines.Modules.Graphics;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace OptimizedSkylines.Modules.Diagnostics
{
    internal static partial class RuntimeOptions
    {
        // A later graphics Apply can replace our override. Only restore values we still own.
        private static Func<bool> s_RestoreQuality;
        private static Func<bool> s_RestorePhase10Quality;
        private static Func<bool> s_RestorePhase13Shadows;

        private static object Component<T>(string name) =>
            typeof(T).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);

        private static VolumeParameter<T> Parameter<T>(object component, string name) =>
            component?.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(component) as VolumeParameter<T>;

        private static void Change<T>(VolumeParameter<T> parameter, Func<T, T> adjust) =>
            OverrideParameter(ref s_RestoreQuality, parameter, adjust);

        private static void OverrideParameter<T>(ref Func<bool> restore, VolumeParameter<T> parameter, Func<T, T> adjust)
        {
            if (parameter == null) return;
            T previous = parameter.value;
            bool overridden = parameter.overrideState;
            T next = adjust(previous);
            if (Equals(previous, next)) return;
            restore += () =>
            {
                bool retained = parameter.overrideState && Equals(parameter.value, next);
                if (retained)
                {
                    parameter.value = previous;
                    parameter.overrideState = overridden;
                }
                return retained;
            };
            parameter.Override(next);
        }

        internal static void ApplyVisualOptions(bool sun, bool fog, bool phase10 = false, bool phase13Shadows = false)
        {
            RestorePackageQuality();
            EndQuality();
            try
            {
                if (sun) ApplyQuality(Trial.SunShadowMap);
                if (fog) ApplyQuality(Trial.FogBudget);
                if (phase10)
                {
                    if (Enabled(Trial.SunShadowMap))
                        OverrideSun(ref s_RestorePhase10Quality);
                    if (Enabled(Trial.MotionSamples))
                        OverrideParameter(ref s_RestorePhase10Quality,
                            Parameter<int>(Component<MotionBlurQualitySettings>("m_MotionBlurComponent"), "m_SampleCount"),
                            samples => Math.Min(samples, 8));
                }
                if (phase13Shadows)
                {
                    CapDirectionalMap("m_SunLightData", Phase13Cuts.Effect.SunMap);
                    CapDirectionalMap("m_MoonLightData", Phase13Cuts.Effect.MoonMap);
                }
            }
            catch (Exception ex)
            {
                RestorePackageQuality();
                EndQuality();
                Mod.Log.Warn($"[Graphics] Skipping unsupported runtime overrides. {ex.Message}");
            }
        }

        private static void RestorePackageQuality()
        {
            var shadows = s_RestorePhase13Shadows;
            s_RestorePhase13Shadows = null;
            if (shadows != null) RestoreOverrides(shadows.GetInvocationList());
            var restore = s_RestorePhase10Quality;
            s_RestorePhase10Quality = null;
            if (restore != null) RestoreOverrides(restore.GetInvocationList());
        }

        private static void CapDirectionalMap(string field, Phase13Cuts.Effect effect)
        {
            if (!(Component<ShadowsQualitySettings>(field) is HDAdditionalLightData light) || light == null ||
                !light.shadowResolution.useOverride) return;
            int before = light.shadowResolution.@override;
            int after = Math.Min(before, Phase13Cuts.ShadowMapLimit);
            if (before != after)
            {
                s_RestorePhase13Shadows += () =>
                {
                    bool retained = light != null && light.shadowResolution.useOverride &&
                        light.shadowResolution.@override == after;
                    if (retained) light.SetShadowResolution(before);
                    return retained;
                };
                light.SetShadowResolution(after);
            }
            Phase13Cuts.Record(effect, before, light.shadowResolution.@override);
        }

        private static void OverrideSun(ref Func<bool> restore)
        {
            if (Component<ShadowsQualitySettings>("m_SunLightData") is HDAdditionalLightData sun &&
                sun != null && sun.shadowResolution.useOverride && sun.shadowResolution.@override == 4096)
            {
                restore += () =>
                {
                    if (sun == null) return false;
                    bool retained = sun.shadowResolution.useOverride && sun.shadowResolution.@override == 2048;
                    if (retained) sun.SetShadowResolution(4096);
                    return retained;
                };
                sun.SetShadowResolution(2048);
            }
        }

        // One frozen Port West city, two matching controls around three reversible pairs.
        private static bool Enabled(Trial trial)
        {
            var graphics = SharedSettings.instance?.graphics;
            if (graphics == null) return false;
            switch (trial)
            {
                case Trial.FogBudget: return graphics.GetQualitySetting<VolumetricsQualitySettings>()?.enabled == true;
                case Trial.CloudShadowMap:
                case Trial.DistantCloudShadow:
                    var cloud = graphics.GetQualitySetting<CloudsQualitySettings>();
                    return cloud != null && (trial == Trial.CloudShadowMap
                        ? cloud.volumetricCloudsEnabled && cloud.volumetricCloudsShadows
                        : cloud.distanceCloudsEnabled && cloud.distanceCloudsShadows);
                case Trial.SunShadowMap: return graphics.GetQualitySetting<ShadowsQualitySettings>()?.enabled == true;
                case Trial.AmbientSteps:
                case Trial.AmbientRadius: return graphics.GetQualitySetting<SSAOQualitySettings>()?.enabled == true;
                case Trial.ReflectionSteps:
                case Trial.TransparentReflections: return graphics.GetQualitySetting<SSRQualitySettings>()?.enabled == true;
                case Trial.FocusSamples: return graphics.GetQualitySetting<DepthOfFieldQualitySettings>()?.enabled == true;
                case Trial.MotionSamples: return graphics.GetQualitySetting<MotionBlurQualitySettings>()?.enabled == true;
                default: return false;
            }
        }

        private static void ApplyQuality(Trial trial)
        {
            if (!Enabled(trial)) return;
            switch (trial)
            {
                case Trial.FogBudget:
                    Change(Parameter<float>(Component<VolumetricsQualitySettings>("m_FogComponent"),
                        "m_VolumetricFogBudget"), budget => budget * 0.9f);
                    break;
                case Trial.DistantCloudShadow:
                    if (Component<CloudsQualitySettings>("m_CloudLayer") is CloudLayer layer && layer != null)
                        Change(layer.layerA.castShadows, _ => false);
                    break;
                case Trial.CloudShadowMap:
                    if (Component<CloudsQualitySettings>("m_VolumetricClouds") is VolumetricClouds clouds && clouds != null)
                        Change(clouds.shadowResolution, size => (int)size > 128
                            ? (VolumetricClouds.CloudShadowResolution)((int)size / 2) : size);
                    break;
                case Trial.SunShadowMap:
                    OverrideSun(ref s_RestoreQuality);
                    break;
                case Trial.AmbientSteps:
                    Change(Parameter<int>(Component<SSAOQualitySettings>("m_AOComponent"), "m_StepCount"),
                        steps => steps == 16 ? 12 : steps);
                    break;
                case Trial.AmbientRadius:
                    Change(Parameter<int>(Component<SSAOQualitySettings>("m_AOComponent"), "m_MaximumRadiusInPixels"),
                        radius => radius == 80 ? 64 : radius);
                    break;
                case Trial.ReflectionSteps:
                    Change(Parameter<int>(Component<SSRQualitySettings>("m_SSRComponent"), "m_RayMaxIterations"),
                        steps => steps == 64 ? 48 : steps);
                    break;
                case Trial.TransparentReflections:
                    Change(Parameter<bool>(Component<SSRQualitySettings>("m_SSRComponent"), "enabledTransparent"),
                        _ => false);
                    break;
                case Trial.FocusSamples:
                    Change(Parameter<int>(Component<DepthOfFieldQualitySettings>("m_DOFComponent"), "m_FarSampleCount"),
                        samples => samples == 14 ? 12 : samples);
                    break;
                case Trial.MotionSamples:
                    Change(Parameter<int>(Component<MotionBlurQualitySettings>("m_MotionBlurComponent"), "m_SampleCount"),
                        samples => samples == 12 ? 10 : samples);
                    break;
            }
        }

        internal static void EndQuality()
        {
            var restore = s_RestoreQuality;
            s_RestoreQuality = null;
            if (restore == null) return;
            RestoreOverrides(restore.GetInvocationList());
        }

        private static bool RestoreOverrides(Delegate[] actions)
        {
            bool retained = true;
            foreach (Func<bool> undo in actions)
            {
                try { retained &= undo(); }
                catch (Exception ex)
                {
                    retained = false;
                    Mod.Log.Error(ex, "Graphics restoration failed.");
                }
            }
            return retained;
        }
    }
}
