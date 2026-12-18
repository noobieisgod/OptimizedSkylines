#if CSII_TOOLCHAIN
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

#pragma warning disable CS0649 // Bound at the vanilla scheduling site.
namespace OptimizedSkylines.Modules.Simulation
{
    [BurstCompile]
    internal struct CommercialSpawns : IJob
    {
        [ReadOnly] public NativeList<Entity> m_CompanyPrefabs;
        [ReadOnly] public NativeList<Entity> m_PropertyLessCompanies;
        [ReadOnly] public NativeArray<int> m_ResourceDemands;
        public Random m_Random;
        public uint m_FrameIndex;
        public DemandParameterData m_DemandParameterData;
        [ReadOnly] public ComponentLookup<IndustrialProcessData> m_Processes;
        [ReadOnly] public ComponentLookup<ArchetypeData> m_Archetypes;
        [ReadOnly] public ComponentLookup<PrefabRef> m_Prefabs;
        public int m_EmptySignatureBuildingCount;
        public NativeArray<uint> m_LastSpawnedCommercialFrame;
        public EntityCommandBuffer m_CommandBuffer;
        public Trial Experiment;

        public void Execute()
        {
            bool pack = Experiment == Trial.SimulationPack;
            int probes = 0, matches = 0, selections = 0, skipped = 0;
            NativeHashSet<ulong> outputs = default;
            var iterator = ResourceIterator.GetIterator();
            while (iterator.Next())
            {
                Resource resource = iterator.resource;
                int index = EconomyUtils.GetResourceIndex(resource);
                if (m_EmptySignatureBuildingCount <= 0 && (m_ResourceDemands[index] <= 0 ||
                    m_FrameIndex - m_LastSpawnedCommercialFrame[index] <= m_DemandParameterData.m_FrameIntervalForSpawning.y))
                    continue;
                if ((Experiment == Trial.SpawnIndex || Experiment == Trial.SpawnBundle || pack) && !outputs.IsCreated)
                {
                    if (!pack && m_PropertyLessCompanies.Length > 0) TrialWork.Mark();
                    outputs = new NativeHashSet<ulong>(math.max(1, m_PropertyLessCompanies.Length), Allocator.Temp);
                    for (int i = 0; i < m_PropertyLessCompanies.Length; i++)
                        if (TryOutput(i, out var output)) outputs.Add((ulong)output);
                }
                bool present = outputs.IsCreated ? outputs.Contains((ulong)resource) : AlreadyPresent(resource);
                if (pack)
                {
                    probes++;
                    if (present) matches++;
                }
                if (present) continue;
                int tail = Spawn(resource);
                if (pack && tail >= 0)
                {
                    selections++;
                    skipped += tail;
                }
                m_LastSpawnedCommercialFrame[index] = m_FrameIndex;
            }
            if (pack && outputs.IsCreated)
            {
                TrialWork.Add(13, probes);
                TrialWork.Add(14, matches);
                TrialWork.Add(15, selections * m_CompanyPrefabs.Length);
                TrialWork.Add(16, skipped);
                TrialWork.Add(19, m_PropertyLessCompanies.Length);
            }
            if (outputs.IsCreated) outputs.Dispose();
        }

        private bool TryOutput(int i, out Resource output)
        {
            output = Resource.NoResource;
            if (!m_Prefabs.TryGetComponent(m_PropertyLessCompanies[i], out var prefab) ||
                !m_Processes.TryGetComponent(prefab.m_Prefab, out var process)) return false;
            output = process.m_Output.m_Resource;
            return true;
        }

        private bool AlreadyPresent(Resource resource)
        {
            for (int i = 0; i < m_PropertyLessCompanies.Length; i++)
                if (TryOutput(i, out var output) && output == resource) return true;
            return false;
        }

        private int Spawn(Resource resource)
        {
            // Existence uses equality. Prefab selection uses a mask and preserves the draw order.
            int count = 0;
            for (int i = 0; i < m_CompanyPrefabs.Length; i++)
                if ((m_Processes[m_CompanyPrefabs[i]].m_Output.m_Resource & resource) != Resource.NoResource) count++;
            if (count == 0) return -1;
            int selection = m_Random.NextInt(count);
            for (int i = 0; i < m_CompanyPrefabs.Length; i++)
            {
                Entity prefab = m_CompanyPrefabs[i];
                if ((m_Processes[prefab].m_Output.m_Resource & resource) == Resource.NoResource || selection-- != 0) continue;
                Entity company = m_CommandBuffer.CreateEntity(m_Archetypes[prefab].m_Archetype);
                m_CommandBuffer.SetComponent(company, new PrefabRef { m_Prefab = prefab });
                if (Experiment == Trial.SimulationPack) return m_CompanyPrefabs.Length - i - 1;
                if (Experiment == Trial.SpawnExit || Experiment == Trial.SpawnBundle)
                {
                    if (i + 1 < m_CompanyPrefabs.Length) TrialWork.Mark(2);
                    return -1;
                }
            }
            return -1;
        }
    }

    [BurstCompile]
    internal struct StationTick : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle m_EntityType;
        [ReadOnly] public BufferTypeHandle<Efficiency> m_EfficiencyType;
        [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabRefType;
        [ReadOnly] public BufferTypeHandle<InstalledUpgrade> m_InstalledUpgradeType;
        public ComponentTypeHandle<Game.Buildings.TransportStation> m_TransportStationType;
        [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabRefData;
        [ReadOnly] public ComponentLookup<TransportStationData> m_PrefabTransportStationData;
        [ReadOnly] public BufferLookup<ConnectedRoute> m_ConnectedRoutes;
        [ReadOnly] public BufferLookup<Game.Objects.SubObject> m_SubObjectBuffers;
        [ReadOnly] public ComponentLookup<Owner> m_Owners;

        private bool HasLine(Entity entity)
        {
            if (m_ConnectedRoutes.TryGetBuffer(entity, out var routes))
                for (int i = 0; i < routes.Length; i++)
                    if (m_Owners.HasComponent(routes[i].m_Waypoint)) return true;
            if (m_SubObjectBuffers.TryGetBuffer(entity, out var children))
                for (int i = 0; i < children.Length; i++)
                    if (HasLine(children[i].m_SubObject)) return true;
            return false;
        }

        public void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
        {
            var entities = chunk.GetNativeArray(m_EntityType);
            var prefabs = chunk.GetNativeArray(ref m_PrefabRefType);
            var stations = chunk.GetNativeArray(ref m_TransportStationType);
            var efficiency = chunk.GetBufferAccessor(ref m_EfficiencyType);
            var upgrades = chunk.GetBufferAccessor(ref m_InstalledUpgradeType);
            for (int i = 0; i < stations.Length; i++)
            {
                var station = stations[i];
                m_PrefabTransportStationData.TryGetComponent(prefabs[i].m_Prefab, out var data);
                if (upgrades.Length != 0)
                    UpgradeUtils.CombineStats(ref data, upgrades[i], ref m_PrefabRefData, ref m_PrefabTransportStationData);
                float factor = BuildingUtils.GetEfficiency(efficiency, i);
                station.m_ComfortFactor = math.saturate(data.m_ComfortFactor * factor);
                station.m_LoadingFactor = math.max(0f, (1f + data.m_LoadingFactor) * factor);
                bool active = factor > 0;
                station.m_CarRefuelTypes = active ? data.m_CarRefuelTypes : EnergyTypes.None;
                station.m_TrainRefuelTypes = active ? data.m_TrainRefuelTypes : EnergyTypes.None;
                station.m_WatercraftRefuelTypes = active ? data.m_WatercraftRefuelTypes : EnergyTypes.None;
                station.m_AircraftRefuelTypes = active ? data.m_AircraftRefuelTypes : EnergyTypes.None;
                bool refuels = (station.m_CarRefuelTypes | station.m_TrainRefuelTypes |
                    station.m_WatercraftRefuelTypes | station.m_AircraftRefuelTypes) != EnergyTypes.None;
                if (active && (!refuels || HasLine(entities[i]))) station.m_Flags |= TransportStationFlags.TransportStopsActive;
                else station.m_Flags &= ~TransportStationFlags.TransportStopsActive;
                stations[i] = station;
            }
        }
    }
}
#endif
