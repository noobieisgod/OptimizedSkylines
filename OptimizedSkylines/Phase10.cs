using OptimizedSkylines.Modules.Diagnostics;

namespace OptimizedSkylines
{
    internal static class Phase10
    {
        private static Trial Current => RuntimeOptions.Current;
        internal static bool Graphics => Current == Trial.P10Dawn || Current == Trial.P10Graphics || Phase11.Blend || Current == Trial.P10Core || Current == Trial.P10Streets || GPU;
        internal static bool Population => Current == Trial.P10Population || GPU;
        internal static bool Lights => Current == Trial.P10Lights || GPU;
        internal static bool Cadence => Current == Trial.P10Cadence || CPU;
        internal static bool Economy => Current == Trial.P10Economy || Current == Trial.P10Complete;
        internal static bool Search => (Phase11.Blend && !Phase13.NativeSearch) || Economy || Current == Trial.P10Search || CPU;
        internal static bool Spread => Phase11.Blend || Current == Trial.P10Core || CPU;
        internal static bool Agents => Current == Trial.P10Agents || CPU;
        internal static bool Terrain => Current == Trial.P10Terrain || GPU;
        internal static bool Roads => Current == Trial.P10Roads || Current == Trial.P10Streets || GPU;
        internal static bool Flow => Current == Trial.P10Flow || GPU;
        internal static bool LocalRoutes => Current == Trial.P10LocalRoutes || CPU;
        internal static bool School => Current == Trial.P10School || CPU;
        internal static bool Audio => Current == Trial.P10Audio || CPU;
        internal static bool Dawn => Current == Trial.P10Dawn || GPU;
        internal static bool Impostors => Current == Trial.P10Impostors || GPU;
        internal static bool RenderCache => Current == Trial.P10RenderCache || GPU;
        internal static bool Aquifer => Current == Trial.P10Aquifer || CPU;
        internal static bool Compact => Current == Trial.P10Compact || GPU;
        private static bool CPU => Current == Trial.P10CPU || Current == Trial.P10Complete;
        private static bool GPU => Current == Trial.P10GPU || Current == Trial.P10Complete;
    }
}
