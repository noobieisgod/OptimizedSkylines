using System;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Diagnostics;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines
{
    internal static class Phase13
    {
        private static bool s_Recommended;
        internal static string Suspended { get; private set; }
        internal static string Status => s_Recommended ? "Recommended" : "Recommended (restart required)";
        // A city can load under a different preset before the player switches back.
        internal static bool TrackScene => s_Recommended || ShadowCuts || OtherCuts;
        internal static bool Compatible => typeof(Game.GameSystemBase).Module.ModuleVersionId == new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d") &&
            typeof(UnityEngine.Rendering.HighDefinition.HDRenderPipeline).Module.ModuleVersionId == new Guid("53610c5a-8f66-4353-9eff-5bb43216fe97");

        internal static bool Start(OptimizedSkylinesSettings settings, ConflictDetector conflicts)
        {
            Stop();
            if (!settings.Phase13Recommended) return true;
            if (!Compatible)
            {
                Suspended = "Inactive (unsupported game build)";
                Mod.Log.Warn("Recommended optimizations suspended on an unverified game or render pipeline build.");
                return false;
            }
            if (conflicts.HasBroadOptimizer || conflicts.HasMapExtOrEconomyEx || conflicts.HasLiteBooster || conflicts.HasTrafficSimulationAdjuster ||
                conflicts.HasCitizenEntityCleaner || conflicts.HasLumina)
            {
                Suspended = "Inactive (overlapping mods)";
                Mod.Log.Warn("Recommended suspended this session to avoid overlapping optimizations.");
                return false;
            }
            s_Recommended = !Array.Exists(Environment.GetCommandLineArgs(), a => a == "--benchmark");
            Mod.Log.Info($"Recommended package registered={s_Recommended} enabled={settings.Enabled}");
            return true;
        }

        internal static void Stop()
        {
            s_Recommended = false;
            Suspended = null;
        }
        internal static bool Density => RuntimeOptions.Current == Trial.P16Density;
        private static Trial Current => Density || s_Recommended && Mod.Settings?.Phase13Recommended == true ?
            Trial.P13Candidate : RuntimeOptions.Current;
        internal static bool Active => Current >= Trial.P13Base && Current <= Trial.P13Candidate;
        internal static bool PresetControls => Current is >= Trial.P13Orbit and <= Trial.P13Candidate;
        private static bool RenderScreen => Current >= Trial.P13Survey && Current <= Trial.P13Render;
        internal static bool Survey => Current is Trial.P13Survey or Trial.P13TierSurvey;
        internal static bool ShadowCuts => RenderScreen || Current is Trial.P13Shadow or Trial.P13Cuts ||
            Current is >= Trial.P13Sky and <= Trial.P13Candidate;
        internal static bool OtherCuts => RenderScreen || Current is Trial.P13Other or Trial.P13Cuts or Trial.P13Sky or Trial.P13Limits or Trial.P13Glide or Trial.P13Pipeline;
        internal static bool Glide => Current is Trial.P13Glide or Trial.P13Orbit;
        internal static bool Orbit => Current == Trial.P13Orbit;
        internal static bool NativeSearch => Current == Trial.P13Native;
        internal static bool Labor => Active && !PresetControls && Current is not (Trial.P13Native or Trial.P13Lite);
        internal static bool Trade => Current == Trial.P13Retail || Labor && Current != Trial.P13Labor;
        internal static bool JobClock => Current is Trial.P13Clock or Trial.P13Window || Referral;
        internal static bool Wide => Current == Trial.P13Window;
        internal static bool ReserveSeats => Current is >= Trial.P13Seats32 and <= Trial.P13Candidate;
        internal static bool RoutingBudget => Current == Trial.P13Budget32 || Current is >= Trial.P13Budget48 and <= Trial.P13Candidate;
        internal static bool Headers => Current is Trial.P13Headers or Trial.P13Candidate;
        internal static bool AfterHires => Current == Trial.P13Settle;
        internal static bool Depth => Current == Trial.P13Depth;
        internal static bool Referral => ReserveSeats || Current == Trial.P13Referral;
        internal static bool Sky => Current == Trial.P13Sky || PresetControls;
        internal static bool LiveWaves => Current == Trial.P13Sky;
        internal static bool ModelTiers => Density || Current is Trial.P13Models or Trial.P13Render or Trial.P13TierSurvey;
        internal static bool Fog => Current is Trial.P13Fog or Trial.P13Render;
        internal static bool OutlineCulling => Current is Trial.P13Cull or Trial.P13Render or Trial.P13Pipeline;
        internal static bool PaceVacancies => Current == Trial.P13Jobs;
        internal static bool PixelScale => Current == Trial.P13Pixels;
        internal static bool CloudCookie => Current is Trial.P13Clouds or Trial.P13Render;
        internal static bool Probe => Current is Trial.P13Probe or Trial.P13Street or Trial.P13Motion or Trial.P13Limits;
        internal static int ProbeFrame { get; set; } = -1;
        internal static string ProbeStep { get; set; } = "";
    }
}
