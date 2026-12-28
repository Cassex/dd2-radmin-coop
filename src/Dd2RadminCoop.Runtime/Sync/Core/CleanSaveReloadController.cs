using System;
using System.IO;
using System.Reflection;
using Assets.Code.Audio.Narration;
using Assets.Code.Game;
using Assets.Code.Map;
using Assets.Code.Platform;
using Assets.Code.Profile;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    /// <summary>
    /// Coordinates a clean rollback/reload of the last saved state on disk without overwriting it with dirty
    /// in-memory state. Available to Host and Offline mode; when triggered by Host during an active co-op session,
    /// Guest receives DevCleanReloadNotice, exits safely to Main Menu while its sandbox is still active, disconnects,
    /// and automatically reconnects to pull Host's freshly reloaded checkpoint.
    /// </summary>
    public sealed class CleanSaveReloadController
    {
        private enum ReloadPhase
        {
            Idle = 0,
            HostWaitingNoticeFlush = 1,
            HostExitingToMainMenu = 2,
            HostReloadingAndContinuing = 3,
            HostWaitingPlayableScene = 4,
            GuestExitingToMainMenu = 5,
            GuestWaitingReconnect = 6
        }

        private readonly Dd2RadminCoopRuntime _runtime;
        private readonly ManualLogSource _log;

        private ReloadPhase _phase = ReloadPhase.Idle;
        private float _phaseEnteredAt;
        private float _startedAt;
        private float _lastExitAttemptAt = -999f;
        private float _nextContinueAttemptAt;
        private int _continueAttempts;
        private GameType _targetGameType = GameType.EXPEDITION;
        private uint _targetProfileGuid;
        private string _preserveProfileName = string.Empty;
        private byte[] _pendingSnapshotBytes;
        private string _activeOperationLabel = "Save reload";

        private string _guestReconnectIp = string.Empty;
        private int _guestReconnectPort;
        private float _guestReconnectAt;
        private int _guestReconnectAttempts;

        public static bool SuppressDiskSaves { get; private set; }

        public static void SetDiskSaveSuppression(bool suppress)
        {
            SuppressDiskSaves = suppress;
        }

        public bool IsHostReloadInProgress =>
            _phase == ReloadPhase.HostWaitingNoticeFlush
            || _phase == ReloadPhase.HostExitingToMainMenu
            || _phase == ReloadPhase.HostReloadingAndContinuing
            || _phase == ReloadPhase.HostWaitingPlayableScene;

        public bool IsGuestReloadInProgress =>
            _phase == ReloadPhase.GuestExitingToMainMenu
            || _phase == ReloadPhase.GuestWaitingReconnect;

        public bool IsAnyReloadInProgress => _phase != ReloadPhase.Idle;

        public string StatusText { get; private set; } = string.Empty;

        public CleanSaveReloadController(Dd2RadminCoopRuntime runtime, ManualLogSource log)
        {
            _runtime = runtime;
            _log = log;
        }

        public static void InstallPatches(Harmony harmony, ManualLogSource log)
        {
            try
            {
                var noCbPrefix = new HarmonyMethod(typeof(CleanSaveReloadController), nameof(SuppressSaveNoCallbackPrefix));
                var cbPrefix = new HarmonyMethod(typeof(CleanSaveReloadController), nameof(SuppressSaveWithCallbackPrefix));

                PatchIfFound(harmony, AccessTools.Method(typeof(SaveUtils), nameof(SaveUtils.SaveCurrentGameMode), new[] { typeof(string), typeof(bool) }), noCbPrefix);
                PatchIfFound(harmony, AccessTools.Method(typeof(SaveUtils), "SaveCurrentGameModeAsync"), noCbPrefix);
                PatchIfFound(harmony, AccessTools.Method(typeof(SaveUtils), nameof(SaveUtils.SaveCurrentProfile), Type.EmptyTypes), noCbPrefix);
                PatchIfFound(harmony, AccessTools.Method(typeof(PlatformMgr), nameof(PlatformMgr.SaveCurrentProfile), new[] { typeof(bool) }), noCbPrefix);
                PatchIfFound(harmony, AccessTools.Method(typeof(PlatformMgr), nameof(PlatformMgr.SaveRunToFile)), cbPrefix);

                log?.LogInfo(ModLoc.T(
                    "[DevReload] Installed disk-save protection for clean save reload.",
                    "[DevReload] Установлена защита от перезаписи сейва на время аккуратной перезагрузки."));
            }
            catch (Exception ex)
            {
                log?.LogWarning(ModLoc.T(
                    $"[DevReload] Failed to install save-protection patches: {ex.Message}",
                    $"[DevReload] Не удалось установить патчи защиты от сохранения: {ex.Message}"));
            }
        }

        public static void ResetStaticGuard()
        {
            SuppressDiskSaves = false;
        }

        public bool StartHostOrOfflineReload()
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Save reload is available to Host or Offline mode only.",
                    "Перезагрузка сейва доступна только Хосту или в оффлайне."));
                return false;
            }

            if (IsAnyReloadInProgress)
            {
                return false;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            _targetGameType = CaptureCurrentGameType();
            CaptureActiveProfileTarget();
            _pendingSnapshotBytes = null;
            _activeOperationLabel = ModLoc.T("Reload save from disk", "Перезагрузка сейва с диска");
            return BeginHostProfileLoadFlow(mode, "host-clean-reload");
        }

        public bool StartHostOrOfflineLoadEmbeddedValley(string operationLabel = null)
        {
            if (!DevSaveSnapshotService.TryReadEmbeddedValleyTemplate(out byte[] bytes, out string err))
            {
                _log.LogWarning(ModLoc.T(
                    $"[DevReload] Failed to read embedded Valley template: {err}",
                    $"[DevReload] Не удалось прочитать вшитый эталон Долины: {err}"));
                _runtime.Ui.PushToast(ModLoc.T($"Valley template error: {err}", $"Ошибка эталона Долины: {err}"));
                return false;
            }

            return StartHostOrOfflineLoadSnapshotBytes(
                bytes,
                string.IsNullOrWhiteSpace(operationLabel)
                    ? ModLoc.T("Start from Valley ('Darkest' template)", "Начать с Долины (эталон «Darkest»)")
                    : operationLabel,
                GameType.EXPEDITION);
        }

        public bool StartHostOrOfflineLoadSnapshotFile(string zipPath, string operationLabel = null, GameType gameType = null)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            {
                _runtime.Ui.PushToast(ModLoc.T("Selected save file not found.", "Файл выбранного сейва не найден."));
                return false;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(zipPath);
                string label = string.IsNullOrWhiteSpace(operationLabel)
                    ? ModLoc.T(
                        $"Loading save '{Path.GetFileNameWithoutExtension(zipPath)}'",
                        $"Загрузка сейва «{Path.GetFileNameWithoutExtension(zipPath)}»")
                    : operationLabel;
                return StartHostOrOfflineLoadSnapshotBytes(bytes, label, gameType ?? GameType.EXPEDITION);
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[DevReload] Error reading save archive '{zipPath}': {ex}",
                    $"[DevReload] Ошибка чтения архива сейва '{zipPath}': {ex}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    $"Failed to read save file: {ex.Message}",
                    $"Не удалось прочитать файл сейва: {ex.Message}"));
                return false;
            }
        }

        public bool StartHostOrOfflineLoadSnapshotBytes(byte[] zipBytes, string operationLabel, GameType gameType = null)
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Loading a save is available to Host or Offline mode only.",
                    "Загрузка сейва доступна только Хосту или в оффлайне."));
                return false;
            }

            if (IsAnyReloadInProgress)
            {
                return false;
            }

            if (zipBytes == null || zipBytes.Length == 0)
            {
                _runtime.Ui.PushToast(ModLoc.T("Save archive is empty.", "Архив сейва пуст."));
                return false;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            _targetGameType = gameType ?? GameType.EXPEDITION;
            CaptureActiveProfileTarget();
            _pendingSnapshotBytes = zipBytes;
            _activeOperationLabel = string.IsNullOrWhiteSpace(operationLabel)
                ? ModLoc.T("Load save", "Загрузка сейва")
                : operationLabel;
            return BeginHostProfileLoadFlow(mode, "dev-load-snapshot");
        }

        private void CaptureActiveProfileTarget()
        {
            _targetProfileGuid = 0u;
            _preserveProfileName = string.Empty;
            if (ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null)
            {
                var p = ProfileBhv.Instance.GetCurrentProfile();
                if (p != null)
                {
                    _targetProfileGuid = p.ProfileGuid;
                    _preserveProfileName = p.GetName() ?? string.Empty;
                }
                else
                {
                    _targetProfileGuid = ProfileBhv.Instance.GetCurrentProfileGuid();
                }
            }
        }

        public bool TryStartHostOrOfflineLoadProfileByName(string profileName, GameType gameType, string operationLabel)
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Loading a save is available to Host or Offline mode only.",
                    "Загрузка сейва доступна только Хосту или в оффлайне."));
                return false;
            }

            if (IsAnyReloadInProgress)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(profileName) || !ProfileBhv.HasInstance(false) || ProfileBhv.Instance == null)
            {
                return false;
            }

            ProfileInstance matched = FindProfileByName(ProfileBhv.Instance, profileName);
            if (matched == null)
            {
                return false;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            _targetGameType = gameType ?? GameType.EXPEDITION;
            _targetProfileGuid = matched.ProfileGuid;
            _activeOperationLabel = string.IsNullOrWhiteSpace(operationLabel)
                ? ModLoc.T($"Loading profile '{profileName}'", $"Загрузка профиля «{profileName}»")
                : operationLabel;

            _log.LogInfo(ModLoc.T(
                $"[DevReload] Found profile '{matched.GetName()}' (GUID={matched.ProfileGuid}) — starting clean load.",
                $"[DevReload] Найден профиль '{matched.GetName()}' (GUID={matched.ProfileGuid}) — запускаю чистую загрузку."));
            return BeginHostProfileLoadFlow(mode, "dev-load-valley-profile");
        }

        private static ProfileInstance FindProfileByName(ProfileBhv profileBhv, string targetName)
        {
            if (profileBhv == null || string.IsNullOrWhiteSpace(targetName)) return null;
            string needle = targetName.Trim();
            try
            {
                int count = profileBhv.GetNumberOfProfiles();
                for (int i = 0; i < count; i++)
                {
                    ProfileInstance p = profileBhv.GetProfileAtIndex(i);
                    if (p == null) continue;
                    string n = p.GetName();
                    if (!string.IsNullOrWhiteSpace(n) && string.Equals(n.Trim(), needle, StringComparison.OrdinalIgnoreCase))
                    {
                        return p;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private bool BeginHostProfileLoadFlow(GameModeType mode, string noticeReason)
        {
            _startedAt = Time.unscaledTime;
            _lastExitAttemptAt = -999f;
            _continueAttempts = 0;

            _runtime.ResetGameplaySyncControllersForReload();

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                _runtime.Net.SendReliable(PacketType.DevCleanReloadNotice, new DevCleanReloadNoticePacket
                {
                    ReconnectDelaySeconds = 2.5f,
                    Reason = noticeReason ?? "host-clean-reload"
                }.Write);

                SetPhase(ReloadPhase.HostWaitingNoticeFlush, ModLoc.T(
                    $"{_activeOperationLabel}: notifying Guest...",
                    $"{_activeOperationLabel}: уведомляю Гостя..."));
                _runtime.Ui.PushToast(ModLoc.T(
                    $"{_activeOperationLabel} (Guest will disconnect and reconnect)...",
                    $"{_activeOperationLabel} (Гость отключится и переподключится)..."));
            }
            else if (mode == GameModeType.MAIN_MENU)
            {
                SuppressDiskSaves = false;
                _nextContinueAttemptAt = Time.unscaledTime + 0.15f;
                SetPhase(ReloadPhase.HostReloadingAndContinuing, ModLoc.T(
                    $"{_activeOperationLabel}: running Continue...",
                    $"{_activeOperationLabel}: запуск Continue..."));
                _runtime.Ui.PushToast($"{_activeOperationLabel}...");
            }
            else
            {
                SuppressDiskSaves = true;
                SetPhase(ReloadPhase.HostExitingToMainMenu, ModLoc.T(
                    $"{_activeOperationLabel}: exiting to menu without saving...",
                    $"{_activeOperationLabel}: выход в меню без сохранения..."));
                _runtime.Ui.PushToast($"{_activeOperationLabel}...");
            }

            _log.LogInfo(ModLoc.T(
                $"[DevReload] Host/Solo starting '{_activeOperationLabel}' (mode={mode}, gameType={_targetGameType}, profileGuid={_targetProfileGuid}).",
                $"[DevReload] Хост/Соло начинает '{_activeOperationLabel}' (mode={mode}, gameType={_targetGameType}, profileGuid={_targetProfileGuid})."));
            return true;
        }

        public void HandleGuestCleanReloadNotice(DevCleanReloadNoticePacket notice)
        {
            if (!_runtime.Net.IsGuest) return;

            _guestReconnectIp = _runtime.Settings.LastHostAddress.Value;
            _guestReconnectPort = _runtime.Settings.GamePort.Value;
            float delay = notice != null ? Mathf.Clamp(notice.ReconnectDelaySeconds, 1.5f, 8.0f) : 2.5f;
            _guestReconnectAt = Time.unscaledTime + delay;
            _guestReconnectAttempts = 0;
            _startedAt = Time.unscaledTime;
            _lastExitAttemptAt = -999f;

            _runtime.ResetGameplaySyncControllersForReload();
            SuppressDiskSaves = true;

            SetPhase(ReloadPhase.GuestExitingToMainMenu, ModLoc.T(
                "Host is reloading save — returning to menu to reconnect...",
                "Хост перезагружает сейв — выхожу в меню для переподключения..."));
            _runtime.Ui.PushToast(ModLoc.T(
                "Host is reloading save: disconnecting and reconnecting automatically...",
                "Хост перезагружает сейв: отключаюсь и переподключусь автоматически..."));
            _log.LogInfo(ModLoc.T(
                $"[DevReload] Guest received DevCleanReloadNotice (delay={delay:F1}s, target={_guestReconnectIp}:{_guestReconnectPort}).",
                $"[DevReload] Гость получил DevCleanReloadNotice (delay={delay:F1}s, target={_guestReconnectIp}:{_guestReconnectPort})."));
        }

        public void Abort(string statusMessage = "")
        {
            SuppressDiskSaves = false;
            _pendingSnapshotBytes = null;
            _phase = ReloadPhase.Idle;
            StatusText = statusMessage ?? string.Empty;

            if (SaveSandboxPatch.IsSandboxActive
                && !_runtime.Net.IsPartnerConnected
                && ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.MAIN_MENU)
            {
                SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
            }
        }

        public void Tick()
        {
            if (_phase == ReloadPhase.Idle) return;

            // Safety timeout so disk-save suppression can never get stuck
            if (Time.unscaledTime - _startedAt > 35f)
            {
                _log.LogWarning(ModLoc.T(
                    $"[DevReload] Operation timeout in phase {_phase} -> aborting.",
                    $"[DevReload] Таймаут операции на фазе {_phase} -> сброс."));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Save reload timeout — state reset.",
                    "Таймаут перезагрузки сейва — состояние сброшено."));
                Abort(ModLoc.T("Reset on timeout", "Сброшено по таймауту"));
                return;
            }

            switch (_phase)
            {
                case ReloadPhase.HostWaitingNoticeFlush:
                    TickHostWaitingNoticeFlush();
                    break;

                case ReloadPhase.HostExitingToMainMenu:
                    TickHostExitingToMainMenu();
                    break;

                case ReloadPhase.HostReloadingAndContinuing:
                    TickHostReloadingAndContinuing();
                    break;

                case ReloadPhase.HostWaitingPlayableScene:
                    TickHostWaitingPlayableScene();
                    break;

                case ReloadPhase.GuestExitingToMainMenu:
                    TickGuestExitingToMainMenu();
                    break;

                case ReloadPhase.GuestWaitingReconnect:
                    TickGuestWaitingReconnect();
                    break;
            }
        }

        private void TickHostWaitingNoticeFlush()
        {
            if (!_runtime.Net.IsPartnerConnected || Time.unscaledTime - _phaseEnteredAt >= 0.35f)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                if (mode == GameModeType.MAIN_MENU)
                {
                    SuppressDiskSaves = false;
                    _nextContinueAttemptAt = Time.unscaledTime + 0.25f;
                    SetPhase(ReloadPhase.HostReloadingAndContinuing, ModLoc.T(
                        $"{_activeOperationLabel}: loading profile from disk...",
                        $"{_activeOperationLabel}: загрузка профиля с диска..."));
                }
                else
                {
                    SuppressDiskSaves = true;
                    SetPhase(ReloadPhase.HostExitingToMainMenu, ModLoc.T(
                        $"{_activeOperationLabel}: exiting to main menu without saving...",
                        $"{_activeOperationLabel}: выход в главное меню без сохранения..."));
                }
            }
        }

        private void TickHostExitingToMainMenu()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU)
            {
                SuppressDiskSaves = false;
                _nextContinueAttemptAt = Time.unscaledTime + 0.30f;
                SetPhase(ReloadPhase.HostReloadingAndContinuing, ModLoc.T(
                    "Reloading profile from disk and running Continue...",
                    "Перечитывание профиля с диска и запуск Continue..."));
                return;
            }

            if (SaveUtils.IsSaveInProgress) return;

            if (Time.unscaledTime - _lastExitAttemptAt >= 3.0f)
            {
                _lastExitAttemptAt = Time.unscaledTime;
                ExitToMainMenuWithoutSaving();
            }
        }

        private void TickHostReloadingAndContinuing()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != GameModeType.MAIN_MENU)
            {
                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
                {
                    CompleteHostReload(mode);
                }
                return;
            }

            if (Time.unscaledTime < _nextContinueAttemptAt) return;
            _nextContinueAttemptAt = Time.unscaledTime + 1.0f;

            if (!MainMenuControllerBhv.HasInstance(false) || MainMenuControllerBhv.Instance == null)
            {
                return;
            }

            try
            {
                if (_continueAttempts == 0)
                {
                    if (_pendingSnapshotBytes != null)
                    {
                        byte[] snapBytes = _pendingSnapshotBytes;
                        _pendingSnapshotBytes = null;
                        if (!DevSaveSnapshotService.TryApplySnapshotToActiveProfile(
                                snapBytes,
                                _targetProfileGuid,
                                _preserveProfileName,
                                _log,
                                out _,
                                out string snapErr))
                        {
                            _runtime.Ui.PushToast(ModLoc.T(
                                $"Error applying save: {snapErr}",
                                $"Ошибка применения сейва: {snapErr}"));
                            Abort(ModLoc.T($"Error: {snapErr}", $"Ошибка: {snapErr}"));
                            return;
                        }
                    }

                    SaveSandboxPatch.ReloadProfileByGuid(_targetProfileGuid);
                }

                _continueAttempts++;
                bool started = MainMenuControllerBhv.Instance.OnContinueGameType(
                    _targetGameType,
                    out SaveUtils.SaveValidationAction validation,
                    out SaveUtils.SaveFailureReason failure);

                _log.LogInfo(ModLoc.T(
                    $"[DevReload] OnContinueGameType({_targetGameType}) attempt #{_continueAttempts}: started={started}, validation={validation}, failure={failure}",
                    $"[DevReload] OnContinueGameType({_targetGameType}) попытка #{_continueAttempts}: started={started}, validation={validation}, failure={failure}"));

                if (started)
                {
                    SetPhase(ReloadPhase.HostWaitingPlayableScene, ModLoc.T(
                        "Loading latest save from disk...",
                        "Загрузка последнего сохранения с диска..."));
                }
                else if (_continueAttempts >= 4)
                {
                    _runtime.Ui.PushToast(ModLoc.T(
                        $"Failed to continue save from disk ({failure}).",
                        $"Не удалось продолжить сейв с диска ({failure})."));
                    Abort(ModLoc.T($"Continue error: {failure}", $"Ошибка Continue: {failure}"));
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[DevReload] Error reloading save: {ex}",
                    $"[DevReload] Ошибка при перезагрузке сейва: {ex}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Error reloading save (see BepInEx log).",
                    "Ошибка при перезагрузке сейва (см. лог BepInEx)."));
                Abort(ModLoc.T($"Error: {ex.Message}", $"Ошибка: {ex.Message}"));
            }
        }

        private void TickHostWaitingPlayableScene()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                CompleteHostReload(mode);
            }
        }

        private void CompleteHostReload(GameModeType loadedMode)
        {
            SuppressDiskSaves = false;
            _phase = ReloadPhase.Idle;
            StatusText = ModLoc.T(
                $"{_activeOperationLabel} — done ({loadedMode}) at {DateTime.Now:HH:mm:ss}",
                $"{_activeOperationLabel} — готово ({loadedMode}) в {DateTime.Now:HH:mm:ss}");
            _runtime.Ui.PushToast(ModLoc.T(
                $"{_activeOperationLabel}: done!",
                $"{_activeOperationLabel}: готово!"));
            _log.LogInfo(ModLoc.T(
                $"[DevReload] Host/Solo completed '{_activeOperationLabel}' into mode {loadedMode}.",
                $"[DevReload] Хост/Соло завершил '{_activeOperationLabel}' в режим {loadedMode}."));

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                _runtime.Checkpoints.RequestHostCheckpointTransfer("dev-clean-reload");
            }
        }

        private void TickGuestExitingToMainMenu()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU)
            {
                // Safe point: Guest is now in MAIN_MENU, so disabling sandbox and disconnecting cannot touch personal saves!
                SuppressDiskSaves = false;
                _runtime.LeaveSessionSilent(ModLoc.T("Host is reloading save", "Хост перезагружает сейв"));
                _guestReconnectAt = Math.Max(_guestReconnectAt, Time.unscaledTime + 1.5f);
                SetPhase(ReloadPhase.GuestWaitingReconnect, ModLoc.T(
                    "Disconnected — waiting for auto-reconnect to Host...",
                    "Отключено — ожидание авто-переподключения к Хосту..."));
                return;
            }

            if (SaveUtils.IsSaveInProgress) return;

            if (Time.unscaledTime - _lastExitAttemptAt >= 3.0f)
            {
                _lastExitAttemptAt = Time.unscaledTime;
                ExitToMainMenuWithoutSaving();
            }
        }

        private void TickGuestWaitingReconnect()
        {
            if (_runtime.Net.IsPartnerConnected)
            {
                _phase = ReloadPhase.Idle;
                StatusText = ModLoc.T(
                    $"Reconnected to Host at {DateTime.Now:HH:mm:ss}",
                    $"Переподключено к Хосту в {DateTime.Now:HH:mm:ss}");
                return;
            }

            if (Time.unscaledTime < _guestReconnectAt) return;

            if (_runtime.Net.Role == TransportRole.Connecting)
            {
                _guestReconnectAt = Time.unscaledTime + 1.5f;
                return;
            }

            if (string.IsNullOrWhiteSpace(_guestReconnectIp))
            {
                Abort(ModLoc.T("No Host IP configured for reconnect", "Не указан IP Хоста для переподключения"));
                return;
            }

            _guestReconnectAttempts++;
            if (_guestReconnectAttempts > 12)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Failed to auto-reconnect to Host (please reconnect in F8).",
                    "Не удалось автоматически переподключиться к Хосту (подключитесь в F8)."));
                Abort(ModLoc.T("Reconnect failed", "Переподключение не удалось"));
                return;
            }

            StatusText = ModLoc.T(
                $"Reconnecting to {_guestReconnectIp}:{_guestReconnectPort} (attempt #{_guestReconnectAttempts})...",
                $"Переподключение к {_guestReconnectIp}:{_guestReconnectPort} (попытка #{_guestReconnectAttempts})...");
            _log.LogInfo(ModLoc.T(
                $"[DevReload] Guest reconnecting to {_guestReconnectIp}:{_guestReconnectPort} (attempt #{_guestReconnectAttempts}).",
                $"[DevReload] Гость переподключается к {_guestReconnectIp}:{_guestReconnectPort} (попытка #{_guestReconnectAttempts})."));
            _runtime.JoinHostSession(_guestReconnectIp, _guestReconnectPort);
            _guestReconnectAt = Time.unscaledTime + 2.0f;
        }

        private void ExitToMainMenuWithoutSaving()
        {
            ExitToMainMenuWithoutSavingStatic(_log);
        }

        public static void ExitToMainMenuWithoutSavingStatic(ManualLogSource log)
        {
            try
            {
                // 1) Close any active Story/Assistance modal so it doesn't block returning to Main Menu
                Type storyBhvType = AccessTools.TypeByName("Assets.Code.Story.StoryBhv");
                if (storyBhvType != null)
                {
                    object storyInst = UnityEngine.Object.FindObjectOfType(storyBhvType);
                    if (storyInst != null && Traverse.Create(storyInst).Method("IsRunning").GetValue<bool>())
                    {
                        Traverse.Create(storyInst).Method("EndStory").GetValue();
                    }
                }

                // 2) Clear open UI screen stack and stop active narration
                if (SingletonMonoBehaviour<ScreenStackBhv>.HasInstance(false) && SingletonMonoBehaviour<ScreenStackBhv>.Instance != null)
                {
                    SingletonMonoBehaviour<ScreenStackBhv>.Instance.Clear();
                }

                if (SingletonMonoBehaviour<NarrationMgr>.HasInstance(false) && SingletonMonoBehaviour<NarrationMgr>.Instance != null)
                {
                    SingletonMonoBehaviour<NarrationMgr>.Instance.Stop();
                }

                // 3) Transition cleanly to MAIN_MENU with MapMgrBhv.ClearGame() on exit complete (matching PauseMenuUiControllerBhv.ExitToMainMenu minus WriteSoftSaveToDisk)
                var gm = Singleton<GameModeMgr>.Instance;
                if (gm != null)
                {
                    gm.OnNextGameModeExitComplete(_ =>
                    {
                        try
                        {
                            if (MapMgrBhv.HasInstance(false) && MapMgrBhv.Instance != null)
                            {
                                MapMgrBhv.Instance.ClearGame();
                            }
                        }
                        catch (Exception clearEx)
                        {
                            log?.LogWarning(ModLoc.T(
                                $"[DevReload] Warning in ClearGame: {clearEx.Message}",
                                $"[DevReload] Предупреждение в ClearGame: {clearEx.Message}"));
                        }
                    });

                    gm.SetMode(GameModeType.MAIN_MENU, isLoad: false, transitionOverride: null, showTransitionThrobberOverride: null, unloadEverything: false, isGameOverTransition: false);
                    return;
                }

                if (MapMgrBhv.HasInstance(false) && MapMgrBhv.Instance != null)
                {
                    MapMgrBhv.Instance.ReturnToMainMenu();
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning(ModLoc.T(
                    $"[DevReload] Error exiting to main menu without saving: {ex.Message}",
                    $"[DevReload] Ошибка при выходе в главное меню без сохранения: {ex.Message}"));
            }
        }

        private static GameType CaptureCurrentGameType()
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                if (gt != null && gt.CurrentGameType != null)
                {
                    return gt.CurrentGameType;
                }
            }
            catch
            {
            }
            return GameType.EXPEDITION;
        }

        private void SetPhase(ReloadPhase phase, string status)
        {
            _phase = phase;
            _phaseEnteredAt = Time.unscaledTime;
            StatusText = status;
        }

        private static void PatchIfFound(Harmony harmony, MethodBase method, HarmonyMethod prefix)
        {
            if (method != null)
            {
                harmony.Patch(method, prefix: prefix);
            }
        }

        private static bool SuppressSaveNoCallbackPrefix()
        {
            return !SuppressDiskSaves;
        }

        private static bool SuppressSaveWithCallbackPrefix(Action __0)
        {
            if (!SuppressDiskSaves) return true;
            try
            {
                __0?.Invoke();
            }
            catch
            {
            }
            return false;
        }
    }
}
