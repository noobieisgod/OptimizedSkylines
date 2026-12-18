#if CSII_TOOLCHAIN
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System;
using Game.Citizens;
using Game.Creatures;
using Game.Rendering;
using Game.Tools;
using Game.UI.InGame;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Writer = Colossal.Rendering.NativeBatchInstances<Game.Rendering.CullingData, Game.Rendering.GroupData, Game.Rendering.BatchData, Game.Rendering.InstanceData>.ParallelInstanceWriter;

namespace OptimizedSkylines.Modules.Graphics
{
    internal static class PedestrianVisibility
    {
        internal static void Register(Harmony harmony) =>
            HarmonyGuard.PatchMethod(harmony, typeof(BatchDataSystem), "OnUpdate",
                transpiler: AccessTools.Method(typeof(PedestrianVisibility), nameof(Inject)));

        private static IEnumerable<CodeInstruction> Inject(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var call = code.Single(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                m.Name == "Schedule" && m.GetGenericArguments()[0].Name == "BatchDataJob");
            var job = ((MethodInfo)call.operand).GetGenericArguments()[0];
            if (AccessTools.Field(job, "m_NativeBatchInstances")?.FieldType != typeof(Writer))
                return code;
            code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call));
            call.operand = typeof(Hook<>).MakeGenericType(job).GetMethod("Schedule");
            return code;
        }

        private static class Hook<T> where T : struct, IJobParallelForDefer
        {
            private static readonly Func<SystemBase, JobHandle> GetDependency =
                AccessTools.MethodDelegate<Func<SystemBase, JobHandle>>(AccessTools.PropertyGetter(typeof(SystemBase), "Dependency"));
            private static readonly AccessTools.StructFieldRef<T, Writer> Instances =
                AccessTools.StructFieldRefAccess<T, Writer>("m_NativeBatchInstances");

            // Chain the visibility bit write between vanilla transform generation and BatchLodJob.
            public static JobHandle Schedule(T job, NativeList<PreCullingData> list, int batch,
                JobHandle dependency, BatchDataSystem system)
            {
                if (!Phase10.Population || !Mod.GraphicsActive) return job.Schedule(list, batch, dependency);
                var world = system.World;
                var mask = new Mask
                {
                    Source = list,
                    Instances = Instances(ref job),
                    Batches = system.GetBufferLookup<MeshBatch>(true),
                    Residents = system.GetComponentLookup<Resident>(true),
                    Citizens = system.GetComponentLookup<Citizen>(true),
                    Passengers = system.GetComponentLookup<CurrentVehicle>(true),
                    Hidden = system.GetComponentLookup<Hidden>(true),
                    Selected = world.GetExistingSystemManaged<SelectedInfoUISystem>()?.selectedEntity ?? Entity.Null,
                    ToolSelection = world.GetExistingSystemManaged<ToolSystem>()?.selected ?? Entity.Null,
                    Followed = world.GetExistingSystemManaged<CameraUpdateSystem>()?.orbitCameraController?.followedEntity ?? Entity.Null
                };
                var written = job.Schedule(list, batch, dependency);
                return mask.Schedule(list, 128, JobHandle.CombineDependencies(written, GetDependency(system)));
            }
        }

        [BurstCompile]
        private struct Mask : IJobParallelForDefer
        {
            [ReadOnly] public NativeList<PreCullingData> Source;
            [ReadOnly] public BufferLookup<MeshBatch> Batches;
            [ReadOnly] public ComponentLookup<Resident> Residents;
            [ReadOnly] public ComponentLookup<Citizen> Citizens;
            [ReadOnly] public ComponentLookup<CurrentVehicle> Passengers;
            [ReadOnly] public ComponentLookup<Hidden> Hidden;
            public Writer Instances;
            public Entity Selected, ToolSelection, Followed;

            private bool Highlighted(Entity e) => e == Selected || e == ToolSelection || e == Followed;

            public void Execute(int index)
            {
                var item = Source[index];
                // Mirror the game's valid instance window. Distance never decides which half is hidden.
                const PreCullingFlags required = PreCullingFlags.Object | PreCullingFlags.NearCamera;
                const PreCullingFlags exclude = PreCullingFlags.Deleted | PreCullingFlags.Temp;
                var e = item.m_Entity;
                if ((item.m_Flags & (exclude | required)) != required ||
                    !Residents.TryGetComponent(e, out var resident) || resident.m_Citizen == Entity.Null ||
                    Passengers.HasComponent(e) || !Batches.TryGetBuffer(e, out var batches) || batches.Length == 0)
                    return;
                var citizen = resident.m_Citizen;
                // Serialized per citizen, unlike entity indices which can change on reload.
                if (!Citizens.TryGetComponent(citizen, out var person) || (person.m_PseudoRandom & 1) == 0) return;
                bool reveal = Highlighted(e) || Highlighted(citizen);
                bool hidden = !reveal || Hidden.HasComponent(e);
                for (int j = 0; j < batches.Length; j++)
                {
                    var mesh = batches[j];
                    if (mesh.m_GroupIndex < 0 || mesh.m_InstanceIndex < 0) continue;
                    ref var data = ref Instances.AccessCullingData(mesh.m_GroupIndex, mesh.m_InstanceIndex);
                    data.isHidden = hidden;
                }
                TrialWork.Add(hidden ? 22 : 23, 1);
            }
        }
    }
}
#endif
