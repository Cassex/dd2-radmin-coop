using System;
using System.Reflection;
using Assets.Code.Game;
using Assets.Code.Run;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    /// <summary>
    /// Guards against a vanilla DD2 v2.04.85095 crash when continuing/loading a save created
    /// in ValleyIntro (where doom_manager.json is not present yet): RunValues.GetMaxValue(DOOM)
    /// returns float.MaxValue, MathUtils.RoundToInt overflows to int.MinValue (-2147483648),
    /// and DoomMeterWidgetBhv.UpdateMaxDoomObjects throws ArgumentOutOfRangeException inside
    /// GameModeMgr.WaitForPreStartSystemsToResolve, causing an infinite loading screen.
    /// </summary>
    public static class LoadingSafetyPatch
    {
        public static void Install(Harmony harmony, ManualLogSource log)
        {
            try
            {
                MethodInfo initMethod = AccessTools.Method(typeof(DoomMeterWidgetBhv), "Init");
                if (initMethod != null)
                {
                    harmony.Patch(initMethod, prefix: new HarmonyMethod(typeof(LoadingSafetyPatch), nameof(DoomMeterGuardPrefix)));
                }

                MethodInfo updateMaxMethod = AccessTools.Method(typeof(DoomMeterWidgetBhv), "UpdateMaxDoomObjects");
                if (updateMaxMethod != null)
                {
                    harmony.Patch(updateMaxMethod, prefix: new HarmonyMethod(typeof(LoadingSafetyPatch), nameof(DoomMeterGuardPrefix)));
                }

                log.LogInfo("[LoadingSafety] Установлена защита от переполнения DoomMeterWidgetBhv при загрузке сейвов ValleyIntro.");
            }
            catch (Exception ex)
            {
                log.LogWarning($"[LoadingSafety] Не удалось установить патч DoomMeterWidgetBhv: {ex.Message}");
            }
        }

        private static bool DoomMeterGuardPrefix()
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                var rv = gt?.RunValues;
                if (rv == null) return false;

                float rawMax = rv.GetMaxValue(RunValueType.DOOM);
                if (float.IsNaN(rawMax) || float.IsInfinity(rawMax) || rawMax < 0f || rawMax > 100f)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            return true;
        }
    }
}
