using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal struct CandidateShortlist
    {
        public const int Capacity = 16;

        private struct Candidate
        {
            public Entity Entity;
            public float Cost;
            public float Rank;
        }

        private FixedList512Bytes<Candidate> m_Items;
        private int m_Worst;
        private float m_WorstRank;
        public bool CacheRank;

        public static int ScanBudget(bool housing, PathfindFlags flags, int length)
        {
            if (!housing) return length > 8 && flags == 0 ? 8 : -1;
            const PathfindFlags home = PathfindFlags.Simplified | PathfindFlags.IgnorePath;
            return length > 5 && (flags == (home | PathfindFlags.MultipleOrigins) ||
                flags == (home | PathfindFlags.MultipleDestinations)) ? 5 : -1;
        }

        // One building can expose several lanes. Only a building with at least one endpoint spends budget.
        public void Consider(ref PathfindTargetSeeker<PathfindSetupBuffer> seeker, Entity entity, float cost, int limit, ref int remaining)
        {
            if (remaining < 0) Add(ref seeker, entity, cost, limit);
            else if (seeker.FindTargets(entity, cost) > 0) remaining--;
        }

        public static int ScanIndex(int offset, int slot, int length)
        {
            int index = offset + slot;
            return index < length ? index : index - length;
        }

        public void Add(ref PathfindTargetSeeker<PathfindSetupBuffer> seeker, Entity entity, float cost, int limit)
        {
            if (limit == 0)
            {
                seeker.FindTargets(entity, cost);
                return;
            }

            // Online searches choose by the emitted cost, including vanilla's per-target random offset.
            float rank = cost;
            if ((seeker.m_PathfindParameters.m_PathfindFlags & PathfindFlags.SkipPathfind) != 0)
            {
                rank += seeker.m_RandomSeed.GetRandom(entity.Index).NextFloat(seeker.m_SetupQueueTarget.m_RandomCost);
                limit = 1;
            }
            if (m_Items.Length < limit)
            {
                m_Items.Add(new Candidate { Entity = entity, Cost = cost, Rank = rank });
                if (m_Items.Length == 1 || rank > (CacheRank ? m_WorstRank : m_Items[m_Worst].Rank))
                {
                    m_Worst = m_Items.Length - 1;
                    if (CacheRank) m_WorstRank = rank;
                }
            }
            else if (rank < (CacheRank ? m_WorstRank : m_Items[m_Worst].Rank))
            {
                m_Items[m_Worst] = new Candidate { Entity = entity, Cost = cost, Rank = rank };
                if (CacheRank)
                {
                    // Start with the replaced slot. Equal ranks must keep the same incumbent.
                    int worst = m_Worst;
                    for (int i = 0; i < m_Items.Length; i++)
                    {
                        float other = m_Items[i].Rank;
                        if (other > rank)
                        {
                            worst = i;
                            rank = other;
                        }
                    }
                    m_WorstRank = rank;
                    m_Worst = worst;
                    return;
                }
                for (int i = 0; i < m_Items.Length; i++)
                {
                    if (m_Items[i].Rank > m_Items[m_Worst].Rank)
                    {
                        m_Worst = i;
                    }
                }
            }
        }

        public void Emit(ref PathfindTargetSeeker<PathfindSetupBuffer> seeker)
        {
            foreach (Candidate item in m_Items)
            {
                seeker.FindTargets(item.Entity, item.Cost);
            }
        }
    }
}
