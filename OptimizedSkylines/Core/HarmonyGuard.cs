using System;
using System.Reflection;
using HarmonyLib;

namespace OptimizedSkylines.Core
{
    /// <summary>
    /// Safe Harmony patch helper with explicit target verification and clear diagnostic logging
    /// so a game update never breaks the entire mod if a single method signature shifts.
    /// </summary>
    public static class HarmonyGuard
    {
        public static bool PatchMethod(
            Harmony harmony,
            Type targetType,
            string methodName,
            Type[] parameterTypes = null,
            MethodInfo prefix = null,
            MethodInfo postfix = null,
            MethodInfo transpiler = null,
            string tag = null)
        {
            string label = tag ?? $"{targetType?.Name}.{methodName}";
            try
            {
                if (targetType == null)
                {
                    Mod.Log.Warn($"[Patch:{label}] Skipped: targetType is null.");
                    return false;
                }

                MethodInfo target = parameterTypes != null
                    ? AccessTools.Method(targetType, methodName, parameterTypes)
                    : AccessTools.Method(targetType, methodName);

                if (target == null)
                {
                    Mod.Log.Warn($"[Patch:{label}] Target method not found on {targetType.FullName}. Skipping safely.");
                    return false;
                }

                HarmonyMethod pre = prefix != null ? new HarmonyMethod(prefix) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(postfix) : null;
                HarmonyMethod trans = transpiler != null ? new HarmonyMethod(transpiler) : null;

                harmony.Patch(target, prefix: pre, postfix: post, transpiler: trans);

                if (Mod.Settings?.VerboseLogging == true)
                {
                    Mod.Log.Info($"[Patch:{label}] Applied to {targetType.FullName}.{target.Name}.");
                }

                return true;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Patch:{label}] Failed cleanly: {ex.GetBaseException().Message}");
                return false;
            }
        }

        public static bool PatchGetter(
            Harmony harmony,
            Type targetType,
            string propertyName,
            MethodInfo prefix = null,
            MethodInfo postfix = null,
            string tag = null)
        {
            string label = tag ?? $"{targetType?.Name}.get_{propertyName}";
            try
            {
                MethodInfo getter = AccessTools.PropertyGetter(targetType, propertyName);
                if (getter == null)
                {
                    Mod.Log.Warn($"[Patch:{label}] Property getter not found on {targetType?.FullName}. Skipping safely.");
                    return false;
                }

                harmony.Patch(
                    getter,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null);

                if (Mod.Settings?.VerboseLogging == true)
                {
                    Mod.Log.Info($"[Patch:{label}] Applied to {targetType.FullName}.get_{propertyName}.");
                }

                return true;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn($"[Patch:{label}] Failed cleanly: {ex.Message}");
                return false;
            }
        }

        public static FieldInfo FindField(Type targetType, string fieldName, string tag = null)
        {
            FieldInfo field = AccessTools.Field(targetType, fieldName);
            if (field == null)
            {
                Mod.Log.Warn($"[Reflect:{tag ?? fieldName}] Field '{fieldName}' not found on {targetType?.FullName}.");
            }
            return field;
        }
    }
}
