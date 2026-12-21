using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.UI;
using Assets.Code.UI.Events;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.Sync.UI
{
    /// <summary>
    /// Synchronizes tabs/subscreens (Altar of Hope, Inn, Store, Trainer, Hospital, Hospital sub-tabs,
    /// and Trainer/Hospital hero browsing) in FullSyncMode using a Host-arbitrated loading barrier (tabSeq + ACK).
    /// Explicitly NEVER mirrors local DRIVING tabs (Map, Character Sheet, Inventory, Stagecoach).
    /// </summary>
    public sealed class WindowTabSyncController
    {
        public static WindowTabSyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<SubScreenCollectionBhv, Coroutine> ToggleCoroutineRef =
            AccessTools.FieldRefAccess<SubScreenCollectionBhv, Coroutine>("m_ToggleCoroutine");

        private static readonly AccessTools.FieldRef<SubScreenCollectionBhv, List<ISubscreenContent>> SpawnedElementsRef =
            AccessTools.FieldRefAccess<SubScreenCollectionBhv, List<ISubscreenContent>>("m_SpawnedElements");

        private static readonly AccessTools.FieldRef<SubScreenCollectionBhv, List<ISubscreenContent>> DynamicContentRef =
            AccessTools.FieldRefAccess<SubScreenCollectionBhv, List<ISubscreenContent>>("m_DynamicContent");

        private static readonly AccessTools.FieldRef<SubScreenCollectionBhv, bool> SubScreenIsInitedRef =
            AccessTools.FieldRefAccess<SubScreenCollectionBhv, bool>("m_IsInited");

        private static readonly AccessTools.FieldRef<HospitalScreenBhv, int> HospitalCurrentTabRef =
            AccessTools.FieldRefAccess<HospitalScreenBhv, int>("m_currentTab");

        private static readonly AccessTools.FieldRef<HospitalScreenBhv, ActorInstance> HospitalSelectedActorRef =
            AccessTools.FieldRefAccess<HospitalScreenBhv, ActorInstance>("m_selectedActor");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, uint> TrainerActiveActorRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, uint>("m_activeActorGuid");

        private static readonly MethodInfo TrainerIsPathPanelOpenMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "IsPathPanelOpen");

        private static readonly AccessTools.FieldRef<CharacterSheetTabBhv, CharacterSheetUiBhv> CharSheetTabOwnerRef =
            AccessTools.FieldRefAccess<CharacterSheetTabBhv, CharacterSheetUiBhv>("m_charSheetBhv");

        private static readonly AccessTools.FieldRef<CharacterSheetUiBhv, CharacterSheetTopBarUiBhv> CharSheetTopBarRef =
            AccessTools.FieldRefAccess<CharacterSheetUiBhv, CharacterSheetTopBarUiBhv>("m_characterSheetTopBarBhv");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, bool> HeroSelectPathPanelOpenRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, bool>("m_pathPanelOpen");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, bool> HeroSelectLoadoutPanelOpenRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, bool>("m_partyLoadoutOpen");

        private static readonly MethodInfo CharSheetGetTabPanelMethod =
            AccessTools.Method(typeof(CharacterSheetUiBhv), "GetTabPanel", new[] { typeof(CharacterSheetUiBhv.Tab) });

        private static readonly MethodInfo CharSheetSetPanelActiveMethod =
            AccessTools.Method(typeof(CharacterSheetUiBhv), "SetPanelActive", new[] { typeof(GameObject) });

        private static readonly MethodInfo CharSheetSelectTabMethod =
            AccessTools.Method(typeof(CharacterSheetUiBhv), "SelectTab", new[] { typeof(CharacterSheetUiBhv.Tab) });

        private readonly CoopNetworkTransport _net;
        private readonly TabSyncCoordinator _coordinator;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;
        private int _suppressNestedHooks;
        private bool _pendingCloseCharacterSheet;
        private bool _pendingCloseInventory;
        private bool _pendingCloseSkillLoadout;
        private TabSwitchPacket _pendingExecution;
        private bool _pendingSendAckAfterExec;
        private float _pendingExecQueuedAt;

        // Staged async screen catch-up on Guest after checkpoint load / ForceSync / reconnect
        private HostScreenStatePacket _pendingHostScreen;
        private float _pendingHostScreenStartedAt = -1f;
        private float _nextHostScreenStepAt = -1f;
        private bool _hostScreenRetriggerTried;
        private bool _hostScreenBossOpenTried;
        private bool _hostScreenLootFallbackTried;
        private bool _hostScreenSubScreenToggled;
        private bool _hostScreenCharSheetOpened;

        private Texture2D _dimTex;
        private Texture2D _boxTex;
        private GUIStyle _overlayBoxStyle;

        public bool IsBarrierActive => _coordinator.IsBarrierActive;
        public bool IsApplyingRemote => _applyingRemote;

        public WindowTabSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            TabSyncCoordinator coordinator,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _coordinator = coordinator;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            PatchIfFound(harmony, typeof(SubScreenCollectionBhv), "ToggleSubScreenElement",
                prefix: nameof(ToggleSubScreenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(SubScreenCollectionBhv), "CloseSubScreenElement",
                prefix: nameof(CloseSubScreenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(StoreUiBhv), "HandleDoneButton",
                prefix: nameof(StoreClosePrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleCloseButton",
                prefix: nameof(HospitalClosePrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "InitUI",
                prefix: nameof(SuppressNestedHookPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "OnClosePressed",
                prefix: nameof(TrainerClosePrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "ActivateTabAtIndex",
                prefix: nameof(HospitalSubTabPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "OnHealingOpen",
                prefix: nameof(HospitalHealingOpenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "OnQuirksOpen",
                prefix: nameof(HospitalQuirksOpenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "OnStoreOpen",
                prefix: nameof(HospitalStoreOpenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(PartyBrowserBhv), "OnBrowse",
                prefix: nameof(PartyBrowsePrefix), finalizer: nameof(NestedHookFinalizer));

            // Inn-only CommonUiBhv overlays (Character Sheet, Stagecoach Sheet, Inventory) — NEVER mirrored during DRIVING!
            PatchIfFound(harmony, typeof(CommonUiBhv), "ShowCharacterSheet",
                prefix: nameof(ShowCharacterSheetPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "HideCharacterSheet",
                prefix: nameof(HideCharacterSheetPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "SetActiveCharacterSheetActor",
                prefix: nameof(SetActiveCharacterSheetActorPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CharacterSheetUiBhv), "TrySwitchToNewActor",
                prefix: nameof(CharacterSheetSwitchActorPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "ToggleStageCoachSheet",
                prefix: nameof(ToggleStageCoachSheetPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "HideStageCoachSheet",
                prefix: nameof(HideStageCoachSheetPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "TogglePlayerInventory",
                prefix: nameof(TogglePlayerInventoryPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "HidePlayerInventory",
                prefix: nameof(HidePlayerInventoryPrefix), finalizer: nameof(NestedHookFinalizer));

            // Catch ALL close paths (X button, C/I hotkey, Esc, outside click, ScreenStack pop)
            PatchIfFound(harmony, typeof(CharacterSheetUiBhv), "OnScreenCloseStart",
                postfix: nameof(CharacterSheetCloseStartPostfix));
            PatchIfFound(harmony, typeof(InventoryUiBhv), "OnScreenCloseStart",
                postfix: nameof(InventoryCloseStartPostfix));

            // Skill Loadout screen (inside Character Sheet, Inn & Crossroads) — mirrored when FullSyncMode is ON
            PatchIfFound(harmony, typeof(CommonUiBhv), "ToggleSkillLoadoutScreen",
                prefix: nameof(ToggleSkillLoadoutScreenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CommonUiBhv), "CloseSkillLoadoutScreen",
                prefix: nameof(CloseSkillLoadoutScreenPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(SkillLoadoutWidgetBhv), "OnScreenCloseStart",
                postfix: nameof(SkillLoadoutCloseStartPostfix));

            // Character Sheet 5 sub-tabs (Skills, Relationships, Conditions, HeroStory, Cosmetic) — Inn & Crossroads only!
            PatchIfFound(harmony, typeof(CharacterSheetTabBhv), "HandleButtonClick",
                prefix: nameof(CharacterSheetTabClickPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(CharacterSheetUiBhv), "MoveToTab",
                prefix: nameof(CharacterSheetMoveToTabPrefix), finalizer: nameof(NestedHookFinalizer));

            // Crossroads sub-panels (Path selection & Party Loadouts) — synced when Inn/Crossroads tab sync is ON
            PatchIfFound(harmony, typeof(HeroSelectBhv), "TogglePathSelectionPanel",
                prefix: nameof(CrossroadsTogglePathPanelPrefix), finalizer: nameof(NestedHookFinalizer));
            PatchIfFound(harmony, typeof(HeroSelectBhv), "TogglePartyLoadoutPanel",
                prefix: nameof(CrossroadsToggleLoadoutPanelPrefix), finalizer: nameof(NestedHookFinalizer));
            // Allow DD2's automatic path-panel close when Character Sheet opens to run locally without being dropped by the TabSync barrier
            PatchIfFound(harmony, typeof(HeroSelectBhv), "HandleUiWidgetToggled",
                prefix: nameof(SuppressNestedHookPrefix), finalizer: nameof(NestedHookFinalizer));
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null, string finalizer = null)
        {
            try
            {
                MethodInfo mi = AccessTools.Method(t, method);
                if (mi == null)
                {
                    _log.LogWarning($"[TabSync] Метод {t.Name}.{method} не найден.");
                    return;
                }
                harmony.Patch(
                    mi,
                    prefix: prefix != null ? new HarmonyMethod(typeof(WindowTabSyncController), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(WindowTabSyncController), postfix) : null,
                    finalizer: finalizer != null ? new HarmonyMethod(typeof(WindowTabSyncController), finalizer) : null);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[TabSync] Ошибка патча {t?.Name}.{method}: {ex.Message}");
            }
        }

        public void OnModeChanged(GameModeType newMode)
        {
            _coordinator.ResetForNewScene();
            _pendingExecution = null;
            _pendingSendAckAfterExec = false;
            _pendingCloseCharacterSheet = false;
            _pendingCloseInventory = false;
            _pendingCloseSkillLoadout = false;
            if (newMode == GameModeType.MAIN_MENU)
            {
                ClearPendingHostScreenCatchup();
            }
        }

        public void Reset()
        {
            _coordinator.ResetForNewScene();
            _pendingExecution = null;
            _pendingSendAckAfterExec = false;
            _pendingCloseCharacterSheet = false;
            _pendingCloseInventory = false;
            _pendingCloseSkillLoadout = false;
            ClearPendingHostScreenCatchup();
        }

        private void ClearPendingHostScreenCatchup()
        {
            _pendingHostScreen = null;
            _pendingHostScreenStartedAt = -1f;
            _nextHostScreenStepAt = -1f;
            _hostScreenRetriggerTried = false;
            _hostScreenBossOpenTried = false;
            _hostScreenLootFallbackTried = false;
            _hostScreenSubScreenToggled = false;
            _hostScreenCharSheetOpened = false;
        }

        public void ForceUnstickAndReleaseBarrier()
        {
            uint seqToRelease = _coordinator.LastCommittedSeq;
            bool wasActive = _coordinator.IsBarrierActive || _pendingExecution != null;

            _coordinator.Reset();
            _pendingExecution = null;
            _pendingSendAckAfterExec = false;
            _pendingCloseCharacterSheet = false;
            _pendingCloseInventory = false;
            _pendingCloseSkillLoadout = false;

            if (_net.IsHost && _net.IsPartnerConnected)
            {
                _net.SendReliable(PacketType.TabSwitchRelease, w => w.Put(seqToRelease));
            }

            if (wasActive)
            {
                _log.LogInfo($"[TabSync] Барьер вкладок принудительно сброшен (seq={seqToRelease}).");
            }
        }

        public void DisposeResources()
        {
            if (_dimTex != null) { UnityEngine.Object.Destroy(_dimTex); _dimTex = null; }
            if (_boxTex != null) { UnityEngine.Object.Destroy(_boxTex); _boxTex = null; }
        }

        public void Tick()
        {
            if (!_net.IsPartnerConnected)
            {
                if (_coordinator.IsBarrierActive) Reset();
                return;
            }

            // Execute deferred tab switch once SubScreenCollectionBhv finishes any active transition coroutine
            if (_pendingExecution != null)
            {
                bool busy = IsAnySubScreenAnimating();
                if (!busy || Time.unscaledTime - _pendingExecQueuedAt > 1.2f)
                {
                    var toExec = _pendingExecution;
                    bool sendAck = _pendingSendAckAfterExec;
                    _pendingExecution = null;
                    _pendingSendAckAfterExec = false;

                    ExecuteTabSwitchLocally(toExec);

                    if (sendAck && _net.IsGuest)
                    {
                        uint seq = toExec.TabSeq;
                        _net.SendReliable(PacketType.TabSwitchAck, w => w.Put(seq));
                    }
                }
            }

            if (_coordinator.TickTimeout(Time.unscaledTime, out uint timedOutSeq))
            {
                _log.LogWarning($"[TabSync] Таймаут барьера вкладки #{timedOutSeq} (3.0 с) — снимаю блокировку.");
                CoopDiagLog.Write("TAB_TIMEOUT", $"seq={timedOutSeq}");
                _pushToast("Таймаут синхронизации вкладки — проверяю состояние...");

                if (_net.IsHost)
                {
                    _net.SendReliable(PacketType.TabSwitchRelease, w => w.Put(timedOutSeq));
                }
            }

            FlushDeferredCloseIfReady();
            TickHostScreenCatchup();
        }

        // =========================================================================
        // FULL HOST SCREEN SNAPSHOT & STAGED ASYNC GUEST CATCH-UP (Protocol v10)
        // =========================================================================

        public HostScreenStatePacket CaptureHostScreenState()
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            var pkt = new HostScreenStatePacket
            {
                GameModeName = mode != null ? mode.ToString() : string.Empty,
                ActiveSubScreenKey = string.Empty,
                ActiveSubScreenIndex = -1,
                RoadNodeScreen = HostRoadNodeScreenKind.None,
                HospitalTabIndex = -1,
                CharacterSheetTab = -1,
                SelectedBossId = string.Empty
            };

            try
            {
                // 1) Active SubScreenCollectionBhv element (Altar of Hope / Inn / Embark)
                if (mode == GameModeType.ALTAR_OF_HOPE || mode == GameModeType.INN || mode == GameModeType.EMBARK)
                {
                    foreach (var col in UnityEngine.Object.FindObjectsOfType<SubScreenCollectionBhv>())
                    {
                        if (col == null || !col.isActiveAndEnabled) continue;
                        ISubscreenContent openElem = FindCurrentlyOpenSubScreen(col);
                        if (openElem != null)
                        {
                            pkt.ActiveSubScreenKey = BuildElementKey(openElem);
                            pkt.ActiveSubScreenIndex = openElem.ChildIndex;
                            break;
                        }
                    }
                }

                // 2) Road Node / Modal screens (Hospital, Driving Store, Story, Loot, BossSelect)
                var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
                if (hosp != null && hosp.isActiveAndEnabled && hosp.gameObject.activeInHierarchy)
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.Hospital;
                    try { pkt.HospitalTabIndex = HospitalCurrentTabRef(hosp); } catch { pkt.HospitalTabIndex = 0; }
                    try
                    {
                        var selActor = HospitalSelectedActorRef(hosp);
                        if (selActor != null) pkt.HospitalOrTrainerActorGuid = selActor.ActorGuid;
                    }
                    catch { }
                }
                else if (IsBossSelectOpen())
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.BossSelect;
                    if (Dd2RadminCoopRuntime.Instance != null)
                    {
                        pkt.SelectedBossId = Dd2RadminCoopRuntime.Instance.CampaignSync.GetActiveBossSelectId();
                    }
                }
                else if (mode == GameModeType.DRIVING && IsActiveComponent<StoreUiBhv>())
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.DrivingStore;
                }
                else if (mode == GameModeType.DRIVING
                    && Dd2RadminCoopRuntime.Instance != null
                    && Dd2RadminCoopRuntime.Instance.InnSync.IsStoryCurrentlyRunning())
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.Story;
                }
                else if (IsLootScreenOpen())
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.Loot;
                }
                else if (mode == GameModeType.DRIVING && IsActiveComponent<EnterNodeScreenWidgetBhv>())
                {
                    pkt.RoadNodeScreen = HostRoadNodeScreenKind.EnterNodePrompt;
                }

                // 3) Mastery Trainer selected hero & Path panel (Inn)
                var trainer = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
                if (trainer != null && trainer.isActiveAndEnabled && trainer.gameObject.activeInHierarchy)
                {
                    try { pkt.HospitalOrTrainerActorGuid = TrainerActiveActorRef(trainer); } catch { }
                    try { pkt.TrainerPathPanelOpen = TrainerIsPathPanelOpenMethod != null && (bool)TrainerIsPathPanelOpenMethod.Invoke(trainer, null); } catch { }
                }

                // 4) Crossroads preview hero & side panels
                if (mode == GameModeType.HERO_SELECT)
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs != null && hs.isActiveAndEnabled && hs.gameObject.activeInHierarchy)
                    {
                        try { pkt.CrossroadsPreviewActorGuid = hs.GetSpawnedActorGuid(); } catch { }
                        try { pkt.CrossroadsPathPanelOpen = HeroSelectPathPanelOpenRef(hs); } catch { }
                        try { pkt.CrossroadsLoadoutPanelOpen = HeroSelectLoadoutPanelOpenRef(hs); } catch { }
                    }
                }

                // 5) CommonUiBhv overlays (NEVER mirrored during DRIVING or COMBAT!)
                if (mode == GameModeType.INN || mode == GameModeType.EMBARK || mode == GameModeType.HERO_SELECT || mode == GameModeType.RESULTS)
                {
                    if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null)
                    {
                        var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
                        pkt.CommonCharacterSheetOpen = cui.IsCharacterSheetActiveAndNotClosing;
                        if (pkt.CommonCharacterSheetOpen)
                        {
                            var sheet = UnityEngine.Object.FindObjectOfType<CharacterSheetUiBhv>();
                            if (sheet != null && sheet.isActiveAndEnabled)
                            {
                                pkt.CharacterSheetActorGuid = sheet.ActorGuid;
                                pkt.CharacterSheetTab = (int)sheet.ActiveTab;
                            }
                            pkt.SkillLoadoutOpen = IsSkillLoadoutScreenOpen();
                        }

                        if (mode == GameModeType.INN || mode == GameModeType.EMBARK)
                        {
                            pkt.CommonInventoryOpen = cui.IsInventoryActive;
                            pkt.CommonStagecoachOpen = cui.IsStageCoachSheetActive;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[TabSync] Ошибка захвата состояния экрана Хоста: {ex.Message}");
            }

            return pkt;
        }

        public void BroadcastHostScreenStateSnapshot()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            HostScreenStatePacket pkt = CaptureHostScreenState();
            _net.SendReliable(PacketType.HostScreenStateSync, pkt.Write);
            CoopDiagLog.Write("HOST_SCREEN_OUT",
                $"mode={pkt.GameModeName} sub='{pkt.ActiveSubScreenKey}'({pkt.ActiveSubScreenIndex}) road={pkt.RoadNodeScreen} hospTab={pkt.HospitalTabIndex} actor={pkt.HospitalOrTrainerActorGuid} sheet={pkt.CommonCharacterSheetOpen}(tab={pkt.CharacterSheetTab},a={pkt.CharacterSheetActorGuid},lo={pkt.SkillLoadoutOpen}) inv={pkt.CommonInventoryOpen} sc={pkt.CommonStagecoachOpen} crPrev={pkt.CrossroadsPreviewActorGuid} crPath={pkt.CrossroadsPathPanelOpen} crLo={pkt.CrossroadsLoadoutPanelOpen} boss='{pkt.SelectedBossId}'");
        }

        public void OnHostScreenStateReceived(HostScreenStatePacket pkt)
        {
            if (!_net.IsGuest || pkt == null) return;
            _pendingHostScreen = pkt;
            _pendingHostScreenStartedAt = Time.unscaledTime;
            _nextHostScreenStepAt = Time.unscaledTime + 0.15f;
            _hostScreenRetriggerTried = false;
            _hostScreenBossOpenTried = false;
            _hostScreenLootFallbackTried = false;
            _hostScreenSubScreenToggled = false;
            _hostScreenCharSheetOpened = false;
            CoopDiagLog.Write("HOST_SCREEN_IN",
                $"mode={pkt.GameModeName} sub='{pkt.ActiveSubScreenKey}'({pkt.ActiveSubScreenIndex}) road={pkt.RoadNodeScreen} hospTab={pkt.HospitalTabIndex} actor={pkt.HospitalOrTrainerActorGuid} boss='{pkt.SelectedBossId}'");
        }

        private void TickHostScreenCatchup()
        {
            if (!_net.IsGuest || _pendingHostScreen == null) return;

            float now = Time.unscaledTime;
            float elapsed = now - _pendingHostScreenStartedAt;
            if (elapsed > 12.0f)
            {
                CoopDiagLog.Write("HOST_SCREEN_TIMEOUT", $"mode={_pendingHostScreen.GameModeName} road={_pendingHostScreen.RoadNodeScreen} sub='{_pendingHostScreen.ActiveSubScreenKey}'");
                ClearPendingHostScreenCatchup();
                return;
            }

            if (now < _nextHostScreenStepAt) return;
            _nextHostScreenStepAt = now + 0.12f;

            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (IsAnySubScreenAnimating()) return;

            GameModeType curMode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            string curModeName = curMode != null ? curMode.ToString() : string.Empty;
            if (!string.Equals(curModeName, _pendingHostScreen.GameModeName, StringComparison.OrdinalIgnoreCase))
            {
                // Still transitioning into target GameModeType; keep waiting
                return;
            }

            var target = _pendingHostScreen;
            bool prevApplying = _applyingRemote;
            _applyingRemote = true;
            _suppressNestedHooks++;
            try
            {
                bool allDone = true;

                // --- STAGE 1: DRIVING / MODAL ROAD NODE SCREENS ---
                if (target.RoadNodeScreen != HostRoadNodeScreenKind.None && target.RoadNodeScreen != HostRoadNodeScreenKind.EnterNodePrompt)
                {
                    if (!StepRoadNodeCatchup(target, elapsed))
                    {
                        allDone = false;
                    }
                }

                // --- STAGE 2: ALTAR / INN / EMBARK SUBSCREENS ---
                if (allDone && (curMode == GameModeType.ALTAR_OF_HOPE || curMode == GameModeType.INN || curMode == GameModeType.EMBARK))
                {
                    if (!StepSubScreenCollectionCatchup(target))
                    {
                        allDone = false;
                    }
                }

                // --- STAGE 3: CROSSROADS PREVIEW HERO & PANELS ---
                if (allDone && curMode == GameModeType.HERO_SELECT)
                {
                    if (!StepCrossroadsCatchup(target))
                    {
                        allDone = false;
                    }
                }

                // --- STAGE 4: COMMON UI OVERLAYS (NON-DRIVING/COMBAT ONLY) ---
                if (allDone && (curMode == GameModeType.INN || curMode == GameModeType.EMBARK || curMode == GameModeType.HERO_SELECT || curMode == GameModeType.RESULTS))
                {
                    if (!StepCommonOverlaysCatchup(target, curMode))
                    {
                        allDone = false;
                    }
                }

                if (allDone)
                {
                    CoopDiagLog.Write("HOST_SCREEN_DONE", $"mode={target.GameModeName} road={target.RoadNodeScreen} sub='{target.ActiveSubScreenKey}' elapsed={elapsed:F2}s");
                    ClearPendingHostScreenCatchup();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[TabSync] Ошибка авто-догона экрана Хоста: {ex.Message}");
            }
            finally
            {
                _suppressNestedHooks = Math.Max(0, _suppressNestedHooks - 1);
                _applyingRemote = prevApplying;
            }
        }

        private bool StepRoadNodeCatchup(HostScreenStatePacket target, float elapsed)
        {
            var rt = Dd2RadminCoopRuntime.Instance;
            if (rt == null) return true;

            switch (target.RoadNodeScreen)
            {
                case HostRoadNodeScreenKind.Hospital:
                {
                    var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
                    if (hosp == null || !hosp.isActiveAndEnabled || !hosp.gameObject.activeInHierarchy)
                    {
                        if (rt.InnSync.TryTriggerEnterNodeInteractNow())
                        {
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            return false;
                        }
                        if (!_hostScreenRetriggerTried && elapsed >= 1.6f)
                        {
                            _hostScreenRetriggerTried = true;
                            rt.InnSync.TryRetriggerStuckNearbyRoadNode();
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                        }
                        return false;
                    }

                    // Wait for HospitalScreenBhv.InitUI() to populate m_selectedActor
                    ActorInstance curActor = null;
                    try { curActor = HospitalSelectedActorRef(hosp); } catch { }
                    if (curActor == null && elapsed < 6.0f) return false;

                    if (target.HospitalOrTrainerActorGuid != 0 && (curActor == null || curActor.ActorGuid != target.HospitalOrTrainerActorGuid))
                    {
                        InvokePartyBrowseLocally(target.HospitalOrTrainerActorGuid);
                        _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                        return false;
                    }

                    int curTab = -1;
                    try { curTab = HospitalCurrentTabRef(hosp); } catch { }
                    if (target.HospitalTabIndex >= 0 && curTab != target.HospitalTabIndex)
                    {
                        AccessTools.Method(typeof(HospitalScreenBhv), "ActivateTabAtIndex")?.Invoke(hosp, new object[] { target.HospitalTabIndex });
                        _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                        return false;
                    }

                    return true;
                }

                case HostRoadNodeScreenKind.DrivingStore:
                {
                    if (!IsActiveComponent<StoreUiBhv>())
                    {
                        if (rt.InnSync.TryTriggerEnterNodeInteractNow())
                        {
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            return false;
                        }
                        if (!_hostScreenRetriggerTried && elapsed >= 1.6f)
                        {
                            _hostScreenRetriggerTried = true;
                            rt.InnSync.TryRetriggerStuckNearbyRoadNode();
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                        }
                        return false;
                    }
                    return true;
                }

                case HostRoadNodeScreenKind.Story:
                {
                    if (!rt.InnSync.IsStoryCurrentlyRunning())
                    {
                        if (rt.InnSync.TryTriggerEnterNodeInteractNow())
                        {
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            return false;
                        }
                        if (!_hostScreenRetriggerTried && elapsed >= 1.6f)
                        {
                            _hostScreenRetriggerTried = true;
                            rt.InnSync.TryRetriggerStuckNearbyRoadNode();
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                        }
                        return false;
                    }
                    return true;
                }

                case HostRoadNodeScreenKind.Loot:
                {
                    if (!IsLootScreenOpen())
                    {
                        if (rt.InnSync.TryTriggerEnterNodeInteractNow())
                        {
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            return false;
                        }
                        if (!_hostScreenLootFallbackTried && elapsed >= 1.5f)
                        {
                            _hostScreenLootFallbackTried = true;
                            if (rt.InnSync.TryOpenPendingLootWindowFallback())
                            {
                                _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            }
                        }
                        return false;
                    }
                    return true;
                }

                case HostRoadNodeScreenKind.BossSelect:
                {
                    if (!IsBossSelectOpen())
                    {
                        if (rt.InnSync.TryTriggerEnterNodeInteractNow())
                        {
                            _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                            return false;
                        }
                        if (!_hostScreenBossOpenTried && elapsed >= 0.8f
                            && SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                            && SingletonMonoBehaviour<CommonUiBhv>.Instance != null)
                        {
                            _hostScreenBossOpenTried = true;
                            var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
                            cui.StartCoroutine(cui.ShowBossSelectScreen());
                            _nextHostScreenStepAt = Time.unscaledTime + 0.45f;
                        }
                        return false;
                    }

                    if (!string.IsNullOrEmpty(target.SelectedBossId))
                    {
                        rt.CampaignSync.ApplyBossOptionSelectionForCatchup(target.SelectedBossId);
                    }
                    return true;
                }

                default:
                    return true;
            }
        }

        private bool StepSubScreenCollectionCatchup(HostScreenStatePacket target)
        {
            var collections = UnityEngine.Object.FindObjectsOfType<SubScreenCollectionBhv>();
            SubScreenCollectionBhv activeCol = null;
            foreach (var col in collections)
            {
                if (col != null && col.isActiveAndEnabled)
                {
                    activeCol = col;
                    break;
                }
            }

            if (activeCol == null) return string.IsNullOrEmpty(target.ActiveSubScreenKey);

            bool inited = true;
            try { inited = SubScreenIsInitedRef(activeCol); } catch { }
            if (!inited) return false;

            ISubscreenContent curOpen = FindCurrentlyOpenSubScreen(activeCol);

            if (string.IsNullOrEmpty(target.ActiveSubScreenKey))
            {
                if (curOpen != null && !_hostScreenSubScreenToggled)
                {
                    _hostScreenSubScreenToggled = true;
                    activeCol.CloseActiveSubScreen();
                    _nextHostScreenStepAt = Time.unscaledTime + 0.30f;
                    return false;
                }
                return true;
            }

            string curKey = curOpen != null ? BuildElementKey(curOpen) : string.Empty;
            bool alreadyMatched = curOpen != null
                && (string.Equals(curKey, target.ActiveSubScreenKey, StringComparison.OrdinalIgnoreCase)
                    || (target.ActiveSubScreenIndex >= 0 && curOpen.ChildIndex == target.ActiveSubScreenIndex));

            if (!alreadyMatched)
            {
                if (_hostScreenSubScreenToggled) return false;

                ISubscreenContent matched = FindSubScreenContent(activeCol, target.ActiveSubScreenKey, target.ActiveSubScreenIndex);
                if (matched == null) return false;

                _hostScreenSubScreenToggled = true;
                activeCol.ToggleSubScreenElement(matched, null);
                _nextHostScreenStepAt = Time.unscaledTime + 0.35f;
                return false;
            }

            // If Mastery Trainer is open, align selected hero & Path panel
            var trainer = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            if (trainer != null && trainer.isActiveAndEnabled && trainer.gameObject.activeInHierarchy)
            {
                uint curTrainerActor = 0u;
                try { curTrainerActor = TrainerActiveActorRef(trainer); } catch { }
                if (target.HospitalOrTrainerActorGuid != 0 && curTrainerActor != target.HospitalOrTrainerActorGuid)
                {
                    InvokePartyBrowseLocally(target.HospitalOrTrainerActorGuid);
                    _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                    return false;
                }

                bool curPathOpen = false;
                try { curPathOpen = TrainerIsPathPanelOpenMethod != null && (bool)TrainerIsPathPanelOpenMethod.Invoke(trainer, null); } catch { }
                if (curPathOpen != target.TrainerPathPanelOpen)
                {
                    trainer.TogglePathSwitchingPanel();
                    _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                    return false;
                }
            }

            return true;
        }

        private bool StepCrossroadsCatchup(HostScreenStatePacket target)
        {
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null || !hs.isActiveAndEnabled || !hs.gameObject.activeInHierarchy) return false;

            if (target.CrossroadsPreviewActorGuid != 0 && hs.GetSpawnedActorGuid() != target.CrossroadsPreviewActorGuid)
            {
                Dd2RadminCoopRuntime.Instance?.CampaignSync.ApplyRemoteCrossroadsPreviewHero(target.CrossroadsPreviewActorGuid);
                _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                return false;
            }

            bool curPath = false;
            bool curLoadout = false;
            try { curPath = HeroSelectPathPanelOpenRef(hs); } catch { }
            try { curLoadout = HeroSelectLoadoutPanelOpenRef(hs); } catch { }

            if (curPath != target.CrossroadsPathPanelOpen)
            {
                hs.TogglePathSelectionPanel();
                _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                return false;
            }

            if (curLoadout != target.CrossroadsLoadoutPanelOpen)
            {
                hs.TogglePartyLoadoutPanel();
                _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                return false;
            }

            return true;
        }

        private bool StepCommonOverlaysCatchup(HostScreenStatePacket target, GameModeType curMode)
        {
            if (!SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) || SingletonMonoBehaviour<CommonUiBhv>.Instance == null)
            {
                return true;
            }
            var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;

            // Character Sheet + Actor + Sub-Tab + Skill Loadout
            if (target.CommonCharacterSheetOpen)
            {
                if (!cui.IsCharacterSheetActiveAndNotClosing)
                {
                    if (!_hostScreenCharSheetOpened)
                    {
                        _hostScreenCharSheetOpened = true;
                        uint guid = target.CharacterSheetActorGuid;
                        if (guid == 0)
                        {
                            var actors = SoftJsonResyncService.GetPartyActors();
                            if (actors.Count > 0) guid = actors[0].ActorGuid;
                        }
                        if (guid != 0)
                        {
                            CharacterSheetUiBhv.Tab? tab = target.CharacterSheetTab >= 0 ? (CharacterSheetUiBhv.Tab?)target.CharacterSheetTab : null;
                            cui.ShowCharacterSheet(tab, guid, true, true, false, false);
                            _nextHostScreenStepAt = Time.unscaledTime + 0.30f;
                        }
                    }
                    return false;
                }

                var sheet = UnityEngine.Object.FindObjectOfType<CharacterSheetUiBhv>();
                if (sheet != null && sheet.isActiveAndEnabled)
                {
                    if (target.CharacterSheetActorGuid != 0 && sheet.ActorGuid != target.CharacterSheetActorGuid)
                    {
                        cui.SetActiveCharacterSheetActor(target.CharacterSheetActorGuid);
                        _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                        return false;
                    }
                    if (target.CharacterSheetTab >= 0 && (int)sheet.ActiveTab != target.CharacterSheetTab)
                    {
                        ApplyCharacterSheetSubTab(new TabSwitchPacket
                        {
                            Scope = TabSwitchScope.CharacterSheetSubTab,
                            Action = TabSwitchAction.SelectActorOrSubTab,
                            SubIndex = target.CharacterSheetTab,
                            ActorGuid = sheet.ActorGuid
                        });
                        _nextHostScreenStepAt = Time.unscaledTime + 0.20f;
                        return false;
                    }
                    if (target.SkillLoadoutOpen && !IsSkillLoadoutScreenOpen())
                    {
                        cui.ToggleSkillLoadoutScreen(sheet.ActorGuid, ScreenStackBhv.Layer.Modal);
                        _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                        return false;
                    }
                }
            }
            else if (curMode == GameModeType.INN || curMode == GameModeType.EMBARK)
            {
                if (target.CommonInventoryOpen && !cui.IsInventoryActive)
                {
                    cui.TogglePlayerInventory();
                    _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                    return false;
                }

                if (target.CommonStagecoachOpen && !cui.IsStageCoachSheetActive)
                {
                    cui.ToggleStageCoachSheet(null);
                    _nextHostScreenStepAt = Time.unscaledTime + 0.25f;
                    return false;
                }
            }

            return true;
        }

        private static ISubscreenContent FindCurrentlyOpenSubScreen(SubScreenCollectionBhv col)
        {
            if (col == null) return null;
            var candidates = new List<ISubscreenContent>();
            try
            {
                var spawned = SpawnedElementsRef(col);
                if (spawned != null) candidates.AddRange(spawned);
                var dynamic = DynamicContentRef(col);
                if (dynamic != null) candidates.AddRange(dynamic);
            }
            catch
            {
            }

            foreach (var c in candidates)
            {
                if (c == null) continue;
                try
                {
                    if (c.IsOpen() && c.ScreenState != UiScreenState.Closing && c.ScreenState != UiScreenState.Closed)
                    {
                        return c;
                    }
                }
                catch
                {
                }
            }
            return null;
        }

        private static bool IsBossSelectOpen()
        {
            try
            {
                if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                    && SingletonMonoBehaviour<CommonUiBhv>.Instance != null
                    && SingletonMonoBehaviour<CommonUiBhv>.Instance.IsBossSelectActive)
                {
                    return true;
                }
                return IsActiveComponent<BossSelectWidgetBhv>();
            }
            catch
            {
                return false;
            }
        }

        private static void InvokePartyBrowseLocally(uint actorGuid)
        {
            if (actorGuid == 0) return;
            var browser = UnityEngine.Object.FindObjectOfType<PartyBrowserBhv>();
            MethodInfo onBrowse = browser != null ? AccessTools.Method(typeof(PartyBrowserBhv), "OnBrowse") : null;
            if (onBrowse != null)
            {
                onBrowse.Invoke(browser, new object[] { actorGuid });
            }
            else
            {
                EventPartyBrowsed.Trigger(actorGuid);
            }
        }

        private void FlushDeferredCloseIfReady()
        {
            if (!_pendingCloseCharacterSheet && !_pendingCloseInventory && !_pendingCloseSkillLoadout) return;
            if (_coordinator.IsBarrierActive || _pendingExecution != null) return;
            if (!IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode())
            {
                _pendingCloseCharacterSheet = false;
                _pendingCloseInventory = false;
                _pendingCloseSkillLoadout = false;
                return;
            }

            var cui = SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                ? SingletonMonoBehaviour<CommonUiBhv>.Instance
                : null;

            if (_pendingCloseCharacterSheet)
            {
                _pendingCloseCharacterSheet = false;
                _pendingCloseSkillLoadout = false;
                if (cui == null || !cui.IsCharacterSheetActiveAndNotClosing)
                {
                    CoopDiagLog.Write("TAB_CLOSE_FLUSH", "CommonCharacterSheet");
                    InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonCharacterSheet", -1, 0u);
                    return;
                }
            }

            if (_pendingCloseSkillLoadout)
            {
                _pendingCloseSkillLoadout = false;
                if (cui != null && cui.IsCharacterSheetActiveAndNotClosing && !IsSkillLoadoutScreenOpen())
                {
                    CoopDiagLog.Write("TAB_CLOSE_FLUSH", "CommonSkillLoadoutScreen");
                    InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonSkillLoadoutScreen", 0, 0u);
                    return;
                }
            }

            if (_pendingCloseInventory)
            {
                _pendingCloseInventory = false;
                if (cui == null || !cui.IsInventoryActive)
                {
                    CoopDiagLog.Write("TAB_CLOSE_FLUSH", "CommonPlayerInventory");
                    InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonPlayerInventory", 0, 0u);
                }
            }
        }

        private static bool IsSkillLoadoutScreenOpen()
        {
            try
            {
                var widget = UnityEngine.Object.FindObjectOfType<SkillLoadoutWidgetBhv>();
                if (widget == null || !widget.isActiveAndEnabled) return false;
                var scr = widget.GetComponentInParent<UiScreenBhv>();
                if (scr != null && (scr.ScreenState == UiScreenState.Closing || scr.ScreenState == UiScreenState.Closed))
                {
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void OnTabSwitchRequestReceived(TabSwitchPacket req)
        {
            if (!_net.IsHost || req == null) return;
            if (!IsSyncActiveForScope(req.Scope)) return;

            if (_coordinator.TryAcceptGuestRequestOnHost(req, Time.unscaledTime, out var commit))
            {
                CoopDiagLog.Write("TAB_REQ_OK", $"seq={commit.TabSeq} scope={commit.Scope} action={commit.Action} key={commit.TargetKey} sub={commit.SubIndex} actor={commit.ActorGuid}");
                _net.SendReliable(PacketType.TabSwitchCommit, commit.Write);
                QueueLocalExecution(commit, sendAckAfter: false);
            }
            else
            {
                // Race condition: Host wins! Re-send Host's committed tab so Guest converges immediately.
                var hostWin = _coordinator.LastCommittedPacket;
                CoopDiagLog.Write("TAB_REQ_REJECT", $"reqKey={req.TargetKey} reqAction={req.Action} hostWinSeq={_coordinator.LastCommittedSeq} hostWinKey={hostWin?.TargetKey}");
                if (hostWin != null)
                {
                    _net.SendReliable(PacketType.TabSwitchCommit, hostWin.Write);
                }
                else
                {
                    _net.SendReliable(PacketType.TabSwitchRelease, w => w.Put(_coordinator.LastCommittedSeq));
                }
            }
        }

        public void OnTabSwitchCommitReceived(TabSwitchPacket commit)
        {
            if (!_net.IsGuest || commit == null) return;
            if (!IsSyncActiveForScope(commit.Scope))
            {
                _coordinator.Reset();
                return;
            }

            if (_coordinator.ApplyCommitOnGuest(commit, Time.unscaledTime))
            {
                CoopDiagLog.Write("TAB_COMMIT_IN", $"seq={commit.TabSeq} scope={commit.Scope} action={commit.Action} key={commit.TargetKey} sub={commit.SubIndex} actor={commit.ActorGuid}");
                QueueLocalExecution(commit, sendAckAfter: true);
            }
            else
            {
                // Already at or past this seq; still ACK so Host doesn't wait
                CoopDiagLog.Write("TAB_COMMIT_SKIP", $"seq={commit.TabSeq} action={commit.Action} key={commit.TargetKey} (already at/past seq)");
                _net.SendReliable(PacketType.TabSwitchAck, w => w.Put(commit.TabSeq));
                _coordinator.ApplyReleaseOnGuest(commit.TabSeq);
            }
        }

        public void OnTabSwitchAckReceived(uint ackSeq)
        {
            if (!_net.IsHost) return;
            if (_coordinator.HandlePartnerAckOnHost(ackSeq))
            {
                _net.SendReliable(PacketType.TabSwitchRelease, w => w.Put(ackSeq));
            }
        }

        public void OnTabSwitchReleaseReceived(uint releaseSeq)
        {
            if (!_net.IsGuest) return;
            _coordinator.ApplyReleaseOnGuest(releaseSeq);
        }

        public void DrawBarrierOverlayOnGui()
        {
            if (!_coordinator.IsBarrierActive || !_net.IsPartnerConnected) return;

            EnsureOverlayAssets();

            Rect full = new Rect(0f, 0f, Screen.width, Screen.height);
            GUI.DrawTexture(full, _dimTex);

            int dots = ((int)(Time.unscaledTime * 3.5f)) % 4;
            string dotStr = new string('.', dots);
            string label = string.IsNullOrEmpty(_coordinator.StatusText)
                ? $"Синхронизация вкладки{dotStr}"
                : $"{_coordinator.StatusText.TrimEnd('.')}{dotStr}";

            float w = 360f;
            float h = 58f;
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
            GUI.Box(box, label, _overlayBoxStyle);

            // Swallow mouse clicks while synchronization barrier is active
            if (Event.current != null && (Event.current.type == EventType.MouseDown || Event.current.type == EventType.MouseUp))
            {
                Event.current.Use();
            }
        }

        private static bool IsActiveComponent<T>() where T : MonoBehaviour
        {
            var found = UnityEngine.Object.FindObjectOfType<T>();
            return found != null && found.isActiveAndEnabled && found.gameObject.activeInHierarchy;
        }

        private bool IsAltarTabSyncActive()
        {
            if (!_net.IsPartnerConnected) return false;
            var rules = _getRules();
            return rules != null && rules.ShouldSyncAltarWindows();
        }

        private bool IsInnOrCrossroadsTabSyncActive()
        {
            if (!_net.IsPartnerConnected) return false;
            var rules = _getRules();
            return rules != null && rules.ShouldSyncInnAndCrossroadsWindows();
        }

        private bool IsSyncActiveForCurrentMode()
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.ALTAR_OF_HOPE || mode == GameModeType.DRIVING)
            {
                return IsAltarTabSyncActive();
            }
            if (mode == GameModeType.INN || mode == GameModeType.EMBARK || mode == GameModeType.HERO_SELECT || mode == GameModeType.RESULTS || IsLootScreenOpen())
            {
                return IsInnOrCrossroadsTabSyncActive();
            }
            return false;
        }

        private bool IsSyncActiveForScope(TabSwitchScope scope)
        {
            if (scope == TabSwitchScope.AltarSubScreen)
            {
                return IsAltarTabSyncActive();
            }
            if (scope == TabSwitchScope.CrossroadsSubPanel || scope == TabSwitchScope.CharacterSheetSubTab)
            {
                return IsInnOrCrossroadsTabSyncActive();
            }
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.DRIVING)
            {
                return IsAltarTabSyncActive();
            }
            return IsInnOrCrossroadsTabSyncActive();
        }

        private bool InitiateLocalSwitch(TabSwitchScope scope, TabSwitchAction action, string targetKey, int subIndex, uint actorGuid)
        {
            if (_coordinator.IsBarrierActive)
            {
                CoopDiagLog.Write("TAB_DROP_BARRIER", $"scope={scope} action={action} key={targetKey} sub={subIndex} actor={actorGuid} status='{_coordinator.StatusText}'");
                return false;
            }

            if (_net.IsHost)
            {
                var commit = _coordinator.BeginHostLocalSwitch(scope, action, targetKey, subIndex, actorGuid, Time.unscaledTime);
                CoopDiagLog.Write("TAB_SEND", $"HOST seq={commit.TabSeq} scope={scope} action={action} key={targetKey} sub={subIndex} actor={actorGuid}");
                _net.SendReliable(PacketType.TabSwitchCommit, commit.Write);
                return true; // Host executes immediately while waiting for Guest ACK
            }

            var req = _coordinator.BeginGuestLocalRequest(scope, action, targetKey, subIndex, actorGuid, Time.unscaledTime);
            CoopDiagLog.Write("TAB_SEND", $"GUEST req scope={scope} action={action} key={targetKey} sub={subIndex} actor={actorGuid}");
            _net.SendReliable(PacketType.TabSwitchRequest, req.Write);
            return false; // Guest waits for Host TabSwitchCommit so both converge on the same seq
        }

        private void QueueLocalExecution(TabSwitchPacket pkt, bool sendAckAfter)
        {
            _pendingExecution = pkt;
            _pendingSendAckAfterExec = sendAckAfter;
            _pendingExecQueuedAt = Time.unscaledTime;
        }

        private static bool IsAnySubScreenAnimating()
        {
            try
            {
                foreach (var col in UnityEngine.Object.FindObjectsOfType<SubScreenCollectionBhv>())
                {
                    if (col != null && ToggleCoroutineRef(col) != null)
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

        private void ExecuteTabSwitchLocally(TabSwitchPacket pkt)
        {
            if (pkt == null) return;

            _applyingRemote = true;
            try
            {
                switch (pkt.Scope)
                {
                    case TabSwitchScope.AltarSubScreen:
                    case TabSwitchScope.InnSubScreen:
                    {
                        ApplySubScreenCollectionSwitch(pkt);
                        if (pkt.Scope == TabSwitchScope.AltarSubScreen && pkt.Action == TabSwitchAction.Close)
                        {
                            TryRefreshAltarButtons();
                        }
                        break;
                    }

                    case TabSwitchScope.StandaloneScreenClose:
                    {
                        if (pkt.TargetKey == "StoreUiBhv")
                        {
                            UnityEngine.Object.FindObjectOfType<StoreUiBhv>()?.HandleDoneButton();
                        }
                        else if (pkt.TargetKey == "HospitalScreenBhv")
                        {
                            UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>()?.HandleCloseButton();
                        }
                        else if (pkt.TargetKey == "InnUpgradeSkillsBhv")
                        {
                            UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>()?.OnClosePressed();
                        }
                        break;
                    }

                    case TabSwitchScope.HospitalSubTab:
                    {
                        var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
                        if (hosp != null)
                        {
                            AccessTools.Method(typeof(HospitalScreenBhv), "ActivateTabAtIndex")?.Invoke(hosp, new object[] { pkt.SubIndex });
                        }
                        break;
                    }

                    case TabSwitchScope.TrainerHero:
                    case TabSwitchScope.HospitalHero:
                    {
                        if (pkt.ActorGuid != 0)
                        {
                            bool targetScreenReady = pkt.Scope == TabSwitchScope.TrainerHero
                                ? IsActiveComponent<InnUpgradeSkillsBhv>()
                                : IsActiveComponent<HospitalScreenBhv>();

                            if (!targetScreenReady)
                            {
                                CoopDiagLog.Write("TAB_EXEC_DEFER", $"Skip premature {pkt.Scope} OnBrowse({pkt.ActorGuid}) — target screen not active yet");
                                break;
                            }

                            var browser = UnityEngine.Object.FindObjectOfType<PartyBrowserBhv>();
                            MethodInfo onBrowse = browser != null ? AccessTools.Method(typeof(PartyBrowserBhv), "OnBrowse") : null;
                            if (onBrowse != null)
                            {
                                onBrowse.Invoke(browser, new object[] { pkt.ActorGuid });
                            }
                            else
                            {
                                EventPartyBrowsed.Trigger(pkt.ActorGuid);
                            }
                        }
                        break;
                    }

                    case TabSwitchScope.CharacterSheetSubTab:
                    {
                        ApplyCharacterSheetSubTab(pkt);
                        break;
                    }

                    case TabSwitchScope.CrossroadsSubPanel:
                    {
                        ApplyCrossroadsSubPanel(pkt);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[TabSync] Ошибка применения переключения {pkt.Scope}/{pkt.TargetKey}: {ex.Message}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void ApplySubScreenCollectionSwitch(TabSwitchPacket pkt)
        {
            // First handle Inn CommonUiBhv overlays (Character Sheet, Stagecoach Sheet, Player Inventory)
            if (TryApplyInnCommonUiSwitch(pkt))
            {
                return;
            }

            var collections = UnityEngine.Object.FindObjectsOfType<SubScreenCollectionBhv>();
            foreach (var col in collections)
            {
                if (col == null || !col.isActiveAndEnabled) continue;

                ISubscreenContent matched = FindSubScreenContent(col, pkt.TargetKey, pkt.SubIndex);
                if (matched == null) continue;

                if (pkt.Action == TabSwitchAction.Close)
                {
                    if (matched is SubScreenElementBhv elem)
                    {
                        col.CloseSubScreenElement(elem);
                    }
                    else
                    {
                        matched.CloseSubscreen();
                    }
                }
                else
                {
                    col.ToggleSubScreenElement(matched, null);
                }
                return;
            }
        }

        private static ISubscreenContent FindSubScreenContent(SubScreenCollectionBhv col, string key, int childIndex)
        {
            var candidates = new List<ISubscreenContent>();
            try
            {
                var spawned = SpawnedElementsRef(col);
                if (spawned != null) candidates.AddRange(spawned);
                var dynamic = DynamicContentRef(col);
                if (dynamic != null) candidates.AddRange(dynamic);
            }
            catch
            {
            }

            foreach (var c in candidates)
            {
                if (c == null) continue;
                if (!string.IsNullOrEmpty(key) && string.Equals(BuildElementKey(c), key, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }

            foreach (var c in candidates)
            {
                if (c != null && c.ChildIndex == childIndex)
                {
                    return c;
                }
            }

            return null;
        }

        private static string BuildElementKey(ISubscreenContent content)
        {
            if (content == null) return string.Empty;
            try
            {
                string screenName = content.GetScreenName();
                if (!string.IsNullOrWhiteSpace(screenName)) return screenName;
            }
            catch
            {
            }

            try
            {
                if (content.gameObject != null) return content.gameObject.name;
            }
            catch
            {
            }

            return $"idx_{content.ChildIndex}";
        }

        private static bool IsSyncableSubScreenMode(out TabSwitchScope scope)
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.ALTAR_OF_HOPE)
            {
                scope = TabSwitchScope.AltarSubScreen;
                return true;
            }
            if (mode == GameModeType.INN || mode == GameModeType.EMBARK)
            {
                scope = TabSwitchScope.InnSubScreen;
                return true;
            }

            // Explicitly FALSE during DRIVING, COMBAT, HERO_SELECT, etc.!
            scope = TabSwitchScope.InnSubScreen;
            return false;
        }

        private static bool IsLootScreenOpen()
        {
            try
            {
                var loot = UnityEngine.Object.FindObjectOfType<Assets.Code.UI.Controllers.LootUiControllerBhv>();
                if (loot == null || !loot.isActiveAndEnabled || !loot.gameObject.activeInHierarchy) return false;
                var scr = loot.GetComponentInParent<UiScreenBhv>();
                if (scr != null && (scr.ScreenState == UiScreenState.Closing || scr.ScreenState == UiScreenState.Closed))
                {
                    return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInnOnlyMode()
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            return mode == GameModeType.INN
                || mode == GameModeType.EMBARK
                || mode == GameModeType.HERO_SELECT
                || mode == GameModeType.RESULTS
                || IsLootScreenOpen();
        }

        private static bool TryApplyInnCommonUiSwitch(TabSwitchPacket pkt)
        {
            if (pkt == null || string.IsNullOrEmpty(pkt.TargetKey)) return false;
            if (!SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) || SingletonMonoBehaviour<CommonUiBhv>.Instance == null)
            {
                return pkt.TargetKey.StartsWith("Common", StringComparison.Ordinal);
            }

            var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;

            if (pkt.TargetKey == "CommonCharacterSheet")
            {
                if (Instance != null) Instance._pendingCloseCharacterSheet = false;
                bool isOpen = cui.IsCharacterSheetOpen;
                bool isActive = cui.IsCharacterSheetActive;
                CoopDiagLog.Write("TAB_EXEC_COMMON", $"key=CommonCharacterSheet action={pkt.Action} isOpen={isOpen} isActive={isActive} sub={pkt.SubIndex} actor={pkt.ActorGuid}");
                if (pkt.Action == TabSwitchAction.Close)
                {
                    if (isActive) cui.HideCharacterSheet();
                }
                else if (pkt.Action == TabSwitchAction.SelectActorOrSubTab)
                {
                    if (pkt.ActorGuid != 0)
                    {
                        if (cui.IsCharacterSheetOpen) cui.SetActiveCharacterSheetActor(pkt.ActorGuid);
                        else cui.ShowCharacterSheet(null, pkt.ActorGuid, true, true, false, false);
                    }
                }
                else
                {
                    CharacterSheetUiBhv.Tab? tab = pkt.SubIndex >= 0 ? (CharacterSheetUiBhv.Tab?)pkt.SubIndex : null;
                    uint guid = pkt.ActorGuid;
                    if (guid == 0)
                    {
                        var actors = SoftJsonResyncService.GetPartyActors();
                        if (actors.Count > 0) guid = actors[0].ActorGuid;
                    }
                    if (guid != 0)
                    {
                        cui.ShowCharacterSheet(tab, guid, true, true, false, false);
                    }
                }
                return true;
            }

            if (pkt.TargetKey == "CommonStageCoachSheet")
            {
                if (pkt.Action == TabSwitchAction.Close)
                {
                    if (cui.IsStageCoachSheetActive) cui.HideStageCoachSheet();
                }
                else
                {
                    cui.ToggleStageCoachSheet(null);
                }
                return true;
            }

            if (pkt.TargetKey == "CommonPlayerInventory")
            {
                if (Instance != null) Instance._pendingCloseInventory = false;
                if (pkt.Action == TabSwitchAction.Close)
                {
                    if (cui.IsInventoryActive) cui.HidePlayerInventory(false, false);
                }
                else
                {
                    cui.TogglePlayerInventory();
                }
                return true;
            }

            if (pkt.TargetKey == "CommonSkillLoadoutScreen")
            {
                if (Instance != null) Instance._pendingCloseSkillLoadout = false;
                if (pkt.Action == TabSwitchAction.Close)
                {
                    cui.CloseSkillLoadoutScreen();
                }
                else
                {
                    uint guid = pkt.ActorGuid;
                    if (guid == 0) guid = cui.ActiveCharacterSheetActorGuid;
                    if (guid != 0)
                    {
                        if (!cui.IsCharacterSheetOpen)
                        {
                            cui.ShowCharacterSheet(CharacterSheetUiBhv.Tab.Skills, guid, true, true, false, false);
                        }
                        else if (cui.ActiveCharacterSheetActorGuid != guid)
                        {
                            cui.SetActiveCharacterSheetActor(guid);
                        }

                        if (!IsSkillLoadoutScreenOpen())
                        {
                            ScreenStackBhv.Layer layer = pkt.SubIndex >= 0
                                ? (ScreenStackBhv.Layer)pkt.SubIndex
                                : ScreenStackBhv.Layer.Modal;
                            cui.ToggleSkillLoadoutScreen(guid, layer);
                        }
                    }
                }
                return true;
            }

            return false;
        }

        private static bool BeginGuardedSwitch(
            WindowTabSyncController inst,
            TabSwitchScope scope,
            TabSwitchAction action,
            string targetKey,
            int subIndex,
            uint actorGuid,
            out bool __state)
        {
            __state = false;
            bool runLocally = inst.InitiateLocalSwitch(scope, action, targetKey, subIndex, actorGuid);
            if (runLocally)
            {
                inst._suppressNestedHooks++;
                __state = true;
            }
            return runLocally;
        }

        private static void SuppressNestedHookPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst != null)
            {
                inst._suppressNestedHooks++;
                __state = true;
            }
        }

        private static void NestedHookFinalizer(bool __state)
        {
            var inst = Instance;
            if (__state && inst != null && inst._suppressNestedHooks > 0)
            {
                inst._suppressNestedHooks--;
            }
        }

        private static void ApplyCharacterSheetSubTab(TabSwitchPacket pkt)
        {
            if (pkt == null || pkt.SubIndex < 0) return;
            CharacterSheetUiBhv.Tab targetTab = (CharacterSheetUiBhv.Tab)pkt.SubIndex;

            var cui = SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                ? SingletonMonoBehaviour<CommonUiBhv>.Instance
                : null;

            if (cui != null && !cui.IsCharacterSheetOpen)
            {
                uint guid = pkt.ActorGuid;
                if (guid == 0)
                {
                    var actors = SoftJsonResyncService.GetPartyActors();
                    if (actors.Count > 0) guid = actors[0].ActorGuid;
                }
                if (guid != 0)
                {
                    cui.ShowCharacterSheet(targetTab, guid, true, true, false, false);
                }
                return;
            }

            var sheet = UnityEngine.Object.FindObjectOfType<CharacterSheetUiBhv>();
            if (sheet == null || !sheet.isActiveAndEnabled) return;

            if (pkt.ActorGuid != 0 && sheet.ActorGuid != pkt.ActorGuid && cui != null)
            {
                cui.SetActiveCharacterSheetActor(pkt.ActorGuid);
            }

            object panel = CharSheetGetTabPanelMethod?.Invoke(sheet, new object[] { targetTab });
            if (panel is GameObject panelGo && panelGo != null)
            {
                CharSheetSetPanelActiveMethod?.Invoke(sheet, new object[] { panelGo });
            }
            CharSheetSelectTabMethod?.Invoke(sheet, new object[] { targetTab });
            CoopDiagLog.Write("TAB_EXEC_CHARSHEET_SUB", $"tab={targetTab} actor={pkt.ActorGuid}");
        }

        private static void ApplyCrossroadsSubPanel(TabSwitchPacket pkt)
        {
            if (pkt == null) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null || !hs.isActiveAndEnabled) return;

            bool wantOpen = pkt.SubIndex != 0;
            if (pkt.TargetKey == "CrossroadsPathPanel")
            {
                if (wantOpen && pkt.ActorGuid != 0 && hs.GetSpawnedActorGuid() != pkt.ActorGuid)
                {
                    var heroObj = hs.GetHeroSelectObject(pkt.ActorGuid);
                    if (heroObj != null)
                    {
                        hs.OnActorSelected(heroObj, false);
                    }
                }

                if (HeroSelectPathPanelOpenRef(hs) != wantOpen)
                {
                    hs.TogglePathSelectionPanel();
                }
            }
            else if (pkt.TargetKey == "CrossroadsLoadoutPanel")
            {
                if (HeroSelectLoadoutPanelOpenRef(hs) != wantOpen)
                {
                    hs.TogglePartyLoadoutPanel();
                }
            }
        }

        private static bool ToggleSubScreenPrefix(SubScreenCollectionBhv __instance, ISubscreenContent element, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || element == null) return true;
            if (!IsSyncableSubScreenMode(out var scope)) return true;
            if (!inst.IsSyncActiveForScope(scope)) return true;

            string key = BuildElementKey(element);
            return BeginGuardedSwitch(inst, scope, TabSwitchAction.ToggleOrOpen, key, element.ChildIndex, 0u, out __state);
        }

        private static bool CloseSubScreenPrefix(SubScreenCollectionBhv __instance, SubScreenElementBhv toggleSubscreenElement, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || toggleSubscreenElement == null) return true;
            if (!IsSyncableSubScreenMode(out var scope)) return true;
            if (!inst.IsSyncActiveForScope(scope)) return true;

            string key = BuildElementKey(toggleSubscreenElement);
            int childIdx = ((ISubscreenContent)toggleSubscreenElement).ChildIndex;
            return BeginGuardedSwitch(inst, scope, TabSwitchAction.Close, key, childIdx, 0u, out __state);
        }

        private static bool StoreClosePrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsSyncActiveForCurrentMode()) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "StoreUiBhv", 0, 0u, out __state);
        }

        private static bool HospitalClosePrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsSyncActiveForCurrentMode()) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "HospitalScreenBhv", 0, 0u, out __state);
        }

        private static bool TrainerClosePrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive()) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "InnUpgradeSkillsBhv", 0, 0u, out __state);
        }

        private static bool HospitalSubTabPrefix(int newIndex, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsSyncActiveForCurrentMode()) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.HospitalSubTab, TabSwitchAction.SelectActorOrSubTab, "HospitalTab", newIndex, 0u, out __state);
        }

        private static bool HospitalDirectTabOpenPrefix(HospitalScreenBhv instance, int tabIndex, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsSyncActiveForCurrentMode()) return true;
            if (instance != null)
            {
                try
                {
                    if (HospitalCurrentTabRef(instance) == tabIndex)
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }
            return BeginGuardedSwitch(inst, TabSwitchScope.HospitalSubTab, TabSwitchAction.SelectActorOrSubTab, "HospitalTab", tabIndex, 0u, out __state);
        }

        private static bool HospitalHealingOpenPrefix(HospitalScreenBhv __instance, out bool __state)
            => HospitalDirectTabOpenPrefix(__instance, 0, out __state);

        private static bool HospitalQuirksOpenPrefix(HospitalScreenBhv __instance, out bool __state)
            => HospitalDirectTabOpenPrefix(__instance, 1, out __state);

        private static bool HospitalStoreOpenPrefix(HospitalScreenBhv __instance, out bool __state)
            => HospitalDirectTabOpenPrefix(__instance, 2, out __state);

        private static bool PartyBrowsePrefix(uint newActorGuid, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsSyncActiveForCurrentMode() || newActorGuid == 0) return true;

            // When opening Mastery Trainer / Hospital itself (including from road events), DD2 auto-fires
            // PartyBrowserBhv.OnBrowse for the initial hero. While the sync barrier overlay is active,
            // user input is blocked anyway — NEVER drop DD2's internal auto-initialization OnBrowse call
            // (dropping it leaves HospitalScreenBhv stuck with uninitialized placeholder text/portrait).
            if (inst._coordinator.IsBarrierActive)
            {
                CoopDiagLog.Write("TAB_ALLOW_AUTO", $"Allow PartyBrowserBhv.OnBrowse({newActorGuid}) during active barrier");
                return true;
            }

            var trainer = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            if (trainer != null && trainer.isActiveAndEnabled && trainer.gameObject.activeInHierarchy)
            {
                return BeginGuardedSwitch(inst, TabSwitchScope.TrainerHero, TabSwitchAction.SelectActorOrSubTab, "TrainerHero", 0, newActorGuid, out __state);
            }

            var hospital = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
            if (hospital != null && hospital.isActiveAndEnabled && hospital.gameObject.activeInHierarchy)
            {
                return BeginGuardedSwitch(inst, TabSwitchScope.HospitalHero, TabSwitchAction.SelectActorOrSubTab, "HospitalHero", 0, newActorGuid, out __state);
            }

            if (IsInnOnlyMode())
            {
                var sheet = UnityEngine.Object.FindObjectOfType<CharacterSheetUiBhv>();
                if (sheet != null && sheet.isActiveAndEnabled && sheet.gameObject.activeInHierarchy)
                {
                    return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.SelectActorOrSubTab, "CommonCharacterSheet", -1, newActorGuid, out __state);
                }
            }

            return true;
        }

        private static bool ShowCharacterSheetPrefix(CharacterSheetUiBhv.Tab? tab, uint actorGuid, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            inst._pendingCloseCharacterSheet = false;
            int tabIdx = tab.HasValue ? (int)tab.Value : -1;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.ToggleOrOpen, "CommonCharacterSheet", tabIdx, actorGuid, out __state);
        }

        private static bool HideCharacterSheetPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            inst._pendingCloseCharacterSheet = false;
            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null && !SingletonMonoBehaviour<CommonUiBhv>.Instance.IsCharacterSheetOpen)
            {
                CoopDiagLog.Write("TAB_SKIP", "HideCharacterSheet skipped: IsCharacterSheetOpen=False");
                return true;
            }
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonCharacterSheet", -1, 0u, out __state);
        }

        private static bool SetActiveCharacterSheetActorPrefix(uint actorGuid, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode() || actorGuid == 0) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.SelectActorOrSubTab, "CommonCharacterSheet", -1, actorGuid, out __state);
        }

        private static bool CharacterSheetSwitchActorPrefix(uint newActorGuid, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode() || newActorGuid == 0) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.SelectActorOrSubTab, "CommonCharacterSheet", -1, newActorGuid, out __state);
        }

        private static bool CharacterSheetTabClickPrefix(CharacterSheetTabBhv __instance, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || __instance == null) return true;
            if (!inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;

            var sheet = CharSheetTabOwnerRef(__instance);
            uint actorGuid = sheet != null ? sheet.ActorGuid : 0u;
            int tabIdx = (int)__instance.Tab;
            return BeginGuardedSwitch(inst, TabSwitchScope.CharacterSheetSubTab, TabSwitchAction.SelectActorOrSubTab, "CharSheetTab", tabIdx, actorGuid, out __state);
        }

        private static bool CharacterSheetMoveToTabPrefix(CharacterSheetUiBhv __instance, int index, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || __instance == null) return true;
            if (!inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;

            var topBar = CharSheetTopBarRef(__instance);
            if (topBar == null || topBar.TabCount <= 0) return true;

            int count = topBar.TabCount;
            int wrapped = ((index % count) + count) % count;
            var tabBhv = topBar.GetTab(wrapped);
            if (tabBhv == null) return true;

            int tabIdx = (int)tabBhv.Tab;
            return BeginGuardedSwitch(inst, TabSwitchScope.CharacterSheetSubTab, TabSwitchAction.SelectActorOrSubTab, "CharSheetTab", tabIdx, __instance.ActorGuid, out __state);
        }

        private static bool CrossroadsTogglePathPanelPrefix(HeroSelectBhv __instance, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || __instance == null) return true;
            if (!inst.IsInnOrCrossroadsTabSyncActive() || ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.HERO_SELECT) return true;

            bool willOpen = !HeroSelectPathPanelOpenRef(__instance);
            uint actorGuid = __instance.GetSpawnedActorGuid();
            return BeginGuardedSwitch(inst, TabSwitchScope.CrossroadsSubPanel, TabSwitchAction.ToggleOrOpen, "CrossroadsPathPanel", willOpen ? 1 : 0, actorGuid, out __state);
        }

        private static bool CrossroadsToggleLoadoutPanelPrefix(HeroSelectBhv __instance, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || __instance == null) return true;
            if (!inst.IsInnOrCrossroadsTabSyncActive() || ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.HERO_SELECT) return true;

            bool willOpen = !HeroSelectLoadoutPanelOpenRef(__instance);
            return BeginGuardedSwitch(inst, TabSwitchScope.CrossroadsSubPanel, TabSwitchAction.ToggleOrOpen, "CrossroadsLoadoutPanel", willOpen ? 1 : 0, 0u, out __state);
        }

        private static bool ToggleStageCoachSheetPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.ToggleOrOpen, "CommonStageCoachSheet", 0, 0u, out __state);
        }

        private static bool HideStageCoachSheetPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null && !SingletonMonoBehaviour<CommonUiBhv>.Instance.IsStageCoachSheetActive)
            {
                CoopDiagLog.Write("TAB_SKIP", "HideStageCoachSheet skipped: IsStageCoachSheetActive=False");
                return true;
            }
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonStageCoachSheet", 0, 0u, out __state);
        }

        private static bool TogglePlayerInventoryPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            inst._pendingCloseInventory = false;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.ToggleOrOpen, "CommonPlayerInventory", 0, 0u, out __state);
        }

        private static bool HidePlayerInventoryPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            inst._pendingCloseInventory = false;
            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null && !SingletonMonoBehaviour<CommonUiBhv>.Instance.IsInventoryActive)
            {
                CoopDiagLog.Write("TAB_SKIP", "HidePlayerInventory skipped: IsInventoryActive=False");
                return true;
            }
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonPlayerInventory", 0, 0u, out __state);
        }

        private static bool ToggleSkillLoadoutScreenPrefix(uint actorGuid, ScreenStackBhv.Layer screenLayer, out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            inst._pendingCloseSkillLoadout = false;
            bool isOpen = IsSkillLoadoutScreenOpen();
            TabSwitchAction action = isOpen ? TabSwitchAction.Close : TabSwitchAction.ToggleOrOpen;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, action, "CommonSkillLoadoutScreen", (int)screenLayer, actorGuid, out __state);
        }

        private static bool CloseSkillLoadoutScreenPrefix(out bool __state)
        {
            __state = false;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return true;
            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null
                && !SingletonMonoBehaviour<CommonUiBhv>.Instance.IsCharacterSheetActiveAndNotClosing)
            {
                // Character sheet itself is closing; both sides auto-close SkillLoadoutScreen locally
                return true;
            }
            if (!IsSkillLoadoutScreenOpen()) return true;
            inst._pendingCloseSkillLoadout = false;
            return BeginGuardedSwitch(inst, TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonSkillLoadoutScreen", 0, 0u, out __state);
        }

        private static void SkillLoadoutCloseStartPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return;
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null
                && !SingletonMonoBehaviour<CommonUiBhv>.Instance.IsCharacterSheetActiveAndNotClosing)
            {
                return;
            }
            if (inst._coordinator.IsBarrierActive)
            {
                inst._pendingCloseSkillLoadout = true;
                CoopDiagLog.Write("TAB_CLOSE_DEFER", "SkillLoadoutWidgetBhv.OnScreenCloseStart() deferred until barrier release");
                return;
            }
            inst._pendingCloseSkillLoadout = false;
            CoopDiagLog.Write("TAB_CLOSE_HOOK", "SkillLoadoutWidgetBhv.OnScreenCloseStart()");
            inst.InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonSkillLoadoutScreen", 0, 0u);
        }

        private static void CharacterSheetCloseStartPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return;
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (inst._coordinator.IsBarrierActive)
            {
                inst._pendingCloseCharacterSheet = true;
                CoopDiagLog.Write("TAB_CLOSE_DEFER", "CharacterSheetUiBhv.OnScreenCloseStart() deferred until barrier release");
                return;
            }
            inst._pendingCloseCharacterSheet = false;
            CoopDiagLog.Write("TAB_CLOSE_HOOK", "CharacterSheetUiBhv.OnScreenCloseStart()");
            inst.InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonCharacterSheet", -1, 0u);
        }

        private static void InventoryCloseStartPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || inst._suppressNestedHooks > 0 || !inst.IsInnOrCrossroadsTabSyncActive() || !IsInnOnlyMode()) return;
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (inst._coordinator.IsBarrierActive)
            {
                inst._pendingCloseInventory = true;
                CoopDiagLog.Write("TAB_CLOSE_DEFER", "InventoryUiBhv.OnScreenCloseStart() deferred until barrier release");
                return;
            }
            inst._pendingCloseInventory = false;
            CoopDiagLog.Write("TAB_CLOSE_HOOK", "InventoryUiBhv.OnScreenCloseStart()");
            inst.InitiateLocalSwitch(TabSwitchScope.InnSubScreen, TabSwitchAction.Close, "CommonPlayerInventory", 0, 0u);
        }

        private static void TryRefreshAltarButtons()
        {
            try
            {
                var altarUi = UnityEngine.Object.FindObjectOfType<AltarOfHopeUiBhv>();
                if (altarUi != null)
                {
                    AccessTools.Method(typeof(AltarOfHopeUiBhv), "CheckToEnableSubScreenButtons")?.Invoke(altarUi, new object[] { false });
                    CoopDiagLog.Write("ALTAR_UI_REFRESH", "Invoked CheckToEnableSubScreenButtons(false) after remote close");
                }
            }
            catch (Exception ex)
            {
                CoopDiagLog.Write("ALTAR_UI_REFRESH", $"err={ex.Message}");
            }
        }

        private void EnsureOverlayAssets()
        {
            if (_dimTex == null)
            {
                _dimTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _dimTex.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.34f));
                _dimTex.Apply();
                _dimTex.hideFlags = HideFlags.HideAndDontSave;
            }
            if (_boxTex == null)
            {
                _boxTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _boxTex.SetPixel(0, 0, new Color(0.08f, 0.08f, 0.10f, 0.92f));
                _boxTex.Apply();
                _boxTex.hideFlags = HideFlags.HideAndDontSave;
            }
            if (_overlayBoxStyle == null)
            {
                _overlayBoxStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 15,
                    fontStyle = FontStyle.Bold,
                    padding = new RectOffset(14, 14, 10, 10)
                };
                _overlayBoxStyle.normal.background = _boxTex;
                _overlayBoxStyle.normal.textColor = new Color(0.98f, 0.86f, 0.50f);
            }
        }
    }
}
