using System;
using System.Reflection;
using Assets.Code.Presentation;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    /// <summary>
    /// Suppresses game-time pause when pressing Esc during an active co-op session.
    /// Players can still open the Esc menu to adjust audio/video settings or disconnect,
    /// without freezing stagecoach physics, combat timers, or partner animations.
    /// </summary>
    public static class PauseSuppressionPatch
    {
        public static void Install(Harmony harmony, ManualLogSource log)
        {
            try
            {
                MethodInfo setPause = AccessTools.Method(typeof(GameSpeedMgr), "SetPauseActive", new[] { typeof(bool) });
                if (setPause != null)
                {
                    harmony.Patch(setPause, prefix: new HarmonyMethod(typeof(PauseSuppressionPatch), nameof(SetPauseActivePrefix)));
                    log.LogInfo(ModLoc.T(
                        "[PausePatch] Esc pause suppression enabled for co-op (GameSpeedMgr.SetPauseActive).",
                        "[PausePatch] Отключение паузы по Esc в кооперативе установлено (GameSpeedMgr.SetPauseActive)."));
                }
                else
                {
                    log.LogWarning(ModLoc.T(
                        "[PausePatch] Method GameSpeedMgr.SetPauseActive(bool) not found.",
                        "[PausePatch] Метод GameSpeedMgr.SetPauseActive(bool) не найден."));
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ModLoc.T(
                    $"[PausePatch] Failed to install pause patch: {ex.Message}",
                    $"[PausePatch] Не удалось установить патч паузы: {ex.Message}"));
            }
        }

        private static bool SetPauseActivePrefix(ref bool active)
        {
            var plugin = Dd2RadminCoopRuntime.Instance;
            if (!ReferenceEquals(plugin, null) && plugin.Net != null && plugin.Net.IsPartnerConnected)
            {
                // Always suppress Esc pause in co-op so GameSpeedMgr never desyncs with Time.timeScale.
                // Do not force Time.timeScale = 1f while DelaySyncLock intentionally holds it at 0f.
                if (active)
                {
                    active = false;
                    if (!plugin.IsDelaySyncLockActive && Time.timeScale == 0f)
                    {
                        Time.timeScale = 1f;
                    }
                    return false;
                }
            }

            return true;
        }
    }
}
