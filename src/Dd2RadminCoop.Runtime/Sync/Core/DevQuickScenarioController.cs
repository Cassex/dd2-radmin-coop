using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Code.Actor;
using Assets.Code.Boss;
using Assets.Code.Campaign;
using Assets.Code.Combat;
using Assets.Code.Game;
using Assets.Code.Game.StageCoach;
using Assets.Code.Map.Triggers;
using Assets.Code.Platform;
using Assets.Code.Profile;
using Assets.Code.Roster;
using Assets.Code.Run;
using Assets.Code.Story;
using Assets.Code.Story.Events;
using Assets.Code.UI;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    /// <summary>
    /// Developer Mode quick-scenario runner (Host & Offline):
    /// 1) Start a brand-new Expedition right after the intro cutscene.
    /// 2) Start a brand-new Expedition fast-forwarded straight into the Valley with default starter settings
    ///    (Act 1 Denial, Altar skipped, 4 default starter heroes: Plague Doctor, Grave Robber, Highwayman, Man-at-Arms).
    /// 3) Trigger the fixed first Valley road combat (valley_gaunts_1) synchronously for Host and Guest.
    /// 4) Trigger a standard Assistance Encounter (StoryType.ASSISTANCE) synchronously for Host and Guest.
    /// </summary>
    public sealed class DevQuickScenarioController
    {
        private enum ScenarioPhase
        {
            Idle = 0,
            WaitingNoticeFlush = 1,
            ExitingToMainMenu = 2,
            StartingNewExpedition = 3,
            WaitingNewRunStart = 4,
            AutoAdvancingToValley = 5
        }

        public const string DefaultValleyBattleId = "valley_gaunts_1";
        private const string DefaultAssistanceDrawTagsCsv = "assist_destitute_mandatory,assist_destitute_basic,assist_destitute_basic";
        private const string DefaultAssistanceBattleTable = "valley_road_mashes";
        private const string DefaultConfessionBossId = "brain";

        private static readonly string[] DefaultStarterHeroIds =
        {
            "plague_doctor",
            "grave_robber",
            "highwayman",
            "man_at_arms"
        };

        private static readonly AccessTools.FieldRef<StageCoachVehicleControlBhv, StageCoachInternalState> CoachStateRef =
            AccessTools.FieldRefAccess<StageCoachVehicleControlBhv, StageCoachInternalState>("m_state");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, List<uint>> HeroAvailableGuidsRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, List<uint>>("m_HeroActorGuids");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, bool> HeroRosterConfirmedRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, bool>("m_RosterConfirmed");

        private readonly Dd2RadminCoopRuntime _runtime;
        private readonly ManualLogSource _log;

        private ScenarioPhase _phase = ScenarioPhase.Idle;
        private bool _autoAdvanceToValley;
        private float _startedAt;
        private float _phaseEnteredAt;
        private float _lastExitAttemptAt = -999f;
        private float _startExpeditionAt;
        private float _lastAutoActionAt = -999f;
        private float _enteredCrossroadsAt = -1f;
        private bool _crossroadsPopulated;
        private float _confirmCrossroadsAt = -1f;
        private bool _passedCrossroads;
        private bool _bossConfirmTriggered;

        public bool IsHostTransitionInProgress => _phase != ScenarioPhase.Idle;
        public string StatusText { get; private set; } = string.Empty;

        public DevQuickScenarioController(Dd2RadminCoopRuntime runtime, ManualLogSource log)
        {
            _runtime = runtime;
            _log = log;
        }

        public bool StartNewGameAfterCutscene()
        {
            return BeginNewExpeditionFlow(autoAdvanceToValley: false);
        }

        public bool StartNewGameFromValley()
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Starting a new game is available to Host or Offline mode only.",
                    "Запуск новой игры доступен только Хосту или в оффлайне."));
                return false;
            }

            if (_phase != ScenarioPhase.Idle || _runtime.CleanReload.IsAnyReloadInProgress)
            {
                return false;
            }

            // Overwrite active profile (with automatic backup in dev_backups/) from embedded read-only Valley template
            if (_runtime.CleanReload.StartHostOrOfflineLoadEmbeddedValley(ModLoc.T(
                "Start from Valley ('Darkest' template)",
                "Начать с Долины (эталон «Darkest»)")))
            {
                StatusText = ModLoc.T(
                    $"Loading Valley template into active profile ({DateTime.Now:HH:mm:ss})",
                    $"Загрузка эталона Долины в активный профиль ({DateTime.Now:HH:mm:ss})");
                return true;
            }

            _log.LogWarning(ModLoc.T(
                "[DevScenario] Embedded Valley template unavailable — falling back to auto-start.",
                "[DevScenario] Вшитый эталон Долины недоступен — использую запасной авто-старт."));
            return BeginNewExpeditionFlow(autoAdvanceToValley: true);
        }

        public bool TriggerValleyCombat()
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Triggering combat is available to Host or Offline mode only.",
                    "Запуск боя доступен только Хосту или в оффлайне."));
                return false;
            }

            if (!CanTriggerRoadEventNow(out string reason))
            {
                _runtime.Ui.PushToast(reason);
                return false;
            }

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                _runtime.Net.SendReliable(PacketType.DevTriggerEvent, new DevTriggerEventPacket
                {
                    Kind = DevTriggerEventKind.ValleyCombat,
                    PayloadId = DefaultValleyBattleId,
                    SecondaryPayload = string.Empty
                }.Write);
            }

            bool ok = ExecuteLocalValleyCombat(DefaultValleyBattleId);
            if (ok)
            {
                StatusText = ModLoc.T(
                    $"Combat started ({DefaultValleyBattleId}) at {DateTime.Now:HH:mm:ss}",
                    $"Запущен бой ({DefaultValleyBattleId}) в {DateTime.Now:HH:mm:ss}");
                _runtime.Ui.PushToast(ModLoc.T(
                    "Test combat started (1st Valley fight)!",
                    "Запущен тестовый бой (1-й бой Долины)!"));
            }
            return ok;
        }

        public bool TriggerAssistanceStory()
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Triggering Assistance Encounter is available to Host or Offline mode only.",
                    "Запуск страждущих доступен только Хосту или в оффлайне."));
                return false;
            }

            if (!CanTriggerRoadEventNow(out string reason))
            {
                _runtime.Ui.PushToast(reason);
                return false;
            }

            ResolveAssistanceParameters(out string drawTagsCsv, out string battleTableId);

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                _runtime.Net.SendReliable(PacketType.DevTriggerEvent, new DevTriggerEventPacket
                {
                    Kind = DevTriggerEventKind.AssistanceStory,
                    PayloadId = drawTagsCsv,
                    SecondaryPayload = battleTableId
                }.Write);
            }

            bool ok = ExecuteLocalAssistanceStory(drawTagsCsv, battleTableId);
            if (ok)
            {
                StatusText = ModLoc.T(
                    $"Assistance Encounter started at {DateTime.Now:HH:mm:ss}",
                    $"Запущены страждущие в {DateTime.Now:HH:mm:ss}");
                _runtime.Ui.PushToast(ModLoc.T(
                    "Event triggered: Assistance Encounter!",
                    "Запущено событие: Посещение страждущих!"));
            }
            return ok;
        }

        public void HandleRemoteDevTriggerEvent(DevTriggerEventPacket pkt)
        {
            if (pkt == null || !_runtime.Net.IsGuest) return;

            if (pkt.Kind == DevTriggerEventKind.ValleyCombat)
            {
                string battleId = string.IsNullOrWhiteSpace(pkt.PayloadId) ? DefaultValleyBattleId : pkt.PayloadId;
                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Guest received synced combat trigger: {battleId}",
                    $"[DevScenario] Гость получил синхронный запуск боя: {battleId}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Host triggered test combat (1st Valley fight)...",
                    "Хост запустил тестовый бой (1-й бой Долины)..."));
                ExecuteLocalValleyCombat(battleId);
            }
            else if (pkt.Kind == DevTriggerEventKind.AssistanceStory)
            {
                string tagsCsv = string.IsNullOrWhiteSpace(pkt.PayloadId) ? DefaultAssistanceDrawTagsCsv : pkt.PayloadId;
                string battleTable = string.IsNullOrWhiteSpace(pkt.SecondaryPayload) ? DefaultAssistanceBattleTable : pkt.SecondaryPayload;
                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Guest received synced Assistance Encounter trigger (tags={tagsCsv}).",
                    $"[DevScenario] Гость получил синхронный запуск страждущих (tags={tagsCsv})."));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Host triggered event: Assistance Encounter...",
                    "Хост запустил событие: Посещение страждущих..."));
                ExecuteLocalAssistanceStory(tagsCsv, battleTable);
            }
        }

        public bool CanTriggerRoadEventNow(out string blockReason)
        {
            if (_phase != ScenarioPhase.Idle || _runtime.CleanReload.IsAnyReloadInProgress)
            {
                blockReason = ModLoc.T(
                    "Wait for the current reload/transition to finish.",
                    "Дождитесь завершения текущей перезагрузки/перехода.");
                return false;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != GameModeType.DRIVING)
            {
                blockReason = ModLoc.T(
                    "Events can only be triggered on the road (DRIVING mode).",
                    "Событие можно запустить только в пути (режим DRIVING).");
                return false;
            }

            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState())
            {
                blockReason = ModLoc.T(
                    "Scene transition in progress — try again in a second.",
                    "Идёт смена сцены — повторите через секунду.");
                return false;
            }

            if (SoftJsonResyncService.GetPartyActors().Count == 0)
            {
                blockReason = ModLoc.T(
                    "Party is not formed yet (pass the Crossroads or use 'Start from Valley').",
                    "Отряд героев ещё не сформирован (пройдите Перекрёсток или запустите «Новую игру с Долины»).");
                return false;
            }

            if (IsStoryCurrentlyRunning())
            {
                blockReason = ModLoc.T(
                    "Finish the currently open event first.",
                    "Сначала завершите текущее открытое событие.");
                return false;
            }

            blockReason = string.Empty;
            return true;
        }

        public void Abort(string status = "")
        {
            StopAutoDriveIfPresent();
            CleanSaveReloadController.SetDiskSaveSuppression(false);
            _phase = ScenarioPhase.Idle;
            _autoAdvanceToValley = false;
            StatusText = status ?? string.Empty;
        }

        public void Tick()
        {
            if (_phase == ScenarioPhase.Idle) return;

            float maxDuration = _autoAdvanceToValley ? 75f : 35f;
            if (Time.unscaledTime - _startedAt > maxDuration)
            {
                _log.LogWarning(ModLoc.T(
                    $"[DevScenario] Operation timeout in phase {_phase} -> aborting.",
                    $"[DevScenario] Таймаут операции на фазе {_phase} -> сброс."));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Quick-start timeout — operation stopped.",
                    "Таймаут быстрого старта — операция остановлена."));
                Abort(ModLoc.T("Stopped on timeout", "Остановлено по таймауту"));
                return;
            }

            switch (_phase)
            {
                case ScenarioPhase.WaitingNoticeFlush:
                    TickWaitingNoticeFlush();
                    break;

                case ScenarioPhase.ExitingToMainMenu:
                    TickExitingToMainMenu();
                    break;

                case ScenarioPhase.StartingNewExpedition:
                    TickStartingNewExpedition();
                    break;

                case ScenarioPhase.WaitingNewRunStart:
                    TickWaitingNewRunStart();
                    break;

                case ScenarioPhase.AutoAdvancingToValley:
                    TickAutoAdvancingToValley();
                    break;
            }
        }

        private bool BeginNewExpeditionFlow(bool autoAdvanceToValley)
        {
            if (_runtime.Net.IsGuest)
            {
                _runtime.Ui.PushToast(ModLoc.T(
                    "Starting a new game is available to Host or Offline mode only.",
                    "Запуск новой игры доступен только Хосту или в оффлайне."));
                return false;
            }

            if (_phase != ScenarioPhase.Idle || _runtime.CleanReload.IsAnyReloadInProgress)
            {
                return false;
            }

            _autoAdvanceToValley = autoAdvanceToValley;
            _startedAt = Time.unscaledTime;
            _lastExitAttemptAt = -999f;
            _lastAutoActionAt = -999f;
            _enteredCrossroadsAt = -1f;
            _crossroadsPopulated = false;
            _confirmCrossroadsAt = -1f;
            _passedCrossroads = false;
            _bossConfirmTriggered = false;

            _runtime.ResetGameplaySyncControllersForReload();

            string label = autoAdvanceToValley
                ? ModLoc.T("New Game from Valley (starter party)", "Новая игра с Долины (базовый старт)")
                : ModLoc.T("New Game (after cutscene)", "Новая игра (после катсцены)");

            if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
            {
                float guestDelay = autoAdvanceToValley ? 5.0f : 3.0f;
                _runtime.Net.SendReliable(PacketType.DevCleanReloadNotice, new DevCleanReloadNoticePacket
                {
                    ReconnectDelaySeconds = guestDelay,
                    Reason = autoAdvanceToValley ? "dev-new-valley" : "dev-new-game"
                }.Write);

                SetPhase(ScenarioPhase.WaitingNoticeFlush, ModLoc.T(
                    $"{label}: notifying Guest to disconnect...",
                    $"{label}: уведомляю Гостя об отключении..."));
                _runtime.Ui.PushToast(ModLoc.T(
                    $"{label}: Guest will disconnect and reconnect automatically...",
                    $"{label}: Гость отключится и переподключится автоматически..."));
            }
            else
            {
                TransitionToExitOrStart();
                _runtime.Ui.PushToast(ModLoc.T($"Starting: {label}...", $"Запуск: {label}..."));
            }

            _log.LogInfo(ModLoc.T(
                $"[DevScenario] Host/Solo starting '{label}' (autoAdvanceToValley={autoAdvanceToValley}).",
                $"[DevScenario] Хост/Соло начинает '{label}' (autoAdvanceToValley={autoAdvanceToValley})."));
            return true;
        }

        private void TransitionToExitOrStart()
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU)
            {
                _startExpeditionAt = Time.unscaledTime + 0.15f;
                SetPhase(ScenarioPhase.StartingNewExpedition, ModLoc.T(
                    "Starting new Expedition (skipping cutscene)...",
                    "Запуск новой Экспедиции (пропуск катсцены)..."));
            }
            else
            {
                CleanSaveReloadController.SetDiskSaveSuppression(true);
                SetPhase(ScenarioPhase.ExitingToMainMenu, ModLoc.T(
                    "Exiting to main menu to reset current run...",
                    "Выход в главное меню для сброса текущего забега..."));
            }
        }

        private void TickWaitingNoticeFlush()
        {
            if (!_runtime.Net.IsPartnerConnected || Time.unscaledTime - _phaseEnteredAt >= 0.35f)
            {
                TransitionToExitOrStart();
            }
        }

        private void TickExitingToMainMenu()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU)
            {
                CleanSaveReloadController.SetDiskSaveSuppression(false);
                _startExpeditionAt = Time.unscaledTime + 0.30f;
                SetPhase(ScenarioPhase.StartingNewExpedition, ModLoc.T(
                    "Preparing new Expedition...",
                    "Подготовка новой Экспедиции..."));
                return;
            }

            if (SaveUtils.IsSaveInProgress) return;

            if (Time.unscaledTime - _lastExitAttemptAt >= 3.0f)
            {
                _lastExitAttemptAt = Time.unscaledTime;
                CleanSaveReloadController.ExitToMainMenuWithoutSavingStatic(_log);
            }
        }

        private void TickStartingNewExpedition()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm == null || gm.IsChangingState()) return;
            if (Time.unscaledTime < _startExpeditionAt) return;

            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                gt?.SetGameType(GameType.EXPEDITION);

                // Skip intro video cutscene cleanly
                if (ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null)
                {
                    ProfileInstance profile = ProfileBhv.Instance.GetCurrentProfile();
                    if (profile != null && !profile.ViewedIntroCinematic)
                    {
                        profile.OnIntroCinematicViewed();
                    }
                }

                // Abandon any existing Expedition run automatically without confirmation dialog
                RunStartType startType = RunStartType.MAIN_MENU_NEW_RUN;
                if (PlatformMgr.Instance != null && PlatformMgr.Instance.DoesAnySaveExist(GameType.EXPEDITION))
                {
                    GameModeType savedMode = PlatformMgr.Instance.GetGameModeTypeFromSave();
                    bool isCashOut = savedMode != null && Traverse.Create(savedMode).Field("m_isRunEndCashOut").GetValue<bool>();
                    startType = isCashOut ? RunStartType.MAIN_MENU_CASH_OUT : RunStartType.MAIN_MENU_ABANDON;
                }

                if (SingletonMonoBehaviour<RunBhv>.HasInstance(false) && SingletonMonoBehaviour<RunBhv>.Instance != null)
                {
                    SingletonMonoBehaviour<RunBhv>.Instance.SetNextRunStartType(startType);
                }

                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Starting new Expedition: startType={startType}, autoAdvanceToValley={_autoAdvanceToValley}",
                    $"[DevScenario] Запуск новой Экспедиции: startType={startType}, autoAdvanceToValley={_autoAdvanceToValley}"));
                gm.SetMode(GameModeType.DRIVING, isLoad: false, transitionOverride: null, showTransitionThrobberOverride: null, unloadEverything: false, isGameOverTransition: false);

                if (_autoAdvanceToValley)
                {
                    SetPhase(ScenarioPhase.AutoAdvancingToValley, ModLoc.T(
                        "Prelude road -> auto-picking Act 1, skipping Altar, starter party...",
                        "Вводная дорога -> авто-выбор Акта 1, пропуск Алтаря, базовый отряд..."));
                }
                else
                {
                    SetPhase(ScenarioPhase.WaitingNewRunStart, ModLoc.T(
                        "Loading new game start (after cutscene)...",
                        "Загрузка начала новой игры (после катсцены)..."));
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[DevScenario] Error starting new Expedition: {ex}",
                    $"[DevScenario] Ошибка запуска новой Экспедиции: {ex}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    "Error starting new game (see BepInEx log).",
                    "Ошибка запуска новой игры (см. лог BepInEx)."));
                Abort(ModLoc.T($"Error: {ex.Message}", $"Ошибка: {ex.Message}"));
            }
        }

        private void TickWaitingNewRunStart()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && (gm.IsChangingState() || GameModeMgr.IsLoadingGameMode)) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                _phase = ScenarioPhase.Idle;
                StatusText = ModLoc.T(
                    $"New game started ({mode}) at {DateTime.Now:HH:mm:ss}",
                    $"Новая игра запущена ({mode}) в {DateTime.Now:HH:mm:ss}");
                _runtime.Ui.PushToast(ModLoc.T(
                    "New game started (after cutscene)!",
                    "Новая игра запущена (после катсцены)!"));
                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] New game loaded successfully into mode {mode}.",
                    $"[DevScenario] Новая игра успешно загружена в режим {mode}."));

                if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
                {
                    _runtime.Checkpoints.RequestHostCheckpointTransfer("dev-new-game");
                }
            }
        }

        private void TickAutoAdvancingToValley()
        {
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && (gm.IsChangingState() || GameModeMgr.IsLoadingGameMode)) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU || mode == GameModeType.LOADING || mode == GameModeType.UNDETERMINED)
            {
                return;
            }

            // 1) Check completion: arrived in DRIVING with full 4-hero party AFTER Crossroads!
            if (mode == GameModeType.DRIVING && _passedCrossroads && SoftJsonResyncService.GetPartyActors().Count >= 4)
            {
                StopAutoDriveIfPresent();
                _phase = ScenarioPhase.Idle;
                _autoAdvanceToValley = false;
                StatusText = ModLoc.T(
                    $"Valley start ready at {DateTime.Now:HH:mm:ss}",
                    $"Старт с Долины готов в {DateTime.Now:HH:mm:ss}");
                _runtime.Ui.PushToast(ModLoc.T(
                    "New game from Valley ready (Act 1, 4 starter heroes)!",
                    "Новая игра с Долины готова (Акт 1, 4 базовых героя)!"));
                _log.LogInfo(ModLoc.T(
                    "[DevScenario] Auto-advance to Valley completed successfully.",
                    "[DevScenario] Авто-переход в Долину завершён успешно."));

                if (_runtime.Net.IsHost && _runtime.Net.IsPartnerConnected)
                {
                    _runtime.Checkpoints.RequestHostCheckpointTransfer("dev-new-valley");
                }
                return;
            }

            // 2) Altar of Hope -> exit immediately without spending candles
            if (mode == GameModeType.ALTAR_OF_HOPE)
            {
                if (Time.unscaledTime - _lastAutoActionAt < 0.7f) return;
                var altarUi = UnityEngine.Object.FindObjectOfType<AltarOfHopeUiBhv>();
                if (altarUi != null)
                {
                    bool exiting = Traverse.Create(altarUi).Field("m_exiting").GetValue<bool>();
                    if (!exiting)
                    {
                        _lastAutoActionAt = Time.unscaledTime;
                        StatusText = ModLoc.T("Skipping Altar of Hope...", "Пропуск Алтаря Надежды...");
                        _log.LogInfo(ModLoc.T(
                            "[DevScenario] Skipping Altar of Hope (ExitAltar).",
                            "[DevScenario] Пропускаю Алтарь Надежды (ExitAltar)."));
                        Traverse.Create(altarUi).Method("ExitAltar").GetValue();
                    }
                }
                return;
            }

            // 3) Crossroads (Hero Select) -> auto-pick 4 default starter heroes and Embark
            if (mode == GameModeType.HERO_SELECT)
            {
                TickAutoCrossroads();
                return;
            }

            // 4) Prelude DRIVING: handle BossSelect widget, EnterNode prompt, or auto-drive forward
            if (mode == GameModeType.DRIVING)
            {
                if (TryAutoConfirmBossSelect()) return;
                if (TryAutoClickEnterNodePrompt()) return;

                StatusText = _passedCrossroads
                    ? ModLoc.T("Loading Valley...", "Загрузка Долины...")
                    : ModLoc.T(
                        "Auto-driving prelude road (Confession 1 -> Altar -> Crossroads)...",
                        "Авто-проезд вводной дороги (Исповедь 1 -> Алтарь -> Перекрёсток)...");
                DriveStagecoachForwardForPrelude();
            }
        }

        private bool TryAutoConfirmBossSelect()
        {
            var bossSelect = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
            if (bossSelect == null || !bossSelect.gameObject.activeInHierarchy) return false;

            StopAutoDriveIfPresent();

            bool alreadyConfirmed = Traverse.Create(bossSelect).Field("m_confirmClicked").GetValue<bool>();
            if (alreadyConfirmed)
            {
                // Fast-forward wax seal signature timeline if still playing
                object director = Traverse.Create(bossSelect).Field("m_signatureDirector").GetValue();
                if (director != null)
                {
                    var dt = Traverse.Create(director);
                    double duration = dt.Property("duration").GetValue<double>();
                    if (duration > 0.05)
                    {
                        dt.Property("time").SetValue(duration);
                        dt.Method("Evaluate").GetValue();
                    }
                }
                return true;
            }

            if (Time.unscaledTime - _lastAutoActionAt < 0.35f) return true;

            SelectBossOptionBhv[] options = bossSelect.GetComponentsInChildren<SelectBossOptionBhv>(includeInactive: true);
            if (options == null || options.Length == 0) return true;

            SelectBossOptionBhv chosen = null;
            foreach (var opt in options)
            {
                if (opt == null) continue;
                BossDefinition def = opt.GetBossDefinition();
                string bossId = def != null ? (Traverse.Create(def).Property("Id").GetValue<string>() ?? def.ToString()) : string.Empty;
                if (string.Equals(bossId, DefaultConfessionBossId, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = opt;
                    break;
                }
            }
            chosen = chosen ?? options[0];

            _lastAutoActionAt = Time.unscaledTime;
            _bossConfirmTriggered = true;
            StatusText = ModLoc.T("Auto-selecting Confession 1 ('Denial')...", "Авто-выбор Исповеди 1 («Отрицание»)...");
            _log.LogInfo(ModLoc.T(
                "[DevScenario] Auto-selecting Confession 1 (brain) in BossSelectWidgetBhv.",
                "[DevScenario] Авто-выбор Исповеди 1 (brain) в BossSelectWidgetBhv."));

            Traverse.Create(bossSelect).Method("OnBossSelect", new[] { typeof(SelectBossOptionBhv) }).GetValue(chosen);
            Traverse.Create(bossSelect).Method("OnConfirm").GetValue();
            return true;
        }

        private bool TryAutoClickEnterNodePrompt()
        {
            var enterWidget = UnityEngine.Object.FindObjectOfType<EnterNodeScreenWidgetBhv>();
            if (enterWidget == null || !enterWidget.gameObject.activeInHierarchy) return false;

            StopAutoDriveIfPresent();
            if (Time.unscaledTime - _lastAutoActionAt < 0.6f) return true;

            _lastAutoActionAt = Time.unscaledTime;
            StatusText = ModLoc.T("Auto-entering node (Altar / Crossroads)...", "Авто-вход в узел (Алтарь / Перекрёсток)...");
            _log.LogInfo(ModLoc.T(
                "[DevScenario] Auto-clicking EnterNodeScreenWidgetBhv.OnInteractButton().",
                "[DevScenario] Авто-нажатие EnterNodeScreenWidgetBhv.OnInteractButton()."));
            Traverse.Create(enterWidget).Method("OnInteractButton").GetValue();
            return true;
        }

        private void TickAutoCrossroads()
        {
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;

            if (HeroRosterConfirmedRef(hs)) return;

            if (_enteredCrossroadsAt < 0f)
            {
                _enteredCrossroadsAt = Time.unscaledTime;
                StatusText = ModLoc.T("Crossroads: picking 4 starter heroes...", "Перекрёсток: подбор 4 базовых героев...");
                return;
            }

            if (Time.unscaledTime - _enteredCrossroadsAt < 0.45f) return;

            if (!_crossroadsPopulated)
            {
                List<uint> availableGuids = HeroAvailableGuidsRef(hs);
                if (availableGuids == null || availableGuids.Count < 4) return;

                var gt = Singleton<GameTypeMgr>.Instance;
                var roster = gt != null ? Traverse.Create(gt).Field("m_RosterManager").GetValue<RosterManager>() : null;

                var chosenGuids = new List<uint>(4);
                var used = new HashSet<uint>();

                // 1) Try exact classic starter quartet: PD, GR, HWM, MAA
                foreach (string targetActorId in DefaultStarterHeroIds)
                {
                    uint matchedGuid = 0u;
                    if (roster != null)
                    {
                        IReadOnlyRosterEntry byClass = roster.GetReadOnlyRosterEntryByActorClassId(targetActorId);
                        if (byClass != null && byClass.ActorGuid != 0u && availableGuids.Contains(byClass.ActorGuid) && !used.Contains(byClass.ActorGuid))
                        {
                            matchedGuid = byClass.ActorGuid;
                        }
                    }

                    if (matchedGuid == 0u && roster != null)
                    {
                        foreach (uint guid in availableGuids)
                        {
                            if (used.Contains(guid)) continue;
                            IReadOnlyRosterEntry entry = roster.GetReadOnlyRosterEntryByActorGuid(guid);
                            if (entry != null && string.Equals(entry.ActorClassId, targetActorId, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedGuid = guid;
                                break;
                            }
                        }
                    }

                    if (matchedGuid != 0u)
                    {
                        chosenGuids.Add(matchedGuid);
                        used.Add(matchedGuid);
                    }
                }

                // 2) Fallback: fill any missing slot with first remaining available heroes
                foreach (uint guid in availableGuids)
                {
                    if (chosenGuids.Count >= 4) break;
                    if (used.Add(guid))
                    {
                        chosenGuids.Add(guid);
                    }
                }

                if (chosenGuids.Count < 4) return;

                for (int slot = 0; slot < 4; slot++)
                {
                    hs.SetHeroSelection(chosenGuids[slot], slot, true);
                }

                _crossroadsPopulated = true;
                _confirmCrossroadsAt = Time.unscaledTime + 0.40f;
                StatusText = ModLoc.T(
                    "Crossroads: starter party selected, heading to Valley...",
                    "Перекрёсток: базовый отряд выбран, выезд в Долину...");
                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Auto-picked 4 starter heroes: [{string.Join(", ", chosenGuids)}]",
                    $"[DevScenario] Авто-выбраны 4 базовых героя: [{string.Join(", ", chosenGuids)}]"));
                return;
            }

            if (_confirmCrossroadsAt > 0f && Time.unscaledTime >= _confirmCrossroadsAt)
            {
                _confirmCrossroadsAt = -1f;
                _passedCrossroads = true;
                _log.LogInfo(ModLoc.T(
                    "[DevScenario] Confirming party at Crossroads (ConfirmRosterSelection).",
                    "[DevScenario] Подтверждаю отряд на Перекрёстке (ConfirmRosterSelection)."));
                hs.ConfirmRosterSelection();
            }
        }

        private void DriveStagecoachForwardForPrelude()
        {
            if (_bossConfirmTriggered && UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>() != null)
            {
                return;
            }

            var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle == null) return;

            StageCoachInternalState state = CoachStateRef(vehicle);
            if (state == null) return;

            state.SetInputAlwaysMoveForward(true);
            state.StartFastTravelBoost();
            state.StartForceForward();
        }

        private void StopAutoDriveIfPresent()
        {
            try
            {
                var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
                if (vehicle == null) return;

                StageCoachInternalState state = CoachStateRef(vehicle);
                if (state == null) return;

                state.SetInputAlwaysMoveForward(false);
                state.StopFastTravelBoost();
                state.StopForceForward();
            }
            catch
            {
            }
        }

        private bool ExecuteLocalValleyCombat(string battleConfigId)
        {
            try
            {
                var gm = Singleton<GameModeMgr>.Instance;
                var gt = Singleton<GameTypeMgr>.Instance;
                if (gm == null || gt == null || gm.IsChangingState())
                {
                    _runtime.Ui.PushToast(ModLoc.T(
                        "Failed to start combat: GameModeMgr is busy.",
                        "Не удалось запустить бой: GameModeMgr занят."));
                    return false;
                }

                var scenario = new CombatScenarioData(battleConfigId, string.Empty, CombatSource.BARRICADE);
                gt.SetCombatScenario(scenario, isLoad: false);

                if (SingletonMonoBehaviour<ScreenStackBhv>.HasInstance(false) && SingletonMonoBehaviour<ScreenStackBhv>.Instance != null)
                {
                    SingletonMonoBehaviour<ScreenStackBhv>.Instance.Clear();
                }

                gm.SetMode(GameModeType.COMBAT, isLoad: false, transitionOverride: null, showTransitionThrobberOverride: null, unloadEverything: false, isGameOverTransition: false);
                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Started combat '{battleConfigId}' via SetCombatScenario + SetMode(COMBAT).",
                    $"[DevScenario] Запущен бой '{battleConfigId}' через SetCombatScenario + SetMode(COMBAT)."));
                return true;
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[DevScenario] Error starting combat '{battleConfigId}': {ex}",
                    $"[DevScenario] Ошибка запуска боя '{battleConfigId}': {ex}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    $"Error starting combat: {ex.Message}",
                    $"Ошибка запуска боя: {ex.Message}"));
                return false;
            }
        }

        private void ResolveAssistanceParameters(out string drawTagsCsv, out string battleTableId)
        {
            drawTagsCsv = DefaultAssistanceDrawTagsCsv;
            battleTableId = DefaultAssistanceBattleTable;

            try
            {
                TriggerStoryBhv[] triggers = UnityEngine.Object.FindObjectsOfType<TriggerStoryBhv>(includeInactive: true);
                foreach (var tr in triggers)
                {
                    if (tr == null || tr.StoryType != StoryType.ASSISTANCE) continue;

                    var tags = Traverse.Create(tr).Field("m_StoryTags").GetValue<List<string>>();
                    string table = Traverse.Create(tr).Field("m_battleConfigurationTableId").GetValue<string>();
                    if (tags != null && tags.Count > 0)
                    {
                        drawTagsCsv = string.Join(",", tags.Where(t => !string.IsNullOrWhiteSpace(t)));
                    }
                    if (!string.IsNullOrWhiteSpace(table))
                    {
                        battleTableId = table;
                    }
                    break;
                }
            }
            catch
            {
            }
        }

        private bool ExecuteLocalAssistanceStory(string drawTagsCsv, string battleTableId)
        {
            try
            {
                List<string> drawTags = (drawTagsCsv ?? DefaultAssistanceDrawTagsCsv)
                    .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();

                if (drawTags.Count == 0)
                {
                    drawTags.Add("assist_destitute_mandatory");
                    drawTags.Add("assist_destitute_basic");
                }

                var anyTags = new List<string> { StoryType.ASSISTANCE.GetName() };
                Sprite artSprite = null;
                Color glowColor = Color.white;
                string titleLoc = "node_interaction_story_assist_label";

                // Reuse loaded title/tint if an Assistance trigger exists in the current scene
                TriggerStoryBhv[] triggers = UnityEngine.Object.FindObjectsOfType<TriggerStoryBhv>(includeInactive: true);
                foreach (var tr in triggers)
                {
                    if (tr == null || tr.StoryType != StoryType.ASSISTANCE) continue;
                    string candidateTitle = Traverse.Create(tr).Field("m_TitleLocKey").GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(candidateTitle))
                    {
                        titleLoc = candidateTitle;
                    }
                    glowColor = Traverse.Create(tr).Field("m_StoryGlowColour").GetValue<Color>();
                    break;
                }

                if (SingletonMonoBehaviour<ScreenStackBhv>.HasInstance(false) && SingletonMonoBehaviour<ScreenStackBhv>.Instance != null)
                {
                    SingletonMonoBehaviour<ScreenStackBhv>.Instance.Clear();
                }

                EventStoryTriggered.Trigger(
                    StoryType.ASSISTANCE,
                    drawTags,
                    anyTags,
                    string.Empty,
                    battleTableId ?? DefaultAssistanceBattleTable,
                    0u,
                    "assistance",
                    artSprite,
                    titleLoc,
                    null,
                    glowColor);

                _log.LogInfo(ModLoc.T(
                    $"[DevScenario] Triggered Assistance Encounter (tags=[{string.Join(", ", drawTags)}], battleTable={battleTableId}).",
                    $"[DevScenario] Запущено событие страждущих (tags=[{string.Join(", ", drawTags)}], battleTable={battleTableId})."));
                return true;
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[DevScenario] Error triggering Assistance Encounter: {ex}",
                    $"[DevScenario] Ошибка запуска события страждущих: {ex}"));
                _runtime.Ui.PushToast(ModLoc.T(
                    $"Error starting Assistance Encounter: {ex.Message}",
                    $"Ошибка запуска страждущих: {ex.Message}"));
                return false;
            }
        }

        private static bool IsStoryCurrentlyRunning()
        {
            try
            {
                Type storyBhvType = AccessTools.TypeByName("Assets.Code.Story.StoryBhv");
                if (storyBhvType != null)
                {
                    object storyInst = UnityEngine.Object.FindObjectOfType(storyBhvType);
                    if (storyInst != null && Traverse.Create(storyInst).Method("IsRunning").GetValue<bool>())
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private void SetPhase(ScenarioPhase phase, string status)
        {
            _phase = phase;
            _phaseEnteredAt = Time.unscaledTime;
            StatusText = status;
        }
    }
}
