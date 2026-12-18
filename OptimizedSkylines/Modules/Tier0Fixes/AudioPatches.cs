using System;
using Colossal.Serialization.Entities;
using Game;
using Game.Audio;
using Game.Settings;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Settings;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering;
using RadioController = Game.Audio.Radio.Radio;

namespace OptimizedSkylines.Modules.Tier0Fixes
{
    /// <summary>
    /// Fixes vanilla 1.7.0f1 audio CPU/GPU overhead:
    /// 1. Enforces WeatherAudioSystem's intended 16-frame interval (Modification2 ignores GetUpdateInterval).
    /// 2. Throttles AudioGroupingSystem.OnUpdate (every 6 frames) and SFXCullingSystem.OnUpdate (every 3 frames).
    /// 3. Skips WeatherAudioSystem, AudioGroupingSystem, SFXCullingSystem, and AudioManager.SyncAudioSources
    ///    when master volume is effectively 0 (&lt;= 0.0001f), while AudioManager.OnUpdate continues draining
    ///    m_SourceUpdateQueue and completing m_SourceUpdateWriter so no events or jobs are ever leaked.
    /// 4. Guards Radio.Spectrum.Update and Radio.Spectrum.SpectrumBlit when radio UI is closed or radio is off/muted.
    /// </summary>
    internal static class AudioPatches
    {
        private const int kWeatherAudioInterval = 16;
        private const int kAudioGroupingInterval = 6;
        private const int kSfxCullingInterval = 3;
        private const float kMutedVolumeThreshold = 0.0001f;

        private static uint s_WeatherFrameCounter;
        private static uint s_GroupingFrameCounter;
        private static uint s_SfxCullingFrameCounter;
        private static bool s_WasMasterMuted;

        private static World s_CachedWorld;
        private static GamePanelUISystem s_GamePanelUISystem;

        public static void Register(Harmony harmony)
        {
            HarmonyGuard.PatchMethod(
                harmony,
                typeof(WeatherAudioSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(WeatherAudioSystem_OnUpdate_Prefix)),
                tag: "WeatherAudioSystem.OnUpdate");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(AudioGroupingSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(AudioGroupingSystem_OnUpdate_Prefix)),
                tag: "AudioGroupingSystem.OnUpdate");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(SFXCullingSystem),
                "OnUpdate",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(SFXCullingSystem_OnUpdate_Prefix)),
                tag: "SFXCullingSystem.OnUpdate");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(AudioManager),
                "SyncAudioSources",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(AudioManager_SyncAudioSources_Prefix)),
                tag: "AudioManager.SyncAudioSources");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(RadioController.Spectrum),
                "Update",
                new[] { typeof(AudioSource) },
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(RadioSpectrum_Update_Prefix)),
                tag: "Radio.Spectrum.Update");

            HarmonyGuard.PatchMethod(
                harmony,
                typeof(RadioController.Spectrum),
                "SpectrumBlit",
                new[] { typeof(ScriptableRenderContext), typeof(Camera[]) },
                prefix: AccessTools.Method(typeof(AudioPatches), nameof(RadioSpectrum_SpectrumBlit_Prefix)),
                tag: "Radio.Spectrum.SpectrumBlit");
        }

        public static void OnGamePreload(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            ResetState();
            CacheGamePanelSystem(host?.World);
        }

        public static void OnGameLoaded(OptimizerLifecycleSystem host, Purpose purpose, GameMode mode)
        {
            ResetState();
            CacheGamePanelSystem(host?.World);
        }

        public static void OnSettingsApplied(OptimizedSkylinesSettings settings)
        {
            // Reset counters so toggling FixAudioOverhead takes effect cleanly on the next frame.
            s_WeatherFrameCounter = 0u;
            s_GroupingFrameCounter = 0u;
            s_SfxCullingFrameCounter = 0u;
        }

        public static void ResetState()
        {
            s_WeatherFrameCounter = 0u;
            s_GroupingFrameCounter = 0u;
            s_SfxCullingFrameCounter = 0u;
            s_WasMasterMuted = false;
            s_CachedWorld = null;
            s_GamePanelUISystem = null;
        }

        private static void CacheGamePanelSystem(World world)
        {
            if (world == null || !world.IsCreated)
            {
                world = World.DefaultGameObjectInjectionWorld;
            }

            if (world == null || !world.IsCreated)
            {
                return;
            }

            if (s_CachedWorld != world || s_GamePanelUISystem == null)
            {
                s_CachedWorld = world;
                s_GamePanelUISystem = world.GetExistingSystemManaged<GamePanelUISystem>();
            }
        }

        private static bool IsMasterAudioMuted()
        {
            Game.Settings.AudioSettings audioSettings = SharedSettings.instance?.audio;
            return audioSettings != null && audioSettings.masterVolume <= kMutedVolumeThreshold;
        }

        private static bool ShouldRunRadioSpectrum()
        {
            if (IsMasterAudioMuted())
            {
                return false;
            }

            AudioManager manager = AudioManager.instance;
            RadioController radio = manager?.radio;
            if (radio == null || !radio.isActive || !radio.isEnabled || radio.paused || radio.muted)
            {
                return false;
            }

            if (s_GamePanelUISystem == null)
            {
                CacheGamePanelSystem(World.DefaultGameObjectInjectionWorld);
            }

            // Equalizer RenderTexture is only visible when the RadioPanel is open.
            if (s_GamePanelUISystem != null && !(s_GamePanelUISystem.activePanel is RadioPanel))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// WeatherAudioSystem overrides GetUpdateInterval() => 16, but runs in Modification2 which ignores
        /// GetUpdateInterval. Enforce the intended 16-frame cadence (running on frame 0 so Initialize() executes).
        /// </summary>
        private static bool WeatherAudioSystem_OnUpdate_Prefix()
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            if (IsMasterAudioMuted())
            {
                return false;
            }

            uint frame = s_WeatherFrameCounter++;
            return (frame % kWeatherAudioInterval) == 0u;
        }

        /// <summary>
        /// Throttles ambient AudioGroupingSystem (TempJob on-fire tree copy + ambience/terrain lookups) to every 6 frames,
        /// and skips completely while master audio is muted.
        /// </summary>
        private static bool AudioGroupingSystem_OnUpdate_Prefix()
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            if (IsMasterAudioMuted())
            {
                return false;
            }

            uint frame = s_GroupingFrameCounter++;
            return (frame % kAudioGroupingInterval) == 0u;
        }

        /// <summary>
        /// Throttles SFXCullingSystem (TempJob NativeParallelQueue + full enabled-effect scan) to every 3 frames,
        /// and skips while master audio is muted. AudioManager.OnUpdate still runs in Cleanup phase to complete
        /// m_SourceUpdateWriter and drain m_SourceUpdateQueue from all other producers cleanly.
        /// </summary>
        private static bool SFXCullingSystem_OnUpdate_Prefix()
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            bool muted = IsMasterAudioMuted();
            if (muted)
            {
                s_WasMasterMuted = true;
                return false;
            }

            if (s_WasMasterMuted)
            {
                // Immediate rescan on the first unmuted frame so world SFX resumes instantaneously.
                s_WasMasterMuted = false;
                s_SfxCullingFrameCounter = 0u;
                s_WeatherFrameCounter = 0u;
                s_GroupingFrameCounter = 0u;
            }

            uint frame = s_SfxCullingFrameCounter++;
            return (frame % kSfxCullingInterval) == 0u;
        }

        /// <summary>
        /// Skips AudioManager.SyncAudioSources (which blocks on m_EffectControlSystem.GetEnabledData + iterates
        /// all active AudioSources for Transform/Doppler/Volume updates) when master volume is effectively 0.
        /// Note: AudioManager.OnUpdate still completes m_SourceUpdateWriter and drains m_SourceUpdateQueue before calling this.
        /// </summary>
        private static bool AudioManager_SyncAudioSources_Prefix()
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            return !IsMasterAudioMuted();
        }

        /// <summary>
        /// Skips CPU FFT (AudioSource.GetSpectrumData) and synchronous CreateLevels Burst job when radio UI is closed,
        /// radio is off/paused/muted, master volume is 0, or the source isn't playing.
        /// </summary>
        private static bool RadioSpectrum_Update_Prefix(AudioSource source)
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            if (source == null || !source.isPlaying)
            {
                return false;
            }

            return ShouldRunRadioSpectrum();
        }

        /// <summary>
        /// Skips GPU CommandBuffer Blit + RenderTexture.IncrementUpdateCount for the radio equalizer
        /// whenever the radio UI panel is closed or radio/audio is muted/off.
        /// </summary>
        private static bool RadioSpectrum_SpectrumBlit_Prefix()
        {
            if (!Mod.CpuActive || !Mod.Settings.FixAudioOverhead)
            {
                return true;
            }

            return ShouldRunRadioSpectrum();
        }
    }
}
