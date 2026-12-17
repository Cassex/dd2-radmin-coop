using System;
using Assets.Code.Game;
using BepInEx;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Config;
using Dd2RadminCoop.Plugin.Sync.Campaign;
using Dd2RadminCoop.Plugin.Sync.Combat;
using Dd2RadminCoop.Plugin.Sync.Core;
using Dd2RadminCoop.Plugin.Sync.Inn;
using Dd2RadminCoop.Plugin.Sync.Road;
using Dd2RadminCoop.Plugin.Sync.UI;
using Dd2RadminCoop.Plugin.UI;

namespace Dd2RadminCoop.Plugin
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Dd2RadminCoopPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.dd2radmincoop.mod";
        public const string PluginName = "DD2 Radmin Co-op";
        public const string PluginVersion = "1.2.1";

        public static Dd2RadminCoopPlugin Instance { get; private set; }

        public PluginSettings Settings { get; private set; }
        public Harmony HarmonyInstance { get; private set; }
        public SessionRules Rules { get; private set; }
        public HeroOwnershipRegistry Ownership { get; private set; }
        public FirstWinsArbiter Arbiter { get; private set; }
        public TabSyncCoordinator TabCoordinator { get; private set; }
        public VoteCoordinator Votes { get; private set; }
        public SpendApprovalQueue SpendQueue { get; private set; }
        public ReadyBarrier Barrier { get; private set; }
        public CoopNetworkTransport Net { get; private set; }
        public RadminLanDiscovery Discovery { get; private set; }

        public SoftJsonResyncService SoftResync { get; private set; }
        public ProfileCheckpointCoordinator Checkpoints { get; private set; }
        public AltarAndCrossroadsSyncController CampaignSync { get; private set; }
        public StagecoachAndRoadSyncController RoadSync { get; private set; }
        public CombatAndShrineSyncController CombatSync { get; private set; }
        public InnAndEconomySyncController InnSync { get; private set; }
        public WindowTabSyncController TabSync { get; private set; }
        public PartnerCursorOverlay CursorOverlay { get; private set; }
        public PingOverlayManager Pings { get; private set; }
        public CoopUiController Ui { get; private set; }

        private GameModeType _lastMode = GameModeType.UNDETERMINED;
        private string _partnerModeName = string.Empty;
        private float _modeMismatchSince = -1f;
        private float _lastAutoCatchupAt = -999f;
        private float _nextBeaconTime;

        private void Awake()
        {
            Instance = this;
            Application.runInBackground = true;

            Settings = new PluginSettings(Config);
            Rules = Settings.CreateInitialRules();
            Ownership = new HeroOwnershipRegistry();
            Arbiter = new FirstWinsArbiter();
            TabCoordinator = new TabSyncCoordinator();
            Votes = new VoteCoordinator();
            SpendQueue = new SpendApprovalQueue();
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

            SoftResync = new SoftJsonResyncService(Net, Logger);
            Checkpoints = new ProfileCheckpointCoordinator(Net, Ownership, Logger);

            EnsureUiDriver();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (_, __) => EnsureUiDriver();

            Pings = new PingOverlayManager(Net, Ui.PushToast);
            CursorOverlay = new PartnerCursorOverlay(Net, () => Settings.ShowPartnerCursor.Value, () => Ui != null && Ui.IsMenuOpen);

            TabSync = new WindowTabSyncController(
                HarmonyInstance, Net, TabCoordinator, () => Rules, Ui.PushToast, Logger);

            CampaignSync = new AltarAndCrossroadsSyncController(
                HarmonyInstance, Net, Ownership, Barrier, Arbiter, () => Rules, Ui.PushToast, Logger);

            RoadSync = new StagecoachAndRoadSyncController(
                HarmonyInstance, Net, Arbiter, SoftResync, () => Rules, BroadcastSessionRules, Ui.PushToast, Logger);

            CombatSync = new CombatAndShrineSyncController(
                HarmonyInstance, Net, Ownership, Arbiter, SoftResync, () => Rules, Ui.PushToast, Logger);

            InnSync = new InnAndEconomySyncController(
                HarmonyInstance, Net, Ownership, Arbiter, Barrier, SoftResync, CombatSync, () => Rules, Ui.PushToast, Logger);

            Logger.LogInfo($"[Dd2RadminCoop] Загружен {PluginName} v{PluginVersion}. Нажмите {Settings.MenuHotkey.Value} в игре для открытия меню Radmin Co-op.");
        }

        public void LogInfo(string msg) => Logger.LogInfo(msg);
        public void LogError(string msg) => Logger.LogError(msg);

        public void EnsureUiDriver()
        {
            if (Ui != null) return;
            var uiGo = new GameObject("Dd2RadminCoop_Driver");
            DontDestroyOnLoad(uiGo);
            uiGo.hideFlags = HideFlags.HideAndDontSave;
            Ui = uiGo.AddComponent<CoopUiController>();
            Ui.CorePlugin = this;
            Ui.InitializeFromSettings(Settings);
        }

        public void StartHostingSession(int port)
        {
            SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
            Settings.GamePort.Value = port;
            Net.LocalPlayerName = Settings.PlayerName.Value;

            if (Net.StartHost(port))
            {
                DeterministicRngPatch.IsCoopDeterministicActive = true;
                Ui.PushToast($"Комната Хоста открыта (порт {port}). Друг уже видит вас в Radmin VPN!");
            }
            else
            {
                Ui.PushToast($"Ошибка открытия порта {port} (проверьте, не запущена ли вторая копия Хоста)");
            }
        }

        public void JoinHostSession(string hostIp, int port)
        {
            if (string.IsNullOrWhiteSpace(hostIp)) return;
            Settings.LastHostAddress.Value = hostIp.Trim();
            Settings.GamePort.Value = port;
            Net.LocalPlayerName = Settings.PlayerName.Value;

            SaveSandboxPatch.ActivateGuestSandbox();
            if (Net.ConnectToHost(hostIp.Trim(), port))
            {
                DeterministicRngPatch.IsCoopDeterministicActive = true;
                Ui.PushToast($"Подключение к {hostIp}:{port} (песочница сохранений включена)...");
            }
        }

        public void LeaveSession()
        {
            bool wasGuest = Net.IsGuest || SaveSandboxPatch.IsSandboxActive;
            Net.Stop("Игрок покинул сессию");
            DeterministicRngPatch.IsCoopDeterministicActive = false;
            Checkpoints.Reset();
            SoftResync.Reset();
            Arbiter.Reset();
            TabSync.Reset();
            CursorOverlay.Reset();
            Votes.Cancel();
            SpendQueue.Clear();
            Barrier.Reset();
            Pings.ClearAll();

            if (wasGuest)
            {
                SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
            }
            Ui.PushToast("Вы отключились от кооперативной сессии");
        }

        public void ShutdownGracefully(string reason)
        {
            try
            {
                Net?.Stop(reason);
                Discovery?.Dispose();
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

        public void TriggerForceSync(bool fullCheckpoint)
        {
            if (!Net.IsPartnerConnected) return;

            if (Net.IsGuest)
            {
                Net.SendReliable(PacketType.ForceSyncRequest, w => w.Put(fullCheckpoint));
                Ui.PushToast(fullCheckpoint
                    ? "Запрос полной синхронизации сейва отправлен Хосту..."
                    : "Запрос принудительной синхронизации отправлен Хосту...");
                return;
            }

            ExecuteForceSyncOnHost(fullCheckpoint);
        }

        private void ExecuteForceSyncOnHost(bool fullCheckpoint)
        {
            if (!Net.IsHost || !Net.IsPartnerConnected) return;

            if (fullCheckpoint)
            {
                Checkpoints.RequestHostCheckpointTransfer("force-sync-hud");
                Ui.PushToast("Запущена принудительная синхронизация (полный сейв)...");
                return;
            }

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            BroadcastSessionRules();
            if (mode == GameModeType.HERO_SELECT)
            {
                CampaignSync.BroadcastCurrentCrossroadsRoster();
            }
            if (mode == GameModeType.COMBAT)
            {
                CombatSync.BroadcastCurrentCombatSnapshot();
            }
            SoftResync.BroadcastAuthoritativeSoftPatch("force-sync-hud");
            Ui.PushToast("Принудительная синхронизация отправлена напарнику!");
        }

        public void ToggleLocalAfkDelegation()
        {
            if (Net.IsHost || Net.Role == TransportRole.Offline)
            {
                Rules.HostAfkDelegated = !Rules.HostAfkDelegated;
                BroadcastSessionRules();
                Ui.PushToast(Rules.HostAfkDelegated
                    ? "AFK включён: Гость может временно ходить за ваших героев"
                    : "AFK выключен: вы сами управляете своими героями");
            }
            else if (Net.IsGuest)
            {
                Rules.GuestAfkDelegated = !Rules.GuestAfkDelegated;
                Net.SendReliable(PacketType.SessionRulesSync, Rules.Write);
                Ui.PushToast(Rules.GuestAfkDelegated
                    ? "AFK включён: Хост может временно ходить за ваших героев"
                    : "AFK выключен: вы сами управляете своими героями");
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

        public void TickFrame()
        {
            Net.Poll();

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != _lastMode)
            {
                GameModeType prev = _lastMode;
                _lastMode = mode;
                OnGameModeChanged(prev, mode);
            }

            string stageLabel = FormatRussianStage(mode);
            Discovery.Poll(Net.IsHost && !Net.IsPartnerConnected, Settings.PlayerName.Value, Settings.GamePort.Value, Application.version, stageLabel);

            if (Net.IsHost && !Net.IsPartnerConnected && Time.unscaledTime >= _nextBeaconTime)
            {
                _nextBeaconTime = Time.unscaledTime + 1.5f;
                Discovery.BroadcastHostBeacon(Settings.PlayerName.Value, Settings.GamePort.Value, Application.version, stageLabel);
            }

            if (Net.IsHost && Votes.ActiveVote != null)
            {
                var timeoutRes = Votes.TickHostTimeout(Time.unscaledDeltaTime);
                if (timeoutRes != null && Net.IsPartnerConnected)
                {
                    Net.SendReliable(PacketType.VoteResolved, timeoutRes.Write);
                }
            }

            if (Net.IsHost && SpendQueue.PendingRequests.Count > 0)
            {
                foreach (var exp in SpendQueue.ExpireOlderThan(TimeSpan.FromSeconds(45), DateTime.UtcNow))
                {
                    Net.SendReliable(PacketType.SpendApprovalResolved, exp.Write);
                }
            }

            if (Net.IsHost && Net.IsPartnerConnected && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                string hostModeStr = mode.ToString();
                bool partnerMismatched = !string.IsNullOrEmpty(_partnerModeName)
                    && _partnerModeName != hostModeStr
                    && _partnerModeName != "LOADING"
                    && _partnerModeName != "MAIN_MENU"
                    && mode != GameModeType.COMBAT;

                if (partnerMismatched)
                {
                    if (_modeMismatchSince < 0f)
                    {
                        _modeMismatchSince = Time.unscaledTime;
                    }
                    else if (Time.unscaledTime - _modeMismatchSince > 5.0f && Time.unscaledTime - _lastAutoCatchupAt > 12.0f)
                    {
                        _lastAutoCatchupAt = Time.unscaledTime;
                        _modeMismatchSince = -1f;
                        Logger.LogWarning($"[Watchdog] Гость застрял в режиме '{_partnerModeName}', а Хост уже в '{hostModeStr}' -> авто-пересылка чекпоинта.");
                        Checkpoints.RequestHostCheckpointTransfer($"catchup-{hostModeStr}");
                    }
                }
                else
                {
                    _modeMismatchSince = -1f;
                }
            }

            Checkpoints.Tick(Rules);
            RoadSync.Tick(mode);
            CombatSync.Tick(mode);
            InnSync.Tick();
            TabSync.Tick();
            CursorOverlay.Tick(mode);
            Pings.TickInput();
        }

        private void OnGameModeChanged(GameModeType prev, GameModeType next)
        {
            Logger.LogInfo($"[Mode] Переход режима: {prev} -> {next}");
            Arbiter.Reset();
            Votes.Cancel();
            Pings.ClearAll();

            if (next == GameModeType.MAIN_MENU)
            {
                CombatSync.ResetCombatSyncState();
            }

            TabSync.OnModeChanged(next);
            CampaignSync.OnModeChanged(next);
            InnSync.OnModeChanged(next);

            if (Net.IsPartnerConnected)
            {
                Net.SendReliable(PacketType.ModeAndSceneStatus, w => w.Put(next != null ? next.ToString() : string.Empty));
            }

            // If Host enters Altar of Hope / Crossroads / Continue from Main Menu while Guest is waiting, stream checkpoint!
            if (Net.IsHost && Net.IsPartnerConnected && prev == GameModeType.MAIN_MENU && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(next))
            {
                Checkpoints.RequestHostCheckpointTransfer($"enter-{next}");
            }
        }

        private void OnPartnerConnected()
        {
            _partnerModeName = string.Empty;
            _modeMismatchSince = -1f;
            Ui.PushToast($"Подключён игрок: {Net.PartnerName}!");

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            Net.SendReliable(PacketType.ModeAndSceneStatus, w => w.Put(mode != null ? mode.ToString() : string.Empty));

            if (Net.IsHost)
            {
                BroadcastSessionRules();
                if (Ownership.Map.Count > 0)
                {
                    Net.SendReliable(PacketType.HeroOwnershipSync, Ownership.Write);
                }

                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
                {
                    Checkpoints.RequestHostCheckpointTransfer("partner-joined");
                }
            }
        }

        private void OnPartnerDisconnected(string reason)
        {
            _partnerModeName = string.Empty;
            _modeMismatchSince = -1f;
            CombatSync.ResetCombatSyncState();
            Arbiter.Reset();
            TabSync.Reset();
            CursorOverlay.Reset();
            Votes.Cancel();
            SpendQueue.Clear();
            Barrier.Reset();
            Pings.ClearAll();

            if (Net.IsHost)
            {
                Ui.PushToast($"Гость отключился ({reason}). Вы временно управляете всеми 4 героями до его возвращения.");
            }
            else
            {
                DeterministicRngPatch.IsCoopDeterministicActive = false;
                SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
                Ui.PushToast($"Связь с Хостом потеряна ({reason}). Ваши личные сохранения восстановлены.");
            }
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
                        // Guest is only allowed to toggle their own GuestAfkDelegated flag
                        Rules.GuestAfkDelegated = incoming.GuestAfkDelegated;
                        BroadcastSessionRules();
                        Ui.PushToast(Rules.GuestAfkDelegated
                            ? $"{Net.PartnerName} включил AFK и доверил вам своих героев"
                            : $"{Net.PartnerName} вернул управление своими героями");
                    }
                    else
                    {
                        byte prevDriver = Rules.DriverPeerId;
                        bool prevFullSync = Rules.FullSyncMode;
                        Rules = incoming;
                        if (prevDriver != Rules.DriverPeerId)
                        {
                            RoadSync.OnDriverChangedLocally();
                            string who = Rules.DriverPeerId == SessionRules.GuestPeerId ? "Вы за рулём!" : $"Рулит {Net.PartnerName}";
                            Ui.PushToast($"Смена водителя дилижанса: {who}");
                        }
                        if (prevFullSync != Rules.FullSyncMode)
                        {
                            TabSync.Reset();
                            Ui.PushToast(Rules.FullSyncMode
                                ? "Хост включил режим полной синхронизации окон и действий"
                                : "Хост отключил полную синхронизацию (вкладки независимы, решения у Хоста)");
                        }
                    }
                    break;
                }

                case PacketType.ModeAndSceneStatus:
                    _partnerModeName = reader.GetString();
                    break;

                case PacketType.HeroOwnershipSync:
                    Ownership.Read(reader);
                    break;

                case PacketType.ReadyBarrierUpdate:
                {
                    var stage = (BarrierStage)reader.GetByte();
                    byte peerId = reader.GetByte();
                    bool ready = reader.GetBool();
                    if (Barrier.CurrentStage == BarrierStage.None) Barrier.BeginStage(stage);
                    Barrier.SetReady(peerId, ready);
                    if (ready) Ui.PushToast($"{Net.PartnerName} подтвердил готовность!");
                    break;
                }

                case PacketType.ToastNotice:
                    Ui.PushToast(reader.GetString());
                    break;

                case PacketType.GracefulLeave:
                {
                    string why = reader.GetString();
                    Ui.PushToast($"{Net.PartnerName} вышел из сессии ({why})");
                    break;
                }

                case PacketType.SaveTransferLoadedAck:
                {
                    int cp = reader.GetInt();
                    Ui.PushToast($"{Net.PartnerName} загрузил чекпоинт #{cp} — синхронизирую RNG и состояние!");
                    if (Net.IsHost)
                    {
                        SoftResync.BroadcastAuthoritativeSoftPatch($"post-cp-{cp}-rng");
                    }
                    break;
                }

                case PacketType.StateDigestReport:
                    SoftResync.OnDigestReceived(reader.GetString(), reader.GetString());
                    break;

                case PacketType.SoftJsonStatePatch:
                    SoftResync.ApplyIncomingSoftPatch(SoftJsonStatePatchPacket.Read(reader));
                    break;

                case PacketType.ForceSyncRequest:
                {
                    bool fullCp = reader.GetBool();
                    if (Net.IsHost)
                    {
                        Ui.PushToast($"{Net.PartnerName} запросил принудительную синхронизацию");
                        ExecuteForceSyncOnHost(fullCp);
                    }
                    break;
                }

                case PacketType.PingMarker:
                    Pings.OnRemotePingReceived(PingMarkerPacket.Read(reader));
                    break;

                case PacketType.CursorTelemetry:
                    CursorOverlay.OnTelemetryReceived(CursorTelemetryPacket.Read(reader));
                    break;

                case PacketType.VoteOpened:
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

                case PacketType.VoteStateUpdated:
                    break;

                case PacketType.VoteResolved:
                {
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

                case PacketType.InnAndEconomyCommand:
                    InnSync.ApplyIncomingCommand(InnEconomyCommandPacket.Read(reader));
                    break;

                case PacketType.HospitalServiceCommand:
                    InnSync.ApplyIncomingHospitalCommand(HospitalServicePacket.Read(reader));
                    break;

                case PacketType.StoryChoicesSync:
                    InnSync.OnStoryChoicesSyncReceived(StoryChoicesSyncPacket.Read(reader));
                    break;

                case PacketType.TabSwitchRequest:
                    TabSync.OnTabSwitchRequestReceived(TabSwitchPacket.Read(reader));
                    break;

                case PacketType.TabSwitchCommit:
                    TabSync.OnTabSwitchCommitReceived(TabSwitchPacket.Read(reader));
                    break;

                case PacketType.TabSwitchAck:
                    TabSync.OnTabSwitchAckReceived(reader.GetUInt());
                    break;

                case PacketType.TabSwitchRelease:
                    TabSync.OnTabSwitchReleaseReceived(reader.GetUInt());
                    break;

                case PacketType.SpendApprovalRequested:
                {
                    if (!Net.IsHost) break;
                    var req = SpendRequest.Read(reader);
                    SpendQueue.RegisterRemoteRequest(req);
                    Ui.PushToast($"Запрос на трату от {Net.PartnerName}: {req.DisplayText}");
                    break;
                }

                case PacketType.SpendApprovalResolved:
                {
                    var dec = SpendDecision.Read(reader);
                    Ui.PushToast(dec.Approved
                        ? $"Хост одобрил: {dec.Request?.DisplayText}"
                        : $"Хост отклонил трату ({dec.Reason})");
                    break;
                }
            }
        }

        private static string FormatRussianStage(GameModeType mode)
        {
            if (mode == null) return "Загрузка";
            if (mode == GameModeType.MAIN_MENU) return "Главное меню";
            if (mode == GameModeType.ALTAR_OF_HOPE) return "Алтарь Надежды";
            if (mode == GameModeType.HERO_SELECT) return "Перекрёсток";
            if (mode == GameModeType.DRIVING) return "В пути (дилижанс)";
            if (mode == GameModeType.COMBAT) return "Бой";
            if (mode == GameModeType.INN) return "Трактир";
            if (mode == GameModeType.EMBARK) return "Выезд из Трактира";
            if (mode == GameModeType.HERO_STORY_INTRO) return "Святилище Размышлений";
            return mode.ToString();
        }
    }
}
