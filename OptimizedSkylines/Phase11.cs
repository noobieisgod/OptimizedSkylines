using OptimizedSkylines.Modules.Diagnostics;

namespace OptimizedSkylines
{
    internal static class Phase11
    {
        internal static bool Blend => RuntimeOptions.Current == Trial.P11Blend || Deadlines || Phase12.Active;
        internal static bool Deadlines => RuntimeOptions.Current == Trial.P11Peak;
        internal static bool Coverage => RuntimeOptions.Current == Trial.P11Peak;
    }
}
