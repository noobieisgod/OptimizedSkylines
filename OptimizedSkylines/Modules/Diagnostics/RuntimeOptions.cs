namespace OptimizedSkylines
{
    // Release builds omit work accounting, including evaluation of its arguments.
    internal static class TrialWork
    {
        [System.Diagnostics.Conditional("BENCHMARK_COUNTERS")]
        public static void Add(int slot, int count) { }
        [System.Diagnostics.Conditional("BENCHMARK_COUNTERS")]
        public static void Mark(int bit = 1) { }
    }
}

namespace OptimizedSkylines.Modules.Diagnostics
{
    [System.Flags]
    internal enum RenderWork
    {
        Cull = 1, Interpolate = 2, Effect = 4, Batch = 8, Upload = 16, Lod = 32, Zoom = 64, Animation = 128,
        RenderWorkers = Cull | Interpolate | Effect,
        UploadWorkers = Batch | Upload | Lod
    }

    // Shared patch code runs with no experimental overrides in the public build.
    internal static partial class RuntimeOptions
    {
        internal static Trial Current => Trial.None;
        internal static bool Detailed => false;
        internal static bool HoldNightLights => false;
        internal static bool TrialApplied { set { } }
        internal static bool ScheduleChanged { set { } }
        internal static int ScheduleMask { get => 0; set { } }
        internal static void JobIssued(int delay) { }
        internal static void JobDelivered(uint deadline) { }
        internal static void RecordCostClamp() { }
        internal static void RecordPhase10Graphics() { }
        internal static void RecordRender(RenderWork work) { }
        internal static void RecordSpread(int width) { }
        internal static void RecordShadowReduction(float metres) { }
        internal static void AnimationRan() { }
        internal static void CullRan() { }
    }
}
