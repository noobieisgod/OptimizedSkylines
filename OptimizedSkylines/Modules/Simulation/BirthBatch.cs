#if CSII_TOOLCHAIN
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Simulation
{
    // Sample a sparse set of candidates, then thin using the individual household rate.
    [BurstCompile]
    internal struct BirthBatch : IJobChunk
    {
        internal static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = EventTrials.ScheduleSite(code, "CheckBirthJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            var inputs = typeof(JobInputs<,>).MakeGenericType(job, typeof(BirthBatch));
            AccessTools.Method(inputs, "Bind").Invoke(null, null);
            call.operand = AccessTools.Method(typeof(BirthBatch), nameof(Schedule)).MakeGenericMethod(job);
            return code;
        }

        private static JobHandle Schedule<T>(T job, EntityQuery query, JobHandle dependency) where T : struct, IJobChunk
        {
            if (!Mod.CpuActive || !Phase12.Events) return job.ScheduleParallel(query, dependency);
            var batch = JobInputs<T, BirthBatch>.Copy(job, 0, false, Trial.None);
            return batch.ScheduleParallel(query, dependency);
        }

#pragma warning disable CS0649 // Bound once to the game's job fields in Replace.
        public Colossal.NativeCounter.Concurrent m_DebugBirthCounter;
        [ReadOnly] public EntityTypeHandle m_EntityType;
        [ReadOnly] public ComponentTypeHandle<Citizen> m_CitizenType;
        [ReadOnly] public ComponentTypeHandle<HouseholdMember> m_MemberType;
        [ReadOnly] public SharedComponentTypeHandle<UpdateFrame> m_UpdateFrameType;
        [ReadOnly] public BufferLookup<HouseholdCitizen> m_HouseholdCitizens;
        [ReadOnly] public ComponentLookup<Citizen> m_Citizens;
        [ReadOnly] public ComponentLookup<Game.Citizens.Student> m_Students;
        [ReadOnly] public ComponentLookup<PropertyRenter> m_PropertyRenters;
        public uint m_UpdateFrameIndex;
        public RandomSeed m_RandomSeed;
        [ReadOnly] public CitizenParametersData m_CitizenParametersData;
        [ReadOnly] public NativeList<Entity> m_CitizenPrefabs;
        [ReadOnly] public NativeList<ArchetypeData> m_CitizenPrefabArchetypes;
        public EntityCommandBuffer.ParallelWriter m_CommandBuffer;
        public NativeQueue<StatisticsEvent>.ParallelWriter m_StatisticsEventQueue;
#pragma warning restore CS0649

        internal static float Bound(float single, float bonus, float student)
        {
            float couple = single + bonus;
            return math.saturate(math.max(math.max(single, couple), math.max(single * student, couple * student)) / 16f);
        }

        // Clamp the gap before casting. A tiny nonzero rate can otherwise overflow int.
        internal static int Gap(float uniform, double logSurvival, int left) =>
            (int)math.min((double)left, math.log(1.0 - uniform) / logSurvival);

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            if (chunk.GetSharedComponent(m_UpdateFrameType).m_Index != m_UpdateFrameIndex) return;
            var policy = m_CitizenParametersData;
            float bound = Bound(policy.m_BaseBirthRate, policy.m_AdultFemaleBirthRateBonus, policy.m_StudentBirthRateAdjust);
            int count = chunk.Count;
            TrialWork.Add(66, count);
            if (!(bound > 0f)) return;
            var rng = m_RandomSeed.GetRandom(unfilteredChunkIndex);
            double logSurvival = bound < 1f ? math.log(1.0 - bound) : 0.0;
            int i = bound < 1f ? Gap(rng.NextFloat(), logSurvival, count) : 0;
            if (i >= count) return;
            var people = chunk.GetNativeArray(ref m_CitizenType);
            var members = chunk.GetNativeArray(ref m_MemberType);
            var entities = chunk.GetNativeArray(m_EntityType);
            int candidates = 0;
            while (i < count)
            {
                candidates++;
                var person = people[i];
                if (person.GetAge() == CitizenAge.Adult &&
                    (person.m_State & (CitizenFlags.Male | CitizenFlags.Commuter | CitizenFlags.Tourist)) == 0)
                {
                    Entity home = members[i].m_Household;
                    if (m_PropertyRenters.TryGetComponent(home, out PropertyRenter renter) && renter.m_Property != Entity.Null)
                    {
                        float rate = policy.m_BaseBirthRate;
                        var household = m_HouseholdCitizens[home];
                        for (int j = 0; j < household.Length; j++)
                        {
                            if (m_Citizens.TryGetComponent(household[j].m_Citizen, out var partner) &&
                                partner.GetAge() == CitizenAge.Adult && (partner.m_State & CitizenFlags.Male) != 0)
                            {
                                rate += policy.m_AdultFemaleBirthRateBonus;
                                break;
                            }
                        }
                        if (m_Students.HasComponent(entities[i])) rate *= policy.m_StudentBirthRateAdjust;
                        if (rng.NextFloat() * bound < rate / 16f)
                            Spawn(home, renter.m_Property, unfilteredChunkIndex, rng.NextInt(m_CitizenPrefabs.Length));
                    }
                }
                i++;
                if (bound < 1f && i < count) i += Gap(rng.NextFloat(), logSurvival, count - i);
            }
            TrialWork.Add(67, candidates);
        }

        private void Spawn(Entity home, Entity building, int key, int prefab)
        {
            var child = m_CommandBuffer.CreateEntity(key, m_CitizenPrefabArchetypes[prefab].m_Archetype);
            m_CommandBuffer.SetComponent(key, child, new PrefabRef { m_Prefab = m_CitizenPrefabs[prefab] });
            m_CommandBuffer.AddComponent(key, child, new HouseholdMember { m_Household = home });
            m_CommandBuffer.SetComponent(key, child, default(Citizen));
            m_CommandBuffer.AddComponent(key, child, new CurrentBuilding { m_CurrentBuilding = building });
            m_DebugBirthCounter.Increment();
            m_StatisticsEventQueue.Enqueue(new StatisticsEvent { m_Statistic = StatisticType.BirthRate, m_Change = 1f });
        }
    }
}
#endif
