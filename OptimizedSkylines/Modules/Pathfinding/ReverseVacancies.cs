#if CSII_TOOLCHAIN
using System;
using Colossal.Collections;
using Game.Companies;
using Game.Pathfind;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static partial class RouteTrials
    {
        private const int ReverseThreshold = 32;
        private const int ReverseHeapLimit = 16384;

        private static int CompareEntity(Entity a, Entity b) => a.Index == b.Index
            ? a.Version.CompareTo(b.Version) : a.Index.CompareTo(b.Index);

        private static bool TryWalkOffer(SetupQueueItem item, float2 home, float2 workplace, float roadDistance,
            ref FreeWorkplaces free, out float distance, out float seconds, out float cost)
        {
            int level = item.m_Destination.m_Value % 5;
            int best = free.GetBestFor(level);
            distance = seconds = cost = 0;
            if (best < 0 || level < item.m_Destination.m_Value / 5 - 1) return false;
            distance = math.max(roadDistance, math.distance(home, workplace));
            var parms = item.m_Parameters;
            float penalty = math.max(0f, 2f - item.m_Destination.m_Value2) * 4000f * (level - best);
            seconds = WalkSeconds(distance, parms.m_WalkSpeed.x, parms.m_Weights.time, parms.m_MaxCost - penalty);
            if (seconds == 0 || !Reserve(ref free, best)) return false;
            cost = seconds * parms.m_Weights.time + penalty;
            return true;
        }

        private struct Applicant : IComparable<Applicant>
        {
            public Entity Road, Seeker;
            public int Band, Index;

            public int CompareTo(Applicant other)
            {
                if (Band != other.Band) return Band.CompareTo(other.Band);
                int road = CompareEntity(Road, other.Road);
                return road != 0 ? road : CompareEntity(Seeker, other.Seeker);
            }
        }

        private struct VacancyLabels
        {
            private Entity m_First, m_Second, m_Third;

            public bool TryAdd(Entity employer)
            {
                if (employer == m_First || employer == m_Second || employer == m_Third || m_Third != Entity.Null) return false;
                if (m_First == Entity.Null) m_First = employer;
                else if (m_Second == Entity.Null) m_Second = employer;
                else m_Third = employer;
                return true;
            }
        }

        private partial struct LaborExchange
        {
            private int MatchReverse(NativeArray<SetupQueueItem> input, NativeArray<float2> homes,
                NativeParallelMultiHashMap<Entity, int> origins, int roots,
                NativeParallelMultiHashMap<Entity, Entity> jobs, NativeParallelHashMap<Entity, Offer> offers,
                NativeHashMap<Entity, float> lengths)
            {
                var applicants = new NativeList<Applicant>(input.Length, Allocator.Temp);
                foreach (var pair in origins)
                {
                    int index = pair.Value;
                    var item = input[index];
                    int band = item.m_Destination.m_Value % 5;
                    if (band >= item.m_Destination.m_Value / 5 - 1)
                        applicants.Add(new Applicant { Road = pair.Key, Seeker = item.m_Owner, Band = band, Index = index });
                }
                applicants.Sort();
                var ranges = new NativeHashMap<Entity, int2>(roots, Allocator.Temp);
                var cells = new NativeHashSet<int2>(256, Allocator.Temp);
                var settled = new NativeHashMap<Entity, VacancyLabels>(256, Allocator.Temp);
                var heap = new NativeMinHeap<Street>(256, Allocator.Temp);
                int matched = 0, labels = 0;
                int first = 0;
                while (first < applicants.Length)
                {
                    int band = applicants[first].Band;
                    int left = 0;
                    ranges.Clear();
                    cells.Clear();
                    while (first < applicants.Length && applicants[first].Band == band)
                    {
                        int end = first + 1;
                        Entity road = applicants[first].Road;
                        while (end < applicants.Length && applicants[end].Band == band && applicants[end].Road == road) end++;
                        if (Length(road, lengths) > 0)
                        {
                            ranges.Add(road, new int2(first, end));
                            left += end - first;
                            for (int i = first; i < end; i++)
                            {
                                float2 home = homes[applicants[i].Index];
                                int2 cell = (int2)math.floor(home / WalkingLimit);
                                for (int dx = -1; dx <= 1; dx++)
                                for (int dy = -1; dy <= 1; dy++)
                                    cells.Add(cell + new int2(dx, dy));
                            }
                        }
                        first = end;
                    }
                    if (left == 0) continue;

                    settled.Clear();
                    heap.Clear();
                    foreach (var pair in jobs)
                    {
                        var offer = offers[pair.Value];
                        if (offer.Free.GetBestFor(band) < 0 ||
                            !cells.Contains((int2)math.floor(offer.Position / WalkingLimit)) || Length(pair.Key, lengths) <= 0) continue;
                        heap.Insert(new Street { Id = pair.Key, Employer = pair.Value });
                        if (heap.Length >= ReverseHeapLimit) break;
                    }
                    if (heap.Length >= ReverseHeapLimit) continue;

                    // shortcut: three labels and a bounded frontier per education band, revisit limits if fallback dominates.
                    int extracts = heap.Length + 32 * math.clamp(ranges.Count, 8, 256);
                    while (left > 0 && heap.Length > 0 && extracts-- > 0)
                    {
                        var next = heap.Extract();
                        var offer = offers[next.Employer];
                        if (offer.Free.GetBestFor(band) < 0) continue;
                        settled.TryGetValue(next.Id, out var onRoad);
                        if (!onRoad.TryAdd(next.Employer)) continue;
                        settled[next.Id] = onRoad;
                        labels++;

                        if (ranges.TryGetValue(next.Id, out var range))
                        {
                            for (int i = range.x; i < range.y; i++)
                            {
                                int id = applicants[i].Index;
                                if (!Match(input, id, homes[id], next.Distance, ref offer)) continue;
                                left--;
                                matched++;
                                if (offer.Free.GetBestFor(band) < 0) break;
                            }
                            offers[next.Employer] = offer;
                        }

                        if (left == 0 || offer.Free.GetBestFor(band) < 0) continue;
                        var edge = Edges[next.Id];
                        float end = next.Distance + lengths[next.Id] * 0.5f;
                        Expand(edge.m_Start, end, lengths, default, heap, next);
                        Expand(edge.m_End, end, lengths, default, heap, next);
                    }
                }
                heap.Dispose();
                TrialWork.Add(97, 1);
                TrialWork.Add(98, roots);
                TrialWork.Add(99, labels);
                TrialWork.Add(100, matched);
                return matched;
            }
        }
    }
}
#endif
