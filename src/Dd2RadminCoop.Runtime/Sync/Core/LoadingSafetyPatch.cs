using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Game;
using Assets.Code.Run;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    /// <summary>
    /// Guards against a vanilla DD2 v2.04.85095 crash when continuing/loading a save created
    /// in ValleyIntro (where doom_manager.json is not present yet): RunValues.GetMaxValue(DOOM)
    /// returns float.MaxValue, MathUtils.RoundToInt overflows to int.MinValue (-2147483648),
    /// and DoomMeterWidgetBhv.UpdateMaxDoomObjects throws ArgumentOutOfRangeException inside
    /// GameModeMgr.WaitForPreStartSystemsToResolve, causing an infinite loading screen.
    ///
    /// IMPORTANT: Never block DoomMeterWidgetBhv.Init(), otherwise AddEventListeners() is skipped
    /// and the Loathing/Doom meter permanently stops updating for the rest of the run!
    /// </summary>
    public static class LoadingSafetyPatch
    {
        private static readonly AccessTools.FieldRef<DoomMeterWidgetBhv, List<GameObject>> DoomObjectsRef =
            AccessTools.FieldRefAccess<DoomMeterWidgetBhv, List<GameObject>>("m_doomObjects");

        private static readonly MethodInfo UpdateMaxDoomObjectsMethod =
            AccessTools.Method(typeof(DoomMeterWidgetBhv), "UpdateMaxDoomObjects", Type.EmptyTypes);

        public static void Install(Harmony harmony, ManualLogSource log)
        {
            try
            {
                if (UpdateMaxDoomObjectsMethod != null)
                {
                    harmony.Patch(
                        UpdateMaxDoomObjectsMethod,
                        prefix: new HarmonyMethod(typeof(LoadingSafetyPatch), nameof(UpdateMaxDoomGuardPrefix)));
                }

                MethodInfo updateDoomMethod = AccessTools.Method(typeof(DoomMeterWidgetBhv), "UpdateDoom");
                if (updateDoomMethod != null)
                {
                    harmony.Patch(
                        updateDoomMethod,
                        prefix: new HarmonyMethod(typeof(LoadingSafetyPatch), nameof(UpdateDoomEnsureNotchesPrefix)));
                }

                log.LogInfo(ModLoc.T(
                    "[LoadingSafety] Installed DoomMeterWidgetBhv overflow guard for ValleyIntro saves (preserving Init/AddEventListeners).",
                    "[LoadingSafety] Установлена защита от переполнения DoomMeterWidgetBhv при загрузке сейвов ValleyIntro (с сохранением Init/AddEventListeners)."));
            }
            catch (Exception ex)
            {
                log.LogWarning(ModLoc.T(
                    $"[LoadingSafety] Failed to install DoomMeterWidgetBhv patch: {ex.Message}",
                    $"[LoadingSafety] Не удалось установить патч DoomMeterWidgetBhv: {ex.Message}"));
            }
        }

        private static bool IsDoomMaxValid()
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                var rv = gt?.RunValues;
                if (rv == null) return false;

                float rawMax = rv.GetMaxValue(RunValueType.DOOM);
                return !float.IsNaN(rawMax) && !float.IsInfinity(rawMax) && rawMax > 0f && rawMax <= 100f;
            }
            catch
            {
                return false;
            }
        }

        private static bool UpdateMaxDoomGuardPrefix()
        {
            return IsDoomMaxValid();
        }

        private static void UpdateDoomEnsureNotchesPrefix(DoomMeterWidgetBhv __instance)
        {
            if (__instance == null || UpdateMaxDoomObjectsMethod == null || !IsDoomMaxValid()) return;
            try
            {
                var objs = DoomObjectsRef(__instance);
                if (objs == null || objs.Count == 0)
                {
                    UpdateMaxDoomObjectsMethod.Invoke(__instance, null);
                }
            }
            catch
            {
            }
        }
    }
}
