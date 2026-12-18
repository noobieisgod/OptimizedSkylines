#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Colossal.Mathematics;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Groups = Colossal.Rendering.NativeBatchGroups<Game.Rendering.CullingData, Game.Rendering.GroupData, Game.Rendering.BatchData, Game.Rendering.InstanceData>;
using Instances = Colossal.Rendering.NativeBatchInstances<Game.Rendering.CullingData, Game.Rendering.GroupData, Game.Rendering.BatchData, Game.Rendering.InstanceData>;
using MeshData = Game.Prefabs.MeshData;
using MeshFlags = Game.Prefabs.MeshFlags;
using ObjectTransform = Game.Objects.Transform;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class FacadeOcclusion
    {
        private const int Width = 160, Height = 90, Cells = Width * Height, TriangleBudget = 32768;
        private struct SolidBatch
        {
            public Entity Source;
            public uint Placeholder;
        }
        private static NativeList<SolidBatch> s_Solids;
        private static World s_World;
        private static NativeArray<float> s_Grid;
        private static JobHandle s_Fence;
        private static float4x4 s_Projection;
        private static float3 s_Eye;
        private static int s_Frame = -1, s_Camera;
        private static uint s_Layers;

        private enum Counter
        {
            PrepareData, PrepareCamera, PrepareTools, PrepareNearClip,
            RasterFrames, RasterWithCoverage, RasterNearbyGroups, RasterEligibleInstances,
            RasterResidentMeshes, RasterTrianglesRead, RasterTrianglesCovered,
            CameraNoGrid, CameraProjection, CameraId, CameraSlice, CameraMask, CameraFrame, CameraEye, CameraAccepted,
            FilterEmptyGrid, FilterOutputShape, FilterZeroTests, FilterWithTests, FilterGroupOffset, FilterObjectGroups,
            FilterEmptyRanges, FilterRangeShape, FilterVisibleSpan, FilterInvalidIds, FilterTested, FilterWouldHideReferences,
            Count
        }

        private struct SurveyData
        {
            private unsafe struct Storage { public fixed long Values[(int)Counter.Count]; }
            private static readonly SharedStatic<Storage> s_Counts = SharedStatic<Storage>.GetOrCreate<SurveyData>();

            internal static unsafe void Add(Counter counter, int count = 1)
            {
                if (count <= 0) return;
                fixed (long* values = s_Counts.Data.Values) Interlocked.Add(ref values[(int)counter], count);
            }

            internal static unsafe long Take(Counter counter)
            {
                fixed (long* values = s_Counts.Data.Values) return Interlocked.Exchange(ref values[(int)counter], 0);
            }
        }

        private static readonly Func<SystemBase, JobHandle> Dependencies =
            AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));
        private static readonly Action<SystemBase, JobHandle> SetDependency =
            AccessTools.MethodDelegate<Action<SystemBase, JobHandle>>(AccessTools.PropertySetter(typeof(SystemBase), "Dependency"));

        internal static void Register(Harmony harmony)
        {
            if (typeof(BatchManagerSystem).Module.ModuleVersionId != new Guid("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d")) return;
            if (!HarmonyGuard.PatchMethod(harmony, typeof(BatchManagerSystem), "OnPerformCulling",
                new[] { typeof(BatchRendererGroup), typeof(BatchCullingContext), typeof(BatchCullingOutput), typeof(IntPtr) },
                transpiler: AccessTools.Method(typeof(FacadeOcclusion), nameof(Inject)))) return;
            if (!HarmonyGuard.PatchMethod(harmony, typeof(BatchMeshSystem), "AddBatch", new[] { typeof(CustomBatch), typeof(int) },
                postfix: AccessTools.Method(typeof(FacadeOcclusion), nameof(Materials)))) return;
            HarmonyGuard.PatchMethod(harmony, typeof(CompleteRenderingSystem), "OnUpdate",
                postfix: AccessTools.Method(typeof(FacadeOcclusion), nameof(Prepare)));
        }

        internal static void FinishCameraJobs() => s_Fence.Complete();

        internal static void Clear()
        {
            s_Frame = -1;
            FinishCameraJobs();
            s_Fence = default;
            if (s_Grid.IsCreated) s_Grid.Dispose();
            if (s_Solids.IsCreated) s_Solids.Dispose();
            s_World = null;
        }

        // Stock AddBatch registers the placeholder ID and completes loading-state readers before reusing a slot.
        private static void Materials(BatchMeshSystem __instance, CustomBatch batch, int batchIndex)
        {
            if (s_World != __instance.World)
            {
                Clear();
                s_World = __instance.World;
                s_Solids = new NativeList<SolidBatch>(Allocator.Persistent);
            }
            if (batchIndex >= s_Solids.Length) s_Solids.Resize(batchIndex + 1, NativeArrayOptions.ClearMemory);
            const BatchFlags skip = BatchFlags.Animated | BatchFlags.Bones | BatchFlags.Outline | BatchFlags.Overlay |
                BatchFlags.BlendWeights | BatchFlags.CullVertices | BatchFlags.Hanging;
            s_Solids[batchIndex] = batch.sourceType == MeshType.Object && batch.sourceSubMeshIndex == 0 &&
                batch.generatedType == GeneratedType.None && (batch.sourceFlags & skip) == 0 && Solid(batch.loadedMaterial)
                ? new SolidBatch { Source = batch.sourceMeshEntity, Placeholder = batch.meshID.value } : default;
        }

        private static bool Resident(MeshLoadingState state, uint id, uint placeholder) =>
            (state == MeshLoadingState.Complete || state == MeshLoadingState.Obsolete) && id != 0 && id != placeholder;

        private static bool Solid(Material m) => m != null && m.renderQueue >= 0 && m.renderQueue < 2450 &&
            !m.IsKeywordEnabled("_ALPHATEST_ON") && !m.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT") &&
            !m.IsKeywordEnabled("COLOSSAL_GEOMETRY_DILATED") && !m.IsKeywordEnabled("COLOSSAL_GEOMETRY_TILING") &&
            (!m.HasProperty("_ZWrite") || m.GetFloat("_ZWrite") != 0f) &&
            (!m.HasProperty("_AlphaCutoffEnable") || m.GetFloat("_AlphaCutoffEnable") == 0f);

        private static void Prepare(CompleteRenderingSystem __instance)
        {
            s_Frame = -1;
            bool survey = Phase13.Survey;
            if (survey ? Phase13.ProbeFrame < 0 : !Phase12.Occlusion) return;
            if (!Mod.GraphicsActive || s_World != __instance.World || !s_Solids.IsCreated)
            {
                if (survey) SurveyData.Add(Counter.PrepareData);
                return;
            }
            var world = __instance.World;
            var tools = world.GetExistingSystemManaged<ToolSystem>();
            var camera = world.GetExistingSystemManaged<CameraUpdateSystem>()?.activeViewer?.camera;
            if (camera == null || camera.orthographic || camera.stereoEnabled || camera.cameraType != CameraType.Game)
            {
                if (survey) SurveyData.Add(Counter.PrepareCamera);
                return;
            }
            if (!(tools?.activeTool is DefaultToolSystem) || tools.activeInfoview != null || tools.actionMode != Game.GameMode.Game)
            {
                if (survey) SurveyData.Add(Counter.PrepareTools);
                return;
            }
            if (camera.nearClipPlane > 2f)
            {
                if (survey) SurveyData.Add(Counter.PrepareNearClip);
                return;
            }
            if (!s_Grid.IsCreated) s_Grid = new NativeArray<float>(Cells + 1, Allocator.Persistent);
            s_Projection = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix;
            s_Eye = camera.transform.position;
            s_Camera = camera.GetInstanceID();
            s_Layers = (uint)camera.cullingMask;
            var manager = world.GetExistingSystemManaged<BatchManagerSystem>();
            var meshes = world.GetExistingSystemManaged<BatchMeshSystem>();
            if (survey && (manager == null || meshes == null))
            {
                SurveyData.Add(Counter.PrepareData);
                return;
            }
            var build = new Raster
            {
                Grid = s_Grid, Solids = s_Solids, Eye = s_Eye, Projection = s_Projection, Layers = camera.cullingMask, Survey = survey,
                Loading = meshes.GetLoadingState(out var streaming),
                Groups = manager.GetNativeBatchGroups(true, out var groups),
                Instances = manager.GetNativeBatchInstances(true, out var instances),
                Buildings = __instance.GetComponentLookup<Game.Buildings.Building>(true),
                Destroyed = __instance.GetComponentLookup<Game.Common.Destroyed>(true),
                Construction = __instance.GetComponentLookup<Game.Objects.UnderConstruction>(true),
                Transforms = __instance.GetComponentLookup<ObjectTransform>(true),
                Interpolated = __instance.GetComponentLookup<InterpolatedTransform>(true),
                Prefabs = __instance.GetComponentLookup<PrefabRef>(true),
                Parts = __instance.GetBufferLookup<SubMesh>(true),
                Variants = __instance.GetBufferLookup<MeshGroup>(true),
                Ranges = __instance.GetBufferLookup<SubMeshGroup>(true),
                Meshes = __instance.GetComponentLookup<MeshData>(true),
                Shared = __instance.GetComponentLookup<SharedMeshData>(true),
                Vertices = __instance.GetBufferLookup<MeshVertex>(true),
                Indices = __instance.GetBufferLookup<MeshIndex>(true)
            };
            s_Fence = build.Schedule(JobHandle.CombineDependencies(Dependencies(__instance), s_Fence,
                JobHandle.CombineDependencies(groups, instances, streaming)));
            meshes.AddLoadingStateReader(s_Fence);
            manager.AddNativeBatchGroupsReader(s_Fence);
            manager.AddNativeBatchInstancesReader(s_Fence);
            SetDependency(__instance, s_Fence);
            s_Frame = Time.frameCount;
        }

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m &&
                m.DeclaringType == typeof(IJobParallelForExtensions) && m.Name == "Schedule" && m.IsGenericMethod &&
                m.GetGenericArguments()[0].Name == "BatchCullingJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (job.DeclaringType != typeof(BatchManagerSystem) ||
                AccessTools.Field(job, "m_NativeBatchGroups")?.FieldType != typeof(Groups) ||
                AccessTools.Field(job, "m_NativeBatchInstances")?.FieldType != typeof(Instances) ||
                AccessTools.Field(job, "m_CullingOutput")?.FieldType != typeof(BatchCullingOutput))
                throw new InvalidOperationException("Unexpected batch culling job.");
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(call));
            call.operand = typeof(Hook<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static Counter CameraGate(BatchCullingContext context)
        {
            if (s_Frame < 0) return Counter.CameraNoGrid;
            if (context.projectionType != BatchCullingProjectionType.Perspective || context.cullingSplits.Length != 1)
                return Counter.CameraProjection;
            if (context.viewID.GetInstanceID() != s_Camera) return Counter.CameraId;
            if (context.viewID.GetSliceIndex() != 0) return Counter.CameraSlice;
            if ((context.cullingLayerMask & s_Layers) != s_Layers) return Counter.CameraMask;
            if (s_Frame != Time.frameCount) return Counter.CameraFrame;
            return math.all((float3)context.lodParameters.cameraPosition == s_Eye) ? Counter.CameraAccepted : Counter.CameraEye;
        }

        private static class Hook<T> where T : struct, IJobParallelFor
        {
            private static readonly AccessTools.StructFieldRef<T, Groups> Batches =
                AccessTools.StructFieldRefAccess<T, Groups>("m_NativeBatchGroups");
            private static readonly AccessTools.StructFieldRef<T, Instances> Objects =
                AccessTools.StructFieldRefAccess<T, Instances>("m_NativeBatchInstances");
            private static readonly AccessTools.StructFieldRef<T, BatchCullingOutput> Commands =
                AccessTools.StructFieldRefAccess<T, BatchCullingOutput>("m_CullingOutput");

            public static JobHandle Schedule(T job, int count, int size, JobHandle dependency, BatchCullingContext context)
            {
                var stock = job.Schedule(count, size, dependency);
                if (context.viewType != BatchCullingViewType.Camera) return stock;
                bool survey = Phase13.Survey;
                if (survey && Phase13.ProbeFrame < 0) return stock;
                var gate = CameraGate(context);
                if (survey) SurveyData.Add(gate);
                if (gate != Counter.CameraAccepted) return stock;
                if (!survey) TrialWork.Add(117, 1);
                var filter = new Filter
                {
                    Output = Commands(ref job), Groups = Batches(ref job), Instances = Objects(ref job),
                    Projection = s_Projection, Grid = s_Grid, Survey = survey
                };
                s_Fence = filter.Schedule(JobHandle.CombineDependencies(stock, s_Fence));
                return s_Fence;
            }
        }

        [BurstCompile]
        private struct Raster : IJob
        {
            public NativeArray<float> Grid;
            public float4x4 Projection;
            public float3 Eye;
            public int Layers;
            public bool Survey;
            [ReadOnly] public Groups Groups;
            [ReadOnly] public Instances Instances;
            [ReadOnly] public NativeList<SolidBatch> Solids;
            [ReadOnly] public NativeList<MeshLoadingState> Loading;
            [ReadOnly] public ComponentLookup<Game.Buildings.Building> Buildings;
            [ReadOnly] public ComponentLookup<Game.Common.Destroyed> Destroyed;
            [ReadOnly] public ComponentLookup<Game.Objects.UnderConstruction> Construction;
            [ReadOnly] public ComponentLookup<ObjectTransform> Transforms;
            [ReadOnly] public ComponentLookup<InterpolatedTransform> Interpolated;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public BufferLookup<SubMesh> Parts;
            [ReadOnly] public BufferLookup<MeshGroup> Variants;
            [ReadOnly] public BufferLookup<SubMeshGroup> Ranges;
            [ReadOnly] public ComponentLookup<MeshData> Meshes;
            [ReadOnly] public ComponentLookup<SharedMeshData> Shared;
            [ReadOnly] public BufferLookup<MeshVertex> Vertices;
            [ReadOnly] public BufferLookup<MeshIndex> Indices;

            public void Execute()
            {
                for (int i = 0; i < Cells; i++) Grid[i] = 0;
                int triangles = 0, budget = TriangleBudget, pixels = 128 * 1024;
                int nearby = 0, eligible = 0, resident = 0;
                int count = Instances.GetActiveGroupCount();
                for (int i = 0; i < count && budget > 0 && pixels > 0; i++)
                {
                    int g = Instances.GetGroupIndex(i);
                    var group = Groups.GetGroupData(g);
                    if (group.m_MeshType != MeshType.Object || group.m_Layer != MeshLayer.Default ||
                        (group.m_RenderFlags & BatchRenderFlags.IsEnabled) == 0 || Groups.GetMergedGroupCount(g) != 0) continue;
                    Instances.GetBounds(g, out var center, out var extents);
                    if (math.any(math.abs(center - Eye) > extents + 220f)) continue;
                    if (Survey) nearby++;
                    if (!Meshes.TryGetComponent(group.m_Mesh, out var root) || !Static(root)) continue;
                    float3 size = root.m_Bounds.max - root.m_Bounds.min;
                    if (size.y < 6 || math.max(size.x, size.z) < 8) continue;

                    var culling = Instances.GetCullingAccessor(g);
                    int n = Instances.GetInstanceCount(g);
                    for (int j = 0; j < n && budget > 0 && pixels > 0; j++)
                    {
                        var c = culling.Get(j);
                        var range = c.lodRange;
                        if (c.isHidden || c.isFading || range.x + 1 != range.y || c.lodFade.z != 255 ||
                            range.x > group.m_LodCount || math.any(c.m_Bounds.min > Eye + 220f) ||
                            math.any(c.m_Bounds.max < Eye - 220f)) continue;
                        var clip = math.mul(Projection, new float4(MathUtils.Center(c.m_Bounds), 1));
                        if (clip.w < 1 || math.any(math.abs(clip.xy) > clip.w + math.cmax(size) * 2f)) continue;
                        if (!Matrix(Instances.GetInstanceData(g, j), group.m_Mesh, out var matrix)) continue;
                        if (Survey) eligible++;
                        var batches = Groups.GetBatchAccessor(g);
                        for (int k = 0; k < batches.Length; k++)
                        {
                            var batch = batches.GetBatchData(k);
                            if (batch.m_LodIndex != group.m_LodCount - range.x || batch.m_SubMeshIndex != 0 ||
                                (batch.m_RenderFlags & BatchRenderFlags.IsEnabled) == 0 || (Layers & (1 << batch.m_Layer)) == 0 ||
                                batch.m_ShadowCastingMode == (byte)ShadowCastingMode.ShadowsOnly) continue;
                            int index = batches.GetManagedBatchIndex(k);
                            if ((uint)index >= Solids.Length || index >= Loading.Length) break;
                            var solid = Solids[index];
                            Entity lod = batch.m_LodMesh == Entity.Null ? group.m_Mesh : batch.m_LodMesh;
                            if (solid.Source != lod) break;
                            batches.GetRenderData(k, out var id, out _, out int subMesh);
                            if (subMesh == 0 && Resident(Loading[index], id.value, solid.Placeholder))
                            {
                                if (Survey) resident++;
                                triangles += Draw(lod, matrix, ref budget, ref pixels);
                            }
                            break;
                        }
                    }
                }
                Grid[Cells] = triangles;
                if (Survey)
                {
                    SurveyData.Add(Counter.RasterFrames);
                    if (triangles != 0) SurveyData.Add(Counter.RasterWithCoverage);
                    SurveyData.Add(Counter.RasterNearbyGroups, nearby);
                    SurveyData.Add(Counter.RasterEligibleInstances, eligible);
                    SurveyData.Add(Counter.RasterResidentMeshes, resident);
                    SurveyData.Add(Counter.RasterTrianglesRead, TriangleBudget - budget);
                    SurveyData.Add(Counter.RasterTrianglesCovered, triangles);
                }
                else TrialWork.Add(118, triangles);
            }

            private static bool Static(MeshData mesh) =>
                (mesh.m_State & ~(MeshFlags.Base | MeshFlags.MinBounds)) == 0;

            private bool Matrix(Game.Rendering.InstanceData instance, Entity mesh, out float4x4 matrix)
            {
                matrix = default;
                var e = instance.m_Entity;
                if (!Buildings.HasComponent(e) || Destroyed.HasComponent(e) || Construction.HasComponent(e) || Interpolated.HasComponent(e) ||
                    !Transforms.TryGetComponent(e, out var t) || !Prefabs.TryGetComponent(e, out var prefab) ||
                    !Parts.TryGetBuffer(prefab.m_Prefab, out var parts)) return false;
                int index = instance.m_MeshIndex;
                if (Variants.TryGetBuffer(e, out var variants) && instance.m_MeshGroup < variants.Length &&
                    Ranges.TryGetBuffer(prefab.m_Prefab, out var ranges))
                {
                    int variant = variants[instance.m_MeshGroup].m_SubMeshGroup;
                    if (variant >= ranges.Length) return false;
                    index += ranges[variant].m_SubMeshRange.x;
                }
                if ((uint)index >= (uint)parts.Length) return false;
                var part = parts[index];
                if (part.m_SubMesh != mesh || (part.m_Flags & (SubMeshFlags.IsStackStart | SubMeshFlags.IsStackMiddle |
                    SubMeshFlags.IsStackEnd | SubMeshFlags.DefaultMissingMesh)) != 0) return false;
                if ((part.m_Flags & SubMeshFlags.HasTransform) != 0)
                {
                    t.m_Position += math.rotate(t.m_Rotation, part.m_Position);
                    t.m_Rotation = math.mul(t.m_Rotation, part.m_Rotation);
                }
                matrix = math.mul(Projection, new float4x4(t.m_Rotation, t.m_Position));
                return true;
            }

            private int Draw(Entity lod, float4x4 matrix, ref int budget, ref int pixels)
            {
                if (!Meshes.TryGetComponent(lod, out var data) || !Static(data) ||
                    data.m_SubMeshCount != 1 || !Shared.TryGetComponent(lod, out var shared) ||
                    !Vertices.TryGetBuffer(shared.m_Mesh, out var vertices) ||
                    !Indices.TryGetBuffer(shared.m_Mesh, out var indices)) return 0;
                int drawn = 0;
                for (int i = 0; i + 2 < indices.Length && budget > 0 && pixels > 0; i += 3)
                {
                    budget--;
                    int ia = indices[i].m_Index, ib = indices[i + 1].m_Index, ic = indices[i + 2].m_Index;
                    if ((uint)ia >= vertices.Length || (uint)ib >= vertices.Length || (uint)ic >= vertices.Length) continue;
                    float4 a = math.mul(matrix, new float4(vertices[ia].m_Vertex, 1));
                    float4 b = math.mul(matrix, new float4(vertices[ib].m_Vertex, 1));
                    float4 c = math.mul(matrix, new float4(vertices[ic].m_Vertex, 1));
                    if (math.min(a.w, math.min(b.w, c.w)) <= 2f) continue;
                    if (Triangle(Grid, Screen(a), Screen(b), Screen(c), math.max(a.w, math.max(b.w, c.w)), ref pixels)) drawn++;
                }
                return drawn;
            }
        }

        private static float2 Screen(float4 p) => (p.xy / p.w * 0.5f + 0.5f) * new float2(Width, Height);

        // A tile counts only if its worst corner passes all three clockwise edges.
        private static float3 Edge(float2 a, float2 b)
        {
            float2 normal = new float2(b.y - a.y, a.x - b.x);
            return new float3(normal, -math.dot(normal, a) - 0.5f * math.csum(math.abs(normal)) - 0.001f);
        }

        private static bool Triangle(NativeArray<float> grid, float2 a, float2 b, float2 c, float far, ref int pixels)
        {
            float2 lo = math.max(0, math.min(a, math.min(b, c)));
            float2 hi = math.min(new float2(Width, Height), math.max(a, math.max(b, c)));
            if (!math.all(hi - lo >= 1f) || !math.isfinite(far) || far <= 0) return false;
            float3 ab = Edge(a, b), bc = Edge(b, c), ca = Edge(c, a);
            if (!(math.dot(ab, new float3(c, 1)) > 0f)) return false;
            int2 min = (int2)math.ceil(lo), max = (int2)hi;
            pixels -= (max.x - min.x) * (max.y - min.y);
            bool written = false;
            for (int y = min.y; y < max.y; y++)
            for (int x = min.x; x < max.x; x++)
            {
                float3 p = new float3(x + 0.5f, y + 0.5f, 1);
                if (!(math.dot(ab, p) > 0 && math.dot(bc, p) > 0 && math.dot(ca, p) > 0)) continue;
                int i = y * Width + x;
                if (grid[i] == 0 || grid[i] > far) grid[i] = far;
                written = true;
            }
            return written;
        }

        [BurstCompile]
        private struct Filter : IJob
        {
            public BatchCullingOutput Output;
            public float4x4 Projection;
            public bool Survey;
            [ReadOnly] public Groups Groups;
            [ReadOnly] public Instances Instances;
            [ReadOnly] public NativeArray<float> Grid;

            public void Execute()
            {
                if (Grid[Cells] == 0 || Output.drawCommands.Length != 1)
                {
                    if (Survey) SurveyData.Add(Grid[Cells] == 0 ? Counter.FilterEmptyGrid : Counter.FilterOutputShape);
                    return;
                }
                var output = Output.drawCommands[0];
                int offset = 0, tested = 0, hidden = 0;
                int objectGroups = 0, groupOffset = 0;
                RangeEvidence ranges = default;
                int count = Instances.GetActiveGroupCount();
                for (int i = 0; i < count && tested < 65536; i++)
                {
                    int g = Instances.GetGroupIndex(i);
                    var group = Groups.GetGroupData(g);
                    if ((group.m_RenderFlags & BatchRenderFlags.IsEnabled) == 0) continue;
                    int start = offset;
                    offset += Groups.GetBatchCount(g);
                    if (offset > output.drawRangeCount || offset > output.drawCommandCount)
                    {
                        groupOffset = 1;
                        break;
                    }
                    if (group.m_MeshType != MeshType.Object ||
                        (group.m_Layer != MeshLayer.Default && group.m_Layer != MeshLayer.Moving)) continue;
                    var culling = Instances.GetCullingAccessor(g);
                    if (Survey)
                    {
                        objectGroups++;
                        VisitRanges(output, culling, Grid, Projection, start, offset, ref tested, ref hidden, true, ref ranges);
                    }
                    else Compact(output, culling, Grid, Projection, start, offset, ref tested, ref hidden);
                }
                if (Survey)
                {
                    // These counts pair each callback with its own grid before the next raster can clear it.
                    SurveyData.Add(tested == 0 ? Counter.FilterZeroTests : Counter.FilterWithTests);
                    SurveyData.Add(Counter.FilterGroupOffset, groupOffset);
                    SurveyData.Add(Counter.FilterObjectGroups, objectGroups);
                    SurveyData.Add(Counter.FilterEmptyRanges, ranges.Empty);
                    SurveyData.Add(Counter.FilterRangeShape, ranges.Shape);
                    SurveyData.Add(Counter.FilterVisibleSpan, ranges.Span);
                    SurveyData.Add(Counter.FilterInvalidIds, ranges.Ids);
                    SurveyData.Add(Counter.FilterTested, tested);
                    SurveyData.Add(Counter.FilterWouldHideReferences, hidden);
                }
                else
                {
                    TrialWork.Add(119, tested);
                    TrialWork.Add(120, hidden);
                }
            }
        }

        private struct RangeEvidence
        {
            internal int Empty, Shape, Span, Ids;
        }

        private static void Compact(BatchCullingOutputDrawCommands output,
            Colossal.Rendering.NativeCullingAccessor<Game.Rendering.CullingData> culling, NativeArray<float> grid,
            float4x4 projection, int start, int end, ref int tested, ref int hidden)
        {
            RangeEvidence evidence = default;
            VisitRanges(output, culling, grid, projection, start, end, ref tested, ref hidden, false, ref evidence);
        }

        private static unsafe void VisitRanges(BatchCullingOutputDrawCommands output,
            Colossal.Rendering.NativeCullingAccessor<Game.Rendering.CullingData> culling, NativeArray<float> grid,
            float4x4 projection, int start, int end, ref int tested, ref int hidden, bool countOnly, ref RangeEvidence evidence)
        {
            uint last = uint.MaxValue, kept = 0;
            for (int b = start; b < end; b++)
            {
                ref var range = ref output.drawRanges[b];
                if (range.drawCommandsCount != 1 || range.drawCommandsBegin != b)
                {
                    if (countOnly)
                    {
                        if (range.drawCommandsCount == 0) evidence.Empty++;
                        else evidence.Shape++;
                    }
                    continue;
                }
                ref var cmd = ref output.drawCommands[b];
                if (cmd.visibleCount > culling.Length || cmd.visibleOffset > output.visibleInstanceCount ||
                    cmd.visibleCount > output.visibleInstanceCount - cmd.visibleOffset)
                {
                    if (countOnly) evidence.Span++;
                    continue;
                }
                // Stock shares one sorted index list between all submeshes of a given LOD.
                if (last != cmd.visibleOffset)
                {
                    last = cmd.visibleOffset;
                    int* ids = output.visibleInstances + last;
                    kept = 0;
                    for (int j = 0; j < cmd.visibleCount; j++)
                    {
                        int index = ids[j];
                        if ((uint)index < culling.Length && tested < 65536)
                        {
                            tested++;
                            if (Hidden(grid, projection, culling.Get(index).m_Bounds)) continue;
                        }
                        else if (countOnly && (uint)index >= culling.Length) evidence.Ids++;
                        if (!countOnly && kept != j) ids[kept] = index;
                        kept++;
                    }
                    hidden += (int)(cmd.visibleCount - kept);
                }
                if (countOnly) continue;
                cmd.visibleCount = kept;
                if (kept == 0) range.drawCommandsCount = 0;
            }
        }

        private static bool Hidden(NativeArray<float> grid, float4x4 projection, Bounds3 bounds)
        {
            float3 e = MathUtils.Extents(bounds);
            if (!math.all((e >= 0) & (e <= 16))) return false;
            float4 p = math.mul(projection, new float4(MathUtils.Center(bounds), 1));
            float4 radius = math.abs(projection.c0) * e.x + math.abs(projection.c1) * e.y + math.abs(projection.c2) * e.z;
            float near = p.w - radius.w, far = p.w + radius.w;
            if (!(near > 2f && math.isfinite(far))) return false;
            float2 a = p.xy - radius.xy, b = p.xy + radius.xy;
            float2 scale = new float2(Width, Height) * 0.5f;
            float2 lo = (1 + math.min(a / near, a / far)) * scale - 1;
            float2 hi = (1 + math.max(b / near, b / far)) * scale + 1;
            if (!math.all((lo >= 0) & (hi < scale * 2) & (hi - lo <= 12))) return false;
            int2 min = (int2)lo, max = (int2)hi;
            for (int y = min.y; y <= max.y; y++)
            for (int x = min.x; x <= max.x; x++)
            {
                float depth = grid[y * Width + x];
                if (!(depth > 0 && depth + 0.5f < near)) return false;
            }
            return true;
        }
    }
}
#endif
