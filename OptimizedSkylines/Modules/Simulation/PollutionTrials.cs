#if CSII_TOOLCHAIN
using Colossal.Mathematics;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

#pragma warning disable CS0649 // JobInputs binds fields from the game's job at the scheduling site.
namespace OptimizedSkylines.Modules.Simulation
{
    [BurstCompile]
    internal struct WaterCells : IJobParallelFor
    {
        public NativeArray<GroundWater> m_GroundWaterMap;
        [ReadOnly] public NativeArray<GroundPollution> m_PollutionMap;
        public Trial Experiment;

        public void Execute(int i)
        {
            GroundWater cell = m_GroundWaterMap[i];
            if (Experiment == Trial.GroundWaterSkip && cell.m_Polluted == cell.m_Amount) return;
            var pollution = GroundPollutionSystem.GetPollution(GroundWaterSystem.GetCellCenter(i), m_PollutionMap);
            if (pollution.m_Pollution <= 0) return;
            cell.m_Polluted = (short)math.min(cell.m_Amount, cell.m_Polluted + pollution.m_Pollution / 200);
            m_GroundWaterMap[i] = cell;
        }
    }

    [BurstCompile]
    internal struct WaterScan : IJob
    {
        public WaterCells Cells;
        public void Execute()
        {
            for (int i = 0; i < Cells.m_GroundWaterMap.Length; i++) Cells.Execute(i);
        }
    }

    internal struct AirCells
    {
        public NativeArray<AirPollution> m_PollutionMap;
        [ReadOnly] public NativeArray<Wind> m_WindMap;
        public PollutionParameterData m_PollutionParameters;
        public RandomSeed m_Random;
        public uint m_Frame;

        internal JobHandle ScheduleMove(JobHandle deps, bool parallel)
        {
            if (!parallel) return new Serial { Cells = this }.Schedule(deps);
            var scratch = new NativeArray<AirPollution>(m_PollutionMap.Length, Allocator.TempJob,
                NativeArrayOptions.UninitializedMemory);
            var move = new Advection
            {
                Input = m_PollutionMap, Winds = m_WindMap,
                Speed = m_PollutionParameters.m_WindAdvectionSpeed, Output = scratch
            }.Schedule(scratch.Length, 256, deps);
            var finish = new Diffusion { Cells = this, Input = scratch }.Schedule(move);
            return scratch.Dispose(finish);
        }

        private static AirPollution Sample(int i, NativeArray<AirPollution> input, NativeArray<Wind> winds, float speed)
        {
            float3 center = AirPollutionSystem.GetCellCenter(i);
            float2 wind = WindSystem.GetWind(center, winds).m_Wind;
            float3 source = center - speed * new float3(wind.x, 0, wind.y);
            return new AirPollution { m_Pollution = AirPollutionSystem.GetPollution(source, input).m_Pollution };
        }

        // The random stream advances once per cell in row order, including zero cells.
        private void Spread(NativeArray<AirPollution> input)
        {
            int width = AirPollutionSystem.kTextureSize;
            float fade = (float)m_PollutionParameters.m_AirFade / AirPollutionSystem.kUpdatesPerDay;
            var random = m_Random.GetRandom((int)m_Frame);
            for (int y = 0; y < width; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                int original = input[i].m_Pollution;
                int value = original;
                if (x > 0) value += input[i - 1].m_Pollution >> 3;
                if (x + 1 < width) value += input[i + 1].m_Pollution >> 3;
                if (y > 0) value += input[i - width].m_Pollution >> 3;
                if (y + 1 < width) value += input[i + width].m_Pollution >> 3;
                value -= (original >> 1) + MathUtils.RoundToIntRandom(ref random, fade);
                m_PollutionMap[i] = new AirPollution { m_Pollution = (short)math.clamp(value, 0, short.MaxValue) };
            }
        }

        [BurstCompile]
        internal struct Serial : IJob
        {
            public AirCells Cells;
            public void Execute()
            {
                var buffer = new NativeArray<AirPollution>(Cells.m_PollutionMap.Length, Allocator.Temp,
                    NativeArrayOptions.UninitializedMemory);
                for (int i = 0; i < buffer.Length; i++)
                    buffer[i] = Sample(i, Cells.m_PollutionMap, Cells.m_WindMap, Cells.m_PollutionParameters.m_WindAdvectionSpeed);
                Cells.Spread(buffer);
                buffer.Dispose();
            }
        }

        [BurstCompile]
        internal struct Advection : IJobParallelFor
        {
            [ReadOnly] public NativeArray<AirPollution> Input;
            [ReadOnly] public NativeArray<Wind> Winds;
            public float Speed;
            [WriteOnly] public NativeArray<AirPollution> Output;
            public void Execute(int index) => Output[index] = Sample(index, Input, Winds, Speed);
        }

        [BurstCompile]
        internal struct Diffusion : IJob
        {
            public AirCells Cells;
            [ReadOnly] public NativeArray<AirPollution> Input;
            public void Execute() => Cells.Spread(Input);
        }
    }
}
#endif
