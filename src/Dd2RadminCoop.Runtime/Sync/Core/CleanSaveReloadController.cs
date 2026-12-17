using System;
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

                log?.LogInfo("[DevReload] Установлена защита от перезаписи сейва на время аккуратной перезагрузки.");
            }
            catch (Exception ex)
            {
                log?.LogWarning($"[DevReload] Не удалось установить патчи защиты от сохранения: {ex.Message}");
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
                _runtime.Ui.PushToast("Перезагрузка сейва доступна только Хосту или в оффлайне.");
                return false;
            }

            if (IsAnyReloadInProgress)
            {
                return false;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (!ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                _runtime.Ui.PushToast("Войдите в кампанию/забег перед перезагрузкой сейва.");
                return false;
            }

            _targetGameType = CaptureCurrentGameType();
            _targetProfileGuid = ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null
                ? ProfileBhv.Instance.GetCurrentProfileGuid()
                : 0u;
            _startedAt = Time.unscaledTime;
            _lastExitAttemptAt = -999f;
            _continueAttempts = 0;

            _runtime.ResetGameplaySyncControllersForReload();

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                _runtime.Net.SendReliable(PacketType.DevCleanReloadNotice, new DevCleanReloadNoticePacket
                {
                    ReconnectDelaySeconds = 2.5f,
                    Reason = "host-clean-reload"
                }.Write);

                SetPhase(ReloadPhase.HostWaitingNoticeFlush, "Уведомление Гостя об отключении перед перезагрузкой...");
                _runtime.Ui.PushToast("Запущена аккуратная перезагрузка сейва (Гость отключится и переподключится)...");
            }
            else
            {
                SuppressDiskSaves = true;
                SetPhase(ReloadPhase.HostExitingToMainMenu, "Выход в главное меню без перезаписи сейва...");
                _runtime.Ui.PushToast("Запущена аккуратная перезагрузка сейва с диска...");
            }

            _log.LogInfo($"[DevReload] Хост/Соло начинает чистую перезагрузку сейва (mode={mode}, gameType={_targetGameType}, profileGuid={_targetProfileGuid}).");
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

            SetPhase(ReloadPhase.GuestExitingToMainMenu, "Хост перезагружает сейв — выхожу в меню для переподключения...");
            _runtime.Ui.PushToast("Хост перезагружает сейв: отключаюсь и переподключусь автоматически...");
            _log.LogInfo($"[DevReload] Гость получил DevCleanReloadNotice (delay={delay:F1}s, target={_guestReconnectIp}:{_guestReconnectPort}).");
        }

        public void Abort(string statusMessage = "")
        {
            SuppressDiskSaves = false;
            _phase = ReloadPhase.Idle;
            StatusText = statusMessage ?? string.Empty;
        }

        public void Tick()
        {
            if (_phase == ReloadPhase.Idle) return;

            // Safety timeout so disk-save suppression can never get stuck
            if (Time.unscaledTime - _startedAt > 35f)
            {
                _log.LogWarning($"[DevReload] Таймаут операции на фазе {_phase} -> сброс.");
                _runtime.Ui.PushToast("Таймаут перезагрузки сейва — состояние сброшено.");
                Abort("Сброшено по таймауту");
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
                SuppressDiskSaves = true;
                SetPhase(ReloadPhase.HostExitingToMainMenu, "Выход в главное меню без перезаписи сейва...");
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
                SetPhase(ReloadPhase.HostReloadingAndContinuing, "Перечитывание профиля с диска и запуск Continue...");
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
                    SaveSandboxPatch.ReloadProfileByGuid(_targetProfileGuid);
                }

                _continueAttempts++;
                bool started = MainMenuControllerBhv.Instance.OnContinueGameType(
                    _targetGameType,
                    out SaveUtils.SaveValidationAction validation,
                    out SaveUtils.SaveFailureReason failure);

                _log.LogInfo($"[DevReload] OnContinueGameType({_targetGameType}) попытка #{_continueAttempts}: started={started}, validation={validation}, failure={failure}");

                if (started)
                {
                    SetPhase(ReloadPhase.HostWaitingPlayableScene, "Загрузка последнего сохранения с диска...");
                }
                else if (_continueAttempts >= 4)
                {
                    _runtime.Ui.PushToast($"Не удалось продолжить сейв с диска ({failure}).");
                    Abort($"Ошибка Continue: {failure}");
                }
            }
            catch (Exception ex)
            {
                _log.LogError($"[DevReload] Ошибка при перезагрузке сейва: {ex}");
                _runtime.Ui.PushToast("Ошибка при перезагрузке сейва (см. лог BepInEx).");
                Abort($"Ошибка: {ex.Message}");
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
            StatusText = $"Сейв перезагружен ({loadedMode}) в {DateTime.Now:HH:mm:ss}";
            _runtime.Ui.PushToast("Сейв аккуратно перезагружен с диска!");
            _log.LogInfo($"[DevReload] Хост/Соло завершил чистую перезагрузку в режим {loadedMode}.");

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
                _runtime.LeaveSessionSilent("Хост перезагружает сейв");
                _guestReconnectAt = Math.Max(_guestReconnectAt, Time.unscaledTime + 1.5f);
                SetPhase(ReloadPhase.GuestWaitingReconnect, "Отключено — ожидание авто-переподключения к Хосту...");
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
                StatusText = $"Переподключено к Хосту в {DateTime.Now:HH:mm:ss}";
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
                Abort("Не указан IP Хоста для переподключения");
                return;
            }

            _guestReconnectAttempts++;
            if (_guestReconnectAttempts > 12)
            {
                _runtime.Ui.PushToast("Не удалось автоматически переподключиться к Хосту (подключитесь в F8).");
                Abort("Переподключение не удалось");
                return;
            }

            StatusText = $"Переподключение к {_guestReconnectIp}:{_guestReconnectPort} (попытка #{_guestReconnectAttempts})...";
            _log.LogInfo($"[DevReload] Гость переподключается к {_guestReconnectIp}:{_guestReconnectPort} (попытка #{_guestReconnectAttempts}).");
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
                            log?.LogWarning($"[DevReload] Предупреждение в ClearGame: {clearEx.Message}");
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
                log?.LogWarning($"[DevReload] Ошибка при выходе в главное меню без сохранения: {ex.Message}");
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
