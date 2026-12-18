using System;
using Game;
using Game.Pathfind;
using Game.Simulation;

namespace OptimizedSkylines.Modules.Simulation
{
    internal static class CityTrials
    {
        internal static bool Eligible(Type caller, int delay, int spread)
        {
            if (caller == typeof(LeisureSystem)) return delay == 64 && (spread == 0 || spread == 8);
            if (delay != 80) return false;
            if (caller == typeof(FindJobSystem)) return spread == 16 || spread == 32;
            return spread == 16 && (caller == typeof(ResourceBuyerSystem) ||
                                    caller == typeof(HouseholdFindPropertySystem));
        }

        // SimulationSystem slows below 48 ticks of slack. Do not add headroom
        // to an already extreme backlog, or collide with the no-deadline sentinel.
        internal static int Extra(uint tick, uint deadline, int pending)
        {
            if (pending < 128 || pending >= 2048 || deadline == uint.MaxValue ||
                deadline <= tick || tick >= uint.MaxValue - 112) return 0;
            uint slack = deadline - tick - 1;
            return slack >= 48 ? 0 : slack >= 24 ? 16 : 32;
        }

        internal static void Adjust(object system, ref int maxDelayFrames, int spreadFrames)
        {
            if (!Phase11.Deadlines || !Mod.CpuActive || !(system is GameSystemBase caller) ||
                !Eligible(caller.GetType(), maxDelayFrames, spreadFrames)) return;

            var simulation = caller.World.GetExistingSystemManaged<SimulationSystem>();
            var results = caller.World.GetExistingSystemManaged<PathfindResultSystem>();
            if (simulation == null || results == null) return;

            TrialWork.Add(55, 1);
            int extra = Extra(simulation.frameIndex, results.pendingSimulationFrame, results.pendingRequestCount);
            if (extra == 0) return;
            maxDelayFrames += extra;
            TrialWork.Add(54, 1);
        }
    }
}
