using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Assets.Code.Platform;
using Assets.Code.Profile;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public static class SaveSandboxPatch
    {
        private static bool _installed;
        private static bool _patchInstalled;
        private static bool _sandboxActive;
        private static string _originalDefaultPath;
        private static string _originalBackupPath;
        private static uint _originalPersonalProfileGuid;
        private static ManualLogSource _log;

        public static string GuestSandboxRoot { get; private set; }
        public static bool IsSandboxActive => _sandboxActive && _patchInstalled;

        public static bool IsPathInsideSandbox(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(GuestSandboxRoot))
            {
                return false;
            }
            try
            {
                string root = Path.GetFullPath(GuestSandboxRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string candidate = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static void Install(Harmony harmony, ManualLogSource log)
        {
            if (_installed) return;
            _log = log;

            string baseDir = Path.Combine(Application.persistentDataPath, "Dd2RadminCoop", "guest");
            GuestSandboxRoot = Path.GetFullPath(baseDir).Replace('\\', '/');
            Directory.CreateDirectory(GuestSandboxRoot);

            MethodInfo getter = AccessTools.PropertyGetter(typeof(SaveUtils), nameof(SaveUtils.SAVE_PARENT_DIR));
            if (getter != null)
            {
                harmony.Patch(getter, postfix: new HarmonyMethod(typeof(SaveSandboxPatch), nameof(SaveParentDirPostfix)));
                _patchInstalled = true;
                _log?.LogInfo(ModLoc.T(
                    $"[Sandbox] Guest sandbox ready: {GuestSandboxRoot}",
                    $"[Sandbox] Песочница гостя готова: {GuestSandboxRoot}"));
            }
            else
            {
                _patchInstalled = false;
                _log?.LogError(ModLoc.T(
                    "[Sandbox] CRITICAL: SaveUtils.SAVE_PARENT_DIR getter not found — Guest sandbox disabled to protect personal saves!",
                    "[Sandbox] КРИТИЧНО: не найден геттер SaveUtils.SAVE_PARENT_DIR — песочница гостя отключена для защиты личных сейвов!"));
            }

            _installed = true;
        }

        public static void ActivateGuestSandbox()
        {
            if (_sandboxActive) return;
            if (!_patchInstalled)
            {
                _log?.LogError(ModLoc.T(
                    "[Sandbox] CRITICAL: refusing to activate sandbox because SaveUtils.SAVE_PARENT_DIR Harmony patch is not installed!",
                    "[Sandbox] КРИТИЧНО: отказ активации песочницы, т.к. Harmony-патч SaveUtils.SAVE_PARENT_DIR не установлен!"));
                return;
            }

            try
            {
                if (ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null)
                {
                    _originalPersonalProfileGuid = ProfileBhv.Instance.GetCurrentProfileGuid();
                }

                _originalDefaultPath = RunSaveLocation.DEFAULT?.Path;
                _originalBackupPath = RunSaveLocation.BACKUP?.Path;

                Directory.CreateDirectory(GuestSandboxRoot);
                Directory.CreateDirectory(GuestSandboxRoot + "/SaveFiles");
                Directory.CreateDirectory(GuestSandboxRoot + "/SaveFilesBackup");

                SetRunSaveLocationPath(RunSaveLocation.DEFAULT, GuestSandboxRoot);
                SetRunSaveLocationPath(RunSaveLocation.BACKUP, GuestSandboxRoot + "/SaveFilesBackup");

                _sandboxActive = true;
                _log?.LogInfo(ModLoc.T(
                    $"[Sandbox] Strict Guest save sandbox enabled: {GuestSandboxRoot}",
                    $"[Sandbox] Включена строгая песочница сохранений гостя: {GuestSandboxRoot}"));
            }
            catch (Exception ex)
            {
                _sandboxActive = false;
                _log?.LogError(ModLoc.T(
                    $"[Sandbox] Error activating sandbox: {ex}",
                    $"[Sandbox] Ошибка активации песочницы: {ex}"));
            }
        }

        public static void DeactivateGuestSandboxAndRestorePersonalProfile()
        {
            if (!_sandboxActive) return;
            _sandboxActive = false;

            try
            {
                if (!string.IsNullOrEmpty(_originalDefaultPath))
                {
                    SetRunSaveLocationPath(RunSaveLocation.DEFAULT, _originalDefaultPath);
                }
                if (!string.IsNullOrEmpty(_originalBackupPath))
                {
                    SetRunSaveLocationPath(RunSaveLocation.BACKUP, _originalBackupPath);
                }

                ReloadProfileByGuid(_originalPersonalProfileGuid);
                _log?.LogInfo(ModLoc.T(
                    "[Sandbox] Guest personal saves restored (no personal profile files modified).",
                    "[Sandbox] Личные сохранения гостя восстановлены (ни один файл личного профиля не изменён)."));
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ModLoc.T(
                    $"[Sandbox] Error restoring personal profile: {ex}",
                    $"[Sandbox] Ошибка восстановления личного профиля: {ex}"));
            }
        }

        public static void ExportCarryover(Dictionary<string, object> bag)
        {
            if (bag == null) return;
            bag["SandboxActive"] = _sandboxActive;
            bag["SandboxOrigDefault"] = _originalDefaultPath ?? string.Empty;
            bag["SandboxOrigBackup"] = _originalBackupPath ?? string.Empty;
            bag["SandboxOrigProfileGuid"] = _originalPersonalProfileGuid;
        }

        public static void RestoreCarryover(Dictionary<string, object> bag)
        {
            if (bag == null) return;
            bool wasActive = bag.TryGetValue("SandboxActive", out object activeObj) && activeObj is bool b && b;
            if (!wasActive) return;

            _originalDefaultPath = bag.TryGetValue("SandboxOrigDefault", out object d) ? d as string : null;
            _originalBackupPath = bag.TryGetValue("SandboxOrigBackup", out object bk) ? bk as string : null;
            _originalPersonalProfileGuid = bag.TryGetValue("SandboxOrigProfileGuid", out object g) && g is uint guid ? guid : 0u;

            try
            {
                if (!_patchInstalled)
                {
                    _log?.LogError(ModLoc.T(
                        "[Sandbox] CRITICAL: SaveUtils.SAVE_PARENT_DIR patch not installed after hot-reload!",
                        "[Sandbox] КРИТИЧНО: после hot-reload патч SaveUtils.SAVE_PARENT_DIR не установлен!"));
                    return;
                }
                if (!string.IsNullOrEmpty(GuestSandboxRoot))
                {
                    Directory.CreateDirectory(GuestSandboxRoot);
                    Directory.CreateDirectory(GuestSandboxRoot + "/SaveFiles");
                    Directory.CreateDirectory(GuestSandboxRoot + "/SaveFilesBackup");
                    SetRunSaveLocationPath(RunSaveLocation.DEFAULT, GuestSandboxRoot);
                    SetRunSaveLocationPath(RunSaveLocation.BACKUP, GuestSandboxRoot + "/SaveFilesBackup");
                }
                _sandboxActive = true;
                _log?.LogInfo(ModLoc.T(
                    $"[Sandbox] Guest sandbox preserved after hot-reload (personal saves isolated): {GuestSandboxRoot}",
                    $"[Sandbox] Песочница гостя сохранена после hot-reload (личные сейвы изолированы): {GuestSandboxRoot}"));
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ModLoc.T(
                    $"[Sandbox] Error restoring sandbox state after hot-reload: {ex}",
                    $"[Sandbox] Ошибка восстановления состояния песочницы после hot-reload: {ex}"));
            }
        }

        public static void ReloadProfileByGuid(uint targetProfileGuid)
        {
            if (!ProfileBhv.HasInstance(false) || ProfileBhv.Instance == null) return;

            var profileBhv = ProfileBhv.Instance;
            var regList = Traverse.Create(profileBhv).Field("m_RegularProfiles").GetValue<List<ProfileInstance>>();
            regList?.Clear();
            var modList = Traverse.Create(profileBhv).Field("m_ModProfiles").GetValue<List<ProfileInstance>>();
            modList?.Clear();

            string profilesRoot = SaveUtils.PROFILES_SAVE_ROOT_PATH;
            Directory.CreateDirectory(profilesRoot);
            PlatformMgr.Instance?.LoadProfileFromJson(profilesRoot);

            ProfileInstance chosen = null;
            if (targetProfileGuid != 0)
            {
                chosen = profileBhv.GetProfileByGUID(targetProfileGuid);
                if (chosen != null)
                {
                    profileBhv.SetCurrentProfile(targetProfileGuid);
                }
            }

            chosen = profileBhv.GetCurrentProfile();
            if (chosen != null)
            {
                SaveUtils.LoadNarrationForProfile(chosen);
                SaveUtils.LoadTutorialsForProfile(chosen);
                SaveUtils.LoadPlayerCollectionForProfile(chosen);
                SaveUtils.LoadLoadoutsForProfile(chosen.ProfileGuid);
                _log?.LogInfo(ModLoc.T(
                    $"[Sandbox] Loaded profile GUID={chosen.ProfileGuid} from {profilesRoot}",
                    $"[Sandbox] Загружен профиль GUID={chosen.ProfileGuid} из {profilesRoot}"));
            }
        }

        private static void SetRunSaveLocationPath(RunSaveLocation location, string newPath)
        {
            if (location == null || string.IsNullOrEmpty(newPath)) return;
            FieldInfo f = AccessTools.Field(typeof(RunSaveLocation), "m_Path");
            f?.SetValue(location, newPath);
        }

        private static void SaveParentDirPostfix(ref string __result)
        {
            if (_sandboxActive && !string.IsNullOrEmpty(GuestSandboxRoot))
            {
                __result = GuestSandboxRoot;
            }
        }
    }
}
