using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Game;
using Assets.Code.UI;
using Assets.Code.UI.Events;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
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

        private readonly CoopNetworkTransport _net;
        private readonly TabSyncCoordinator _coordinator;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;
        private TabSwitchPacket _pendingExecution;
        private bool _pendingSendAckAfterExec;
        private float _pendingExecQueuedAt;

        private Texture2D _dimTex;
        private Texture2D _boxTex;
        private GUIStyle _overlayBoxStyle;

        public bool IsBarrierActive => _coordinator.IsBarrierActive;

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
            PatchIfFound(harmony, typeof(SubScreenCollectionBhv), "ToggleSubScreenElement", prefix: nameof(ToggleSubScreenPrefix));
            PatchIfFound(harmony, typeof(SubScreenCollectionBhv), "CloseSubScreenElement", prefix: nameof(CloseSubScreenPrefix));
            PatchIfFound(harmony, typeof(StoreUiBhv), "HandleDoneButton", prefix: nameof(StoreClosePrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleCloseButton", prefix: nameof(HospitalClosePrefix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "OnClosePressed", prefix: nameof(TrainerClosePrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "ActivateTabAtIndex", prefix: nameof(HospitalSubTabPrefix));
            PatchIfFound(harmony, typeof(PartyBrowserBhv), "OnBrowse", prefix: nameof(PartyBrowsePrefix));
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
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
                    postfix: postfix != null ? new HarmonyMethod(typeof(WindowTabSyncController), postfix) : null);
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
        }

        public void Reset()
        {
            _coordinator.ResetForNewScene();
            _pendingExecution = null;
            _pendingSendAckAfterExec = false;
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
                _pushToast("Таймаут синхронизации вкладки — проверяю состояние...");

                if (_net.IsHost)
                {
                    _net.SendReliable(PacketType.TabSwitchRelease, w => w.Put(timedOutSeq));
                }
            }
        }

        public void OnTabSwitchRequestReceived(TabSwitchPacket req)
        {
            if (!_net.IsHost || req == null) return;
            if (!IsFullSyncActive()) return;

            if (_coordinator.TryAcceptGuestRequestOnHost(req, Time.unscaledTime, out var commit))
            {
                _net.SendReliable(PacketType.TabSwitchCommit, commit.Write);
                QueueLocalExecution(commit, sendAckAfter: false);
            }
            else
            {
                // Race condition: Host wins! Re-send Host's committed tab so Guest converges immediately.
                var hostWin = _coordinator.LastCommittedPacket;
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
            if (!IsFullSyncActive())
            {
                _coordinator.Reset();
                return;
            }

            if (_coordinator.ApplyCommitOnGuest(commit, Time.unscaledTime))
            {
                QueueLocalExecution(commit, sendAckAfter: true);
            }
            else
            {
                // Already at or past this seq; still ACK so Host doesn't wait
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

        private bool IsFullSyncActive()
        {
            if (!_net.IsPartnerConnected) return false;
            var rules = _getRules();
            return rules != null && rules.ShouldSyncWindows();
        }

        private bool InitiateLocalSwitch(TabSwitchScope scope, TabSwitchAction action, string targetKey, int subIndex, uint actorGuid)
        {
            if (_coordinator.IsBarrierActive)
            {
                return false;
            }

            if (_net.IsHost)
            {
                var commit = _coordinator.BeginHostLocalSwitch(scope, action, targetKey, subIndex, actorGuid, Time.unscaledTime);
                _net.SendReliable(PacketType.TabSwitchCommit, commit.Write);
                return true; // Host executes immediately while waiting for Guest ACK
            }

            var req = _coordinator.BeginGuestLocalRequest(scope, action, targetKey, subIndex, actorGuid, Time.unscaledTime);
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

        private static bool ToggleSubScreenPrefix(SubScreenCollectionBhv __instance, ISubscreenContent element)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive() || element == null) return true;
            if (!IsSyncableSubScreenMode(out var scope)) return true;

            string key = BuildElementKey(element);
            return inst.InitiateLocalSwitch(scope, TabSwitchAction.ToggleOrOpen, key, element.ChildIndex, 0u);
        }

        private static bool CloseSubScreenPrefix(SubScreenCollectionBhv __instance, SubScreenElementBhv toggleSubscreenElement)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive() || toggleSubscreenElement == null) return true;
            if (!IsSyncableSubScreenMode(out var scope)) return true;

            string key = BuildElementKey(toggleSubscreenElement);
            int childIdx = ((ISubscreenContent)toggleSubscreenElement).ChildIndex;
            return inst.InitiateLocalSwitch(scope, TabSwitchAction.Close, key, childIdx, 0u);
        }

        private static bool StoreClosePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive()) return true;
            return inst.InitiateLocalSwitch(TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "StoreUiBhv", 0, 0u);
        }

        private static bool HospitalClosePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive()) return true;
            return inst.InitiateLocalSwitch(TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "HospitalScreenBhv", 0, 0u);
        }

        private static bool TrainerClosePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive()) return true;
            return inst.InitiateLocalSwitch(TabSwitchScope.StandaloneScreenClose, TabSwitchAction.Close, "InnUpgradeSkillsBhv", 0, 0u);
        }

        private static bool HospitalSubTabPrefix(int newIndex)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive()) return true;
            return inst.InitiateLocalSwitch(TabSwitchScope.HospitalSubTab, TabSwitchAction.SelectActorOrSubTab, "HospitalTab", newIndex, 0u);
        }

        private static bool PartyBrowsePrefix(uint newActorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst.IsFullSyncActive() || newActorGuid == 0) return true;

            // Only sync hero cycling inside Trainer or Hospital (NOT Character Sheet during DRIVING!)
            var trainer = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            if (trainer != null && trainer.isActiveAndEnabled && trainer.gameObject.activeInHierarchy)
            {
                return inst.InitiateLocalSwitch(TabSwitchScope.TrainerHero, TabSwitchAction.SelectActorOrSubTab, "TrainerHero", 0, newActorGuid);
            }

            var hospital = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
            if (hospital != null && hospital.isActiveAndEnabled && hospital.gameObject.activeInHierarchy)
            {
                return inst.InitiateLocalSwitch(TabSwitchScope.HospitalHero, TabSwitchAction.SelectActorOrSubTab, "HospitalHero", 0, newActorGuid);
            }

            return true;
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
