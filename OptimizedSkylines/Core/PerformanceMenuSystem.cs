using Colossal.UI.Binding;
using Game;
using Game.UI;
using OptimizedSkylines.Settings;

namespace OptimizedSkylines.Core
{
    public sealed partial class PerformanceMenuSystem : UISystemBase
    {
        private const string Group = "OptimizedSkylines";
        public override GameMode gameMode => GameMode.Game;

        protected override void OnCreate()
        {
            base.OnCreate();
            AddUpdateBinding(new GetterValueBinding<int>(Group, "controls", () => State(Mod.Settings)));
            AddBinding(new TriggerBinding<bool>(Group, "setCpu", value => SetGroup(true, value)));
            AddBinding(new TriggerBinding<bool>(Group, "setGpu", value => SetGroup(false, value)));
        }

        // One binding keeps the master switch and both saved choices in sync.
        internal static int State(OptimizedSkylinesSettings settings) => settings == null || Phase13.Suspended != null ?
            -1 : (settings.Enabled ? 1 : 0) | (settings.CpuOptimizations ? 2 : 0) | (settings.GpuOptimizations ? 4 : 0);

        private static void SetGroup(bool cpu, bool value)
        {
            var settings = Mod.Settings;
            if (!Mod.IsActive || (cpu ? settings.CpuOptimizations : settings.GpuOptimizations) == value) return;
            if (cpu) settings.CpuOptimizations = value;
            else settings.GpuOptimizations = value;
            settings.ApplyAndSave();
        }
    }
}
