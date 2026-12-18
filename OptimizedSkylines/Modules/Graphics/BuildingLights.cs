#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Effects;
using Game.Prefabs;
using Game.Prefabs.Effects;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace OptimizedSkylines.Modules.Graphics
{
    // Only the renderer sees the compacted list. Effect indices, audio and ownership stay intact.
    internal static class BuildingLights
    {
        private static NativeParallelHashMap<int3, int> s_Groups;
        private static JobHandle s_Reader;
        private static World s_World;
        private static readonly Func<SystemBase, JobHandle> GetDependency =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));
        private static readonly Action<SystemBase, JobHandle> SetDependency =
            AccessTools.MethodDelegate<Action<SystemBase, JobHandle>>(AccessTools.PropertySetter(typeof(SystemBase), "Dependency"));

        internal static void Register(Harmony harmony) =>
            HarmonyGuard.PatchMethod(harmony, typeof(LightCullingSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(BuildingLights), nameof(Inject)));

        internal static void Clear()
        {
            if (!s_Groups.IsCreated) return;
            s_Reader.Complete();
            s_Groups.Dispose();
            s_Groups = default;
            s_World = null;
        }

        internal static void Prepare(World world)
        {
            Clear();
            if (!Phase10.Lights || !Mod.GraphicsActive) return;
            var manager = world.EntityManager;
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<BuildingData>(),
                ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<Effect>());
            using var buildings = query.ToEntityArray(Allocator.Temp);
            var groups = new Dictionary<int3, int>();
            foreach (var prefab in buildings)
            {
                if (!prefabs.TryGetPrefab<BuildingPrefab>(prefab, out var building) || !building.isBuiltin)
                    continue;
                var effects = manager.GetBuffer<Effect>(prefab, true);
                for (int i = 0; i < effects.Length; i++)
                {
                    Effect first = effects[i];
                    var key = new int3(prefab.Index, prefab.Version, i);
                    if (groups.ContainsKey(key) || !Fixed(first) ||
                        !manager.HasComponent<LightEffectData>(first.m_Effect) ||
                        !prefabs.TryGetPrefab<EffectPrefab>(first.m_Effect, out var effect) || !effect.isBuiltin ||
                        effect.GetComponent<LightEffect>()?.m_Type != Game.Rendering.LightType.Point)
                        continue;
                    float radius = math.min(3f, manager.GetComponentData<LightEffectData>(first.m_Effect).m_Range * .25f);
                    int count = 1;
                    for (int j = i + 1; j < effects.Length && count < 4; j++)
                    {
                        Effect other = effects[j];
                        var candidate = new int3(prefab.Index, prefab.Version, j);
                        if (other.m_Effect != first.m_Effect || !Fixed(other) || other.m_ParentMesh != first.m_ParentMesh ||
                            math.any(first.m_Scale != other.m_Scale) || first.m_Intensity != other.m_Intensity ||
                            math.distancesq(first.m_Position, other.m_Position) > radius * radius ||
                            groups.ContainsKey(candidate)) continue;
                        groups[key] = i;
                        groups.Add(candidate, i);
                        count++;
                    }
                }
            }
            Mod.Log.Info($"Phase 10 clustered building light slots={groups.Count}");
            if (groups.Count == 0) return;
            s_Groups = new NativeParallelHashMap<int3, int>(groups.Count, Allocator.Persistent);
            foreach (var pair in groups) s_Groups.TryAdd(pair.Key, pair.Value);
            s_World = world;
        }

        private static bool Fixed(Effect e) =>
            e.m_BoneIndex.x < 0 && e.m_AnimationIndex < 0 && !e.m_Procedural;

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                m.Name == "Schedule" && m.GetGenericArguments()[0].Name == "LightCullingJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (AccessTools.Field(job, "m_EnabledEffectData")?.FieldType != typeof(NativeList<EnabledEffectData>))
                return code;
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call));
            call.operand = typeof(Hook<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static class Hook<T> where T : struct, IJobParallelForDefer
        {
            private static readonly AccessTools.StructFieldRef<T, NativeList<EnabledEffectData>> Data =
                AccessTools.StructFieldRefAccess<T, NativeList<EnabledEffectData>>("m_EnabledEffectData");

            public static JobHandle Schedule(T job, NativeList<EnabledEffectData> list, int batch,
                JobHandle dependency, LightCullingSystem system)
            {
                if (Diagnostics.RuntimeOptions.HoldNightLights || system.World != s_World || !s_Groups.IsCreated || !Mod.GraphicsActive)
                    return job.Schedule(list, batch, dependency);
                var output = new NativeList<EnabledEffectData>(Allocator.TempJob);
                var refs = system.GetComponentLookup<PrefabRef>(true);
                var merge = new Merge { Source = list, Result = output, Prefabs = refs, Groups = s_Groups };
                s_Reader = merge.Schedule(JobHandle.CombineDependencies(dependency, GetDependency(system)));
                SetDependency(system, s_Reader);
                Data(ref job) = output;
                return output.Dispose(job.Schedule(output, batch, s_Reader));
            }
        }

        [BurstCompile]
        private struct Merge : IJob
        {
            [ReadOnly] public NativeList<EnabledEffectData> Source;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public NativeParallelHashMap<int3, int> Groups;
            public NativeList<EnabledEffectData> Result;

            public void Execute()
            {
                const EnabledEffectFlags required = EnabledEffectFlags.IsEnabled | EnabledEffectFlags.IsLight;
                const EnabledEffectFlags exclude = EnabledEffectFlags.RandomTransform | EnabledEffectFlags.RandomColor |
                    EnabledEffectFlags.DynamicTransform | EnabledEffectFlags.TempOwner | EnabledEffectFlags.Deleted;
                var indices = new NativeHashMap<int3, int>(128, Allocator.Temp);
                int removed = 0;
                for (int i = 0; i < Source.Length; i++)
                {
                    var item = Source[i];
                    if ((item.m_Flags & required) != required || item.m_Intensity == 0f) continue;
                    if ((item.m_Flags & exclude) == 0 && Prefabs.TryGetComponent(item.m_Owner, out var owner) &&
                        Groups.TryGetValue(new int3(owner.m_Prefab.Index, owner.m_Prefab.Version, item.m_EffectIndex), out int group))
                    {
                        var key = new int3(item.m_Owner.Index, item.m_Owner.Version, group);
                        if (indices.TryGetValue(key, out int slot))
                        {
                            var first = Result[slot];
                            if (first.m_Prefab == item.m_Prefab && first.m_Intensity > 0 && item.m_Intensity > 0)
                            {
                                float total = first.m_Intensity + item.m_Intensity;
                                first.m_Position = math.lerp(first.m_Position, item.m_Position, item.m_Intensity / total);
                                first.m_Intensity = total;
                                Result[slot] = first;
                                removed++;
                                continue;
                            }
                        }
                        else indices.Add(key, Result.Length);
                    }
                    Result.Add(item);
                }
                TrialWork.Add(24, indices.Count);
                TrialWork.Add(25, removed);
                indices.Dispose();
            }
        }
    }
}
#endif
