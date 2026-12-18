using Colossal.Entities;
using Game.Agents;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Companies;
using Game.Debug;
using Game.Economy;
using Game.Net;
using Game.Objects;
using Game.Pathfind;
using Game.Policies;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Game.Vehicles;
using Game.Zones;
using Unity.Burst.Intrinsics;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Game.Simulation;

#pragma warning disable CS0649 // SetupJobPatches binds these inputs to the vanilla schedule.

namespace OptimizedSkylines.Modules.Pathfinding
{
    // 1.7.0f1 reads only free. Keep the original map layout and all downstream scoring.
    [BurstCompile]
    internal struct VacancyJob : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle m_EntityType;
        [ReadOnly] public ComponentLookup<BuildingPropertyData> m_BuildingProperties;
        [ReadOnly] public ComponentLookup<BuildingPropertyData> m_BuildingPropertyData;
        [ReadOnly] public ComponentLookup<PrefabRef> m_Prefabs;
        [ReadOnly] public BufferLookup<Renter> m_Renters;
        [ReadOnly] public ComponentLookup<Abandoned> m_Abandoneds;
        [ReadOnly] public ComponentLookup<Game.Buildings.Park> m_Parks;
        [ReadOnly] public ComponentLookup<BuildingData> m_BuildingDatas;
        [ReadOnly] public ComponentLookup<ParkData> m_ParkDatas;
        [ReadOnly] public ComponentLookup<Household> m_Households;
        public NativeParallelHashMap<Entity, HouseholdFindPropertySystem.CachedPropertyInformation>.ParallelWriter m_PropertyData;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var properties = chunk.GetNativeArray(m_EntityType);
            foreach (var property in properties) Prepare(property);
        }

        internal void Prepare(Entity property)
        {
            Entity prefab = m_Prefabs[property].m_Prefab;
            int free;
            if (m_BuildingDatas.HasComponent(prefab) && (m_Abandoneds.HasComponent(property) ||
                (m_Parks.HasComponent(property) && m_ParkDatas[prefab].m_AllowHomeless)))
            {
                free = BuildingUtils.GetShelterHomelessCapacity(prefab, ref m_BuildingDatas,
                    ref m_BuildingPropertyData) - m_Renters[property].Length;
            }
            else if (m_BuildingProperties.TryGetComponent(prefab, out var building))
            {
                free = building.CountProperties(Game.Zones.AreaType.Residential);
                var renters = m_Renters[property];
                for (int i = 0; i < renters.Length; i++)
                    if (m_Households.HasComponent(renters[i].m_Renter)) free--;
            }
            else return;
            if (free > 0) m_PropertyData.TryAdd(property,
                new HouseholdFindPropertySystem.CachedPropertyInformation { free = free });
        }
    }

    // Only ProcessPathInformations consumes this update's map. Include every alternative
    // because an earlier household can rent the last unit before a later one is scored.
    [BurstCompile]
    internal struct HousingResultsJob : IJobChunk
    {
        public VacancyJob Vacancies;
        public EntityQueryMask Available;
        [ReadOnly] public BufferTypeHandle<PathInformations> Paths;
        [ReadOnly] public ComponentTypeHandle<PropertySeeker> Seekers;

        public void Execute(in ArchetypeChunk chunk, int index, bool useEnabledMask, in v128 enabledMask)
        {
            var paths = chunk.GetBufferAccessor(ref Paths);
            var seekers = chunk.GetNativeArray(ref Seekers);
            var iterator = new ChunkEntityEnumerator(useEnabledMask, enabledMask, chunk.Count);
            int examined = 0;
            while (iterator.NextEntityIndex(out int i))
            {
                var results = paths[i];
                if (results.Length == 0 || (results[0].m_State & PathFlags.Pending) != 0) continue;
                var seeker = seekers[i];
                for (int j = 0; j < results.Length; j++)
                    Include(Endpoint(seeker, results[j]), ref examined);
                // Vanilla can substitute the previous best and decrement its available units.
                Include(seeker.m_BestProperty, ref examined);
            }
            TrialWork.Add(37, examined);
        }

        internal static Entity Endpoint(PropertySeeker seeker, PathInformations result) =>
            seeker.m_TargetProperty != Entity.Null ? result.m_Origin : result.m_Destination;

        private void Include(Entity property, ref int examined)
        {
            if (property == Entity.Null || !Vacancies.m_Prefabs.HasComponent(property) ||
                !Available.MatchesIgnoreFilter(property)) return;
            examined++;
            Vacancies.Prepare(property);
        }
    }

    // The scheduling bridge copies each vanilla job's inputs by field name. Eligibility and costs follow 1.7.0f1.
    [BurstCompile]
    internal struct SetupJobSeekerToJob : IJobChunk
    {
        [ReadOnly]
        public EntityTypeHandle m_EntityType;

        [ReadOnly]
        public ComponentTypeHandle<FreeWorkplaces> m_FreeWorkplaceType;

        [ReadOnly]
        public ComponentTypeHandle<WorkProvider> m_WorkProviderType;

        [ReadOnly]
        public ComponentTypeHandle<CityServiceUpkeep> m_CityServiceType;

        [ReadOnly]
        public ComponentLookup<Game.Objects.OutsideConnection> m_OutsideConnections;

        public PathfindSetupSystem.SetupData m_SetupData;

        public int CandidateLimit;
        public bool ReuseInputs;
        public Trial Experiment;

        private struct Vacancy
        {
            public int Index;
            public int Levels;
            public float BaseCost;
            public bool Outside;
            public bool CanHire;
        }

        private static int FirstLevel(int levels) => math.tzcnt((uint)levels);

        private static int BestLevel(int levels, int education)
        {
            // The highest set bit at or below the requested education. lzcnt(0) is 32.
            int eligible = levels & ((1 << (education + 1)) - 1);
            return 31 - math.lzcnt((uint)eligible);
        }

        public unsafe void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            NativeArray<Entity> employers = chunk.GetNativeArray(m_EntityType);
            NativeArray<FreeWorkplaces> vacancies = chunk.GetNativeArray(ref m_FreeWorkplaceType);
            NativeArray<WorkProvider> workProviders = chunk.GetNativeArray(ref m_WorkProviderType);
            float serviceCost = (chunk.Has(ref m_CityServiceType) ? (-4000f) : 0f);
            bool compact = Experiment == Trial.SparseVacancies || Experiment == Trial.SimulationPack;
            bool measure = Experiment == Trial.SimulationPack || Experiment == Trial.EmployerPack;
            int possible = 0, skipped = 0, eligible = 0, reads = 0;
            bool bands = (Experiment == Trial.EmployerBands || Experiment == Trial.EmployerPack) && m_SetupData.Length >= 5 && employers.Length <= 256;
            int cacheSize = ((ReuseInputs || compact) && m_SetupData.Length > 1) || bands ? employers.Length : 0;
            int* indices = stackalloc int[bands ? 5 * cacheSize : 0];
            int* lengths = stackalloc int[5];
            if (bands) for (int k = 0; k < 5; k++) lengths[k] = 0;
            int count = cacheSize > 0 ? 0 : employers.Length;
            Vacancy* cache = stackalloc Vacancy[cacheSize];
            for (int j = 0; j < cacheSize; j++)
            {
                FreeWorkplaces free = vacancies[j];
                int capacity = workProviders.Length > 0 ? workProviders[j].m_MaxWorkers : 0;
                int levels = 0;
                for (int level = 0; level < 5; level++)
                {
                    if (free.GetFree(level) > 0) levels |= 1 << level;
                }
                // Export searches also need vacancies at providers without a positive capacity.
                if (compact && levels == 0) continue;
                if (bands && capacity > 0 && levels != 0)
                {
                    // Each ordinary search accepts vacancies at or below its education.
                    // Append in entity order so eligible random draws stay aligned.
                    for (int k = FirstLevel(levels); k < 5; k++)
                        indices[k * cacheSize + lengths[k]++] = count;
                }
                cache[count++] = new Vacancy
                {
                    Index = j,
                    Levels = levels,
                    Outside = m_OutsideConnections.HasComponent(employers[j]),
                    CanHire = capacity > 0 && levels != 0,
                    BaseCost = capacity > 0 ? 6000f * (1f - (float)free.Count / capacity) : 0f
                };
            }
            for (int i = 0; i < m_SetupData.Length; i++)
            {
                m_SetupData.GetItem(i, out var _, out var targetSeeker);
                var candidates = new CandidateShortlist { CacheRank = Experiment == Trial.ShortlistRanks };
                Unity.Mathematics.Random random = targetSeeker.m_RandomSeed.GetRandom(unfilteredChunkIndex);
                int education = targetSeeker.m_SetupQueueTarget.m_Value % 5;
                int minimumEducation = targetSeeker.m_SetupQueueTarget.m_Value / 5 - 1;
                float experience = targetSeeker.m_SetupQueueTarget.m_Value2;
                SetupTargetFlags flags = targetSeeker.m_SetupQueueTarget.m_Flags;
                bool export = (flags & SetupTargetFlags.Export) != 0;
                bool import = (flags & SetupTargetFlags.Import) != 0;
                if (education < 0 || (!export && education < minimumEducation)) continue;
                float penalty = math.max(0f, 2f - experience) * 4000f;
                int visits = bands && !export ? lengths[education] : count;
                if (measure)
                {
                    possible += employers.Length;
                    skipped += employers.Length - visits;
                    if (cacheSize > 0) reads += visits;
                    if (cacheSize > 0 && (compact || (bands && !export))) eligible += employers.Length;
                }
                for (int k = 0; k < visits; k++)
                {
                    int slot = bands && !export ? indices[education * cacheSize + k] : k;
                    int j = cacheSize > 0 ? cache[slot].Index : slot;
                    Entity employer = employers[j];
                    int best;
                    bool outside;
                    float baseCost;
                    if (cacheSize > 0)
                    {
                        if (i == 1 && k == 0 && (Experiment == Trial.VacancyCache || Experiment == Trial.JobVacancies)) TrialWork.Mark();
                        Vacancy vacancy = cache[slot];
                        outside = vacancy.Outside;
                        if (export)
                        {
                            if (!outside && (vacancy.Levels & (1 << education)) != 0)
                                targetSeeker.FindTargets(employer, 2000f);
                            continue;
                        }
                        if (!vacancy.CanHire || (import && outside)) continue;
                        best = BestLevel(vacancy.Levels, education);
                        if (best < 0) continue;
                        baseCost = vacancy.BaseCost;
                    }
                    else
                    {
                        FreeWorkplaces free = vacancies[j];
                        if (export)
                        {
                            if (free.GetFree(education) > 0 && !m_OutsideConnections.HasComponent(employer))
                                targetSeeker.FindTargets(employer, 2000f);
                            continue;
                        }
                        int capacity = workProviders.Length > 0 ? workProviders[j].m_MaxWorkers : 0;
                        if (capacity <= 0) continue;
                        best = free.GetBestFor(education);
                        if (best < 0) continue;
                        outside = m_OutsideConnections.HasComponent(employer);
                        if (import && outside) continue;
                        baseCost = 6000f * (1f - (float)free.Count / capacity);
                    }
                    float cost = baseCost + penalty * (education - best)
                        + serviceCost + random.NextInt(4000) + (outside ? 8000 : -4000);
                    candidates.Add(ref targetSeeker, employer, cost, CandidateLimit);
                }
                candidates.Emit(ref targetSeeker);
            }
            if (measure)
            {
                TrialWork.Add(0, possible);
                TrialWork.Add(1, skipped);
                TrialWork.Add(2, reads);
                TrialWork.Add(3, cacheSize > 0 ? count : 0);
                TrialWork.Add(17, eligible);
            }
        }

    }

    [BurstCompile]
    internal struct SetupFindHomeJob : IJobChunk
    {
        [ReadOnly]
        public EntityTypeHandle m_EntityType;

        [ReadOnly]
        public BufferTypeHandle<Renter> m_RenterType;

        [ReadOnly]
        public ComponentTypeHandle<PrefabRef> m_PrefabType;

        [ReadOnly]
        public ComponentLookup<Building> m_Buildings;

        [ReadOnly]
        public ComponentLookup<BuildingData> m_BuildingDatas;

        [ReadOnly]
        public ComponentLookup<ZoneData> m_ZoneDatas;

        [ReadOnly]
        public ComponentLookup<ZonePropertiesData> m_ZonePropertiesDatas;

        [ReadOnly]
        public BufferLookup<Game.Net.ServiceCoverage> m_Coverages;

        public PathfindSetupSystem.SetupData m_SetupData;

        [ReadOnly]
        public ComponentLookup<PropertyOnMarket> m_PropertiesOnMarket;

        [ReadOnly]
        public ComponentLookup<PrefabRef> m_PrefabRefs;

        [ReadOnly]
        public ComponentLookup<BuildingPropertyData> m_BuildingProperties;

        [ReadOnly]
        public ComponentLookup<SpawnableBuildingData> m_SpawnableDatas;

        [ReadOnly]
        public BufferLookup<ResourceAvailability> m_Availabilities;

        [ReadOnly]
        public BufferLookup<Game.Net.ServiceCoverage> m_ServiceCoverages;

        [ReadOnly]
        public ComponentLookup<Household> m_Households;

        [ReadOnly]
        public ComponentLookup<HomelessHousehold> m_HomelessHouseholds;

        [ReadOnly]
        public ComponentLookup<Citizen> m_Citizens;

        [ReadOnly]
        public ComponentLookup<HealthProblem> m_HealthProblems;

        [ReadOnly]
        public ComponentLookup<Worker> m_Workers;

        [ReadOnly]
        public ComponentLookup<Game.Citizens.Student> m_Students;

        [ReadOnly]
        public ComponentLookup<CrimeProducer> m_Crimes;

        [ReadOnly]
        public ComponentLookup<Game.Objects.Transform> m_Transforms;

        [ReadOnly]
        public ComponentLookup<Locked> m_Lockeds;

        [ReadOnly]
        public BufferLookup<CityModifier> m_CityModifiers;

        [ReadOnly]
        public ComponentLookup<Game.Buildings.Park> m_Parks;

        [ReadOnly]
        public ComponentLookup<Abandoned> m_Abandoneds;

        [ReadOnly]
        public BufferLookup<HouseholdCitizen> m_HouseholdCitizens;

        [ReadOnly]
        public ComponentLookup<ElectricityConsumer> m_ElectricityConsumers;

        [ReadOnly]
        public ComponentLookup<WaterConsumer> m_WaterConsumers;

        [ReadOnly]
        public ComponentLookup<GarbageProducer> m_GarbageProducers;

        [ReadOnly]
        public ComponentLookup<MailProducer> m_MailProducers;

        [ReadOnly]
        public ComponentLookup<CompanyData> m_Companies;

        [ReadOnly]
        public NativeArray<int> m_TaxRates;

        [ReadOnly]
        public NativeArray<AirPollution> m_AirPollutionMap;

        [ReadOnly]
        public NativeArray<GroundPollution> m_PollutionMap;

        [ReadOnly]
        public NativeArray<NoisePollution> m_NoiseMap;

        [ReadOnly]
        public CellMapData<TelecomCoverage> m_TelecomCoverages;

        public HealthcareParameterData m_HealthcareParameters;

        public ParkParameterData m_ParkParameters;

        public EducationParameterData m_EducationParameters;

        public EconomyParameterData m_EconomyParameters;

        public TelecomParameterData m_TelecomParameters;

        public GarbageParameterData m_GarbageParameters;

        public PoliceConfigurationData m_PoliceParameters;

        public CitizenHappinessParameterData m_CitizenHappinessParameterData;

        [ReadOnly]
        public Entity m_City;

        public int CandidateLimit;
        public bool ReuseInputs;

        public Trial Experiment;

        private struct ScoreInput
        {
            public bool Ready;
            public float Availability;
            public HouseholdFindPropertySystem.GenericApartmentQuality Quality;
        }

        private struct FamilyTraits
        {
            public bool Ready;
            public int Children, Happiness, Tax;
        }

        // ReadHousing has already excluded shelters and checked the building.
        // Commute exclusions still depend on this address.
        private float Score(Entity property, DynamicBuffer<HouseholdCitizen> family, ref ScoreInput input, ref FamilyTraits traits)
        {
            if (!input.Ready)
            {
                var building = m_Buildings[property];
                input.Quality = PropertyUtils.GetGenericApartmentQuality(property, m_PrefabRefs[property].m_Prefab,
                    ref building, ref m_BuildingProperties, ref m_BuildingDatas, ref m_SpawnableDatas,
                    ref m_Crimes, ref m_ServiceCoverages, ref m_Lockeds, ref m_ElectricityConsumers,
                    ref m_WaterConsumers, ref m_GarbageProducers, ref m_MailProducers, ref m_Transforms,
                    ref m_Abandoneds, m_PollutionMap, m_AirPollutionMap, m_NoiseMap, m_TelecomCoverages,
                    m_CityModifiers[m_City], m_HealthcareParameters.m_HealthcareServicePrefab,
                    m_ParkParameters.m_ParkServicePrefab, m_EducationParameters.m_EducationServicePrefab,
                    m_TelecomParameters.m_TelecomServicePrefab, m_GarbageParameters.m_GarbageServicePrefab,
                    m_PoliceParameters.m_PoliceServicePrefab, m_CitizenHappinessParameterData, m_GarbageParameters);
                input.Availability = PropertyUtils.GetServiceAvailability(building.m_RoadEdge,
                    building.m_CurvePosition, m_Availabilities);
                input.Ready = true;
            }
            int commuters = 0;
            float commute = 0;
            for (int i = 0; i < family.Length; i++)
            {
                var person = family[i].m_Citizen;
                if (!traits.Ready)
                {
                    var citizen = m_Citizens[person];
                    traits.Happiness += citizen.Happiness;
                    if (citizen.GetAge() == CitizenAge.Child) traits.Children++;
                    else traits.Tax += CitizenHappinessSystem.GetTaxBonuses(citizen.GetEducationLevel(), m_TaxRates,
                        m_CityModifiers[m_City], in m_CitizenHappinessParameterData).y;
                }
                if (m_Students.TryGetComponent(person, out var student))
                {
                    commuters++;
                    if (student.m_School != property) commute += student.m_LastCommuteTime;
                }
                else if (m_Workers.TryGetComponent(person, out var worker))
                {
                    commuters++;
                    if (worker.m_Workplace != property) commute += worker.m_LastCommuteTime;
                }
            }
            if (commuters > 0) commute /= commuters;
            if (!traits.Ready)
            {
                if (family.Length > 0) traits.Happiness /= family.Length;
                if (family.Length > traits.Children) traits.Tax /= family.Length - traits.Children;
                traits.Ready = true;
            }
            return input.Availability + PropertyUtils.GetCachedApartmentQuality(family.Length, traits.Children,
                traits.Happiness, input.Quality) * 10f + 2 * traits.Tax - commute;
        }

        private struct HousingInput
        {
            public float Share;
            public bool IsShelter;
            public Building Building;
            public int Capacity;
            public int AskingRent;
            public Entity Zone;
        }

        private HousingInput ReadHousing(Entity property, Entity prefab, DynamicBuffer<Renter> renters)
        {
            Building building = m_Buildings[property];
            if (building.m_RoadEdge == Entity.Null || !m_Coverages.HasBuffer(building.m_RoadEdge) || !m_BuildingDatas.HasComponent(prefab))
                return default;

            if (BuildingUtils.IsHomelessShelterBuilding(property, ref m_Parks, ref m_Abandoneds))
            {
                return new HousingInput
                {
                    IsShelter = true,
                    Building = building,
                    Capacity = BuildingUtils.GetShelterHomelessCapacity(prefab, ref m_BuildingDatas, ref m_BuildingProperties)
                };
            }

            if (!m_BuildingProperties.TryGetComponent(prefab, out var data)) return default;
            int capacity = data.CountProperties();
            if (renters.Length >= capacity) return default;

            int residents = renters.Length;
            if (data.CountProperties(Game.Zones.AreaType.Commercial) + data.CountProperties(Game.Zones.AreaType.Industrial) != 0)
            {
                for (int k = 0; k < renters.Length; k++)
                {
                    if (m_Companies.HasComponent(renters[k])) residents--;
                }
            }
            if (residents >= data.CountProperties(Game.Zones.AreaType.Residential)) return default;
            return new HousingInput
            {
                Capacity = capacity,
                AskingRent = m_PropertiesOnMarket[property].m_AskingRent,
                Zone = m_SpawnableDatas[prefab].m_ZonePrefab
            };
        }

        private float IncomeShare(Entity zone)
        {
            if (!m_ZonePropertiesDatas.TryGetComponent(zone, out var data)) return 0f;
            return PropertyUtils.GetZoneDensity(m_ZoneDatas[zone], data) switch
            {
                ZoneDensity.Medium => 0.7f,
                ZoneDensity.Low => 0.5f,
                _ => 1f
            };
        }

        public unsafe void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            NativeArray<Entity> properties = chunk.GetNativeArray(m_EntityType);
            NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
            BufferAccessor<Renter> renters = chunk.GetBufferAccessor(ref m_RenterType);
            bool pack = Experiment == Trial.SimulationPack;
            int validHouseholds = 0;
            int skipped = 0;
            bool compact = (Experiment == Trial.HousingEligibility || pack) && m_SetupData.Length > 1;
            int cacheSize = (ReuseInputs || compact) && m_SetupData.Length > 1 ? properties.Length : 0;
            int scoreCount = Experiment == Trial.HousingSnapshot && m_SetupData.Length > 1 ? properties.Length : 0;
            ScoreInput* scores = stackalloc ScoreInput[scoreCount];
            for (int j = 0; j < scoreCount; j++) scores[j] = default;
            HousingInput* cache = stackalloc HousingInput[cacheSize];
            int* slots = stackalloc int[compact ? cacheSize : 0];
            int count = compact ? 0 : properties.Length;
            for (int j = 0; j < cacheSize; j++)
            {
                cache[j] = ReadHousing(properties[j], prefabs[j].m_Prefab, renters[j]);
                if (!compact) continue;
                if (!cache[j].IsShelter && (cache[j].Capacity == 0 ||
                    (cache[j].Share = IncomeShare(cache[j].Zone)) == 0f)) continue;
                slots[count++] = j;
            }

            for (int i = 0; i < m_SetupData.Length; i++)
            {
                m_SetupData.GetItem(i, out var _, out var targetSeeker);
                var candidates = new CandidateShortlist { CacheRank = Experiment == Trial.ShortlistRanks };
                Unity.Mathematics.Random random = targetSeeker.m_RandomSeed.GetRandom(unfilteredChunkIndex);
                Entity household = targetSeeker.m_SetupQueueTarget.m_Entity;
                if (!m_HouseholdCitizens.TryGetBuffer(household, out var householdCitizens))
                {
                    continue;
                }
                if (pack) validHouseholds++;
                bool hasTemporaryHome = m_HomelessHouseholds.HasComponent(household) && m_HomelessHouseholds[household].m_TempHome != Entity.Null;
                bool evaluatedAffordability = false;
                int householdIncome = 0;
                bool needSupport = false;
                FamilyTraits traits = default;
                int remaining = Experiment == Trial.P10Economy
                    ? CandidateShortlist.ScanBudget(true, targetSeeker.m_PathfindParameters.m_PathfindFlags, count) : -1;
                int offset = remaining > 0 ? random.NextInt(count) : 0;
                int slot = 0;
                for (; slot < count && remaining != 0; slot++)
                {
                    int j = compact ? slots[slot] : CandidateShortlist.ScanIndex(offset, slot, count);
                    Entity property = properties[j];
                    if (i == 1 && slot == 0 && cacheSize > 0 && Experiment == Trial.HousingCache) TrialWork.Mark();
                    HousingInput input = cacheSize > 0 ? cache[j] : ReadHousing(property, prefabs[j].m_Prefab, renters[j]);
                    if (input.IsShelter)
                    {
                        if (!hasTemporaryHome && renters[j].Length < input.Capacity)
                        {
                            float coverage = NetUtils.GetServiceCoverage(m_Coverages[input.Building.m_RoadEdge], CoverageService.Police, input.Building.m_CurvePosition);
                            float cost = 100f * coverage + 1000f * renters[j].Length / input.Capacity + 10000f;
                            candidates.Consider(ref targetSeeker, property, cost, CandidateLimit, ref remaining);
                        }
                        continue;
                    }
                    if (input.Capacity == 0) continue;
                    if (!evaluatedAffordability)
                    {
                        householdIncome = EconomyUtils.GetHouseholdIncome(householdCitizens, ref m_Workers, ref m_Citizens, ref m_HealthProblems, ref m_EconomyParameters, m_TaxRates);
                        needSupport = CitizenUtils.IsHouseholdNeedSupport(householdCitizens, ref m_Citizens, ref m_Students);
                        evaluatedAffordability = true;
                    }
                    float incomeShare = compact ? input.Share : IncomeShare(input.Zone);
                    if (incomeShare != 0f)
                    {
                        if (needSupport || !((float)input.AskingRent > (float)householdIncome * incomeShare))
                        {
                            float propertyScore;
                            if (scoreCount > 0)
                            {
                                FamilyTraits perPair = default;
                                propertyScore = Score(property, householdCitizens, ref scores[j], ref perPair);
                            }
                            else if (Experiment == Trial.HouseholdTraits)
                            {
                                ScoreInput perPair = default;
                                propertyScore = Score(property, householdCitizens, ref perPair, ref traits);
                            }
                            else propertyScore = PropertyUtils.GetPropertyScore(property, household, householdCitizens,
                                ref m_PrefabRefs, ref m_BuildingProperties, ref m_Buildings, ref m_BuildingDatas,
                                ref m_Households, ref m_Citizens, ref m_Students, ref m_Workers, ref m_SpawnableDatas,
                                ref m_Crimes, ref m_ServiceCoverages, ref m_Lockeds, ref m_ElectricityConsumers,
                                ref m_WaterConsumers, ref m_GarbageProducers, ref m_MailProducers, ref m_Transforms,
                                ref m_Abandoneds, ref m_Parks, ref m_Availabilities, m_TaxRates, m_PollutionMap,
                                m_AirPollutionMap, m_NoiseMap, m_TelecomCoverages, m_CityModifiers[m_City],
                                m_HealthcareParameters.m_HealthcareServicePrefab, m_ParkParameters.m_ParkServicePrefab,
                                m_EducationParameters.m_EducationServicePrefab, m_TelecomParameters.m_TelecomServicePrefab,
                                m_GarbageParameters.m_GarbageServicePrefab, m_PoliceParameters.m_PoliceServicePrefab,
                                m_CitizenHappinessParameterData, m_GarbageParameters);
                            candidates.Consider(ref targetSeeker, property, 0f - propertyScore + 1000f * (float)renters[j].Length / (float)input.Capacity + (float)random.NextInt(500), CandidateLimit, ref remaining);
                        }
                    }
                }
                skipped += count - slot;
                candidates.Emit(ref targetSeeker);
            }
            if (skipped > 0) TrialWork.Add(51, skipped);
            if (pack)
            {
                TrialWork.Add(4, validHouseholds * properties.Length);
                TrialWork.Add(5, validHouseholds * (properties.Length - count));
                TrialWork.Add(18, validHouseholds * cacheSize);
            }
        }

    }

    [BurstCompile]
    internal struct SetupSchoolSeekerToJob : IJobChunk
    {
        [ReadOnly] public EntityTypeHandle m_EntityType;
        [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabRefType;
        [ReadOnly] public BufferTypeHandle<Game.Buildings.Student> m_StudentType;
        [ReadOnly] public BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
        [ReadOnly] public ComponentLookup<SchoolData> m_SchoolDatas;
        [ReadOnly] public BufferLookup<Efficiency> m_Efficiencies;
        [ReadOnly] public BufferLookup<ServiceDistrict> m_ServiceDistricts;
        public PathfindSetupSystem.SetupData m_SetupData;

        public unsafe void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
        {
            var schools = chunk.GetNativeArray(m_EntityType);
            var prefabs = chunk.GetNativeArray(ref m_PrefabRefType);
            var students = chunk.GetBufferAccessor(ref m_StudentType);
            var upgrades = chunk.GetBufferAccessor(ref m_UpgradeType);
            int2* places = stackalloc int2[schools.Length];
            for (int i = 0; i < schools.Length; i++) places[i] = new int2(-1, 0);
            for (int request = 0; request < m_SetupData.Length; request++)
            {
                m_SetupData.GetItem(request, out var entity, out var seeker);
                int requested = seeker.m_SetupQueueTarget.m_Value;
                for (int i = 0; i < schools.Length; i++)
                {
                    if (!AreaUtils.CheckServiceDistrict(entity, schools[i], m_ServiceDistricts)) continue;
                    if (places[i].x == -1)
                    {
                        places[i] = default;
                        if (!m_SchoolDatas.TryGetComponent(prefabs[i].m_Prefab, out var data)) continue;
                        if (upgrades.Length > 0)
                            UpgradeUtils.CombineStats(ref data, upgrades[i], ref seeker.m_PrefabRef, ref m_SchoolDatas);
                        int capacity = data.m_StudentCapacity;
                        if (m_Efficiencies.TryGetBuffer(schools[i], out var efficiency))
                            capacity = Mathf.RoundToInt(capacity * math.min(1f, BuildingUtils.GetEfficiency(buffer: efficiency)));
                        places[i] = new int2(data.m_EducationLevel, capacity - students[i].Length);
                    }
                    bool special = places[i].x == 5;
                    if (places[i].y > 0 && (places[i].x == requested || (special && requested > 1)))
                        seeker.FindTargets(schools[i], math.max(0f, -places[i].y + (special ? 5000f : 0f)));
                }
            }
        }
    }

    [BurstCompile]
    internal struct SetupResourceSellerJob : IJobChunk
    {
        [ReadOnly]
        public EntityTypeHandle m_EntityType;

        [ReadOnly]
        public BufferTypeHandle<OwnedVehicle> m_OwnedVehicles;

        [ReadOnly]
        public ComponentLookup<IndustrialProcessData> m_IndustrialProcessDatas;

        [ReadOnly]
        public ComponentLookup<ServiceAvailable> m_ServiceAvailables;

        [ReadOnly]
        public ComponentLookup<ServiceCompanyData> m_ServiceCompanies;

        [ReadOnly]
        public ComponentLookup<ResourceData> m_ResourceDatas;

        [ReadOnly]
        public ResourcePrefabs m_ResourcePrefabs;

        [ReadOnly]
        public ComponentLookup<StorageCompanyData> m_StorageCompanyDatas;

        [ReadOnly]
        public ComponentLookup<PropertyRenter> m_PropertyRenters;

        [ReadOnly]
        public BufferLookup<Game.Economy.Resources> m_Resources;

        [ReadOnly]
        public BufferLookup<TradeCost> m_TradeCosts;

        [ReadOnly]
        public ComponentLookup<Game.Objects.OutsideConnection> m_OutsideConnections;

        [ReadOnly]
        public ComponentLookup<Game.Buildings.CargoTransportStation> m_CargoTransportStations;

        [ReadOnly]
        public BufferTypeHandle<StorageTransferRequest> m_StorageTransferRequestType;

        [ReadOnly]
        public ComponentLookup<TransportCompanyData> m_TransportCompanyDatas;

        [ReadOnly]
        public BufferTypeHandle<TripNeeded> m_TripNeededType;

        [ReadOnly]
        public ComponentLookup<PrefabRef> m_Prefabs;

        [ReadOnly]
        public ComponentLookup<Building> m_Buildings;

        [ReadOnly]
        public ComponentLookup<Game.Vehicles.DeliveryTruck> m_DeliveryTrucks;

        [ReadOnly]
        public BufferLookup<GuestVehicle> m_GuestVehicleBufs;

        [ReadOnly]
        public BufferLookup<LayoutElement> m_LayoutElementBufs;

        [ReadOnly]
        public BufferTypeHandle<InstalledUpgrade> m_InstalledUpgradeType;

        [ReadOnly]
        public RandomSeed m_RandomSeed;

        public PathfindSetupSystem.SetupData m_SetupData;

        public int CandidateLimit;
        public bool ReuseInputs;
        public Trial Experiment;

        private struct SellerProfile
        {
            public Entity Prefab;
            public bool Outside, Cargo, Storage, Retail, Industry, Inactive, Ready;
        }

        private struct ImportMask
        {
            public bool Ready;
            public Resource Resources;
        }

        private struct Stock
        {
            public Resource Resource;
            public int Available;
            public bool Valid;
        }

        private struct Price
        {
            public float Multiplier, Penalty;
            public bool Ready;
        }

        private struct Quote
        {
            public Resource Resource;
            public float Cost;
            public bool Ready;
        }

        private unsafe float BuyCost(Entity seller, Resource resource, Quote* quotes, int slot)
        {
            if (quotes[slot].Ready && quotes[slot].Resource == resource) return quotes[slot].Cost;
            float cost = m_TradeCosts.TryGetBuffer(seller, out var costs)
                ? EconomyUtils.GetTradeCost(resource, costs).m_BuyCost : 0f;
            quotes[slot] = new Quote { Ready = true, Resource = resource, Cost = cost };
            return cost;
        }

        public unsafe void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            NativeArray<Entity> sellers = chunk.GetNativeArray(m_EntityType);
            BufferAccessor<StorageTransferRequest> transfers = chunk.GetBufferAccessor(ref m_StorageTransferRequestType);
            BufferAccessor<InstalledUpgrade> upgrades = chunk.GetBufferAccessor(ref m_InstalledUpgradeType);
            BufferAccessor<TripNeeded> trips = chunk.GetBufferAccessor(ref m_TripNeededType);
            BufferAccessor<OwnedVehicle> ownedVehicles = chunk.GetBufferAccessor(ref m_OwnedVehicles);
            int repeated = m_SetupData.Length > 1 ? sellers.Length : 0;
            bool pack = Experiment == Trial.SimulationPack;
            int stocks = 0, hits = 0, secondHits = 0, imports = 0, maskHits = 0, ranked = 0, emitted = 0;
            int skipped = 0;
            int secondCount = Experiment == Trial.TwoStock || pack ? repeated : 0;
            int cacheSize = ReuseInputs ? repeated : secondCount;
            Stock* second = stackalloc Stock[secondCount];
            for (int j = 0; j < secondCount; j++) second[j] = default;
            int priceCount = Experiment == Trial.RetailPricing ? repeated : 0;
            Price* prices = stackalloc Price[priceCount];
            for (int j = 0; j < priceCount; j++) prices[j] = default;
            int quoteCount = Experiment == Trial.SellerTradeCost ? repeated : 0;
            Quote* quotes = stackalloc Quote[quoteCount];
            for (int j = 0; j < quoteCount; j++) quotes[j] = default;
            int outputCount = Experiment == Trial.SellerOutput ? repeated : 0;
            ImportMask* outputs = stackalloc ImportMask[outputCount];
            for (int j = 0; j < outputCount; j++) outputs[j] = default;
            bool shared = Experiment == Trial.SellerTypes && sellers.Length > 0;
            // Component presence is uniform in an archetype. Component values are not.
            bool outsideChunk = shared && m_OutsideConnections.HasComponent(sellers[0]);
            bool cargoChunk = shared && m_CargoTransportStations.HasComponent(sellers[0]);
            bool retailChunk = shared && m_ServiceAvailables.HasComponent(sellers[0]);
            bool buildingChunk = shared && m_Buildings.HasComponent(sellers[0]);
            // Lazy per chunk. Self purchases and buyers without vehicles may skip the entire profile.
            int profileCount = Experiment == Trial.SellerProfiles && m_SetupData.Length > 1 ? sellers.Length : 0;
            SellerProfile* profiles = stackalloc SellerProfile[profileCount];
            for (int j = 0; j < profileCount; j++) profiles[j] = default;
            int maskCount = (Experiment == Trial.ImportMasks || Experiment == Trial.SearchBundle || pack) && upgrades.Length > 0 && m_SetupData.Length > 1 ? sellers.Length : 0;
            ImportMask* masks = stackalloc ImportMask[maskCount];
            for (int j = 0; j < maskCount; j++) masks[j] = default;
            Stock* cache = stackalloc Stock[cacheSize];
            for (int j = 0; j < cacheSize; j++) cache[j] = default;
            Unity.Mathematics.Random random = m_RandomSeed.GetRandom(unfilteredChunkIndex);
            for (int i = 0; i < m_SetupData.Length; i++)
            {
                m_SetupData.GetItem(i, out var buyer, out var targetSeeker);
                var candidates = new CandidateShortlist { CacheRank = Experiment == Trial.ShortlistRanks };
                int candidateLimit = CandidateLimit > 0 && (targetSeeker.m_PathfindParameters.m_PathfindFlags & PathfindFlags.SkipPathfind) != 0 ? 1 : CandidateLimit;
                Resource resource = targetSeeker.m_SetupQueueTarget.m_Resource;
                int amount = targetSeeker.m_SetupQueueTarget.m_Value;
                if ((targetSeeker.m_SetupQueueTarget.m_Flags & SetupTargetFlags.RequireTransport) != SetupTargetFlags.None && ownedVehicles.Length == 0)
                {
                    continue;
                }
                bool reuse = Experiment == Trial.BuyerConstants;
                bool haveWeight = false, havePrice = false, weightless = false, officeResource = false;
                float marketPrice = 0f;
                bool single = (Experiment == Trial.OnlineMinimum || Experiment == Trial.SearchBundle || pack) && candidateLimit == 1;
                Entity best = Entity.Null;
                float bestRank = 0, bestCost = 0;
                int remaining = Experiment == Trial.P10Economy
                    ? CandidateShortlist.ScanBudget(false, targetSeeker.m_PathfindParameters.m_PathfindFlags, sellers.Length) : -1;
                int offset = remaining > 0 ? targetSeeker.m_RandomSeed.GetRandom(unfilteredChunkIndex).NextInt(sellers.Length) : 0;
                int slot = 0;
                for (; slot < sellers.Length && remaining != 0; slot++)
                {
                    int j = CandidateShortlist.ScanIndex(offset, slot, sellers.Length);
                    Entity seller = sellers[j];
                    if (seller.Equals(buyer)) continue;
                    SellerProfile profile = profileCount > 0 ? profiles[j] : default;
                    if (!profile.Ready)
                    {
                        profile.Prefab = m_Prefabs[seller].m_Prefab;
                        profile.Outside = shared ? outsideChunk : m_OutsideConnections.HasComponent(seller);
                        profile.Cargo = shared ? cargoChunk : m_CargoTransportStations.HasComponent(seller);
                        profile.Storage = m_StorageCompanyDatas.HasComponent(profile.Prefab) && !profile.Cargo && !profile.Outside;
                        profile.Retail = shared ? retailChunk : m_ServiceAvailables.HasComponent(seller);
                        profile.Industry = m_IndustrialProcessDatas.HasComponent(profile.Prefab) && !profile.Retail && !profile.Storage;
                        profile.Inactive = ((shared ? buildingChunk : m_Buildings.HasComponent(seller)) && BuildingUtils.CheckOption(m_Buildings[seller], BuildingOption.Inactive)) ||
                            ((profile.Retail || profile.Industry) && (!m_PropertyRenters.HasComponent(seller) || m_PropertyRenters[seller].m_Property == Entity.Null));
                        profile.Ready = true;
                        if (profileCount > 0) profiles[j] = profile;
                    }
                    if (profile.Inactive) continue;
                    Entity prefab = profile.Prefab;
                    bool outsideConnection = profile.Outside;
                    bool cargoStation = profile.Cargo;
                    bool storageCompany = profile.Storage;
                    bool retail = profile.Retail;
                    bool industry = profile.Industry;
                    int requestCount = transfers.Length > 0 ? transfers[j].Length : 0;
                    if (!reuse || !haveWeight)
                    {
                        officeResource = EconomyUtils.IsOfficeResource(resource);
                        weightless = EconomyUtils.GetWeight(resource, m_ResourcePrefabs, ref m_ResourceDatas) == 0f;
                        haveWeight = true;
                    }
                    bool buildingUpkeep = (targetSeeker.m_SetupQueueTarget.m_Flags & SetupTargetFlags.BuildingUpkeep) != 0;
                    var flags = targetSeeker.m_SetupQueueTarget.m_Flags;
                    bool eligible = false;
                    if ((industry && (officeResource || (flags & SetupTargetFlags.Industrial) != 0)) ||
                        (retail && (flags & SetupTargetFlags.Commercial) != 0))
                    {
                        Resource output;
                        if (outputCount > 0 && outputs[j].Ready) output = outputs[j].Resources;
                        else
                        {
                            output = m_IndustrialProcessDatas[prefab].m_Output.m_Resource;
                            if (outputCount > 0) outputs[j] = new ImportMask { Ready = true, Resources = output };
                        }
                        eligible = (output & resource) != Resource.NoResource;
                    }
                    if (!eligible && (flags & SetupTargetFlags.Import) != SetupTargetFlags.None && (outsideConnection || cargoStation || storageCompany))
                    {
                        if (pack) imports++;
                        Resource stored;
                        if (maskCount > 0 && masks[j].Ready)
                        {
                            if (pack) maskHits++;
                            else TrialWork.Mark(4);
                            stored = masks[j].Resources;
                        }
                        else
                        {
                            StorageCompanyData data = m_StorageCompanyDatas[prefab];
                            if (upgrades.Length != 0)
                                UpgradeUtils.CombineStats(ref data, upgrades[j], ref targetSeeker.m_PrefabRef, ref m_StorageCompanyDatas);
                            stored = data.m_StoredResources;
                            if (maskCount > 0) masks[j] = new ImportMask { Ready = true, Resources = stored };
                        }
                        if ((stored & resource) != Resource.NoResource || (outsideConnection && weightless))
                        {
                            eligible = true;
                        }
                    }
                    if (!eligible || (!outsideConnection && buildingUpkeep && trips.Length > 0 && trips[j].Length > 0))
                    {
                        continue;
                    }
                    bool early = Experiment == Trial.EarlyCargo;
                    if (early && cargoStation && !retail &&
                        (((targetSeeker.m_SetupQueueTarget.m_Flags & SetupTargetFlags.RequireTransport) != 0 &&
                          (!m_TransportCompanyDatas.TryGetComponent(prefab, out var company) ||
                           ownedVehicles[j].Length >= company.m_MaxTransports)) ||
                         (trips.Length > 0 && trips[j].Length >= ResourcePathfindSetup.kCargoStationMaxTripNeededQueue)))
                        continue;
                    int available;
                    if (outsideConnection && weightless)
                    {
                        available = amount;
                    }
                    else
                    {
                        if (pack) stocks++;
                        if (cacheSize > 0 && cache[j].Valid && cache[j].Resource == resource)
                        {
                            if (pack) hits++;
                            else if (Experiment == Trial.SellerCache || Experiment == Trial.SearchBundle) TrialWork.Mark(2);
                            available = cache[j].Available;
                        }
                        else if (secondCount > 0 && second[j].Valid && second[j].Resource == resource)
                        {
                            if (pack) secondHits++;
                            available = second[j].Available;
                        }
                        else
                        {
                            int incoming = VehicleUtils.GetAllBuyingResourcesTrucks(seller, resource, ref m_DeliveryTrucks, ref m_GuestVehicleBufs, ref m_LayoutElementBufs);
                            available = EconomyUtils.GetResources(resource, m_Resources[seller]) - incoming;
                            if (secondCount > 0) second[j] = cache[j];
                            if (cacheSize > 0)
                                cache[j] = new Stock { Resource = resource, Available = available, Valid = true };
                        }
                        if (available <= 0 || (!outsideConnection && available < amount / 2))
                        {
                            continue;
                        }
                    }
                    float cost = 0f;
                    if (retail)
                    {
                        Price price = priceCount > 0 ? prices[j] : default;
                        if (!price.Ready)
                        {
                            int service = m_ServiceAvailables[seller].m_ServiceAvailable;
                            int maxService = math.max(1, m_ServiceCompanies[prefab].m_MaxService);
                            price.Multiplier = EconomyUtils.GetServicePriceMultiplier(service, maxService);
                            price.Penalty = 100f * math.saturate(1f - 2f * ((float)service / maxService));
                            price.Ready = true;
                            if (priceCount > 0) prices[j] = price;
                        }
                        if (!reuse || !havePrice)
                        {
                            marketPrice = EconomyUtils.GetMarketPrice(resource, m_ResourcePrefabs, ref m_ResourceDatas);
                            havePrice = true;
                        }
                        float buyCost = 0f;
                        if (quoteCount > 0) buyCost = BuyCost(seller, resource, quotes, j);
                        else if (m_TradeCosts.HasBuffer(seller))
                        {
                            buyCost = EconomyUtils.GetTradeCost(resource, m_TradeCosts[seller]).m_BuyCost;
                        }
                        float referencePrice = marketPrice * 0.5f;
                        float priceDelta = (marketPrice * (price.Multiplier - 1f) + buyCost - referencePrice) * (float)amount;
                        cost = (priceDelta + price.Penalty) * targetSeeker.m_PathfindParameters.m_Weights.money;
                    }
                    else
                    {
                        float availabilityRatio = math.min(1f, (float)available * 1f / (float)amount);
                        cost += 100f * (1f - availabilityRatio);
                        if (cargoStation)
                        {
                            if (!early && (targetSeeker.m_SetupQueueTarget.m_Flags & SetupTargetFlags.RequireTransport) != SetupTargetFlags.None)
                            {
                                if (!m_TransportCompanyDatas.HasComponent(prefab))
                                {
                                    continue;
                                }
                                TransportCompanyData transportCompanyData = m_TransportCompanyDatas[prefab];
                                if (ownedVehicles[j].Length >= transportCompanyData.m_MaxTransports)
                                {
                                    continue;
                                }
                            }
                            if (!early && trips.Length > 0 && trips[j].Length >= ResourcePathfindSetup.kCargoStationMaxTripNeededQueue)
                            {
                                continue;
                            }
                            cost += ResourcePathfindSetup.kCargoStationAmountBasedPenalty * (float)amount;
                            cost += ResourcePathfindSetup.kCargoStationPerRequestPenalty * (float)requestCount;
                        }
                        if (outsideConnection)
                        {
                            cost += ResourcePathfindSetup.kOutsideConnectionAmountBasedPenalty * (float)amount;
                            if (buildingUpkeep)
                            {
                                cost += (float)random.NextInt(300);
                            }
                        }
                        DynamicBuffer<TradeCost> costs = default;
                        bool lookup = Experiment == Trial.TradeLookup;
                        if (quoteCount > 0) cost += BuyCost(seller, resource, quotes, j) * amount * 0.01f;
                        else if (lookup ? m_TradeCosts.TryGetBuffer(seller, out costs) : m_TradeCosts.HasBuffer(seller))
                        {
                            if (!lookup) costs = m_TradeCosts[seller];
                            cost += EconomyUtils.GetTradeCost(resource, costs).m_BuyCost * (float)amount * 0.01f;
                        }
                    }
                    if (single)
                    {
                        if (pack) ranked++;
                        float rank = cost + targetSeeker.m_RandomSeed.GetRandom(seller.Index)
                            .NextFloat(targetSeeker.m_SetupQueueTarget.m_RandomCost);
                        if (best == Entity.Null || rank < bestRank)
                        {
                            best = seller;
                            bestRank = rank;
                            bestCost = cost;
                        }
                    }
                    else candidates.Consider(ref targetSeeker, seller, cost, candidateLimit, ref remaining);
                }
                skipped += sellers.Length - slot;
                if (single)
                {
                    if (best != Entity.Null)
                    {
                        if (pack) emitted++;
                        else TrialWork.Mark();
                        targetSeeker.FindTargets(best, bestCost);
                    }
                }
                else candidates.Emit(ref targetSeeker);
            }
            if (skipped > 0) TrialWork.Add(52, skipped);
            if (pack)
            {
                TrialWork.Add(6, stocks);
                TrialWork.Add(7, hits);
                TrialWork.Add(8, secondHits);
                TrialWork.Add(9, imports);
                TrialWork.Add(10, maskHits);
                TrialWork.Add(11, ranked);
                TrialWork.Add(12, emitted);
            }
        }

    }
}
