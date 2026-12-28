using System;
using System.IO;
using System.Linq;
using Assets.Code.Combat;
using Assets.Code.Game;
using Assets.Code.Map;
using Assets.Code.Profile;
using Assets.Code.Story;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Managers;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public sealed class ProfileCheckpointCoordinator
    {
        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly ManualLogSource _log;

        private int _checkpointCounter;
        private bool _hostPendingSend;
        private string _hostPendingReason;
        private float _hostPendingRequestedAt;
        private float _hostSaveTriggeredAt;
        private float _hostLastCheckpointSentAt = -999f;
        private bool _hostSaveTriggered;
        private int _awaitingCheckpointAckId;
        private float _awaitingCheckpointAckUntil = -1f;

        private SaveBundleMetadata _guestPendingMeta;
        private byte[] _guestPendingBundle;
        private bool _guestWaitingMainMenuToContinue;
        private float _guestNextContinueAttempt;
        private float _guestLastReturnToMenuAt = -999f;
        private float _guestFlowStartedAt = -1f;
        private int _guestPendingLoadedAckCheckpointId;
        private int _guestBundleFailRetries;
        private float _guestLastAutoRetryAt = -999f;

        public int CurrentCheckpointId { get; private set; }
        public string LastTransferStatus { get; private set; } = string.Empty;
        public bool IsGuestSyncedInRun { get; private set; }
        public bool IsHostTransferInProgress => _hostPendingSend;
        public bool IsWaitingCombatSafeBoundary { get; private set; }
        public float LastHostCheckpointSentAt => _hostLastCheckpointSentAt;
        public bool IsAwaitingGuestAck =>
            _awaitingCheckpointAckId > 0 && Time.unscaledTime < _awaitingCheckpointAckUntil;

        public event Action CheckpointApplied;

        public ProfileCheckpointCoordinator(CoopNetworkTransport net, HeroOwnershipRegistry ownership, ManualLogSource log)
        {
            _net = net;
            _ownership = ownership;
            _log = log;

            _net.IncomingSaveAssembler.ChunkProgress += (cp, got, total) =>
            {
                LastTransferStatus = ModLoc.T(
                    $"Downloading Host profile #{cp}: {got}/{total}",
                    $"Загрузка профиля Хоста #{cp}: {got}/{total}");
            };
            _net.IncomingSaveAssembler.BundleCompleted += OnGuestBundleCompleted;
            _net.IncomingSaveAssembler.BundleFailed += OnGuestBundleFailed;
        }

        public void NotifyGuestCheckpointAck(int checkpointId)
        {
            if (_awaitingCheckpointAckId > 0 && (checkpointId == _awaitingCheckpointAckId || checkpointId <= 0))
            {
                _awaitingCheckpointAckId = 0;
                _awaitingCheckpointAckUntil = -1f;
            }
        }

        private void OnGuestBundleFailed(SaveBundleMetadata meta, string reason)
        {
            _log.LogWarning(ModLoc.T(
                $"[Checkpoint] Failed to assemble save archive #{meta?.CheckpointId ?? 0}: {reason}",
                $"[Checkpoint] Сбой сборки архива сейва #{meta?.CheckpointId ?? 0}: {reason}"));
            _guestPendingMeta = null;
            _guestPendingBundle = null;
            _guestWaitingMainMenuToContinue = false;
            _guestPendingLoadedAckCheckpointId = 0;
            _guestFlowStartedAt = -1f;
            LastTransferStatus = ModLoc.T($"Save download error: {reason}", $"Ошибка загрузки сейва: {reason}");

            if (_net.IsGuest && _net.IsPartnerConnected
                && _guestBundleFailRetries < 3
                && Time.unscaledTime - _guestLastAutoRetryAt > 3.0f)
            {
                _guestBundleFailRetries++;
                _guestLastAutoRetryAt = Time.unscaledTime;
                _log.LogInfo(ModLoc.T(
                    $"[Checkpoint] Auto-retrying Host save request (attempt {_guestBundleFailRetries}/3).",
                    $"[Checkpoint] Автоповтор запроса сейва Хоста (попытка {_guestBundleFailRetries}/3)."));
                _net.SendReliable(PacketType.ForceSyncRequest, w => w.Put(true));
            }
        }

        public static GameModeType GetCurrentGameMode()
        {
            try
            {
                GameModeType mode = GameModeMgr.CurrentMode;
                if (mode != null) return mode;
                var mgr = Singleton<GameModeMgr>.Instance;
                return mgr != null ? mgr.GetCurrentMode() : GameModeType.UNDETERMINED;
            }
            catch
            {
                return GameModeType.UNDETERMINED;
            }
        }

        public static bool IsInPlayableCampaignMode(GameModeType mode)
        {
            return mode == GameModeType.ALTAR_OF_HOPE
                || mode == GameModeType.HERO_SELECT
                || mode == GameModeType.DRIVING
                || mode == GameModeType.INN
                || mode == GameModeType.COMBAT
                || mode == GameModeType.EMBARK
                || mode == GameModeType.HERO_STORY_INTRO;
        }

        public static bool IsSafeHubMode(GameModeType mode)
        {
            return mode == GameModeType.INN
                || mode == GameModeType.ALTAR_OF_HOPE
                || mode == GameModeType.HERO_SELECT
                || mode == GameModeType.EMBARK;
        }

        public void RequestHostCheckpointTransfer(string reason, bool force = false)
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;

            if (force)
            {
                _hostPendingSend = false;
                _hostSaveTriggered = false;
                _hostLastCheckpointSentAt = -999f;
            }
            else if (_hostPendingSend || Time.unscaledTime - _hostLastCheckpointSentAt < 2.5f)
            {
                return;
            }

            _hostPendingSend = true;
            _hostPendingReason = reason ?? "sync";
            _hostPendingRequestedAt = Time.unscaledTime;
            _hostSaveTriggered = false;
            LastTransferStatus = ModLoc.T(
                $"Preparing save ({_hostPendingReason})...",
                $"Подготовка сохранения ({_hostPendingReason})...");
        }

        public void Reset()
        {
            _hostPendingSend = false;
            _hostSaveTriggered = false;
            _hostPendingRequestedAt = 0f;
            _hostLastCheckpointSentAt = -999f;
            _awaitingCheckpointAckId = 0;
            _awaitingCheckpointAckUntil = -1f;
            _guestPendingMeta = null;
            _guestPendingBundle = null;
            _guestWaitingMainMenuToContinue = false;
            _guestLastReturnToMenuAt = -999f;
            _guestFlowStartedAt = -1f;
            _guestPendingLoadedAckCheckpointId = 0;
            _guestBundleFailRetries = 0;
            _guestLastAutoRetryAt = -999f;
            IsGuestSyncedInRun = false;
            IsWaitingCombatSafeBoundary = false;
            LastTransferStatus = string.Empty;
        }

        public void Tick(SessionRules rules)
        {
            if (_net.IsHost)
            {
                TickHost(rules);
            }
            else if (_net.IsGuest)
            {
                TickGuest();
            }
        }

        private void TickHost(SessionRules rules)
        {
            if (_awaitingCheckpointAckId > 0 && Time.unscaledTime >= _awaitingCheckpointAckUntil)
            {
                _log.LogWarning(ModLoc.T(
                    $"[Checkpoint] Timeout waiting for Guest ACK on checkpoint #{_awaitingCheckpointAckId} (25s).",
                    $"[Checkpoint] Таймаут ожидания ACK от Гостя для чекпоинта #{_awaitingCheckpointAckId} (25 с)."));
                _awaitingCheckpointAckId = 0;
                _awaitingCheckpointAckUntil = -1f;
            }

            if (!_hostPendingSend || !_net.IsPartnerConnected)
            {
                IsWaitingCombatSafeBoundary = false;
                return;
            }

            // Safety timeout if Host was stuck in a scene transition or save lock
            if (Time.unscaledTime - _hostPendingRequestedAt > 20f)
            {
                _log.LogWarning(ModLoc.T(
                    $"[Checkpoint] Host save preparation timeout ({_hostPendingReason}) — resetting.",
                    $"[Checkpoint] Таймаут подготовки сохранения Хоста ({_hostPendingReason}) — сброс."));
                _hostPendingSend = false;
                _hostSaveTriggered = false;
                IsWaitingCombatSafeBoundary = false;
                LastTransferStatus = ModLoc.T("Save preparation timeout", "Таймаут подготовки сохранения");
                return;
            }

            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (SaveUtils.IsSaveInProgress) return;

            GameModeType mode = GetCurrentGameMode();
            if (!IsInPlayableCampaignMode(mode))
            {
                IsWaitingCombatSafeBoundary = false;
                // Host is still in MAIN_MENU; wait until Host enters ALTAR_OF_HOPE / HERO_SELECT / Continue
                LastTransferStatus = ModLoc.T(
                    "Waiting for Host to enter campaign (Altar / Continue)...",
                    "Ожидание входа Хоста в кампанию (Алтарь / Продолжить)...");
                return;
            }

            if (!_hostSaveTriggered)
            {
                // In COMBAT, wait up to 3.0s for a safe turn boundary (IN_TURN_SELECT) so we don't snapshot mid-animation/mid-calculation.
                if (mode == GameModeType.COMBAT
                    && CombatBhv.HasInstance(false)
                    && CombatBhv.Instance != null
                    && CombatBhv.Instance.CurrentBattleState != BattleState.IN_TURN_SELECT
                    && Time.unscaledTime - _hostPendingRequestedAt < 3.0f)
                {
                    IsWaitingCombatSafeBoundary = true;
                    LastTransferStatus = ModLoc.T(
                        "Waiting for turn animation to finish before saving...",
                        "Ожидание завершения анимации хода перед сохранением...");
                    return;
                }

                IsWaitingCombatSafeBoundary = false;
                try
                {
                    SaveUtils.SaveCurrentGameMode("Dd2RadminCoopCheckpoint", isSoftSave: false);
                    SaveUtils.SaveCurrentProfile();
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ModLoc.T(
                        $"[Checkpoint] Warning saving mode {mode}: {ex.Message}",
                        $"[Checkpoint] Предупреждение при сохранении режима {mode}: {ex.Message}"));
                }
                _hostSaveTriggered = true;
                _hostSaveTriggeredAt = Time.unscaledTime;
                return;
            }

            if (Time.unscaledTime - _hostSaveTriggeredAt < 0.35f || SaveUtils.IsSaveInProgress)
            {
                return;
            }

            _hostPendingSend = false;
            _hostSaveTriggered = false;

            try
            {
                string profilesRoot = SaveUtils.PROFILES_SAVE_ROOT_PATH;
                if (string.IsNullOrEmpty(profilesRoot) || !Directory.Exists(profilesRoot))
                {
                    _log.LogWarning(ModLoc.T(
                        $"[Checkpoint] Profiles folder not found: {profilesRoot}",
                        $"[Checkpoint] Папка профилей не найдена: {profilesRoot}"));
                    return;
                }

                uint profileGuid = ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null
                    ? ProfileBhv.Instance.GetCurrentProfileGuid()
                    : 1u;

                byte[] compressed = PackActiveProfileOnly(profilesRoot, profileGuid, out int fileCount);
                int cpId = ++_checkpointCounter;
                CurrentCheckpointId = cpId;

                var meta = new SaveBundleMetadata
                {
                    CheckpointId = cpId,
                    ProfileGuid = profileGuid,
                    NextActorGuid = DeterministicRngPatch.GetNextActorGuid(),
                    RunSeed = DeterministicRngPatch.ReadCurrentRunSeed(),
                    HostGameMode = mode.ToString(),
                    Reason = _hostPendingReason,
                    FileCount = fileCount
                };

                var partyGuids = SoftJsonResyncService.GetPartyActors().Select(a => a.ActorGuid).ToArray();
                if (partyGuids.Length > 0)
                {
                    if (Dd2RadminCoopRuntime.Instance != null)
                    {
                        Dd2RadminCoopRuntime.Instance.ReconcileOwnershipWithActiveParty(forceBroadcast: true, explicitGuids: partyGuids);
                    }
                    else
                    {
                        _ownership.ReconcileWithParty(partyGuids);
                        _net.SendReliable(PacketType.HeroOwnershipSync, _ownership.Write);
                    }
                }

                _net.StreamSaveBundle(meta, compressed);
                _hostLastCheckpointSentAt = Time.unscaledTime;
                _awaitingCheckpointAckId = cpId;
                _awaitingCheckpointAckUntil = Time.unscaledTime + 25.0f;
                LastTransferStatus = ModLoc.T(
                    $"Save #{cpId} sent ({compressed.Length / 1024} KB)",
                    $"Сейв #{cpId} отправлен ({compressed.Length / 1024} КБ)");
            }
            catch (Exception ex)
            {
                _log.LogError(ModLoc.T(
                    $"[Checkpoint] Error packing Host save: {ex}",
                    $"[Checkpoint] Ошибка упаковки сейва Хоста: {ex}"));
            }
        }

        private static byte[] PackActiveProfileOnly(string profilesRoot, uint profileGuid, out int fileCount)
        {
            string guidStr = profileGuid.ToString();
            bool IsActiveProfileRelPath(string rel)
            {
                if (string.IsNullOrEmpty(rel)) return false;
                if (rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string lower = rel.ToLowerInvariant();
                if (lower.StartsWith($"profile_{guidStr}.", StringComparison.Ordinal)
                    || lower.StartsWith($"profile_{guidStr}_", StringComparison.Ordinal)
                    || lower.StartsWith($"profile_{guidStr}/", StringComparison.Ordinal))
                {
                    return true;
                }

                return lower.Contains($"_{guidStr}.")
                    || lower.Contains($"_{guidStr}_")
                    || lower.Contains($"_{guidStr}/");
            }

            byte[] filtered = SaveArchiveBundler.PackDirectory(profilesRoot, IsActiveProfileRelPath, out fileCount);
            if (fileCount > 0)
            {
                return filtered;
            }

            // Defensive fallback if DD2 ever changes naming convention: pack all non-temp files
            return SaveArchiveBundler.PackDirectory(profilesRoot, rel =>
                !rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                && !rel.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                && !rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase),
                out fileCount);
        }

        private void OnGuestBundleCompleted(SaveBundleMetadata meta, byte[] bundle)
        {
            _guestPendingMeta = meta;
            _guestPendingBundle = bundle;
            _guestWaitingMainMenuToContinue = false;
            _guestPendingLoadedAckCheckpointId = 0;
            _guestLastReturnToMenuAt = -999f;
            _guestFlowStartedAt = Time.unscaledTime;
            CurrentCheckpointId = meta.CheckpointId;
            LastTransferStatus = ModLoc.T(
                $"Save #{meta.CheckpointId} received, applying...",
                $"Сейв #{meta.CheckpointId} получен, применение...");
            _log.LogInfo(ModLoc.T(
                $"[Checkpoint] Received checkpoint #{meta.CheckpointId} (Host mode: {meta.HostGameMode}, files: {meta.FileCount}).",
                $"[Checkpoint] Получен чекпоинт #{meta.CheckpointId} (режим Хоста: {meta.HostGameMode}, файлов: {meta.FileCount})."));
        }

        private void TickGuest()
        {
            bool guestFlowActive = _guestPendingBundle != null
                || _guestWaitingMainMenuToContinue
                || _guestPendingLoadedAckCheckpointId > 0;

            if (guestFlowActive && _guestFlowStartedAt > 0f && Time.unscaledTime - _guestFlowStartedAt > 28f)
            {
                _log.LogWarning(ModLoc.T(
                    "[Checkpoint] Guest checkpoint load timeout (28s) — resetting wait state.",
                    "[Checkpoint] Таймаут загрузки чекпоинта на Госте (28 с) — сбрасываю состояние ожидания."));
                _guestPendingBundle = null;
                _guestPendingMeta = null;
                _guestWaitingMainMenuToContinue = false;
                _guestPendingLoadedAckCheckpointId = 0;
                _guestFlowStartedAt = -1f;
                LastTransferStatus = ModLoc.T(
                    "Load timeout — click '⟳ Reload' again",
                    "Таймаут загрузки — нажмите «⟳ Перезагрузка» ещё раз");
                return;
            }

            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (SaveUtils.IsSaveInProgress) return;

            GameModeType mode = GetCurrentGameMode();

            if (_guestPendingBundle != null && _guestPendingMeta != null)
            {
                SaveSandboxPatch.ActivateGuestSandbox();

                if (mode != GameModeType.MAIN_MENU)
                {
                    // Throttle ReturnToMainMenu so we never spam it 60x/sec while scene transition is starting
                    if (Time.unscaledTime - _guestLastReturnToMenuAt >= 3.0f)
                    {
                        _guestLastReturnToMenuAt = Time.unscaledTime;
                        ReturnToMainMenuCleanly();
                    }
                    return;
                }

                try
                {
                    string guestProfilesDir = SaveUtils.PROFILES_SAVE_ROOT_PATH;
                    if (!SaveSandboxPatch.IsSandboxActive || !SaveSandboxPatch.IsPathInsideSandbox(guestProfilesDir))
                    {
                        _log.LogError(ModLoc.T(
                            $"[Checkpoint] CRITICAL: unpack blocked — path outside Guest sandbox (active={SaveSandboxPatch.IsSandboxActive}, dir='{guestProfilesDir}').",
                            $"[Checkpoint] КРИТИЧНО: распаковка заблокирована — путь вне песочницы гостя (active={SaveSandboxPatch.IsSandboxActive}, dir='{guestProfilesDir}')."));
                        _guestPendingMeta = null;
                        return;
                    }
                    SaveArchiveBundler.UnpackToDirectory(_guestPendingBundle, guestProfilesDir, cleanExisting: true);
                    if (string.Equals(_guestPendingMeta.HostGameMode, "DRIVING", StringComparison.OrdinalIgnoreCase))
                    {
                        SanitizeTriggeredNodesInGuestSandbox(guestProfilesDir);
                    }
                    SaveSandboxPatch.ReloadProfileByGuid(_guestPendingMeta.ProfileGuid);

                    DeterministicRngPatch.ActiveRunSeed = _guestPendingMeta.RunSeed;
                    DeterministicRngPatch.SyncNextActorGuid(_guestPendingMeta.NextActorGuid, _log);

                    _guestWaitingMainMenuToContinue = true;
                    _guestNextContinueAttempt = Time.unscaledTime + 0.25f;
                }
                catch (Exception ex)
                {
                    _log.LogError(ModLoc.T(
                        $"[Checkpoint] Error unpacking save into Guest sandbox: {ex}",
                        $"[Checkpoint] Ошибка распаковки сейва в песочницу гостя: {ex}"));
                }
                finally
                {
                    _guestPendingBundle = null;
                }
                return;
            }

            if (_guestWaitingMainMenuToContinue && mode == GameModeType.MAIN_MENU && Time.unscaledTime >= _guestNextContinueAttempt)
            {
                _guestNextContinueAttempt = Time.unscaledTime + 1.0f;
                if (MainMenuControllerBhv.HasInstance(false) && MainMenuControllerBhv.Instance != null)
                {
                    bool started = MainMenuControllerBhv.Instance.OnContinueGameType(
                        GameType.EXPEDITION,
                        out SaveUtils.SaveValidationAction validation,
                        out SaveUtils.SaveFailureReason failure);

                    _log.LogInfo(ModLoc.T(
                        $"[Checkpoint] Guest starting Continue: started={started}, validation={validation}, failure={failure}",
                        $"[Checkpoint] Гость запускает Continue: started={started}, validation={validation}, failure={failure}"));
                    if (started)
                    {
                        _guestWaitingMainMenuToContinue = false;
                        _guestPendingLoadedAckCheckpointId = CurrentCheckpointId;
                        LastTransferStatus = ModLoc.T("Loading Host scene...", "Загрузка сцены Хоста...");
                    }
                }
                return;
            }

            // Send SaveTransferLoadedAck only AFTER Guest has actually finished loading into the playable scene!
            if (_guestPendingLoadedAckCheckpointId > 0 && IsInPlayableCampaignMode(mode))
            {
                int cpId = _guestPendingLoadedAckCheckpointId;
                _guestPendingLoadedAckCheckpointId = 0;
                _guestFlowStartedAt = -1f;
                _guestBundleFailRetries = 0;
                IsGuestSyncedInRun = true;
                LastTransferStatus = ModLoc.T("Synced with Host", "Синхронизировано с Хостом");
                _net.SendReliable(PacketType.SaveTransferLoadedAck, w => w.Put(cpId));
                CheckpointApplied?.Invoke();
                _log.LogInfo(ModLoc.T(
                    $"[Checkpoint] Guest finished loading scene ({mode}) and sent ACK for checkpoint #{cpId}.",
                    $"[Checkpoint] Гость завершил загрузку сцены ({mode}) и отправил ACK для чекпоинта #{cpId}."));
            }
        }

        private void SanitizeTriggeredNodesInGuestSandbox(string guestProfilesDir)
        {
            if (string.IsNullOrEmpty(guestProfilesDir) || !Directory.Exists(guestProfilesDir)) return;
            if (!SaveSandboxPatch.IsSandboxActive) return;

            try
            {
                int filesPatched = 0;
                int nodesReset = 0;

                foreach (string mapFile in Directory.GetFiles(guestProfilesDir, "map.json", SearchOption.AllDirectories))
                {
                    string raw = File.ReadAllText(mapFile);
                    if (string.IsNullOrEmpty(raw) || raw.IndexOf("\"Triggered\"", StringComparison.Ordinal) < 0)
                    {
                        continue;
                    }

                    JObject root = JObject.Parse(raw);
                    int changedInFile = ReplaceTriggeredNodeStates(root);
                    if (changedInFile > 0)
                    {
                        File.WriteAllText(mapFile, root.ToString(Formatting.Indented));
                        filesPatched++;
                        nodesReset += changedInFile;
                    }
                }

                if (nodesReset > 0)
                {
                    CoopDiagLog.Write("CP_SANITIZE_MAP", $"files={filesPatched} nodesReset={nodesReset}");
                    _log.LogInfo(ModLoc.T(
                        $"[Checkpoint] Reset {nodesReset} active road nodes (Triggered -> None) across {filesPatched} map.json in Guest sandbox.",
                        $"[Checkpoint] В песочнице Гостя сброшено {nodesReset} активных дорожных узлов (Triggered -> None) в {filesPatched} map.json для корректного входа в текущий узел Хоста."));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[Checkpoint] Warning sanitizing Guest map.json: {ex.Message}",
                    $"[Checkpoint] Предупреждение при санитизации map.json Гостя: {ex.Message}"));
            }
        }

        private static int ReplaceTriggeredNodeStates(JToken token)
        {
            int count = 0;
            if (token is JObject obj)
            {
                foreach (var prop in obj.Properties())
                {
                    if (string.Equals(prop.Name, "nodeTrig", StringComparison.Ordinal) && prop.Value is JArray arr)
                    {
                        for (int i = 0; i < arr.Count; i++)
                        {
                            if (arr[i].Type == JTokenType.String
                                && string.Equals(arr[i].Value<string>(), "Triggered", StringComparison.Ordinal))
                            {
                                arr[i] = "None";
                                count++;
                            }
                        }
                    }
                    else
                    {
                        count += ReplaceTriggeredNodeStates(prop.Value);
                    }
                }
            }
            else if (token is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    count += ReplaceTriggeredNodeStates(arr[i]);
                }
            }
            return count;
        }

        private void ReturnToMainMenuCleanly()
        {
            // Use the hardened exit sequence (closes StoryBhv, clears ScreenStackBhv, stops NarrationMgr, calls MapMgrBhv.ClearGame())
            // so open modals/loot/dialogs on Guest never block returning to Main Menu.
            CleanSaveReloadController.ExitToMainMenuWithoutSavingStatic(_log);
        }
    }
}
