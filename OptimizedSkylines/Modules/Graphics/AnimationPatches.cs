using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using OptimizedSkylines.Modules.Diagnostics;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using HarmonyLib;
using OptimizedSkylines.Core;
using OptimizedSkylines.Modules.Tier0Fixes;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Transform = Game.Objects.Transform;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class AnimationPatches
    {
        private static AccessTools.FieldRef<AnimatedSystem.Prepare, AnimatedSystem> s_Animated;
        private static AccessTools.FieldRef<AnimatedSystem, NativeQueue<AnimatedSystem.AnimationFrameData>> s_Queue;
        private static AccessTools.FieldRef<AnimatedSystem, NativeList<int>> s_ChangedMetadata;
        private static AccessTools.FieldRef<AnimatedSystem, ComputeBuffer> s_Bones;
        private static Func<SystemBase, JobHandle> s_GetDependency;
        private static Action<SystemBase, JobHandle> s_SetDependency;
        private static AnimatedSystem s_Owner;
        private static NativeHashMap<int, AnimatedSystem.AnimationFrameData> s_Previous;
        private struct Preparation
        {
            public int Culling, Queued, Distant;
            public bool Paused, Unchanged, Fast, Reusable, Held;
        }

        private static NativeReference<Preparation> s_Preparation;
        private static int s_MaskFrame = -1;
        private static JobHandle s_CompareJob;
        private static int s_PreparedFrame = -1;
        private static ComputeBuffer s_PreviousBones;
        private static bool s_PreviousMotionVectors;
        private static bool s_Dirty = true;
        private static int s_StableFrames;
        private static bool s_SkipPlaying;
        private static int s_PoseFrame = -2;

        internal static RenderWork BundleFor(Trial trial) => trial switch
        {
            Trial.RenderWorkers => RenderWork.RenderWorkers,
            Trial.UploadWorkers => RenderWork.UploadWorkers,
            Trial.ZoomLod => RenderWork.Zoom,
            Trial.P10GPU or Trial.P10Complete or Trial.P13Pipeline or Trial.P13Schedule => RenderWork.RenderWorkers | RenderWork.UploadWorkers | RenderWork.Animation,
            Trial.RenderPack or Trial.CombinedPack => RenderWork.RenderWorkers | RenderWork.UploadWorkers | RenderWork.Zoom | RenderWork.Animation,
            _ => 0
        };

        private static bool Active(GameSystemBase system) =>
            Mod.GraphicsActive && Mod.Settings.OptimizeAnimationDetail &&
            system.World.GetExistingSystemManaged<ToolSystem>().actionMode.IsGame();

        public static void Register(Harmony harmony)
        {
            s_Animated = Tier0FixesModule.CreateFieldRef<AnimatedSystem.Prepare, AnimatedSystem>("m_AnimatedSystem");
            s_Queue = Tier0FixesModule.CreateFieldRef<AnimatedSystem, NativeQueue<AnimatedSystem.AnimationFrameData>>("m_TempAnimationQueue");
            s_ChangedMetadata = Tier0FixesModule.CreateFieldRef<AnimatedSystem, NativeList<int>>("m_UpdatedMetaIndices");
            s_Bones = Tier0FixesModule.CreateFieldRef<AnimatedSystem, ComputeBuffer>("m_BoneBuffer");
            MethodInfo dependencyGetter = AccessTools.PropertyGetter(typeof(SystemBase), "Dependency");
            MethodInfo dependencySetter = AccessTools.PropertySetter(typeof(SystemBase), "Dependency");
            if (s_Animated != null && s_Queue != null && s_ChangedMetadata != null && s_Bones != null &&
                dependencyGetter != null && dependencySetter != null)
            {
                s_GetDependency = AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(dependencyGetter);
                s_SetDependency = AccessTools.MethodDelegate<Action<SystemBase, JobHandle>>(dependencySetter);
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem.Prepare), "OnUpdate", transpiler: Method(nameof(ReplaceSchedule)));
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem), "UpdateMetaData", prefix: Method(nameof(CheckMetadata)));
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem), "LoadAnimation", postfix: Method(nameof(AnimationLoaded)));
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem), "UnloadAnimation", postfix: Method(nameof(AnimationUnloaded)));
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem), "UpdateInstances", prefix: Method(nameof(BeforeInstanceUpload)));
                HarmonyGuard.PatchMethod(harmony, typeof(AnimatedSystem), "PlayAnimations", prefix: Method(nameof(BeforePlay)));
            }
            HarmonyGuard.PatchMethod(harmony, typeof(ObjectInterpolateSystem), "OnUpdate", transpiler: Method(nameof(ReplaceSchedule)));
        }

        public static void Reset()
        {
            if (s_Previous.IsCreated)
            {
                s_CompareJob.Complete();
                s_Previous.Dispose();
                s_Preparation.Dispose();
            }
            s_Owner = null;
            s_PoseFrame = -2;
            s_PreviousBones = null;
            s_PreparedFrame = -1;
            s_Dirty = true;
            s_StableFrames = 0;
            s_SkipPlaying = false;
        }

        private static MethodInfo Method(string name) => AccessTools.Method(typeof(AnimationPatches), name);

        private static IEnumerable<CodeInstruction> ReplaceSchedule(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            bool isPrepare = original.DeclaringType == typeof(AnimatedSystem.Prepare);
            string target = isPrepare ? "AddAnimationInstancesJob" : "UpdateTransformDataJob";
            List<CodeInstruction> code = instructions.ToList();
            CodeInstruction call = code.Single(instruction => instruction.operand is MethodInfo method &&
                method.Name == "Schedule" && method.IsGenericMethod && method.GetGenericArguments()[0].Name == target);
            Type vanilla = ((MethodInfo)call.operand).GetGenericArguments()[0];
            MethodInfo replacement = isPrepare
                ? Method(nameof(ScheduleAnimation)).MakeGenericMethod(vanilla)
                : AccessTools.Method(typeof(TransformSchedule<>).MakeGenericType(vanilla), "Schedule");
            var loadSystem = new CodeInstruction(OpCodes.Ldarg_0);
            call.MoveLabelsTo(loadSystem);
            call.MoveBlocksTo(loadSystem);
            code.Insert(code.IndexOf(call), loadSystem);
            call.operand = replacement;
            return code;
        }

        private static JobHandle ScheduleAnimation<T>(T vanilla, JobHandle dependencies, AnimatedSystem.Prepare prepare) where T : struct, IJob
        {
            Camera camera = Camera.main;
            if (!Active(prepare) || camera == null)
            {
                s_StableFrames = 0;
                s_Dirty = true;
                return vanilla.Schedule(dependencies);
            }

            if (RuntimeOptions.Current == Trial.NoAnimationFilter)
            {
                RuntimeOptions.TrialApplied = true;
                s_PreparedFrame = -1;
                return vanilla.Schedule(dependencies);
            }

            AnimatedSystem system = s_Animated(prepare);
            if (s_Owner != system)
            {
                Reset();
                s_Owner = system;
                s_Previous = new NativeHashMap<int, AnimatedSystem.AnimationFrameData>(64, Allocator.Persistent);
                s_Preparation = new NativeReference<Preparation>(Allocator.Persistent);
            }
            bool paused = prepare.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed == 0f;
            int mode = Phase12.Frames ? FrameTrials.Mode() : 0;
            if (mode < 0)
            {
                TrialWork.Add(72, 1);
                s_PreparedFrame = -1;
                s_Dirty = true;
                return vanilla.Schedule(dependencies);
            }
            var culling = prepare.World.GetExistingSystemManaged<PreCullingSystem>();
            NativeList<PreCullingData> cullingData = culling.GetCullingData(true, out JobHandle cullingDependencies);
            bool ordered = Phase12.Frames || RuntimeOptions.Current == Trial.AnimationFastPath || RuntimeOptions.Current == Trial.AnimationCull ||
                (BundleFor(RuntimeOptions.Current) & RenderWork.Animation) != 0;
            var frameJob = new PrepareAnimationFrames
            {
                CheckPose = mode > 0 && !paused,
                FastEmpty = ordered || RuntimeOptions.Current is Trial.None or Trial.EmptyAnimation || Phase13.PresetControls,
                Ordered = ordered,
                Queue = s_Queue(system),
                Culling = cullingData,
                Animated = prepare.GetBufferLookup<Animated>(true),
                Transforms = prepare.GetComponentLookup<InterpolatedTransform>(true),
                CameraPosition = camera.transform.position,
                Previous = s_Previous,
                Result = s_Preparation,
                Paused = paused
            };
            JobHandle renderDependencies = JobHandle.CombineDependencies(dependencies, cullingDependencies, s_CompareJob);
            s_CompareJob = frameJob.Schedule(JobHandle.CombineDependencies(renderDependencies, s_GetDependency(prepare)));
            s_SetDependency(prepare, s_CompareJob);
            culling.AddCullingDataReader(s_CompareJob);
            s_PreparedFrame = Time.frameCount;
            return vanilla.Schedule(s_CompareJob);
        }

        private static void CheckMetadata(AnimatedSystem __instance)
        {
            if (__instance == s_Owner && s_ChangedMetadata(__instance).Length != 0)
            {
                s_Dirty = true;
            }
        }

        private static void AnimationLoaded(bool __result) => s_Dirty |= __result;

        private static void AnimationUnloaded() => s_Dirty = true;

        private static bool BeforeInstanceUpload(AnimatedSystem __instance)
        {
            s_SkipPlaying = false;
            if (!Active(__instance) || __instance != s_Owner || s_PreparedFrame != Time.frameCount)
            {
                s_StableFrames = 0;
                s_Dirty = true;
                return true;
            }

            ComputeBuffer bones = s_Bones(__instance);
            bool motionVectors = __instance.World.GetExistingSystemManaged<RenderingSystem>().motionVectors;
            // AnimatedSystem already completed the instance job and its dependency here.
            var result = s_Preparation.Value;
            // Both jobs consume the same deferred pre-culling list. Its length
            // is only valid after the producer runs, never at the schedule site.
            bool masked = s_MaskFrame == s_PreparedFrame;
            if (masked && result.Culling > 0)
            {
                if ((BundleFor(RuntimeOptions.Current) & RenderWork.Interpolate) != 0)
                    RuntimeOptions.RecordRender(RenderWork.Interpolate);
                else if (RuntimeOptions.Current == Trial.CullInterpolate) RuntimeOptions.AnimationRan();
                else if (RuntimeOptions.Current == Trial.Interpolate64 || RuntimeOptions.Current == Trial.ParallelCarMask)
                    RuntimeOptions.TrialApplied = true;
            }
            if (result.Fast)
            {
                if ((BundleFor(RuntimeOptions.Current) & RenderWork.Animation) != 0)
                    RuntimeOptions.RecordRender(RenderWork.Animation);
                else if (RuntimeOptions.Current == Trial.AnimationCull) RuntimeOptions.AnimationRan();
                else if (RuntimeOptions.Current == Trial.EmptyAnimation) RuntimeOptions.TrialApplied = true;
            }
            bool valid = !s_Dirty && bones == s_PreviousBones && motionVectors == s_PreviousMotionVectors;
            bool unchanged = valid && result.Unchanged;
            if (Phase12.Frames)
            {
                result.Held = CanHold(valid && bones != null, result.Reusable, s_PreparedFrame, s_PoseFrame);
                s_PoseFrame = result.Held || result.Paused ? -2 : s_PreparedFrame;
                if (result.Held) TrialWork.Add(74, 1);
            }
            s_StableFrames = unchanged ? math.min(2, s_StableFrames + 1) : 0;
            s_PreviousBones = bones;
            s_PreviousMotionVectors = motionVectors;
            s_Dirty = false;
            s_SkipPlaying = result.Held || s_StableFrames >= (motionVectors ? 2 : 1);
            return !s_SkipPlaying;
        }

        internal static bool CanHold(bool valid, bool reusable, int frame, int lastUpload) =>
            valid && reusable && lastUpload == frame - 1;

        private static bool BeforePlay()
        {
            bool skip = s_SkipPlaying;
            s_SkipPlaying = false;
            return !skip;
        }

        [BurstCompile]
        private struct PrepareAnimationFrames : IJob
        {
            public bool CheckPose;
            public bool FastEmpty;
            public bool Ordered;
            public NativeQueue<AnimatedSystem.AnimationFrameData> Queue;
            [ReadOnly] public NativeList<PreCullingData> Culling;
            [ReadOnly] public BufferLookup<Animated> Animated;
            [ReadOnly] public ComponentLookup<InterpolatedTransform> Transforms;
            public float3 CameraPosition;
            public NativeHashMap<int, AnimatedSystem.AnimationFrameData> Previous;
            public NativeReference<Preparation> Result;
            public bool Paused;

            public unsafe void Execute()
            {
                int count = Queue.Count;
                var result = new Preparation { Culling = Culling.Length, Queued = count, Paused = Paused };
                if (FastEmpty && count == 0)
                {
                    result.Unchanged = Paused && Previous.Count == 0;
                    result.Fast = true;
                    result.Distant = -1; // Skipped the scan.
                    Result.Value = result;
                    Previous.Clear();
                    return;
                }
                var distant = new NativeHashSet<int>(math.max(1, count), Allocator.Temp);
                for (int i = 0; i < Culling.Length; i++)
                {
                    PreCullingData item = Culling[i];
                    if ((item.m_Flags & (PreCullingFlags.Animated | PreCullingFlags.NearCamera)) !=
                        (PreCullingFlags.Animated | PreCullingFlags.NearCamera) ||
                        !Transforms.TryGetComponent(item.m_Entity, out InterpolatedTransform transform) ||
                        math.distancesq(transform.m_Position, CameraPosition) <= 20f * 20f ||
                        !Animated.TryGetBuffer(item.m_Entity, out DynamicBuffer<Animated> animated))
                    {
                        continue;
                    }
                    for (int j = 0; j < animated.Length; j++)
                    {
                        distant.Add(animated[j].m_MetaIndex);
                    }
                }

                result.Distant = distant.Count;
                if (FastEmpty && !Paused && !CheckPose && result.Distant == 0)
                {
                    result.Fast = true;
                    Result.Value = result;
                    Previous.Clear();
                    distant.Dispose();
                    return;
                }
                bool unchanged = Paused && Previous.Count == count;
                bool reusable = CheckPose && count > 0 && Previous.Count == count;
                if (CheckPose) TrialWork.Add(73, 1);
                // Index the paused snapshot by queue position. A metadata key may occur
                // more than once, so a single value per key cannot prove equality.
                bool ordered = Ordered && Paused;
                if (ordered && !unchanged) Previous.Clear();
                // A parallel writer's partial block can precede other blocks. Re-enqueuing
                // during traversal can visit the same frame twice and miss another one.
                var frames = Queue.ToArray(Allocator.Temp);
                bool changed = false;
                for (int i = 0; i < count; i++)
                {
                    var item = frames[i];
                    if ((item.m_FaceData.m_CurrentIndex != -1 || item.m_CorrectiveIndex != -1) &&
                        distant.Contains(item.m_MetaIndex))
                    {
                        item.m_FaceData.m_CurrentIndex = -1;
                        item.m_CorrectiveIndex = -1;
                        frames[i] = item;
                        changed = true;
                    }
                    // Consume each previous key once. Queue order can change across workers.
                    if (reusable)
                    {
                        reusable = item.m_ResetHistory == 0 && Previous.TryGetValue(item.m_MetaIndex, out var prior) &&
                            prior.m_MetaIndex == item.m_MetaIndex && prior.m_RestPoseIndex == item.m_RestPoseIndex &&
                            Previous.Remove(item.m_MetaIndex);
                    }
                    if (unchanged)
                    {
                        unchanged = item.m_ResetHistory == 0 && Previous.TryGetValue(ordered ? i : item.m_MetaIndex, out var old) &&
                            UnsafeUtility.MemCmp(&item, &old, sizeof(AnimatedSystem.AnimationFrameData)) == 0 &&
                            (ordered || Previous.Remove(item.m_MetaIndex));
                    }
                    if (ordered && !unchanged) Previous[i] = item;
                }
                if (changed)
                {
                    Queue.Clear();
                    for (int i = 0; i < count; i++) Queue.Enqueue(frames[i]);
                }
                result.Reusable = reusable;
                result.Unchanged = unchanged;
                result.Fast = ordered;
                Result.Value = result;
                distant.Dispose();
                if (!ordered) Previous.Clear();
                if (!ordered && (Paused || CheckPose))
                {
                    for (int i = 0; i < count; i++)
                    {
                        var item = frames[i];
                        Previous[item.m_MetaIndex] = item;
                    }
                }
                frames.Dispose();
            }
        }

        private static class TransformSchedule<T> where T : struct, IJobParallelForDefer
        {
            private static readonly AccessTools.StructFieldRef<T, NativeList<PreCullingData>> s_Culling =
                AccessTools.StructFieldRefAccess<T, NativeList<PreCullingData>>("m_CullingData");

            public static JobHandle Schedule(T vanilla, NativeList<PreCullingData> culling, int batch, JobHandle dependsOn, ObjectInterpolateSystem system)
            {
                Camera camera = Camera.main;
                if (!Active(system) || camera == null)
                {
                    return vanilla.Schedule(culling, batch, dependsOn);
                }
                if (Phase12.Frames && FrameTrials.Mode() < 0)
                    return vanilla.Schedule(culling, batch, dependsOn);
                if (RuntimeOptions.Current == Trial.NoCarMask)
                {
                    RuntimeOptions.TrialApplied = true;
                    return vanilla.Schedule(culling, batch, dependsOn);
                }

                var masked = new NativeList<PreCullingData>(Allocator.TempJob);
                s_MaskFrame = Time.frameCount;
                bool bundled = (BundleFor(RuntimeOptions.Current) & RenderWork.Interpolate) != 0;
                if (bundled && batch != 16)
                    s_MaskFrame = -1;
                else if (RuntimeOptions.Current == Trial.Interpolate64 || RuntimeOptions.Current == Trial.CullInterpolate || bundled)
                    batch = 64;
                RenderingSystem rendering = system.World.GetExistingSystemManaged<RenderingSystem>();
                bool paused = system.World.GetExistingSystemManaged<SimulationSystem>().selectedSpeed == 0f && rendering.frameDelta == 0f;
                var maskJob = new MaskDistantCars
                {
                    Source = culling,
                    Result = masked,
                    Cars = system.GetComponentLookup<Car>(true),
                    Transforms = system.GetComponentLookup<Transform>(true),
                    CameraPosition = camera.transform.position,
                    Frame = Time.frameCount,
                    Paused = paused
                };
                JobHandle mask;
                if (RuntimeOptions.Current == Trial.ParallelCarMask)
                {
                    // The source length is only valid after the producer finishes.
                    var sized = new SizeMask { Source = culling, Result = masked }.Schedule(dependsOn);
                    mask = new ParallelMask { Job = maskJob }.Schedule(culling, 128, sized);
                }
                else mask = maskJob.Schedule(dependsOn);
                s_Culling(ref vanilla) = masked;
                return masked.Dispose(vanilla.Schedule(masked, batch, mask));
            }
        }

        [BurstCompile]
        private struct SizeMask : IJob
        {
            [ReadOnly] public NativeList<PreCullingData> Source;
            public NativeList<PreCullingData> Result;
            public void Execute() => Result.ResizeUninitialized(Source.Length);
        }

        [BurstCompile]
        private struct ParallelMask : IJobParallelForDefer
        {
            public MaskDistantCars Job;

            public void Execute(int index)
            {
                var item = Job.Source[index];
                Job.Mask(ref item);
                Job.Result[index] = item;
            }
        }

        [BurstCompile]
        private struct MaskDistantCars : IJob
        {
            [ReadOnly] public NativeList<PreCullingData> Source;
            [ReadOnly] public ComponentLookup<Car> Cars;
            [ReadOnly] public ComponentLookup<Transform> Transforms;
            public NativeList<PreCullingData> Result;
            public float3 CameraPosition;
            public int Frame;
            public bool Paused;

            public void Execute()
            {
                Result.CopyFrom(Source);
                for (int i = 0; i < Result.Length; i++) Mask(ref Result.ElementAt(i));
            }

            public void Mask(ref PreCullingData item)
            {
                const PreCullingFlags excluded = PreCullingFlags.NearCameraUpdated | PreCullingFlags.Updated |
                    PreCullingFlags.Created | PreCullingFlags.VehicleLayout | PreCullingFlags.Relative |
                    PreCullingFlags.Temp | PreCullingFlags.Animated | PreCullingFlags.Emissive;
                if ((item.m_Flags & (excluded | PreCullingFlags.Skeleton | PreCullingFlags.NearCamera)) !=
                    (PreCullingFlags.Skeleton | PreCullingFlags.NearCamera) ||
                    !Cars.HasComponent(item.m_Entity) ||
                    !Transforms.TryGetComponent(item.m_Entity, out Transform transform))
                {
                    return;
                }

                float distance = math.distancesq(transform.m_Position, CameraPosition);
                int period = distance > 100f * 100f ? 4 : 2;
                if (distance > 60f * 60f && ((Frame + item.m_Entity.Index) & (period - 1)) != 0)
                {
                    item.m_Flags &= Paused ? ~PreCullingFlags.NearCamera : ~PreCullingFlags.Skeleton;
                }
            }
        }
    }
}
