using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Code.Game;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using UnityEngine.EventSystems;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Config;
using Dd2RadminCoop.Plugin.Sync.Campaign;
using Dd2RadminCoop.Plugin.Sync.Combat;
using Dd2RadminCoop.Plugin.Sync.Core;
using Dd2RadminCoop.Plugin.Sync.Inn;
using Dd2RadminCoop.Plugin.Sync.Road;
using Dd2RadminCoop.Plugin.UI;

namespace Dd2RadminCoop.Plugin
{
    public sealed class Dd2RadminCoopRuntime
    {
        public const string PluginGuid = "com.dd2radmincoop.mod";
        public const string PluginName = "DD2 Radmin Co-op";
        public const string PluginVersion = "1.3.3";

        public static Dd2RadminCoopRuntime Instance { get; private set; }

        public ManualLogSource Logger { get; }
        public ConfigFile Config { get; }
        public PluginSettings Settings { get; }
        public Harmony HarmonyInstance { get; }
        public SessionRules Rules { get; private set; }
        public HeroOwnershipRegistry Ownership { get; }
        public FirstWinsArbiter Arbiter { get; }
        public TransitionCoordinator Transitions { get; }
        public VoteCoordinator Votes { get; }
        public ReadyBarrier Barrier { get; }
        public CoopNetworkTransport Net { get; }
        public RadminLanDiscovery Discovery { get; }

        public SoftJsonResyncService SoftResync { get; }
        public DomainSyncService DomainSync { get; }
        public SceneTransitionController SceneTransitions { get; }
        public ProfileCheckpointCoordinator Checkpoints { get; }
        public CleanSaveReloadController CleanReload { get; }
        public DevQuickScenarioController DevScenarios { get; }
        public AltarAndCrossroadsSyncController CampaignSync { get; }
        public StagecoachAndRoadSyncController RoadSync { get; }
        public CombatAndShrineSyncController CombatSync { get; }
        public InnAndEconomySyncController InnSync { get; }
        public PartnerCursorOverlay CursorOverlay { get; }
        public HeroPortraitCache PortraitCache { get; }
        public CoopUiController Ui { get; }

        public int HotReloadGeneration { get; }
        public string HotReloadLoadedAtText { get; }
        public string HotReloadRuntimeDirectory { get; }

        public bool IsHostDevTransitionActive => CleanReload.IsHostReloadInProgress || DevScenarios.IsHostTransitionInProgress;
        public bool IsAnyDevTransitionActive => CleanReload.IsAnyReloadInProgress || DevScenarios.IsHostTransitionInProgress;
        public bool IsDelaySyncLockActive { get; private set; }
        public string DelaySyncLockReason { get; private set; } = string.Empty;
        public bool IsHostWaitingForGuestLoad =>
            Net != null
            && Net.IsHost
            && Net.IsPartnerConnected
            && ((_hostWaitingGuestLoadUntil > 0f && Time.unscaledTime < _hostWaitingGuestLoadUntil)
                || (Checkpoints != null && Checkpoints.IsHostTransferInProgress));

        private readonly Action<string> _requestHotReload;
        private readonly Func<string> _getReloadStatus;
        private readonly Func<string> _getLastReloadError;

        private GameModeType _lastMode = GameModeType.UNDETERMINED;
        private string _partnerModeName = string.Empty;
        private float _modeMismatchSince = -1f;
        private float _guestInMenuSince = -1f;
        private float _lastAutoCatchupAt = -999f;
        private float _lastHostForceSyncRequestAt = -999f;
        private float _hostWaitingGuestLoadUntil = -1f;
        private float _highLatencySince = -1f;
        private float _delayLockSuppressedUntil = -1f;
        private bool _remoteDelayLockActive;
        private string _remoteDelayLockReason = string.Empty;
        private bool _lastSentDelayLockActive;
        private string _lastSentDelayLockReason = string.Empty;
        private bool _syncLockFrozenTime;
        private float _preSyncLockTimeScale = 1f;
        private readonly HashSet<EventSystem> _disabledEventSystems = new HashSet<EventSystem>();
        private float _lastGuestForcedMenuReturnAt = -10f;
        private float _pendingGuestDisconnectFinalizeAt = -1f;
        private string _pendingGuestDisconnectReason = string.Empty;
        private bool _pendingGuestSandboxDeactivateOnMenu;
        private float _nextBeaconTime;
        private Dictionary<uint, byte> _savedOwnershipHints;
        private float _nextOwnershipMonitorAt;
        private float _lastHeroRequestToastAt = -10f;

        // Hot-reload seamless reconnect state
        private float _hotReloadSkipCheckpointUntil = -1f;
        private string _hotReloadExpectedMode = string.Empty;
        private string _hotReloadGuestReconnectIp = string.Empty;
        private int _hotReloadGuestReconnectPort;
        private float _hotReloadGuestReconnectAt = -1f;
        private int _hotReloadGuestReconnectAttempts;

        public Dd2RadminCoopRuntime(
            ManualLogSource logger,
            ConfigFile config,
            Dictionary<string, object> hostServices,
            Dictionary<string, object> carryover)
        {
            try
            {
                Instance = this;
                Logger = logger;
                Config = config;
                Application.runInBackground = true;

                if (hostServices != null)
                {
                    if (hostServices.TryGetValue("Generation", out object genObj) && genObj is int g) HotReloadGeneration = g;
                    if (hostServices.TryGetValue("LoadedAtText", out object loadedObj) && loadedObj is string lt) HotReloadLoadedAtText = lt;
                    if (hostServices.TryGetValue("RuntimeDirectory", out object dirObj) && dirObj is string rd) HotReloadRuntimeDirectory = rd;
                    if (hostServices.TryGetValue("RequestHotReload", out object reqObj)) _requestHotReload = reqObj as Action<string>;
                    if (hostServices.TryGetValue("GetReloadStatus", out object stObj)) _getReloadStatus = stObj as Func<string>;
                    if (hostServices.TryGetValue("GetLastReloadError", out object errObj)) _getLastReloadError = errObj as Func<string>;
                }

                Settings = new PluginSettings(Config);
                ModLoc.Current = ModLoc.ParseOrDefault(Settings.Language.Value, ModLanguage.En);
                CoopDiagLog.Initialize(HotReloadGeneration, "OFFLINE", Settings.DeveloperMode.Value);
                Rules = Settings.CreateInitialRules();
                Ownership = new HeroOwnershipRegistry();
                _savedOwnershipHints = HeroOwnershipRegistry.ParseHints(Settings.SavedHeroOwnershipHints.Value);
                PortraitCache = new HeroPortraitCache();
                Arbiter = new FirstWinsArbiter();
                Transitions = new TransitionCoordinator(Arbiter);
                Votes = new VoteCoordinator();
                Barrier = new ReadyBarrier();

                Net = new CoopNetworkTransport(msg => Logger.LogInfo(msg), warn => Logger.LogWarning(warn))
                {
                    LocalPlayerName = Settings.PlayerName.Value,
                    LocalGameVersion = Application.version,
                    DisconnectTimeoutMs = Settings.DisconnectTimeoutMs.Value
                };
                Net.PartnerConnected += OnPartnerConnected;
                Net.PartnerDisconnected += OnPartnerDisconnected;
                Net.PacketReceived += OnPacketReceived;

                Discovery = new RadminLanDiscovery(Settings.DiscoveryPort.Value);
                Discovery.Start();

                HarmonyInstance = new Harmony(PluginGuid);
                SaveSandboxPatch.Install(HarmonyInstance, Logger);
                DeterministicRngPatch.Install(HarmonyInstance, Logger);
                PauseSuppressionPatch.Install(HarmonyInstance, Logger);
                LoadingSafetyPatch.Install(HarmonyInstance, Logger);
                CleanSaveReloadController.InstallPatches(HarmonyInstance, Logger);

                SoftResync = new SoftJsonResyncService(Net, Logger);
                DomainSync = new DomainSyncService(Net, SoftResync, Logger);
                SceneTransitions = new SceneTransitionController(Net, Transitions, SoftResync, Logger);
                Checkpoints = new ProfileCheckpointCoordinator(Net, Ownership, Logger);
                CleanReload = new CleanSaveReloadController(this, Logger);
                DevScenarios = new DevQuickScenarioController(this, Logger);

                Ui = new CoopUiController(this);
                Ui.InitializeFromSettings(Settings);

                CursorOverlay = new PartnerCursorOverlay(Net, () => Settings.ShowPartnerCursor.Value, () => Ui != null && Ui.IsMenuOpen);

                CampaignSync = new AltarAndCrossroadsSyncController(
                    HarmonyInstance, Net, Ownership, Barrier, Arbiter, () => Rules, Ui.PushToast, Logger);

                RoadSync = new StagecoachAndRoadSyncController(
                    HarmonyInstance, Net, Arbiter, SoftResync, () => Rules, BroadcastSessionRules, Ui.PushToast, Logger);

                CombatSync = new CombatAndShrineSyncController(
                    HarmonyInstance, Net, Ownership, Arbiter, SoftResync, () => Rules, Ui.PushToast, Logger);

                InnSync = new InnAndEconomySyncController(
                    HarmonyInstance, Net, Ownership, Arbiter, Barrier, SoftResync, CombatSync, () => Rules, Ui.PushToast, Logger);

                _lastMode = ProfileCheckpointCoordinator.GetCurrentGameMode();

                if (carryover != null)
                {
                    RestoreFromCarryover(carryover);
                }

                Logger.LogInfo(ModLoc.T(
                    $"[Dd2RadminCoop] Loaded {PluginName} v{PluginVersion} (generation #{HotReloadGeneration}). Press {Settings.MenuHotkey.Value} in-game to open the Radmin Co-op menu.",
                    $"[Dd2RadminCoop] Загружен {PluginName} v{PluginVersion} (поколение #{HotReloadGeneration}). Нажмите {Settings.MenuHotkey.Value} в игре для открытия меню Radmin Co-op."));
            }
            catch
            {
                ShutdownGracefully("ctor-failed");
                Instance = null;
                throw;
            }
        }

        public void LogInfo(string msg) => Logger.LogInfo(msg);
        public void LogError(string msg) => Logger.LogError(msg);

        public string GetHotReloadStatus() => _getReloadStatus != null ? _getReloadStatus() : string.Empty;
        public string GetHotReloadLastError() => _getLastReloadError != null ? _getLastReloadError() : string.Empty;

        public void RequestHotReload(string reason)
        {
            if (_requestHotReload == null)
            {
                Ui.PushToast(ModLoc.T(
                    "Hot Reload unavailable (runtime started without Bootstrapper).",
                    "Hot Reload недоступен (рантайм запущен без Bootstrapper)."));
                return;
            }
            Ui.PushToast(ModLoc.T("Starting code Hot Reload...", "Запускаю Hot Reload кода..."));
            _requestHotReload(reason);
        }

        public void TriggerDevCleanSaveReload()
        {
            CleanReload.StartHostOrOfflineReload();
        }

        public void ResetGameplaySyncControllersForReload()
        {
            ResetForNewSession("reload");
        }

        public void ResetForNewSession(string reason)
        {
            Checkpoints.Reset();
            SoftResync.Reset();
            DomainSync.Reset();
            CombatSync.ResetCombatSyncState(preserveHostLiveTurnCache: Net.IsHost && ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.COMBAT);
            Arbiter.Reset();
            SceneTransitions.ResetForNewSession();
            CampaignSync.Reset();
            RoadSync.ResetPendingRoadState();
            InnSync.Reset();
            DeterministicRngPatch.ActiveRunSeed = 0;
            CursorOverlay.Reset();
            Votes.Cancel();
            Barrier.Reset();
            _partnerModeName = string.Empty;
            _modeMismatchSince = -1f;
            _guestInMenuSince = -1f;
            _lastAutoCatchupAt = -999f;
            _lastHostForceSyncRequestAt = -999f;
            _hostWaitingGuestLoadUntil = -1f;
            ResetDelaySyncLock();
            CoopDiagLog.Write("SESSION_RESET", $"reason={reason} epoch={Net.SessionEpoch}");
        }

        public Dictionary<string, object> ShutdownForHotReload()
        {
            var bag = new Dictionary<string, object>(StringComparer.Ordinal);
            try
            {
                string role = Net.IsHost ? "Host" : (Net.IsGuest || Net.Role == TransportRole.Connecting || !string.IsNullOrEmpty(_hotReloadGuestReconnectIp) || _pendingGuestDisconnectFinalizeAt > 0f ? "Guest" : "Offline");
                GameModeType curMode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                string curModeName = curMode != null ? curMode.ToString() : string.Empty;
                bool preserveSkip = Net.IsPartnerConnected || _pendingGuestDisconnectFinalizeAt > 0f || (_hotReloadSkipCheckpointUntil > 0f && Time.unscaledTime < _hotReloadSkipCheckpointUntil);

                bag["Role"] = role;
                bag["WasPartnerConnected"] = preserveSkip;
                bag["GamePort"] = Settings.GamePort.Value;
                bag["HostIp"] = !string.IsNullOrEmpty(_hotReloadGuestReconnectIp) ? _hotReloadGuestReconnectIp : (Settings.LastHostAddress.Value ?? string.Empty);
                bag["MenuOpen"] = Ui != null && Ui.IsMenuOpen;
                bag["SelectedTab"] = Ui != null ? Ui.SelectedTab : 0;
                bag["GameModeName"] = curModeName;
                bag["PartnerModeName"] = !string.IsNullOrEmpty(_partnerModeName) ? _partnerModeName : (preserveSkip ? _hotReloadExpectedMode : string.Empty);
                bag["DeterministicRngActive"] = DeterministicRngPatch.IsCoopDeterministicActive;
                bag["ActiveRunSeed"] = DeterministicRngPatch.ActiveRunSeed;
                bag["ActiveShrineHeroGuid"] = CombatSync.ActiveShrineHeroGuid;
                if (CombatSync.ActiveShrineOwnerPeerId.HasValue)
                {
                    bag["ActiveShrineOwnerPeerId"] = CombatSync.ActiveShrineOwnerPeerId.Value;
                }

                // SessionRules primitives
                bag["RulesDriverPeerId"] = Rules.DriverPeerId;
                bag["RulesHostAfk"] = Rules.HostAfkDelegated;
                bag["RulesGuestAfk"] = Rules.GuestAfkDelegated;
                bag["RulesSlot0"] = Rules.GuestHeroSlots != null && Rules.GuestHeroSlots.Length > 0 ? Rules.GuestHeroSlots[0] : 2;
                bag["RulesSlot1"] = Rules.GuestHeroSlots != null && Rules.GuestHeroSlots.Length > 1 ? Rules.GuestHeroSlots[1] : 3;

                // HeroOwnershipRegistry primitives
                bag["OwnershipGuids"] = Ownership.Map.Keys.ToArray();
                bag["OwnershipOwners"] = Ownership.Map.Values.ToArray();

                // Preserve active Guest sandbox without restoring personal profile mid-run!
                SaveSandboxPatch.ExportCarryover(bag);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ModLoc.T(
                    $"[HotReload] Warning exporting carryover state: {ex.Message}",
                    $"[HotReload] Предупреждение при сохранении carryover-состояния: {ex.Message}"));
            }

            try
            {
                ApplyDelaySyncInputLock(false);
                DevScenarios?.Abort();
                CleanSaveReloadController.ResetStaticGuard();
                Net.PartnerConnected -= OnPartnerConnected;
                Net.PartnerDisconnected -= OnPartnerDisconnected;
                Net.PacketReceived -= OnPacketReceived;
                Net.Stop("Hot Reload");
                Discovery?.Dispose();
                HarmonyInstance?.UnpatchSelf();
                Ui?.DisposeResources();
                PortraitCache?.Clear();
                CursorOverlay?.DisposeResources();
                CampaignSync?.DisposeResources();
                InnSync?.DisposeResources();
                CoopDiagLog.CloseForReload();
                Instance = null;
            }
            catch (Exception ex)
            {
                Logger.LogError(ModLoc.T(
                    $"[HotReload] Error shutting down previous generation: {ex}",
                    $"[HotReload] Ошибка при остановке старого поколения: {ex}"));
            }

            return bag;
        }

        private void RestoreFromCarryover(Dictionary<string, object> bag)
        {
            try
            {
                // 1) Restore Guest sandbox FIRST so personal saves stay strictly isolated
                SaveSandboxPatch.RestoreCarryover(bag);

                if (bag.TryGetValue("ActiveRunSeed", out object seedObj) && seedObj is int seed)
                {
                    DeterministicRngPatch.ActiveRunSeed = seed;
                }
                if (bag.TryGetValue("DeterministicRngActive", out object detObj) && detObj is bool det)
                {
                    DeterministicRngPatch.IsCoopDeterministicActive = det;
                }
                if (bag.TryGetValue("ActiveShrineHeroGuid", out object shrineGuidObj) && shrineGuidObj is uint shrineGuid && shrineGuid != 0)
                {
                    byte? shrineOwner = bag.TryGetValue("ActiveShrineOwnerPeerId", out object soObj) && soObj is byte so ? so : (byte?)null;
                    CombatSync.RestoreShrineContext(shrineGuid, shrineOwner);
                }

                // 2) Restore SessionRules
                if (bag.TryGetValue("RulesDriverPeerId", out object drObj) && drObj is byte dr) Rules.DriverPeerId = dr;
                if (bag.TryGetValue("RulesHostAfk", out object haObj) && haObj is bool ha) Rules.HostAfkDelegated = ha;
                if (bag.TryGetValue("RulesGuestAfk", out object gaObj) && gaObj is bool ga) Rules.GuestAfkDelegated = ga;
                if (bag.TryGetValue("RulesSlot0", out object s0Obj) && s0Obj is int s0
                    && bag.TryGetValue("RulesSlot1", out object s1Obj) && s1Obj is int s1)
                {
                    Rules.GuestHeroSlots = new[] { s0, s1 };
                    Rules.Normalize();
                }

                // 3) Restore HeroOwnershipRegistry
                if (bag.TryGetValue("OwnershipGuids", out object guidsObj) && guidsObj is uint[] guids
                    && bag.TryGetValue("OwnershipOwners", out object ownersObj) && ownersObj is byte[] owners)
                {
                    int len = Math.Min(guids.Length, owners.Length);
                    for (int i = 0; i < len; i++)
                    {
                        Ownership.SetOwner(guids[i], owners[i]);
                    }
                }

                // 4) Restore UI open/tab state
                bool menuOpen = bag.TryGetValue("MenuOpen", out object moObj) && moObj is bool mo && mo;
                int selectedTab = bag.TryGetValue("SelectedTab", out object tabObj) && tabObj is int tab ? tab : 0;
                Ui.RestoreMenuState(menuOpen, selectedTab);

                // 5) Restore network role seamlessly
                string role = bag.TryGetValue("Role", out object roleObj) ? roleObj as string : "Offline";
                bool wasConnected = bag.TryGetValue("WasPartnerConnected", out object connObj) && connObj is bool wc && wc;
                int port = bag.TryGetValue("GamePort", out object portObj) && portObj is int p && p > 0 ? p : Settings.GamePort.Value;
                string hostIp = bag.TryGetValue("HostIp", out object ipObj) ? ipObj as string : Settings.LastHostAddress.Value;
                string savedMode = bag.TryGetValue("GameModeName", out object gmObj) ? gmObj as string : string.Empty;
                string savedPartnerMode = bag.TryGetValue("PartnerModeName", out object pmObj) ? pmObj as string : string.Empty;

                if (role == "Host")
                {
                    StartHostingSession(port, silentToast: true);
                    if (wasConnected && !string.IsNullOrEmpty(savedMode) && savedMode == savedPartnerMode)
                    {
                        _hotReloadSkipCheckpointUntil = Time.unscaledTime + 25f;
                        _hotReloadExpectedMode = savedMode;
                    }
                    Ui.PushToast(ModLoc.T(
                        $"Hot Reload #{HotReloadGeneration} complete — Host room reopened (port {port}).",
                        $"Hot Reload #{HotReloadGeneration} выполнен — комната Хоста переоткрыта (порт {port})."));
                }
                else if (role == "Guest" && !string.IsNullOrWhiteSpace(hostIp))
                {
                    _hotReloadGuestReconnectIp = hostIp;
                    _hotReloadGuestReconnectPort = port;
                    _hotReloadGuestReconnectAt = Time.unscaledTime + 0.25f;
                    _hotReloadGuestReconnectAttempts = 0;
                    Ui.PushToast(ModLoc.T(
                        $"Hot Reload #{HotReloadGeneration} complete — auto-reconnecting to {hostIp}:{port}...",
                        $"Hot Reload #{HotReloadGeneration} выполнен — авто-переподключение к {hostIp}:{port}..."));
                }
                else
                {
                    Ui.PushToast(ModLoc.T(
                        $"Hot Reload #{HotReloadGeneration} complete!",
                        $"Hot Reload #{HotReloadGeneration} выполнен!"));
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ModLoc.T(
                    $"[HotReload] Error restoring state after hot-reload: {ex}",
                    $"[HotReload] Ошибка восстановления состояния после hot-reload: {ex}"));
            }
        }

        public void StartHostingSession(int port, bool silentToast = false)
        {
            SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
            Settings.GamePort.Value = port;
            Net.LocalPlayerName = Settings.PlayerName.Value;

            if (Net.StartHost(port))
            {
                DeterministicRngPatch.IsCoopDeterministicActive = true;
                if (!silentToast)
                {
                    Ui.PushToast(ModLoc.T(
                        $"Host room opened (port {port}). Your partner can now see you in Radmin VPN!",
                        $"Комната Хоста открыта (порт {port}). Друг уже видит вас в Radmin VPN!"));
                }
            }
            else
            {
                Ui.PushToast(ModLoc.T(
                    $"Error opening port {port} (check if another Host instance is already running)",
                    $"Ошибка открытия порта {port} (проверьте, не запущена ли вторая копия Хоста)"));
            }
        }

        public void JoinHostSession(string hostIp, int port, bool silentToast = false)
        {
            if (string.IsNullOrWhiteSpace(hostIp)) return;
            Settings.LastHostAddress.Value = hostIp.Trim();
            Settings.GamePort.Value = port;
            Net.LocalPlayerName = Settings.PlayerName.Value;

            SaveSandboxPatch.ActivateGuestSandbox();
            if (Net.ConnectToHost(hostIp.Trim(), port))
            {
                _pendingGuestSandboxDeactivateOnMenu = false;
                DeterministicRngPatch.IsCoopDeterministicActive = true;
                if (!silentToast)
                {
                    Ui.PushToast(ModLoc.T(
                        $"Connecting to {hostIp}:{port} (save sandbox active)...",
                        $"Подключение к {hostIp}:{port} (песочница сохранений включена)..."));
                }
            }
            else if (ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.MAIN_MENU)
            {
                SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
            }
        }

        public void LeaveSession()
        {
            LeaveSessionInternal(ModLoc.T("Player left the session", "Игрок покинул сессию"), silentToast: false);
        }

        public void LeaveSessionSilent(string reason)
        {
            LeaveSessionInternal(reason, silentToast: true);
        }

        private void LeaveSessionInternal(string reason, bool silentToast)
        {
            _hotReloadGuestReconnectIp = string.Empty;
            _hotReloadGuestReconnectAt = -1f;
            _hotReloadSkipCheckpointUntil = -1f;
            _pendingGuestDisconnectFinalizeAt = -1f;
            _pendingGuestDisconnectReason = string.Empty;

            bool wasGuest = Net.IsGuest || SaveSandboxPatch.IsSandboxActive;
            Net.Stop(reason);
            DeterministicRngPatch.IsCoopDeterministicActive = false;
            ResetDelaySyncLock();
            ResetGameplaySyncControllersForReload();

            if (wasGuest)
            {
                if (!silentToast)
                {
                    DeactivateGuestSandboxSafely(reason);
                }
                else
                {
                    GameModeType curMode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                    if (curMode == GameModeType.MAIN_MENU)
                    {
                        SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
                    }
                    else
                    {
                        CleanSaveReloadController.SetDiskSaveSuppression(true);
                        _pendingGuestSandboxDeactivateOnMenu = true;
                    }
                }
            }
            if (!silentToast)
            {
                Ui.PushToast(ModLoc.T(
                    "You disconnected from the co-op session",
                    "Вы отключились от кооперативной сессии"));
            }
        }

        private void DeactivateGuestSandboxSafely(string reason)
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU)
            {
                _pendingGuestSandboxDeactivateOnMenu = false;
                CleanSaveReloadController.SetDiskSaveSuppression(false);
                SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
                return;
            }

            // Never deactivate Guest sandbox while Host's run is still live in memory!
            // Suppress disk saves and defer restoration until MAIN_MENU is reached cleanly.
            CleanSaveReloadController.SetDiskSaveSuppression(true);
            _pendingGuestSandboxDeactivateOnMenu = true;
            ReturnGuestToMainMenuIfNeeded(reason);
        }

        private void TickPendingGuestSandboxDeactivate()
        {
            if (!_pendingGuestSandboxDeactivateOnMenu) return;
            if (Net.IsPartnerConnected || Net.Role == TransportRole.Connecting)
            {
                _pendingGuestSandboxDeactivateOnMenu = false;
                CleanSaveReloadController.SetDiskSaveSuppression(false);
                return;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != GameModeType.MAIN_MENU)
            {
                ReturnGuestToMainMenuIfNeeded("pending-sandbox-restore");
                return;
            }

            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (SaveUtils.IsSaveInProgress) return;

            _pendingGuestSandboxDeactivateOnMenu = false;
            CleanSaveReloadController.SetDiskSaveSuppression(false);
            SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
        }

        private void ReturnGuestToMainMenuIfNeeded(string reason)
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.MAIN_MENU || mode == GameModeType.UNDETERMINED)
            {
                return;
            }

            if (Time.unscaledTime - _lastGuestForcedMenuReturnAt < 3.0f)
            {
                return;
            }
            _lastGuestForcedMenuReturnAt = Time.unscaledTime;

            Logger.LogInfo(ModLoc.T(
                $"[Disconnect] Guest returning to main menu (mode={mode}, reason={reason}).",
                $"[Disconnect] Гость возвращается в главное меню (режим={mode}, причина={reason})."));
            CoopDiagLog.Write("GUEST_EXIT_MENU", $"mode={mode} reason={reason}");
            CleanSaveReloadController.ExitToMainMenuWithoutSavingStatic(Logger);
        }

        public void ShutdownGracefully(string reason)
        {
            try
            {
                ApplyDelaySyncInputLock(false);
                DevScenarios?.Abort();
                bool sandboxStillActive = SaveSandboxPatch.IsSandboxActive;
                if (sandboxStillActive)
                {
                    // On application quit while Guest sandbox is active, KEEP disk save suppression
                    // and DO NOT unpatch SaveSandboxPatch so DD2's own OnApplicationQuit handlers
                    // cannot overwrite Guest's personal profile with Host's in-memory run!
                    CleanSaveReloadController.SetDiskSaveSuppression(true);
                }
                else
                {
                    CleanSaveReloadController.ResetStaticGuard();
                }
                Net?.Stop(reason);
                Discovery?.Dispose();
                if (!sandboxStillActive)
                {
                    HarmonyInstance?.UnpatchSelf();
                }
                Ui?.DisposeResources();
                PortraitCache?.Clear();
                CursorOverlay?.DisposeResources();
                CampaignSync?.DisposeResources();
                InnSync?.DisposeResources();
                CoopDiagLog.CloseForReload();
            }
            catch
            {
            }
        }

        public void BroadcastSessionRules()
        {
            if (!Net.IsPartnerConnected) return;
            Net.SendReliable(PacketType.SessionRulesSync, Rules.Write);
        }

        public void BroadcastHeroOwnership()
        {
            if (!Net.IsHost || !Net.IsPartnerConnected) return;
            if (Ownership.Map.Count == 0) return;
            Net.SendReliable(PacketType.HeroOwnershipSync, Ownership.Write);
        }

        public bool ReconcileOwnershipWithActiveParty(bool forceBroadcast = false, IReadOnlyList<uint> explicitGuids = null)
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            IReadOnlyList<uint> partyGuids = explicitGuids ?? HeroPortraitCache.CollectCurrentPartyGuids(mode);

            if (partyGuids == null || partyGuids.Count == 0)
            {
                return false;
            }

            if (Net.IsGuest && Net.IsPartnerConnected)
            {
                // Guest is non-authoritative when connected; only fallback if Host map has not arrived yet.
                if (Ownership.Map.Count == 0)
                {
                    Ownership.ReconcileWithParty(partyGuids);
                }
                return false;
            }

            bool changed = Ownership.ReconcileWithParty(partyGuids, _savedOwnershipHints);
            if (changed)
            {
                PersistOwnershipHints();
                CoopDiagLog.Write("OWNERSHIP_RECONCILE", $"mode={mode} map=[{Ownership.FormatCompact()}]");
            }

            if ((changed || forceBroadcast) && Net.IsHost && Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.HeroOwnershipSync, Ownership.Write);
            }

            return changed;
        }

        public bool ApplyHostHeroAssignment(IReadOnlyCollection<uint> guestGuids)
        {
            if (Net.IsGuest) return false;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            var partyGuids = HeroPortraitCache.CollectCurrentPartyGuids(mode);
            if (partyGuids.Count == 0) return false;

            if (!Ownership.TrySetGuestHeroes(partyGuids, guestGuids))
            {
                return false;
            }

            PersistOwnershipHints();
            CoopDiagLog.Write("OWNERSHIP_ASSIGN", $"mode={mode} map=[{Ownership.FormatCompact()}]");

            if (Net.IsHost && Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.HeroOwnershipSync, Ownership.Write);
            }

            string summary = FormatGuestHeroesSummary(mode);
            Ui.PushToast(string.IsNullOrEmpty(summary)
                ? ModLoc.T("Hero assignment updated", "Распределение героев обновлено")
                : ModLoc.T($"Guest heroes: {summary}", $"Герои Гостя: {summary}"));
            return true;
        }

        public bool SwapHostAndGuestHeroes()
        {
            if (Net.IsGuest) return false;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            var partyGuids = HeroPortraitCache.CollectCurrentPartyGuids(mode);
            if (partyGuids.Count == 0) return false;

            if (!Ownership.TrySwapAllOwners(partyGuids))
            {
                return false;
            }

            PersistOwnershipHints();
            CoopDiagLog.Write("OWNERSHIP_SWAP", $"mode={mode} map=[{Ownership.FormatCompact()}]");

            if (Net.IsHost && Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.HeroOwnershipSync, Ownership.Write);
            }

            string summary = FormatGuestHeroesSummary(mode);
            Ui.PushToast(string.IsNullOrEmpty(summary)
                ? ModLoc.T("Hero pairs swapped", "Пары героев поменяны местами")
                : ModLoc.T($"Pairs swapped! Guest heroes: {summary}", $"Пары поменяны! Герои Гостя: {summary}"));
            return true;
        }

        public void RequestHeroFromHost(PartyHeroInfo hero)
        {
            if (!Net.IsGuest || !Net.IsPartnerConnected || hero == null) return;
            if (Time.unscaledTime - _lastHeroRequestToastAt < 2.5f)
            {
                Ui.PushToast(ModLoc.T(
                    "Request already sent — please wait a few seconds",
                    "Запрос уже отправлен — подождите пару секунд"));
                return;
            }

            _lastHeroRequestToastAt = Time.unscaledTime;
            string heroName = hero.DisplayLabel;
            Net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                $"{Net.LocalPlayerName} is requesting hero: {heroName} (F8)",
                $"{Net.LocalPlayerName} просит передать героя: {heroName} (F8)")));
            Ui.PushToast(ModLoc.T(
                $"Hero request for '{heroName}' sent to Host",
                $"Запрос на героя «{heroName}» отправлен Хосту"));
        }

        public string FormatGuestHeroesSummary(GameModeType mode)
        {
            var heroes = PortraitCache.CollectCurrentPartyHeroes(mode);
            if (heroes.Count == 0) return string.Empty;

            var names = new List<string>(2);
            for (int i = 0; i < heroes.Count; i++)
            {
                if (Ownership.GetOwnerOrDefault(heroes[i].ActorGuid, SessionRules.HostPeerId) == SessionRules.GuestPeerId)
                {
                    names.Add(heroes[i].DisplayLabel);
                }
            }
            return string.Join(", ", names);
        }

        private void PersistOwnershipHints()
        {
            if (Ownership.Map.Count == 0) return;
            foreach (var kv in Ownership.Map)
            {
                _savedOwnershipHints[kv.Key] = kv.Value;
            }
            // Keep persisted hint dictionary bounded to the latest 16 entries
            if (_savedOwnershipHints.Count > 16)
            {
                var trimmed = new Dictionary<uint, byte>();
                foreach (var kv in Ownership.Map)
                {
                    trimmed[kv.Key] = kv.Value;
                }
                _savedOwnershipHints = trimmed;
            }
            Settings.SavedHeroOwnershipHints.Value = Ownership.SerializeHints();
        }

        public void TriggerForceSync(bool fullCheckpoint)
        {
            if (!Net.IsPartnerConnected) return;

            if (Net.IsGuest)
            {
                // Immediately unstick any local wait barriers / coach drift before asking Host to sync
                CombatSync.ClearStuckWaitBarriers();
                if (fullCheckpoint)
                {
                    RoadSync.ResetPendingRoadState();
                }
                else
                {
                    RoadSync.ForceCoachSyncAndSnap();
                }

                Net.SendReliable(PacketType.ForceSyncRequest, w => w.Put(fullCheckpoint));
                Ui.PushToast(fullCheckpoint
                    ? ModLoc.T("Requested full save reload from Host...", "Запрос перезагрузки сейва от Хоста отправлен...")
                    : ModLoc.T("Requested state sync from Host...", "Запрос синхронизации отправлен Хосту..."));
                return;
            }

            ExecuteForceSyncOnHost(fullCheckpoint);
        }

        private void ExecuteForceSyncOnHost(bool fullCheckpoint)
        {
            if (!Net.IsHost || !Net.IsPartnerConnected) return;

            if (fullCheckpoint)
            {
                Arbiter.Reset();
                Votes.Cancel();
                CombatSync.ClearStuckWaitBarriers();
                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(ProfileCheckpointCoordinator.GetCurrentGameMode()))
                {
                    _hostWaitingGuestLoadUntil = Time.unscaledTime + 18.0f;
                }
                Checkpoints.RequestHostCheckpointTransfer("force-sync-hud", force: true);
                Ui.PushToast(ModLoc.T(
                    "Reloading Guest: sending fresh Host save...",
                    "Перезагрузка Гостя: отправляю свежий сейв Хоста..."));
                return;
            }

            BroadcastHostSceneCatchupToGuest("force-sync-hud");
            Ui.PushToast(ModLoc.T(
                "State sync sent to partner!",
                "Синхронизация состояния отправлена напарнику!"));
        }

        private void BroadcastHostSceneCatchupToGuest(string contextTag)
        {
            if (!Net.IsHost || !Net.IsPartnerConnected) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            BroadcastSessionRules();
            ReconcileOwnershipWithActiveParty(forceBroadcast: true);
            RoadSync.BroadcastCurrentPartyOrder();
            SoftResync.BroadcastAuthoritativeSoftPatch(contextTag);

            if (mode == GameModeType.COMBAT)
            {
                CombatSync.BroadcastCurrentCombatSnapshot();
                InnSync.BroadcastActiveLootIfOpen();
            }
            else if (mode == GameModeType.DRIVING)
            {
                RoadSync.ForceCoachSyncAndSnap();
                InnSync.BroadcastActiveStoryIfRunning();
                InnSync.BroadcastActiveLootIfOpen();
                RoadSync.BroadcastActiveIntersectionIfAny();
                CampaignSync.BroadcastBossSelectStateIfActive();
            }
            else if (mode == GameModeType.ALTAR_OF_HOPE)
            {
                CampaignSync.BroadcastAltarOptionsSnapshot();
                CampaignSync.BroadcastBossSelectStateIfActive();
            }
            else if (mode == GameModeType.HERO_SELECT)
            {
                CampaignSync.BroadcastCurrentCrossroadsRoster(isFullShuffle: true);
                CampaignSync.BroadcastLoadoutsSnapshot(saveToDiskFirst: false);
            }
            else if (mode == GameModeType.INN || mode == GameModeType.EMBARK)
            {
                CampaignSync.BroadcastLoadoutsSnapshot(saveToDiskFirst: false);
            }

            // Broadcast per-domain FNV-1a hashes so any single-domain drift heals automatically
            DomainSync.BroadcastDomainDigest(contextTag);
        }

        public void ToggleLocalAfkDelegation()
        {
            if (Net.IsHost || Net.Role == TransportRole.Offline)
            {
                Rules.HostAfkDelegated = !Rules.HostAfkDelegated;
                BroadcastSessionRules();
                Ui.PushToast(Rules.HostAfkDelegated
                    ? ModLoc.T("AFK enabled: Guest can temporarily play your heroes", "AFK включён: Гость может временно ходить за ваших героев")
                    : ModLoc.T("AFK disabled: you control your heroes again", "AFK выключен: вы сами управляете своими героями"));
            }
            else if (Net.IsGuest)
            {
                Rules.GuestAfkDelegated = !Rules.GuestAfkDelegated;
                Net.SendReliable(PacketType.SessionRulesSync, Rules.Write);
                Ui.PushToast(Rules.GuestAfkDelegated
                    ? ModLoc.T("AFK enabled: Host can temporarily play your heroes", "AFK включён: Хост может временно ходить за ваших героев")
                    : ModLoc.T("AFK disabled: you control your heroes again", "AFK выключен: вы сами управляете своими героями"));
            }
        }

        public void SetLocalBarrierReady(bool ready)
        {
            Barrier.SetReady(Net.LocalPeerId, ready);
            if (Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
                {
                    w.Put((byte)Barrier.CurrentStage);
                    w.Put(Net.LocalPeerId);
                    w.Put(ready);
                });
            }
        }

        public void SubmitHudVoteClick(VoteCategory category, int optionIndex)
        {
            if (!Net.IsPartnerConnected) return;
            if (Net.IsHost)
            {
                Net.SendReliable(PacketType.VoteResolved, new VoteResolution
                {
                    Category = category,
                    WinningOption = optionIndex
                }.Write);
            }
            else
            {
                Net.SendReliable(PacketType.VoteClickSubmitted, w =>
                {
                    w.Put((byte)category);
                    w.Put(optionIndex);
                });
            }
        }

        public void DrawOnGui()
        {
            Ui?.DrawOnGui();
        }

        public void TickFrame()
        {
            Net.Poll();
            TickPendingGuestDisconnectFinalize();
            TickPendingGuestSandboxDeactivate();
            TickHotReloadGuestReconnect();
            CleanReload.Tick();
            DevScenarios.Tick();

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != _lastMode)
            {
                GameModeType prev = _lastMode;
                _lastMode = mode;
                OnGameModeChanged(prev, mode);
            }

            if (!Net.IsPartnerConnected)
            {
                string stageLabel = FormatStageLabel(mode);
                bool waitingAsHost = Net.IsHost;
                Discovery.Poll(waitingAsHost, Settings.PlayerName.Value, Settings.GamePort.Value, Application.version, stageLabel);

                if (waitingAsHost && Time.unscaledTime >= _nextBeaconTime)
                {
                    _nextBeaconTime = Time.unscaledTime + 1.5f;
                    Discovery.BroadcastHostBeacon(Settings.PlayerName.Value, Settings.GamePort.Value, Application.version, stageLabel);
                }
            }

            if (Net.IsHost && Votes.ActiveVote != null)
            {
                var timeoutRes = Votes.TickHostTimeout(Time.unscaledDeltaTime);
                if (timeoutRes != null && Net.IsPartnerConnected)
                {
                    Net.SendReliable(PacketType.VoteResolved, timeoutRes.Write);
                }
            }

            if (Net.IsHost && Net.IsPartnerConnected && !IsAnyDevTransitionActive && !Checkpoints.IsAwaitingGuestAck && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                float lastSendRef = Math.Max(_lastAutoCatchupAt, Checkpoints.LastHostCheckpointSentAt);
                string hostModeStr = mode.ToString();
                bool partnerMismatched = !string.IsNullOrEmpty(_partnerModeName)
                    && _partnerModeName != hostModeStr
                    && _partnerModeName != "LOADING"
                    && _partnerModeName != "MAIN_MENU"
                    && _partnerModeName != "UNDETERMINED"
                    && mode != GameModeType.COMBAT;

                if (partnerMismatched)
                {
                    if (_modeMismatchSince < 0f)
                    {
                        _modeMismatchSince = Time.unscaledTime;
                    }
                    else if (Time.unscaledTime - _modeMismatchSince > 5.0f && Time.unscaledTime - lastSendRef > 12.0f)
                    {
                        _lastAutoCatchupAt = Time.unscaledTime;
                        _modeMismatchSince = -1f;
                        Logger.LogWarning(ModLoc.T(
                            $"[Watchdog] Guest stuck in '{_partnerModeName}' while Host is in '{hostModeStr}' -> auto-sending checkpoint.",
                            $"[Watchdog] Гость застрял в режиме '{_partnerModeName}', а Хост уже в '{hostModeStr}' -> авто-пересылка чекпоинта."));
                        Checkpoints.RequestHostCheckpointTransfer($"catchup-{hostModeStr}");
                    }
                }
                else
                {
                    _modeMismatchSince = -1f;
                }

                bool guestStrandedInMenu = _partnerModeName == "MAIN_MENU" && !Checkpoints.IsHostTransferInProgress;
                if (guestStrandedInMenu)
                {
                    if (_guestInMenuSince < 0f)
                    {
                        _guestInMenuSince = Time.unscaledTime;
                    }
                    else if (Time.unscaledTime - _guestInMenuSince > 8.0f && Time.unscaledTime - lastSendRef > 12.0f)
                    {
                        _lastAutoCatchupAt = Time.unscaledTime;
                        _guestInMenuSince = -1f;
                        Logger.LogWarning(ModLoc.T(
                            $"[Watchdog] Guest stranded in MAIN_MENU while Host is in '{hostModeStr}' -> auto-sending checkpoint.",
                            $"[Watchdog] Гость застрял в MAIN_MENU пока Хост в '{hostModeStr}' -> авто-пересылка чекпоинта."));
                        Checkpoints.RequestHostCheckpointTransfer($"catchup-menu-{hostModeStr}");
                    }
                }
                else
                {
                    _guestInMenuSince = -1f;
                }
            }

            Checkpoints.Tick(Rules);
            SoftResync.FlushDeferredCombatPatchIfSafe();
            TickDelaySyncLock(mode);
            if (!Net.IsGuest && Time.unscaledTime >= _nextOwnershipMonitorAt)
            {
                _nextOwnershipMonitorAt = Time.unscaledTime + 0.5f;
                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
                {
                    ReconcileOwnershipWithActiveParty(forceBroadcast: false);
                }
            }
            RoadSync.Tick(mode);
            CombatSync.Tick(mode);
            InnSync.Tick();
            CursorOverlay.Tick(mode);
            Ui.TickUi();
        }

        private void TickHotReloadGuestReconnect()
        {
            if (string.IsNullOrEmpty(_hotReloadGuestReconnectIp)) return;

            if (Net.IsPartnerConnected)
            {
                _hotReloadGuestReconnectIp = string.Empty;
                _hotReloadGuestReconnectAt = -1f;
                return;
            }

            if (_hotReloadGuestReconnectAt < 0f || Time.unscaledTime < _hotReloadGuestReconnectAt) return;

            if (Net.Role == TransportRole.Connecting)
            {
                _hotReloadGuestReconnectAt = Time.unscaledTime + 0.5f;
                return;
            }

            _hotReloadGuestReconnectAttempts++;
            if (_hotReloadGuestReconnectAttempts > 25)
            {
                _hotReloadGuestReconnectIp = string.Empty;
                _hotReloadGuestReconnectAt = -1f;
                Ui.PushToast(ModLoc.T(
                    "Auto-reconnect after Hot Reload failed — please reconnect in F8.",
                    "Авто-переподключение после Hot Reload не удалось — подключитесь в F8."));
                return;
            }

            Logger.LogInfo(ModLoc.T(
                $"[HotReload] Guest auto-reconnecting to {_hotReloadGuestReconnectIp}:{_hotReloadGuestReconnectPort} (attempt #{_hotReloadGuestReconnectAttempts})...",
                $"[HotReload] Гость авто-переподключается к {_hotReloadGuestReconnectIp}:{_hotReloadGuestReconnectPort} (попытка #{_hotReloadGuestReconnectAttempts})..."));
            CoopDiagLog.Write("HOTRELOAD_RECONNECT", $"attempt={_hotReloadGuestReconnectAttempts} target={_hotReloadGuestReconnectIp}:{_hotReloadGuestReconnectPort}");
            JoinHostSession(_hotReloadGuestReconnectIp, _hotReloadGuestReconnectPort, silentToast: true);
            _hotReloadGuestReconnectAt = Time.unscaledTime + 0.6f;
        }

        private void OnGameModeChanged(GameModeType prev, GameModeType next)
        {
            Logger.LogInfo(ModLoc.T($"[Mode] Mode transition: {prev} -> {next}", $"[Mode] Переход режима: {prev} -> {next}"));
            CoopDiagLog.Write("MODE", $"{prev} -> {next} (runInBg={Application.runInBackground}, timeScale={Time.timeScale:F2})");
            Arbiter.Reset();
            Votes.Cancel();
            SceneTransitions.OnLocalModeChanged(next != null ? next.ToString() : string.Empty);

            if (next == GameModeType.MAIN_MENU)
            {
                CombatSync.ResetCombatSyncState();
                DeterministicRngPatch.ActiveRunSeed = 0;
            }

            CursorOverlay.OnModeChanged();
            CampaignSync.OnModeChanged(next);
            InnSync.OnModeChanged(next);

            if (Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.ModeAndSceneStatus, w => w.Put(next != null ? next.ToString() : string.Empty));
            }

            // If Host enters Altar of Hope / Crossroads / Continue from Main Menu while Guest is waiting, stream checkpoint!
            if (Net.IsHost && Net.IsPartnerConnected && !IsHostDevTransitionActive
                && prev == GameModeType.MAIN_MENU && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(next))
            {
                _hostWaitingGuestLoadUntil = Time.unscaledTime + 18.0f;
                Checkpoints.RequestHostCheckpointTransfer($"enter-{next}");
            }
        }

        private void OnPartnerConnected()
        {
            _pendingGuestDisconnectFinalizeAt = -1f;
            _pendingGuestDisconnectReason = string.Empty;
            CoopDiagLog.SetRole(Net.IsHost ? "HOST" : "GUEST");
            ResetForNewSession("partner-connected");
            CoopDiagLog.Write("NET", $"PartnerConnected name='{Net.PartnerName}' gameVer='{Net.PartnerGameVersion}' ping={Net.PartnerPingMs}ms epoch={Net.SessionEpoch}");
            _hotReloadGuestReconnectIp = string.Empty;
            _hotReloadGuestReconnectAt = -1f;
            Ui.PushToast(ModLoc.T($"Player connected: {Net.PartnerName}!", $"Подключён игрок: {Net.PartnerName}!"));

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            Net.SendReliable(PacketType.ModeAndSceneStatus, w => w.Put(mode != null ? mode.ToString() : string.Empty));

            if (Net.IsHost)
            {
                BroadcastSessionRules();
                ReconcileOwnershipWithActiveParty(forceBroadcast: true);

                if (IsHostDevTransitionActive)
                {
                    Logger.LogInfo(ModLoc.T(
                        "[DevScenario] Guest reconnected during Host dev transition — checkpoint will be sent once finished.",
                        "[DevScenario] Гость переподключился во время dev-перехода Хоста — чекпоинт будет отправлен по завершении."));
                    return;
                }

                if (_hotReloadSkipCheckpointUntil > 0f && Time.unscaledTime < _hotReloadSkipCheckpointUntil
                    && mode != null && mode.ToString() == _hotReloadExpectedMode)
                {
                    Logger.LogInfo(ModLoc.T(
                        $"[HotReload] Guest reconnected after hot-reload in same scene ({mode}) — skipping full save transfer, doing soft sync.",
                        $"[HotReload] Гость переподключился после hot-reload в той же сцене ({mode}) — пропускаю полную перезаливку сейва, делаю мягкий синк."));
                    BroadcastHostSceneCatchupToGuest("post-hot-reload");
                    return;
                }

                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode)
                    || mode == GameModeType.LOADING
                    || mode == GameModeType.UNDETERMINED)
                {
                    _hostWaitingGuestLoadUntil = Time.unscaledTime + 18.0f;
                    Checkpoints.RequestHostCheckpointTransfer("partner-joined");
                }
            }
        }

        public void CancelDelaySyncLock()
        {
            _delayLockSuppressedUntil = Time.unscaledTime + 12.0f;
            _hostWaitingGuestLoadUntil = -1f;
            ResetDelaySyncLock();

            if (Net.IsPartnerConnected)
            {
                var cancelPkt = new SyncDelayLockPacket
                {
                    IsLocked = false,
                    CancelledByPeer = true,
                    Reason = string.Empty
                };
                Net.SendReliable(PacketType.SyncDelayLockState, cancelPkt.Write);
                _lastSentDelayLockActive = false;
                _lastSentDelayLockReason = string.Empty;
            }

            Ui.PushToast(ModLoc.T("Sync wait cancelled.", "Ожидание синхронизации отменено."));
        }

        public void ClearDelaySyncLockLocalAndNotify()
        {
            bool hadActive = _lastSentDelayLockActive || IsDelaySyncLockActive;
            ResetDelaySyncLock();

            if (hadActive && Net.IsPartnerConnected)
            {
                var clearPkt = new SyncDelayLockPacket
                {
                    IsLocked = false,
                    CancelledByPeer = false,
                    Reason = string.Empty
                };
                Net.SendReliable(PacketType.SyncDelayLockState, clearPkt.Write);
                _lastSentDelayLockActive = false;
                _lastSentDelayLockReason = string.Empty;
            }
        }

        private void ResetDelaySyncLock()
        {
            IsDelaySyncLockActive = false;
            DelaySyncLockReason = string.Empty;
            _remoteDelayLockActive = false;
            _remoteDelayLockReason = string.Empty;
            _highLatencySince = -1f;
            _lastSentDelayLockActive = false;
            _lastSentDelayLockReason = string.Empty;
            ApplyDelaySyncInputLock(false);
        }

        private void ApplyDelaySyncInputLock(bool locked)
        {
            try
            {
                GameModeType curMode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                bool waitingCombatAnim = Checkpoints != null && Checkpoints.IsWaitingCombatSafeBoundary;
                bool canFreezeTime = locked
                    && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(curMode)
                    && !waitingCombatAnim;

                if (canFreezeTime)
                {
                    if (!_syncLockFrozenTime)
                    {
                        _preSyncLockTimeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
                        _syncLockFrozenTime = true;
                    }
                    if (Time.timeScale != 0f)
                    {
                        Time.timeScale = 0f;
                    }
                }
                else if (_syncLockFrozenTime)
                {
                    Time.timeScale = _preSyncLockTimeScale > 0f ? _preSyncLockTimeScale : 1f;
                    _syncLockFrozenTime = false;
                    RoadSync?.OnGameTimeResumed();
                }

                if (locked)
                {
                    EventSystem current = EventSystem.current;
                    if (!ReferenceEquals(current, null) && current != null && current.enabled)
                    {
                        _disabledEventSystems.Add(current);
                        current.enabled = false;
                    }
                }
                else
                {
                    if (_disabledEventSystems.Count > 0)
                    {
                        foreach (var es in _disabledEventSystems)
                        {
                            if (!ReferenceEquals(es, null) && es != null)
                            {
                                es.enabled = true;
                            }
                        }
                        _disabledEventSystems.Clear();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger?.LogWarning(ModLoc.T(
                    $"[DelayLock] Failed to toggle input/time lock ({locked}): {ex.Message}",
                    $"[DelayLock] Ошибка переключения блокировки ввода/времени ({locked}): {ex.Message}"));
            }
        }

        private void TickDelaySyncLock(GameModeType mode)
        {
            if (!Net.IsPartnerConnected || !Settings.LockInputOnDelayOrDesync.Value)
            {
                if (IsDelaySyncLockActive || _lastSentDelayLockActive)
                {
                    ClearDelaySyncLockLocalAndNotify();
                }
                else
                {
                    _highLatencySince = -1f;
                }
                return;
            }

            float now = Time.unscaledTime;
            if (now < _delayLockSuppressedUntil)
            {
                IsDelaySyncLockActive = false;
                DelaySyncLockReason = string.Empty;
                ApplyDelaySyncInputLock(false);
                return;
            }

            string localReason = string.Empty;
            string wireReason = string.Empty;
            bool mirrorToPartner = false;
            double silenceSec = Net.SecondsSinceLastPartnerSignal;
            int pingMs = Net.PartnerPingMs;

            if (silenceSec >= 3.5)
            {
                localReason = ModLoc.T(
                    $"No response from partner ({silenceSec:0.0} s)",
                    $"Нет ответа от напарника ({silenceSec:0.0} с)");
                wireReason = ModLoc.T("No response from partner", "Нет ответа от напарника");
                mirrorToPartner = true;
            }
            else if (pingMs >= 600)
            {
                if (_highLatencySince < 0f) _highLatencySince = now;
                if (now - _highLatencySince >= 2.0f)
                {
                    localReason = ModLoc.T(
                        $"High network latency ({pingMs} ms)",
                        $"Высокая задержка сети ({pingMs} мс)");
                    wireReason = ModLoc.T("High network latency", "Высокая задержка сети");
                    mirrorToPartner = true;
                }
            }
            else
            {
                _highLatencySince = -1f;
            }

            if (string.IsNullOrEmpty(localReason)
                && Net.IsHost
                && _hostWaitingGuestLoadUntil > 0f)
            {
                if (now < _hostWaitingGuestLoadUntil)
                {
                    // In Inn / Altar / Crossroads / Embark Hub, keep Host unlocked (only departure is blocked).
                    // In active scenes (Combat, Driving, Shrine), freeze Host & block input until Guest finishes loading.
                    if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode)
                        && !ProfileCheckpointCoordinator.IsSafeHubMode(mode))
                    {
                        localReason = mode == GameModeType.COMBAT
                            ? ModLoc.T("Waiting for partner to load into combat...", "Ожидание загрузки напарника в бой...")
                            : ModLoc.T("Waiting for partner to load...", "Ожидание загрузки напарника...");
                    }
                }
                else
                {
                    _hostWaitingGuestLoadUntil = -1f;
                }
            }

            if (string.IsNullOrEmpty(localReason)
                && Net.IsHost
                && !IsAnyDevTransitionActive
                && !Checkpoints.IsHostTransferInProgress
                && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                if (_modeMismatchSince >= 0f && now - _modeMismatchSince >= 2.5f)
                {
                    localReason = ModLoc.T("Scene desync detected", "Обнаружен рассинхрон сцен");
                }
                else if (_guestInMenuSince >= 0f && now - _guestInMenuSince >= 4.0f)
                {
                    localReason = ModLoc.T("Partner is still in main menu", "Напарник ещё в главном меню");
                }
            }

            bool localActive = !string.IsNullOrEmpty(localReason);
            bool sendMirrorActive = localActive && mirrorToPartner;
            string sendMirrorReason = sendMirrorActive ? wireReason : string.Empty;
            if (sendMirrorActive != _lastSentDelayLockActive || !string.Equals(sendMirrorReason, _lastSentDelayLockReason, StringComparison.Ordinal))
            {
                _lastSentDelayLockActive = sendMirrorActive;
                _lastSentDelayLockReason = sendMirrorReason;
                var syncPkt = new SyncDelayLockPacket
                {
                    IsLocked = sendMirrorActive,
                    CancelledByPeer = false,
                    Reason = sendMirrorReason
                };
                Net.SendReliable(PacketType.SyncDelayLockState, syncPkt.Write);
            }

            bool shouldLock = localActive || _remoteDelayLockActive;
            string finalReason = localActive ? localReason : _remoteDelayLockReason;

            IsDelaySyncLockActive = shouldLock;
            DelaySyncLockReason = shouldLock ? finalReason : string.Empty;
            ApplyDelaySyncInputLock(shouldLock);
        }

        private void OnPartnerDisconnected(string reason)
        {
            ResetForNewSession($"partner-disconnected:{reason}");

            if (Net.IsHost)
            {
                if (!IsHostDevTransitionActive)
                {
                    Ui.PushToast(ModLoc.T(
                        $"Guest disconnected ({reason}). You temporarily control all 4 heroes until they return.",
                        $"Гость отключился ({reason}). Вы временно управляете всеми 4 героями до его возвращения."));
                }
            }
            else
            {
                if (CleanReload.IsGuestReloadInProgress)
                {
                    // Guest is intentionally disconnecting for Host's clean save reload — keep sandbox until MAIN_MENU!
                    return;
                }

                // In DeveloperMode, defer sandbox teardown & forced return to MAIN_MENU by 2.0s on RemoteConnectionClose
                // (longer than hotreload.stamp poll 0.50s + 0.18s debounce) so a simultaneous hot-reload on Host
                // doesn't kick Guest to MAIN_MENU right before Guest reloads its DLL!
                if (Settings.DeveloperMode.Value && string.Equals(reason, "RemoteConnectionClose", StringComparison.Ordinal))
                {
                    _pendingGuestDisconnectFinalizeAt = Time.unscaledTime + 2.0f;
                    _pendingGuestDisconnectReason = reason ?? string.Empty;
                    return;
                }

                FinalizeGuestDisconnect(reason);
            }
        }

        private void TickPendingGuestDisconnectFinalize()
        {
            if (_pendingGuestDisconnectFinalizeAt <= 0f) return;
            if (Net.IsPartnerConnected)
            {
                _pendingGuestDisconnectFinalizeAt = -1f;
                _pendingGuestDisconnectReason = string.Empty;
                return;
            }
            if (Time.unscaledTime < _pendingGuestDisconnectFinalizeAt) return;

            string reason = _pendingGuestDisconnectReason;
            _pendingGuestDisconnectFinalizeAt = -1f;
            _pendingGuestDisconnectReason = string.Empty;
            FinalizeGuestDisconnect(reason);
        }

        private void FinalizeGuestDisconnect(string reason)
        {
            DeterministicRngPatch.IsCoopDeterministicActive = false;
            Ui.PushToast(ModLoc.T(
                $"Connection to Host lost ({reason}). Returning to main menu...",
                $"Связь с Хостом потеряна ({reason}). Возвращаемся в меню..."));
            DeactivateGuestSandboxSafely(reason);
        }

        private void OnPacketReceived(PacketType type, NetDataReader reader)
        {
            switch (type)
            {
                case PacketType.SessionRulesSync:
                {
                    var incoming = SessionRules.Read(reader);
                    if (Net.IsHost)
                    {
                        Rules.GuestAfkDelegated = incoming.GuestAfkDelegated;
                        BroadcastSessionRules();
                        Ui.PushToast(Rules.GuestAfkDelegated
                            ? ModLoc.T(
                                $"{Net.PartnerName} enabled AFK and delegated their heroes to you",
                                $"{Net.PartnerName} включил AFK и доверил вам своих героев")
                            : ModLoc.T(
                                $"{Net.PartnerName} reclaimed control of their heroes",
                                $"{Net.PartnerName} вернул управление своими героями"));
                    }
                    else
                    {
                        byte prevDriver = Rules.DriverPeerId;
                        Rules = incoming;
                        Rules.Normalize();
                        if (prevDriver != Rules.DriverPeerId)
                        {
                            RoadSync.OnDriverChangedLocally();
                            string who = Rules.DriverPeerId == SessionRules.GuestPeerId
                                ? ModLoc.T("You are driving!", "Вы за рулём!")
                                : ModLoc.T($"{Net.PartnerName} is driving", $"Рулит {Net.PartnerName}");
                            Ui.PushToast(ModLoc.T(
                                $"Stagecoach driver changed: {who}",
                                $"Смена водителя дилижанса: {who}"));
                        }
                    }
                    break;
                }

                case PacketType.ModeAndSceneStatus:
                {
                    _partnerModeName = reader.GetString();
                    if (Net.IsHost && _hotReloadSkipCheckpointUntil > 0f && Time.unscaledTime < _hotReloadSkipCheckpointUntil)
                    {
                        _hotReloadSkipCheckpointUntil = -1f;
                        GameModeType cur = ProfileCheckpointCoordinator.GetCurrentGameMode();
                        string hostModeStr = cur != null ? cur.ToString() : string.Empty;
                        if (!string.IsNullOrEmpty(_partnerModeName) && _partnerModeName != hostModeStr
                            && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(cur) && !IsHostDevTransitionActive)
                        {
                            Logger.LogInfo(ModLoc.T(
                                $"[HotReload] After reconnect Guest mode '{_partnerModeName}' != '{hostModeStr}' -> sending checkpoint.",
                                $"[HotReload] После реконнекта режим Гостя '{_partnerModeName}' != '{hostModeStr}' -> отправляю чекпоинт."));
                            Checkpoints.RequestHostCheckpointTransfer("post-hot-reload-mismatch");
                        }
                    }
                    break;
                }

                case PacketType.HeroOwnershipSync:
                {
                    bool hadPrevious = Ownership.Map.Count > 0;
                    bool changed = Ownership.Read(reader);
                    CoopDiagLog.Write("OWNERSHIP_IN", $"changed={changed} map=[{Ownership.FormatCompact()}]");
                    if (changed && hadPrevious && Net.IsGuest)
                    {
                        string summary = FormatGuestHeroesSummary(ProfileCheckpointCoordinator.GetCurrentGameMode());
                        Ui.PushToast(string.IsNullOrEmpty(summary)
                            ? ModLoc.T("Host updated hero assignment", "Хост обновил распределение героев")
                            : ModLoc.T($"Host assigned your heroes: {summary}", $"Хост назначил ваших героев: {summary}"));
                    }
                    break;
                }

                case PacketType.ReadyBarrierUpdate:
                {
                    var stage = (BarrierStage)reader.GetByte();
                    byte peerId = reader.GetByte();
                    bool ready = reader.GetBool();
                    if (Barrier.CurrentStage == BarrierStage.None) Barrier.BeginStage(stage);
                    Barrier.SetReady(peerId, ready);
                    if (ready) Ui.PushToast(ModLoc.T($"{Net.PartnerName} is ready!", $"{Net.PartnerName} подтвердил готовность!"));
                    break;
                }

                case PacketType.ToastNotice:
                    Ui.PushToast(reader.GetString());
                    break;

                case PacketType.GracefulLeave:
                {
                    string why = reader.GetString();
                    Ui.PushToast(ModLoc.T(
                        $"{Net.PartnerName} left the session ({why})",
                        $"{Net.PartnerName} вышел из сессии ({why})"));
                    break;
                }

                case PacketType.SaveTransferLoadedAck:
                {
                    int cp = reader.GetInt();
                    _hostWaitingGuestLoadUntil = -1f;
                    Checkpoints.NotifyGuestCheckpointAck(cp);
                    Ui.PushToast(ModLoc.T(
                        $"{Net.PartnerName} loaded checkpoint #{cp} — running state catch-up!",
                        $"{Net.PartnerName} загрузил чекпоинт #{cp} — выполняю авто-догон состояния!"));
                    if (Net.IsHost)
                    {
                        BroadcastHostSceneCatchupToGuest($"post-cp-{cp}-rng");
                    }
                    break;
                }

                case PacketType.StateDigestReport:
                    SoftResync.OnDigestReceived(reader.GetString(), reader.GetString());
                    break;

                case PacketType.DomainDigestReport:
                    DomainSync.OnDomainDigestReceived(DomainDigestPacket.Read(reader));
                    break;

                case PacketType.DomainResyncRequest:
                    DomainSync.OnDomainResyncRequestReceived(DomainResyncRequestPacket.Read(reader));
                    break;

                case PacketType.SoftJsonStatePatch:
                {
                    var patchPkt = SoftJsonStatePatchPacket.Read(reader);
                    if (Net.IsGuest && patchPkt != null && string.Equals(patchPkt.ContextTag, "force-sync-hud", StringComparison.Ordinal))
                    {
                        CombatSync.ClearStuckWaitBarriers();
                        RoadSync.ForceCoachSyncAndSnap();
                    }
                    SoftResync.ApplyIncomingSoftPatch(patchPkt);
                    break;
                }

                case PacketType.ForceSyncRequest:
                {
                    bool fullCp = reader.GetBool();
                    if (Net.IsHost)
                    {
                        if (Time.unscaledTime - _lastHostForceSyncRequestAt < 5.0f)
                        {
                            Logger.LogInfo(ModLoc.T(
                                "[Net] Duplicate ForceSyncRequest from Guest ignored (5s rate-limit).",
                                "[Net] Повторный ForceSyncRequest от Гостя проигнорирован (rate-limit 5 с)."));
                            break;
                        }
                        _lastHostForceSyncRequestAt = Time.unscaledTime;
                        Ui.PushToast(ModLoc.T(
                            $"{Net.PartnerName} requested a force sync",
                            $"{Net.PartnerName} запросил принудительную синхронизацию"));
                        ExecuteForceSyncOnHost(fullCp);
                    }
                    break;
                }

                case PacketType.SyncDelayLockState:
                {
                    var lockPkt = SyncDelayLockPacket.Read(reader);
                    if (lockPkt.CancelledByPeer)
                    {
                        _delayLockSuppressedUntil = Time.unscaledTime + 12.0f;
                        ResetDelaySyncLock();
                        Ui.PushToast(ModLoc.T(
                            $"{Net.PartnerName} cancelled sync wait.",
                            $"{Net.PartnerName} отменил ожидание синхронизации."));
                    }
                    else
                    {
                        _remoteDelayLockActive = lockPkt.IsLocked;
                        _remoteDelayLockReason = lockPkt.Reason ?? string.Empty;
                        if (Settings.LockInputOnDelayOrDesync.Value && Time.unscaledTime >= _delayLockSuppressedUntil)
                        {
                            IsDelaySyncLockActive = _lastSentDelayLockActive || _remoteDelayLockActive;
                            DelaySyncLockReason = _lastSentDelayLockActive ? _lastSentDelayLockReason : _remoteDelayLockReason;
                            ApplyDelaySyncInputLock(IsDelaySyncLockActive);
                        }
                    }
                    break;
                }

                case PacketType.DevCleanReloadNotice:
                {
                    var notice = DevCleanReloadNoticePacket.Read(reader);
                    if (Net.IsGuest)
                    {
                        CleanReload.HandleGuestCleanReloadNotice(notice);
                    }
                    break;
                }

                case PacketType.DevTriggerEvent:
                {
                    var ev = DevTriggerEventPacket.Read(reader);
                    if (Net.IsGuest)
                    {
                        DevScenarios.HandleRemoteDevTriggerEvent(ev);
                    }
                    break;
                }

                case PacketType.CursorTelemetry:
                    CursorOverlay.OnTelemetryReceived(CursorTelemetryPacket.Read(reader));
                    break;

                case PacketType.VoteClickSubmitted:
                {
                    if (!Net.IsHost) break;
                    var cat = (VoteCategory)reader.GetByte();
                    int opt = reader.GetInt();
                    if (cat == VoteCategory.RoadFork)
                    {
                        RoadSync.OnGuestForkRequestReceived(opt);
                    }
                    break;
                }

                case PacketType.VoteResolved:
                {
                    if (Net.IsHost) break;
                    var res = VoteResolution.Read(reader);
                    if (res != null && res.Category == VoteCategory.RoadFork)
                    {
                        RoadSync.OnForkDecisionCommitted(res.WinningOption);
                    }
                    break;
                }

                case PacketType.CoachTransformStream:
                    RoadSync.OnCoachTransformReceived(CoachTransformPacket.Read(reader));
                    break;

                case PacketType.RoadEventTriggered:
                    RoadSync.OnRoadEventPacketReceived(reader.GetString(), reader.GetFloat(), reader.GetFloat());
                    break;

                case PacketType.DriverTransferRequest:
                    RoadSync.OnDriverTransferRequestedByGuest();
                    break;

                case PacketType.PartyOrderSync:
                    RoadSync.OnPartyOrderPacketReceived(PartyOrderPacket.Read(reader));
                    break;

                case PacketType.RoadBarkSync:
                    RoadSync.OnRoadBarkSyncReceived(RoadBarkSyncPacket.Read(reader));
                    break;

                case PacketType.AltarAndCrossroadsCommand:
                    CampaignSync.ApplyIncomingCommand(CampaignCommandPacket.Read(reader));
                    break;

                case PacketType.CombatCommand:
                    CombatSync.EnqueueRemoteCommand(CombatCommandPacket.Read(reader));
                    break;

                case PacketType.CombatScenarioSync:
                    CombatSync.OnCombatScenarioSyncReceived(reader.GetBytesWithLength());
                    break;

                case PacketType.CombatTurnOrderSync:
                {
                    int round = reader.GetInt();
                    byte[] payload = reader.GetBytesWithLength();
                    CombatSync.OnCombatTurnOrderSyncReceived(round, payload);
                    break;
                }

                case PacketType.CombatTurnRngSync:
                {
                    int round = reader.GetInt();
                    int turn = reader.GetInt();
                    uint actorGuid = reader.GetUInt();
                    byte[] payload = reader.GetBytesWithLength();
                    CombatSync.OnCombatTurnRngSyncReceived(round, turn, actorGuid, payload);
                    break;
                }

                case PacketType.CombatActionSync:
                    CombatSync.OnCombatActionSyncReceived(CombatActionSyncPacket.Read(reader));
                    break;

                case PacketType.CombatSkillPreview:
                    CombatSync.OnCombatSkillPreviewReceived(CombatSkillPreviewPacket.Read(reader));
                    break;

                case PacketType.InnAndEconomyCommand:
                    InnSync.ApplyIncomingCommand(InnEconomyCommandPacket.Read(reader));
                    break;

                case PacketType.HospitalServiceCommand:
                    InnSync.ApplyIncomingHospitalCommand(HospitalServicePacket.Read(reader));
                    break;

                case PacketType.StoryChoicesSync:
                    InnSync.OnStoryChoicesSyncReceived(StoryChoicesSyncPacket.Read(reader));
                    break;

                case PacketType.SceneTransitionIntent:
                    SceneTransitions.OnTransitionIntentReceived(SceneTransitionPacket.Read(reader));
                    break;

                case PacketType.SceneTransitionCommit:
                    SceneTransitions.OnTransitionCommitReceived(SceneTransitionPacket.Read(reader));
                    break;
            }
        }

        private static string FormatStageLabel(GameModeType mode)
        {
            if (mode == null) return ModLoc.T("Loading", "Загрузка");
            if (mode == GameModeType.MAIN_MENU) return ModLoc.T("Main Menu", "Главное меню");
            if (mode == GameModeType.ALTAR_OF_HOPE) return ModLoc.T("Altar of Hope", "Алтарь Надежды");
            if (mode == GameModeType.HERO_SELECT) return ModLoc.T("Crossroads", "Перекрёсток");
            if (mode == GameModeType.DRIVING) return ModLoc.T("On the Road (Stagecoach)", "В пути (дилижанс)");
            if (mode == GameModeType.COMBAT) return ModLoc.T("Combat", "Бой");
            if (mode == GameModeType.INN) return ModLoc.T("Inn", "Трактир");
            if (mode == GameModeType.EMBARK) return ModLoc.T("Embarking from Inn", "Выезд из Трактира");
            if (mode == GameModeType.HERO_STORY_INTRO) return ModLoc.T("Shrine of Reflection", "Святилище Размышлений");
            return mode.ToString();
        }
    }
}
