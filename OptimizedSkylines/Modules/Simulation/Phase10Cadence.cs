using System;
using Game;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;

namespace OptimizedSkylines.Modules.Simulation
{
    // Skip work inside the original schedule. Changing UpdateSystem's entries also
    // moves unrelated auto-assigned offsets, including household and worker updates.
    internal static class Phase10Cadence
    {
        internal static void Register(Harmony harmony)
        {
            if (!Phase10.Cadence || typeof(FloodCheckSystem).Module.ModuleVersionId !=
                new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;

#if CSII_TOOLCHAIN
            Phase10Environment.Register(harmony);
#endif
            void Gate<T>(string prefix) where T : GameSystemBase =>
                HarmonyGuard.PatchMethod(harmony, typeof(T), "OnUpdate", Type.EmptyTypes,
                    prefix: AccessTools.Method(typeof(Phase10Cadence), prefix));

            Gate<FloodCheckSystem>(nameof(Flood));
            Gate<AttractionSystem>(nameof(Attraction));
            Gate<MailBoxSystem>(nameof(Mail));
            Gate<DestroyAbandonedSystem>(nameof(Abandoned));
            Gate<TouristFindTargetSystem>(nameof(Tourists));
            if (Mod.Conflicts?.HasMapExtOrEconomyEx == true) return;
            Gate<TelecomCoverageSystem>(nameof(Telecom));
            Gate<CountCityStoredResourceSystem>(nameof(Resources));
            Gate<CountResidentialPropertySystem>(nameof(Vacancies));
            Gate<CommercialDemandSystem>(nameof(Demand));
            Gate<IndustrialDemandSystem>(nameof(Demand));
            Gate<ResidentialDemandSystem>(nameof(Demand));
            Gate<CommercialFindPropertySystem>(nameof(Commercial));
            Gate<IndustrialFindPropertySystem>(nameof(Industrial));
        }

        // Each bucket remains eligible once per multiplier complete sweeps. Stagger
        // the retained work so a 2x throttle doesn't starve every odd bucket.
        internal static bool Due(uint frame, uint interval, uint multiplier, uint buckets, uint phase)
        {
            uint slot = frame / interval;
            return (slot / buckets) % multiplier == (slot % buckets + phase) % multiplier;
        }

        private static bool Run(GameSystemBase system, uint interval, uint multiplier, uint buckets = 1, uint phase = 0)
        {
            if (!Mod.CpuActive || !Phase10.Cadence) return true;
            SimulationSystem sim = system.World.GetExistingSystemManaged<SimulationSystem>();
            if (sim == null) return true;
            bool due = Due(sim.frameIndex, interval, multiplier, buckets, phase);
            TrialWork.Add(due ? 21 : 20, 1);
            if (!due) TrialWork.Mark();
            return due;
        }

        // Active water-level events retain all checks. The normal target query
        // mixes waterfront and inland buildings and excludes already flooded ones.
        private static bool Flood(FloodCheckSystem __instance, EntityQuery ___m_WaterLevelChangeQuery) =>
            !___m_WaterLevelChangeQuery.IsEmptyIgnoreFilter || Run(__instance, 16, 2, 16);

        private static bool Attraction(AttractionSystem __instance) => Run(__instance, 16, 10, 16);
        private static bool Mail(MailBoxSystem __instance) => Run(__instance, 512, 4, phase: 2);
        private static bool Abandoned(DestroyAbandonedSystem __instance) => Run(__instance, 4096, 2);
        private static bool Tourists(TouristFindTargetSystem __instance) => Run(__instance, 16, 4, phase: 3);
        private static bool Telecom(TelecomCoverageSystem __instance) => Run(__instance, 4096, 4, phase: 1);
        private static bool Resources(CountCityStoredResourceSystem __instance) => Run(__instance, 2048, 4);
        private static bool Vacancies(CountResidentialPropertySystem __instance) => Run(__instance, 16, 2);
        private static bool Demand(GameSystemBase __instance) => Run(__instance, 16, 4);
        private static bool Commercial(CommercialFindPropertySystem __instance) => Run(__instance, 16, 4, phase: 1);
        private static bool Industrial(IndustrialFindPropertySystem __instance) => Run(__instance, 16, 4, phase: 2);
    }
}
