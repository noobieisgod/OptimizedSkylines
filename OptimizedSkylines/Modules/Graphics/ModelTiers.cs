#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Colossal.Mathematics;
using Colossal.Rendering;
using Game.Prefabs;
using Game.Rendering;
using Game.SceneFlow;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Groups = Colossal.Rendering.NativeBatchGroups<Game.Rendering.CullingData, Game.Rendering.GroupData, Game.Rendering.BatchData, Game.Rendering.InstanceData>;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class ModelTiers
    {
        private const MeshFlags BaseFlags = MeshFlags.Base | MeshFlags.MinBounds;
        private const BatchFlags Unsupported = BatchFlags.MotionVectors | BatchFlags.Animated | BatchFlags.Bones |
            BatchFlags.Outline | BatchFlags.Overlay | BatchFlags.BlendWeights | BatchFlags.CullVertices | BatchFlags.Hanging;

        private struct Tier
        {
            public Entity Entity;
            public MeshData Mesh;
            public int Indices, First, Count, Stock, Shadow, Adjusted;
            public bool Opaque;
            public int Submeshes => Mesh.m_SubMeshCount + ((Mesh.m_State & MeshFlags.Base) != 0 ? 1 : 0);
        }

        private struct Change
        {
            public string Asset;
            public int Group, TierIndex, FineIndices, CoarseIndices, Submeshes, Stock, Adjusted, Shadow;
            public float RootSize, BoundsDifference;
        }

        private static readonly List<Change> s_Changes = new List<Change>();
        private static int s_Considered, s_Validated, s_ChangedGroups;
        private static int s_AllGroups, s_Loading, s_Shape, s_ReadRoot, s_Opaque, s_Sized, s_Chain, s_SolidTiers;
        private static bool s_Warned;
        internal static bool Applied => s_Changes.Count != 0;

        internal static void Register(Harmony harmony)
        {
            if (!Phase13.ModelTiers) return;
            if (typeof(ManagedBatchSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d") ||
                typeof(Groups).Module.ModuleVersionId != new Guid("1219256e-74b8-46e2-a180-57dfc62132b3"))
            {
                Mod.Log.Warn("Model tier trial skipped on an unverified batch pipeline.");
                return;
            }
            HarmonyGuard.PatchMethod(harmony, typeof(ManagedBatchSystem), "OnUpdate", Type.EmptyTypes,
                transpiler: AccessTools.Method(typeof(ModelTiers), nameof(Inject)), tag: "ModelTiers");
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            var setter = AccessTools.Method(typeof(Groups), nameof(Groups.SetGroupData),
                new[] { typeof(int), typeof(GroupData) });
            var create = AccessTools.Method(typeof(ManagedBatchSystem), "CreateBatch");
            int i = code.FindIndex(c => c.Calls(setter));
            var locals = original.GetMethodBody().LocalVariables;
            if (i < 3 || code.Count(c => c.Calls(setter)) != 1 || code.Count(c => c.Calls(create)) != 1 ||
                code.FindIndex(c => c.Calls(create)) >= i || code[i].opcode != OpCodes.Call ||
                locals.Count < 3 || locals[0].LocalType != typeof(Groups) ||
                locals[2].LocalType != typeof(ManagedBatches<OptionalProperties>))
                throw new InvalidOperationException("Unexpected managed batch finalization.");
            code.Insert(i, new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[i]));
            code.Insert(i + 1, new CodeInstruction(OpCodes.Ldloc_2));
            code[i + 2].operand = AccessTools.Method(typeof(ModelTiers), nameof(FinalizeGroup));
            return code;
        }

        private static void FinalizeGroup(ref Groups groups, int groupIndex, GroupData group,
            ManagedBatchSystem system, ManagedBatches<OptionalProperties> managed)
        {
            groups.SetGroupData(groupIndex, group);
            var game = GameManager.instance;
            s_AllGroups++;
            if (!Phase13.ModelTiers || !Mod.GraphicsActive || game?.state != GameManager.State.Loading ||
                game.gameMode != Game.GameMode.Game) return;
            s_Loading++;
            if (group.m_MeshType != MeshType.Object ||
                group.m_Layer != MeshLayer.Default || group.m_LodCount == 0 || group.m_LodCount >= 16) return;
            s_Considered++;

            // The caller has completed group readers and populated every managed batch before stock merge.
            var batches = groups.GetBatchAccessor(groupIndex);
            Tier[] tiers;
            string asset;
            try
            {
                if (!ReadTiers(system, group, managed, batches, out tiers, out asset)) return;
            }
            catch (Exception error)
            {
                if (!s_Warned)
                {
                    s_Warned = true;
                    Mod.Log.Warn($"Model tier metadata unavailable for a batch group: {error.GetBaseException().Message}");
                }
                return;
            }
            s_Validated++;
            Apply(ref groups, groupIndex, batches, tiers, asset);
        }

        private static bool ReadTiers(ManagedBatchSystem system, GroupData group, ManagedBatches<OptionalProperties> managed,
            NativeBatchAccessor<BatchData> batches, out Tier[] tiers, out string asset)
        {
            tiers = null;
            asset = null;
            var entities = system.EntityManager;
            if (!entities.HasBuffer<LodMesh>(group.m_Mesh)) return false;
            var lods = entities.GetBuffer<LodMesh>(group.m_Mesh, true);
            if (lods.Length != group.m_LodCount || batches.Length < lods.Length + 1 || batches.Length > 16) return false;
            s_Shape++;
            var prefabs = system.World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabs == null || !ReadMesh(entities, prefabs, group.m_Mesh, out var root, out var prefab)) return false;
            s_ReadRoot++;
            if (!root.Opaque || root.Indices < (Phase13.Density ? 600 : 1500)) return false;
            s_Opaque++;
            var size = root.Mesh.m_Bounds.max - root.Mesh.m_Bounds.min;
            if (Phase13.Density ? math.any(size < .5f) || math.cmax(size) > 160f :
                math.any(size < new float3(3, 2, 3)) || math.cmax(size) > 64f) return false;
            s_Sized++;

            tiers = new Tier[lods.Length + 1];
            tiers[0] = root;
            asset = prefab.name ?? "";
            for (int i = 1; i < tiers.Length; i++)
                if (!ReadMesh(entities, prefabs, lods[i - 1].m_LodMesh, out tiers[i], out _)) return false;

            s_Chain++;
            int slot = 0, previous = -1;
            for (int i = tiers.Length - 1; i >= 0; i--)
            {
                ref var tier = ref tiers[i];
                tier.First = slot;
                tier.Count = tier.Submeshes;
                if (tier.Count <= 0 || tier.Count > batches.Length - slot) return false;
                for (int j = 0; j < tier.Count; j++, slot++)
                {
                    var batch = batches.GetBatchData(slot);
                    int index = batches.GetManagedBatchIndex(slot);
                    if (index < 0 || index >= managed.BatchCount || batch.m_LodIndex != i || batch.m_SubMeshIndex != j ||
                        (i == 0 ? batch.m_LodMesh != Entity.Null : batch.m_LodMesh != tier.Entity)) return false;
                    if (j == 0)
                    {
                        if (batch.m_MinLod <= previous) return false;
                        tier.Stock = tier.Adjusted = previous = batch.m_MinLod;
                        tier.Shadow = batch.m_ShadowLod;
                    }
                    else if (batch.m_MinLod != tier.Stock || batch.m_ShadowLod != tier.Shadow) return false;
                    if (tier.Opaque)
                    {
                        var generated = j == tier.Mesh.m_SubMeshCount ? GeneratedType.ObjectBase : GeneratedType.None;
                        tier.Opaque = managed.GetBatch(index) is CustomBatch custom &&
                            custom.sourceType == MeshType.Object && custom.sourceMeshEntity == tier.Entity &&
                            custom.generatedType == generated && (custom.sourceFlags & Unsupported) == 0 &&
                            (batch.m_RenderFlags & BatchRenderFlags.IsEnabled) != 0 &&
                            batch.m_ShadowCastingMode != (byte)ShadowCastingMode.ShadowsOnly && Opaque(custom.loadedMaterial);
                    }
                }
                if (tier.Opaque) s_SolidTiers++;
            }
            return slot == batches.Length;
        }

        private static bool ReadMesh(EntityManager entities, PrefabSystem prefabs, Entity mesh, out Tier tier, out RenderPrefab prefab)
        {
            tier = default;
            prefab = null;
            if (!entities.HasComponent<MeshData>(mesh) || !prefabs.TryGetPrefab(mesh, out prefab) || prefab == null ||
                !prefab.isBuiltin || !prefab.hasGeometryAsset) return false;
            var data = entities.GetComponentData<MeshData>(mesh);
            tier.Entity = mesh;
            tier.Mesh = data;
            tier.Indices = prefab.indexCount;
            // Impostor bounds describe a billboard. Leave that handoff at the authored threshold.
            tier.Opaque = (data.m_State & ~BaseFlags) == 0 && !prefab.isImpostor &&
                (data.m_DecalLayer & (DecalLayers.Vehicles | DecalLayers.Creatures)) == 0;
            return true;
        }

        private static bool Opaque(Material material) => material != null && material.renderQueue >= 0 && material.renderQueue < 2450 &&
            !material.IsKeywordEnabled("_ALPHATEST_ON") && !material.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT") &&
            !material.IsKeywordEnabled("COLOSSAL_GEOMETRY_DILATED") && !material.IsKeywordEnabled("COLOSSAL_GEOMETRY_TILING") &&
            (!material.HasProperty("_ZWrite") || material.GetFloat("_ZWrite") != 0f) &&
            (!material.HasProperty("_AlphaCutoffEnable") || material.GetFloat("_AlphaCutoffEnable") == 0f);

        private static void Apply(ref Groups groups, int group, NativeBatchAccessor<BatchData> batches, Tier[] tiers, string asset)
        {
            var root = tiers[0].Mesh.m_Bounds;
            float3 size = root.max - root.min;
            float largest = math.cmax(size);
            bool changed = false;
            for (int i = 0; i < tiers.Length - 1; i++)
            {
                ref var fine = ref tiers[i];
                ref var coarse = ref tiers[i + 1];
                if (!fine.Opaque || !coarse.Opaque || coarse.Count > fine.Count ||
                    (fine.Mesh.m_State & BaseFlags) != (coarse.Mesh.m_State & BaseFlags) ||
                    fine.Mesh.m_DecalLayer != coarse.Mesh.m_DecalLayer) continue;
                float error = math.max(
                    BoundsDifference(fine.Mesh.m_Bounds, coarse.Mesh.m_Bounds, size),
                    BoundsDifference(root, coarse.Mesh.m_Bounds, size));
                int shift = Phase13.Density ? DensityShift(fine.Indices, coarse.Indices, largest, error, fine.Stock) :
                    Promotion(fine.Indices, coarse.Indices, largest, error);
                fine.Adjusted = i == 0 ? Math.Min(255, fine.Stock + shift) :
                    AdjustedThreshold(fine.Stock, shift, tiers[i - 1].Stock, tiers[i - 1].Adjusted);
                if (fine.Adjusted <= fine.Stock) continue;

                for (int j = fine.First; j < fine.First + fine.Count; j++)
                {
                    var batch = batches.GetBatchData(j);
                    batch.m_MinLod = (byte)fine.Adjusted;
                    groups.SetBatchData(group, j, batch);
                }
                s_Changes.Add(new Change { Asset = asset, Group = group, TierIndex = i,
                    FineIndices = fine.Indices, CoarseIndices = coarse.Indices, Submeshes = fine.Count,
                    Stock = fine.Stock, Adjusted = fine.Adjusted, Shadow = fine.Shadow,
                    RootSize = largest, BoundsDifference = error });
                changed = true;
            }
            if (changed) s_ChangedGroups++;
        }

        private static float BoundsDifference(Bounds3 fine, Bounds3 coarse, float3 rootSize)
        {
            if (!math.all(math.isfinite(rootSize) & (rootSize > 0) &
                math.isfinite(fine.min) & math.isfinite(fine.max) & (fine.max > fine.min) &
                math.isfinite(coarse.min) & math.isfinite(coarse.max) & (coarse.max > coarse.min))) return float.PositiveInfinity;
            return math.cmax(math.max(math.abs(fine.min - coarse.min), math.abs(fine.max - coarse.max)) / rootSize);
        }

        private static int DensityShift(int fine, int coarse, float size, float error, int stock)
        {
            if (coarse < 120 || coarse * 4L > fine * 3L || fine - coarse < 300 ||
                !(size > 0f && size <= 160f && error >= 0f && error <= .08f)) return 0;
            // RenderingUtils.CalculateLod uses the exponent of (metres per reference pixel)^6.
            // shortcut: projected bounds estimate mesh density, verify silhouettes before any default change.
            for (int shift = Math.Min(8, 255 - stock); shift > 0; shift--)
            {
                double pixels = size * Math.Pow(2, (stock + shift - 128) / 6.0);
                if (pixels * pixels <= 9.0 * (coarse / 3) && pixels * error <= 1.5) return shift;
            }
            return 0;
        }

        private static int Promotion(int fine, int coarse, float size, float error)
        {
            // shortcut: axis-aligned silhouette bounds are only a proxy, validate authored transitions in street and skyline views.
            if (fine < 1500 || coarse < 240 || fine - (long)coarse < 900 || coarse * 5L > fine * 3L ||
                coarse * 16L < fine || !(size > 0f && size <= 64f && error >= 0f && error <= .08f)) return 0;
            return size <= 32f && error <= .035f && coarse * 2L <= fine && coarse * 10L >= fine ? 6 : 3;
        }

        private static int AdjustedThreshold(int stock, int shift, int finerStock, int finerAdjusted) =>
            Math.Min(stock + shift, finerAdjusted - Math.Min(3, finerStock - stock));

    }
}
#endif
