#if CSII_TOOLCHAIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Agents;
using Game.Common;
using Game.Companies;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using Unity.Entities;
using Item = Game.Pathfind.PathfindQueueSystem.ActionListItem<Game.Pathfind.PathfindAction>;

namespace OptimizedSkylines.Modules.Pathfinding
{
    internal static partial class RouteTrials
    {
        // The creation ECB is played after that tick's seekers. The next poll is 16 ticks later.
        private static bool FirstWave(uint tick, uint created) => unchecked(tick - created) is > 0 and <= 16;

        private static IEnumerable<CodeInstruction> InsertReferralRetry(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            int publish = code.FindIndex(i => i.StoresField(AccessTools.Field(typeof(PathfindJobs.ResultItem), "m_Owner"))) - 3;
            int after = code.FindIndex(i => i.operand is MethodInfo m && m.Name == "Add" &&
                m.DeclaringType == typeof(Unity.Collections.NativeList<PathfindJobs.ResultItem>)) + 1;
            if (publish < 2 || after <= publish || after >= code.Count ||
                !code[publish - 1].IsStloc() || !code[publish + 1].IsLdloc() ||
                !code[publish + 2].LoadsField(AccessTools.Field(typeof(Item), nameof(Item.m_Owner))) ||
                !code[after].IsLdloc() || !code[after].labels.Any())
                throw new InvalidOperationException("Unknown path result publication.");
            // Skip only this result's ECS write. The original cleanup, timing and query accounting still run.
            var resume = generator.DefineLabel();
            code[after].labels.Add(resume);
            code.InsertRange(publish, new[] { code[publish + 1].Clone(),
                CodeInstruction.Call(typeof(RouteTrials), nameof(RetryReferral)), new CodeInstruction(OpCodes.Brtrue, resume) });
            return code;
        }

        private static bool RetryReferral(Item item)
        {
            if (item.m_System is not FindJobSystem jobs) return false;
            Diagnostics.RuntimeOptions.JobDelivered(item.m_ResultFrame);
            // Drain referrals issued before a preset switch. Stock requests target JobSeekerTo.
            ref var action = ref item.m_Action.data;
            if (action.m_DestinationType != SetupTargetType.CurrentLocation ||
                action.m_OriginType != SetupTargetType.CurrentLocation ||
                action.m_Parameters.m_PathfindFlags != (PathfindFlags.Simplified | PathfindFlags.IgnorePath) ||
                action.m_Result.Length != 1) return false;
            TrialWork.Add(134, 1);
            var result = action.m_Result[0];
            if (result.m_ErrorCode == ErrorCode.None && result.m_PathLength > 0 && result.m_Destination != Entity.Null &&
                jobs.EntityManager.HasComponent<WorkProvider>(result.m_Destination)) return false;
            if (!jobs.EntityManager.HasComponent<JobSeeker>(item.m_Owner) ||
                !jobs.EntityManager.HasComponent<PathInformation>(item.m_Owner) ||
                jobs.EntityManager.HasComponent<Deleted>(item.m_Owner)) return false;
            // Pending excludes this seeker from hiring until the barrier. Its original age forces a full-market retry.
            jobs.World.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer().RemoveComponent<PathInformation>(item.m_Owner);
            TrialWork.Add(135, 1);
            return true;
        }
    }
}
#endif
