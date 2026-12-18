using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using HarmonyLib;
using OptimizedSkylines.Core;
using Unity.Entities;
using UnityEngine;

namespace OptimizedSkylines.Modules.Diagnostics
{
    internal static class EcsUpdateSampler
    {
        private static readonly Harmony s_Harmony = new Harmony(Mod.HarmonyId + ".diagnostics");
        private static readonly Dictionary<Type, long> s_SystemTicks = new Dictionary<Type, long>(256);
        private static int s_Frame = -1;
        private static long s_ChildTicks;
        private static long s_UiTicks;
        private static bool s_Attempted;

        public static bool IsInstalled { get; private set; }
        public static double UiMs => ToMilliseconds(s_UiTicks);

        internal static double Elapsed<T>() => s_SystemTicks.TryGetValue(typeof(T), out long ticks)
            ? ToMilliseconds(ticks) : 0;

        internal static Type Heaviest(out double milliseconds)
        {
            Type system = null;
            long ticks = 0;
            foreach (var entry in s_SystemTicks)
            {
                if (entry.Value > ticks)
                {
                    system = entry.Key;
                    ticks = entry.Value;
                }
            }
            milliseconds = ToMilliseconds(ticks);
            return system;
        }

        public static void Enable()
        {
            if (s_Attempted)
            {
                return;
            }

            s_Attempted = true;
            MethodInfo transpiler = AccessTools.Method(typeof(EcsUpdateSampler), nameof(Instrument));
            IsInstalled = HarmonyGuard.PatchMethod(s_Harmony, typeof(UpdateSystem), nameof(UpdateSystem.Update),
                new[] { typeof(SystemUpdatePhase) }, transpiler: transpiler)
                && HarmonyGuard.PatchMethod(s_Harmony, typeof(UpdateSystem), nameof(UpdateSystem.Update),
                    new[] { typeof(SystemUpdatePhase), typeof(uint), typeof(int) }, transpiler: transpiler);
            if (!IsInstalled)
            {
                s_Harmony.UnpatchAll(s_Harmony.Id);
            }
        }

        public static void Disable()
        {
            if (IsInstalled)
            {
                s_Harmony.UnpatchAll(s_Harmony.Id);
            }
            IsInstalled = false;
            s_Attempted = false;
            BeginFrame(-1);
        }

        public static void BeginFrame(int frame)
        {
            s_Frame = frame;
            s_ChildTicks = 0;
            s_UiTicks = 0;
            s_SystemTicks.Clear();
        }

        public static string TopSystems() => string.Join(", ", s_SystemTicks.OrderByDescending(entry => entry.Value)
            .Take(5).Select(entry => $"{entry.Key.Name} {ToMilliseconds(entry.Value):F2} ms"));

        private static double ToMilliseconds(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);

        private static IEnumerable<CodeInstruction> Instrument(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            MethodInfo original = AccessTools.Method(typeof(ComponentSystemBase), nameof(ComponentSystemBase.Update), Type.EmptyTypes);
            CodeInstruction dispatch = code.Single(instruction => instruction.Calls(original));
            var loadDispatcher = new CodeInstruction(OpCodes.Ldarg_0);
            dispatch.MoveLabelsTo(loadDispatcher);
            dispatch.MoveBlocksTo(loadDispatcher);
            code.Insert(code.IndexOf(dispatch), loadDispatcher);
            dispatch.opcode = OpCodes.Call;
            dispatch.operand = AccessTools.Method(typeof(EcsUpdateSampler), nameof(UpdateSystemSampled));
            return code;
        }

        private static void UpdateSystemSampled(ComponentSystemBase system, UpdateSystem dispatcher)
        {
            if (s_Frame < 0)
            {
                system.Update();
                return;
            }
            int frame = Time.frameCount;
            if (frame > s_Frame && !RuntimeOptions.Detailed)
            {
                s_Frame = -1;
            }
            if ((s_Frame != frame && !RuntimeOptions.Detailed) || system is OptimizerLifecycleSystem)
            {
                system.Update();
                return;
            }

            SystemUpdatePhase phase = dispatcher.currentPhase;
            long parentChildTicks = s_ChildTicks;
            s_ChildTicks = 0;
            long start = Stopwatch.GetTimestamp();
            try
            {
                system.Update();
            }
            finally
            {
                long elapsed = Stopwatch.GetTimestamp() - start;
                long ownTicks = Math.Max(0, elapsed - s_ChildTicks);
                s_ChildTicks = parentChildTicks + elapsed;
                Type type = system.GetType();
                s_SystemTicks.TryGetValue(type, out long previous);
                s_SystemTicks[type] = previous + ownTicks;
                if (phase == SystemUpdatePhase.UIUpdate)
                {
                    s_UiTicks += ownTicks;
                }
            }
        }
    }
}
