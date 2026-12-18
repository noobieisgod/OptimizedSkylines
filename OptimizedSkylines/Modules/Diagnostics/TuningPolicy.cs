using System;

namespace OptimizedSkylines.Modules.Diagnostics
{
    internal enum Bottleneck
    {
        WithinBudget,
        Uncertain,
        Gpu,
        MainThread,
        Ui,
        Pathfinding,
        SimulationWorkers
    }

    // SimulationSystem publishes the cost of the preceding update, per tick.
    internal struct TickTiming
    {
        private uint m_LastTick, m_PreviousSteps, m_Weight;
        private double m_Total;

        public void Reset(uint tick)
        {
            this = default;
            m_LastTick = tick;
        }

        public void Observe(uint tick, double tickMs)
        {
            m_Total += tickMs * m_PreviousSteps;
            m_Weight += m_PreviousSteps;
            m_PreviousSteps = unchecked(tick - m_LastTick);
            m_LastTick = tick;
        }

        public double TakeMean()
        {
            double mean = m_Weight == 0 ? 0 : m_Total / m_Weight;
            m_Total = m_Weight = 0;
            return mean;
        }
    }

    internal struct PerformanceSample
    {
        public double FrameMs;
        public double BudgetMs;
        public double MainMs;
        public double RenderMs;
        public double GpuMs;
        public double UiMs;
        public double TickMs;
        public double RequestedTicksPerSecond;
        public double SimulationRatio;
        public int PathfindSlack;
    }

    internal static class TuningPolicy
    {
        public static Bottleneck Classify(in PerformanceSample sample)
        {
            bool slowSimulation = sample.RequestedTicksPerSecond > 0 && sample.SimulationRatio < 0.90;
            if (slowSimulation && sample.PathfindSlack < 48)
            {
                return Bottleneck.Pathfinding;
            }
            if (slowSimulation && sample.TickMs * sample.RequestedTicksPerSecond >= 700)
            {
                return Bottleneck.SimulationWorkers;
            }
            if (sample.FrameMs <= sample.BudgetMs * 1.05)
            {
                return slowSimulation ? Bottleneck.Uncertain : Bottleneck.WithinBudget;
            }
            if (sample.MainMs <= 0 || sample.RenderMs <= 0 || sample.GpuMs <= 0)
            {
                return Bottleneck.Uncertain;
            }
            if (sample.GpuMs > sample.BudgetMs && sample.GpuMs >= Math.Max(sample.MainMs, sample.RenderMs) * 1.08)
            {
                return Bottleneck.Gpu;
            }
            if (sample.MainMs >= sample.BudgetMs * 0.85 &&
                sample.MainMs >= sample.GpuMs * 0.95 && sample.MainMs >= sample.RenderMs * 0.95)
            {
                return sample.UiMs >= Math.Max(2, sample.MainMs * 0.30) ? Bottleneck.Ui : Bottleneck.MainThread;
            }
            return Bottleneck.Uncertain;
        }

        public static bool HasHeadroom(in PerformanceSample sample) =>
            sample.FrameMs <= sample.BudgetMs * 1.02 && sample.SimulationRatio >= 0.95;

        public static int DemandInterval(int configured, int level) =>
            level == 0 ? configured : Math.Max(configured, configured >= 64 || level >= 2 ? 128 : 64);
    }

    internal struct TuningChannel
    {
        private double m_Pressure;
        private double m_Headroom;
        public int Level { get; private set; }

        public void Update(bool pressure, bool headroom, double seconds, int maximum)
        {
            Level = Math.Min(Level, maximum);
            bool continuous = seconds > 0 && seconds <= 1.5;
            m_Pressure = continuous && pressure && Level < maximum ? m_Pressure + seconds : 0;
            m_Headroom = continuous && !pressure && headroom && Level > 0 ? m_Headroom + seconds : 0;
            if (m_Pressure >= 3)
            {
                Level++;
                m_Pressure = 0;
            }
            else if (m_Headroom >= 8)
            {
                Level--;
                m_Headroom = 0;
            }
        }
    }
}
