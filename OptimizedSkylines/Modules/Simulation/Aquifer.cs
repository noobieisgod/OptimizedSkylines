#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Prefabs;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    [BurstCompile]
    internal struct Aquifer : IJob
    {
#pragma warning disable CS0649 // Bound from GroundWaterTickJob at the scheduling call.
        public NativeArray<GroundWater> m_GroundWaterMap;
        public WaterPipeParameterData m_Parameters;
#pragma warning restore CS0649

        internal static void Register(Harmony harmony)
        {
            if (typeof(GroundWaterSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            HarmonyGuard.PatchMethod(harmony, typeof(GroundWaterSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(Aquifer), nameof(Inject)));
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(IJobExtensions)
                && m.Name == "Schedule" && m.IsGenericMethod && m.GetGenericArguments()[0].Name == "GroundWaterTickJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            AccessTools.Method(typeof(JobInputs<,>).MakeGenericType(job, typeof(Aquifer)), "Bind").Invoke(null, null);
            call.operand = AccessTools.Method(typeof(Aquifer), nameof(ScheduleWater)).MakeGenericMethod(job);
            return code;
        }

        private static JobHandle ScheduleWater<T>(T job, JobHandle deps) where T : struct, IJob
        {
            if (!Mod.CpuActive || !(Phase10.Aquifer || Phase12.Fields)) return job.Schedule(deps);
            var aquifer = JobInputs<T, Aquifer>.Copy(job, 0, false, Trial.None);
            if (!Phase12.Fields) return aquifer.Schedule(deps);
            if (GroundWaterSystem.kTextureSize != 256 || aquifer.m_GroundWaterMap.Length != 65536 ||
                !(aquifer.m_Parameters.m_GroundwaterReplenish >= 0f) ||
                aquifer.m_Parameters.m_GroundwaterPurification < 0)
                return job.Schedule(deps);
            return new ActiveAquifer { Source = aquifer }.Schedule(deps);
        }

        // Equilibrium must be established anew each tick. A pump can invalidate it between updates.
        internal bool Edge(int i, int j, NativeArray<int2> delta, bool flow)
        {
            var a = m_GroundWaterMap[i];
            var b = m_GroundWaterMap[j];
            if (!flow)
            {
                if ((a.m_Polluted | b.m_Polluted) == 0 || a.m_Amount == 0 || b.m_Amount == 0) return false;
                int target = a.m_Amount * (a.m_Polluted + b.m_Polluted) / (a.m_Amount + b.m_Amount);
                int change = math.clamp((target - a.m_Polluted) / 4,
                    (b.m_Polluted - b.m_Amount) / 4, (a.m_Amount - a.m_Polluted) / 4);
                delta[i] += new int2(0, change);
                delta[j] -= new int2(0, change);
                return true;
            }

            int amount = math.clamp((b.m_Amount - b.m_Max - a.m_Amount + a.m_Max) / 4,
                -a.m_Amount / 4, b.m_Amount / 4);
            if (amount == 0) return false;
            // Only the donor's concentration affects this edge. It includes all earlier transfers.
            var donor = amount > 0 ? b : a;
            int2 prior = delta[amount > 0 ? j : i];
            int available = donor.m_Amount + prior.x;
            float fraction = available == 0 ? 0f : (float)(donor.m_Polluted + prior.y) / available;
            int2 transfer = new int2(amount, (int)(amount * fraction));
            delta[i] += transfer;
            delta[j] -= transfer;
            return true;
        }

        public void Execute()
        {
            int width = GroundWaterSystem.kTextureSize;
            int count = m_GroundWaterMap.Length;
            var delta = new NativeArray<int2>(count, Allocator.Temp);
            int skipped = 0;
            for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < count; i++)
            {
                if (i % width != width - 1 && !Edge(i, i + 1, delta, pass == 1)) skipped++;
                if (i + width < count && !Edge(i, i + width, delta, pass == 1)) skipped++;
            }
            for (int i = 0; i < count; i++) Apply(i, delta[i]);
            delta.Dispose();
            TrialWork.Add(48, skipped);
        }

        internal void Apply(int i, int2 delta)
        {
            var cell = m_GroundWaterMap[i];
            if (cell.m_Max == 0 && cell.m_Amount == 0 && cell.m_Polluted == 0 && delta.Equals(default(int2))) return;
            cell.m_Amount = (short)math.min(cell.m_Max, cell.m_Amount + delta.x +
                (int)math.ceil(m_Parameters.m_GroundwaterReplenish * cell.m_Max));
            cell.m_Polluted = (short)math.clamp(cell.m_Polluted + delta.y -
                m_Parameters.m_GroundwaterPurification, 0, cell.m_Amount);
            m_GroundWaterMap[i] = cell;
        }
    }

    [BurstCompile]
    internal struct ActiveAquifer : IJob
    {
        public Aquifer Source;

        // A clean, full pair contributes zero in both passes even with unequal capacities.
        // Rebuild the frontier from the live map so external pump writes never need hooks.
        internal int Classify(NativeArray<uint> rows)
        {
            uint previous = 0;
            int refined = 0;
            for (int y = 0; y < rows.Length; y++)
            {
                uint dirty = 0;
                for (int b = 0; b < 32; b++)
                {
                    int start = y * 256 + b * 8;
                    int flags = 0;
                    for (int i = start; i < start + 8; i++)
                    {
                        var cell = Source.m_GroundWaterMap[i];
                        flags |= (ushort)cell.m_Polluted | (cell.m_Max - cell.m_Amount);
                    }
                    if (flags != 0) dirty |= 1u << b;
                }
                if (y != 0)
                {
                    rows[y-1] |= dirty;
                    refined += math.countbits(rows[y-1]);
                }
                rows[y] = dirty | (dirty << 1) | (dirty >> 1) | previous;
                previous = dirty;
            }
            return refined + math.countbits(rows[rows.Length-1]);
        }

        internal void Advance(NativeArray<uint> rows, NativeArray<int2> delta)
        {
            // Preserve the original edge order. Concentration depends on prior transfers.
            for (int pass = 0; pass < 3; pass++)
            for (int y = 0; y < rows.Length; y++)
            for (uint mask = rows[y]; mask != 0; mask &= mask - 1)
            {
                int start = y * 256 + math.tzcnt(mask) * 8;
                for (int i = start; i < start + 8; i++)
                {
                    if (pass == 2) Source.Apply(i, delta[i]);
                    else
                    {
                        if ((i & 255) != 255) Source.Edge(i, i + 1, delta, pass == 1);
                        if (i + 256 < delta.Length) Source.Edge(i, i + 256, delta, pass == 1);
                    }
                }
            }
        }

        public void Execute()
        {
            var rows = new NativeArray<uint>(256, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            int refined = Classify(rows);
            if (refined != 0)
            {
                var delta = new NativeArray<int2>(65536, Allocator.Temp);
                Advance(rows, delta);
                delta.Dispose();
            }
            rows.Dispose();
            TrialWork.Add(70, 8192);
            TrialWork.Add(71, refined);
        }
    }
}
#endif
