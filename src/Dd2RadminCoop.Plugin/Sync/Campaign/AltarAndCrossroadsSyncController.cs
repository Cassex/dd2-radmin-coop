using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Boss.Events;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.UI;
using Assets.Code.UI.Events;
using Assets.Code.UI.HeroSelect;
using BepInEx.Logging;
using HarmonyLib;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.Sync.Campaign
{
    public sealed class AltarAndCrossroadsSyncController
    {
        public static AltarAndCrossroadsSyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<HeroSelectBhv, List<uint>> SelectedActorGuidsRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, List<uint>>("m_SelectedActorGuids");

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly ReadyBarrier _barrier;
        private readonly FirstWinsArbiter _arbiter;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;

        public AltarAndCrossroadsSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            ReadyBarrier barrier,
            FirstWinsArbiter arbiter,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _ownership = ownership;
            _barrier = barrier;
            _arbiter = arbiter;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            TryPatch(harmony, typeof(AltarProgressTrackBaseBhv), "OnTrackSpendAttempt",
                prefix: nameof(AltarSpendPrefix));
            TryPatch(harmony, typeof(AltarOfHopeUiBhv), "HandleInputEmbark",
                prefix: nameof(AltarEmbarkPrefix));
            TryPatch(harmony, typeof(AltarOfHopeUiBhv), "OnEmbark",
                prefix: nameof(AltarEmbarkPrefix));
            TryPatch(harmony, typeof(AltarOfHopeUiBhv), "ExitAltar",
                prefix: nameof(AltarExitPrefix));

            TryPatch(harmony, typeof(HeroSelectBhv), "SetHeroSelection",
                prefix: nameof(SetHeroSelectionPrefix), postfix: nameof(CrossroadsRosterChangedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "AddToFirstPossibleSlot",
                prefix: nameof(AddToFirstPossibleSlotPrefix));
            TryPatch(harmony, typeof(HeroSelectBhv), "SwapActorGuidsAtRosterIndexes",
                prefix: nameof(SwapActorGuidsPrefix), postfix: nameof(CrossroadsRosterChangedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "ClearRosterIndex",
                prefix: nameof(ClearRosterIndexPrefix), postfix: nameof(CrossroadsRosterChangedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "ClearRosterSlotWithActorGuid",
                prefix: nameof(ClearRosterWithGuidPrefix), postfix: nameof(CrossroadsRosterChangedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "OnRandomCompositionButton",
                postfix: nameof(CrossroadsRosterChangedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "ConfirmRosterSelection",
                prefix: nameof(ConfirmRosterSelectionPrefix));
            TryPatch(harmony, typeof(EventHeroSelectPathChange), "Trigger",
                prefix: nameof(HeroPathChangePrefix));
            TryPatch(harmony, typeof(EventActorChangeSkillEquipped), "Trigger",
                prefix: nameof(ChangeSkillEquippedPrefix));
            TryPatch(harmony, typeof(EventSelectBoss), "Trigger",
                prefix: nameof(SelectBossPrefix));
        }

        private void TryPatch(Harmony harmony, Type targetType, string methodName, string prefix = null, string postfix = null)
        {
            try
            {
                MethodInfo method = AccessTools.Method(targetType, methodName);
                if (method == null)
                {
                    _log.LogWarning($"[CampaignSync] Метод {targetType.Name}.{methodName} не найден.");
                    return;
                }
                HarmonyMethod pre = prefix != null ? new HarmonyMethod(typeof(AltarAndCrossroadsSyncController), prefix) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(typeof(AltarAndCrossroadsSyncController), postfix) : null;
                harmony.Patch(method, prefix: pre, postfix: post);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CampaignSync] Ошибка патча {targetType?.Name}.{methodName}: {ex.Message}");
            }
        }

        public void OnModeChanged(GameModeType newMode)
        {
            if (newMode == GameModeType.ALTAR_OF_HOPE)
            {
                _barrier.BeginStage(BarrierStage.AltarEmbark);
            }
            else if (newMode == GameModeType.HERO_SELECT)
            {
                _barrier.BeginStage(BarrierStage.CrossroadsEmbark);
                CaptureCurrentCrossroadsOwnership();
            }
        }

        public void CaptureCurrentCrossroadsOwnership()
        {
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;
            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected != null && selected.Count > 0)
            {
                _ownership.AssignFromPartyOrder(selected, _getRules());
                if (_net.IsHost && _net.IsPartnerConnected)
                {
                    _net.SendReliable(PacketType.HeroOwnershipSync, _ownership.Write);
                }
            }
        }

        public void ApplyIncomingCommand(CampaignCommandPacket pkt)
        {
            if (pkt == null) return;

            // Host first-wins arbitration for Guest requests
            if (_net.IsHost && pkt.IsRequestToHost)
            {
                HandleGuestRequestOnHost(pkt);
                return;
            }

            _applyingRemote = true;
            try
            {
                switch (pkt.ActionType)
                {
                    case CampaignActionType.AltarSpendCandle:
                        ApplyRemoteAltarCandleSpend(pkt.StringArg1);
                        break;

                    case CampaignActionType.AltarSelectBossConfession:
                        ApplyRemoteBossConfession(pkt.StringArg1);
                        break;

                    case CampaignActionType.CrossroadsAssignHeroSlot:
                    {
                        var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                        if (hs != null)
                        {
                            hs.SetHeroSelection(pkt.ActorGuid, pkt.SlotIndex, playNarration: false);
                            CaptureCurrentCrossroadsOwnership();
                            _barrier.SetReady(pkt.SenderPeerId, false);
                            _pushToast($"Напарник выбрал героя в слот #{pkt.SlotIndex + 1}");
                        }
                        break;
                    }

                    case CampaignActionType.CrossroadsFullRosterSync:
                    {
                        ApplyRemoteCrossroadsFullRoster(pkt.StringArg1);
                        break;
                    }

                    case CampaignActionType.CrossroadsSelectPath:
                    {
                        var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                        if (hs != null && pkt.ActorGuid != 0)
                        {
                            AccessTools.Method(typeof(HeroSelectBhv), "SpawnActor")?.Invoke(hs, new object[] { pkt.ActorGuid });
                            Traverse.Create(hs).Field("m_SelectedPathId").SetValue(pkt.StringArg1);
                            AccessTools.Method(typeof(HeroSelectBhv), "SetSelectedActorPath")?.Invoke(hs, null);
                            EventHeroSelectPathChange.Trigger(pkt.StringArg1);
                            _pushToast($"Напарник сменил Путь героя ({pkt.StringArg1})");
                        }
                        break;
                    }

                    case CampaignActionType.CrossroadsToggleSkillEquipped:
                    {
                        EventActorChangeSkillEquipped.Trigger(pkt.ActorGuid, pkt.StringArg1, pkt.BoolArg, refreshStats: true);
                        break;
                    }

                    case CampaignActionType.CrossroadsConfirmEmbark:
                    {
                        var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                        if (hs != null)
                        {
                            CaptureCurrentCrossroadsOwnership();
                            hs.ConfirmRosterSelection();
                        }
                        break;
                    }

                    case CampaignActionType.AltarConfirmEmbark:
                    {
                        _log.LogInfo("[CampaignSync] Получена команда выезда с Алтаря Надежды.");
                        TriggerLocalAltarExit();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CampaignSync] Ошибка применения команды {pkt.ActionType}: {ex}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void HandleGuestRequestOnHost(CampaignCommandPacket req)
        {
            var rules = _getRules();
            double now = UnityEngine.Time.unscaledTime;

            switch (req.ActionType)
            {
                case CampaignActionType.AltarSpendCandle:
                {
                    if (!_arbiter.TryClaim($"altar-spend:{req.StringArg1}", now, 0.5))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put("Эта веха Алтаря уже обработана"));
                        return;
                    }

                    _applyingRemote = true;
                    try
                    {
                        ApplyRemoteAltarCandleSpend(req.StringArg1);
                    }
                    finally
                    {
                        _applyingRemote = false;
                    }

                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.AltarSpendCandle,
                        StringArg1 = req.StringArg1
                    }.Write);
                    break;
                }

                case CampaignActionType.AltarSelectBossConfession:
                {
                    if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put("В текущем режиме Исповедь выбирает Хост"));
                        return;
                    }
                    if (!_arbiter.TryClaim("altar-confession", now, 0.6)) return;

                    _applyingRemote = true;
                    try
                    {
                        ApplyRemoteBossConfession(req.StringArg1);
                    }
                    finally
                    {
                        _applyingRemote = false;
                    }

                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.AltarSelectBossConfession,
                        StringArg1 = req.StringArg1
                    }.Write);
                    break;
                }

                case CampaignActionType.AltarConfirmEmbark:
                {
                    if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put("В текущем режиме выезд с Алтаря запускает Хост"));
                        return;
                    }
                    if (!_arbiter.TryClaim("altar-embark", now, 2.0)) return;

                    _log.LogInfo("[CampaignSync] Гость инициировал выезд с Алтаря Надежды (FullSyncMode) -> синхронный выезд обоих.");
                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.AltarConfirmEmbark
                    }.Write);

                    _applyingRemote = true;
                    try
                    {
                        TriggerLocalAltarExit();
                    }
                    finally
                    {
                        _applyingRemote = false;
                    }
                    break;
                }

                case CampaignActionType.CrossroadsConfirmEmbark:
                {
                    if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put("В текущем режиме старт с Перекрёстка запускает Хост"));
                        return;
                    }
                    if (!_arbiter.TryClaim("crossroads-embark", now, 2.0)) return;

                    CaptureCurrentCrossroadsOwnership();
                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.CrossroadsConfirmEmbark
                    }.Write);

                    _applyingRemote = true;
                    try
                    {
                        UnityEngine.Object.FindObjectOfType<HeroSelectBhv>()?.ConfirmRosterSelection();
                    }
                    finally
                    {
                        _applyingRemote = false;
                    }
                    break;
                }
            }
        }

        private void TriggerLocalAltarExit()
        {
            var altarUi = UnityEngine.Object.FindObjectOfType<AltarOfHopeUiBhv>();
            if (altarUi == null) return;

            MethodInfo exitMethod = AccessTools.Method(typeof(AltarOfHopeUiBhv), "ExitAltar");
            if (exitMethod != null)
            {
                exitMethod.Invoke(altarUi, null);
            }
            else
            {
                AccessTools.Method(typeof(AltarOfHopeUiBhv), "OnEmbark")?.Invoke(altarUi, null);
            }
        }

        public void ExecuteApprovedAltarSpend(string trackId)
        {
            _applyingRemote = true;
            try
            {
                ApplyRemoteAltarCandleSpend(trackId);
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = _net.LocalPeerId,
                    ActionType = CampaignActionType.AltarSpendCandle,
                    StringArg1 = trackId
                }.Write);
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void ApplyRemoteAltarCandleSpend(string trackId)
        {
            if (string.IsNullOrEmpty(trackId)) return;
            foreach (var track in UnityEngine.Object.FindObjectsOfType<AltarProgressTrackBaseBhv>())
            {
                string id = ReadTrackId(track);
                if (string.Equals(id, trackId, StringComparison.OrdinalIgnoreCase))
                {
                    Traverse.Create(track).Method("OnMilestoneUnlocked", true, false).GetValue();
                    _pushToast($"Алтарь Надежды: открыта веха ({trackId})");
                    break;
                }
            }
        }

        private void ApplyRemoteBossConfession(string bossId)
        {
            if (string.IsNullOrEmpty(bossId)) return;
            _pushToast($"Выбрана Исповедь: {bossId}");
        }

        private static string ReadTrackId(AltarProgressTrackBaseBhv track)
        {
            if (track == null) return string.Empty;
            object def = Traverse.Create(track).Field("m_trackDefinition").GetValue()
                         ?? Traverse.Create(track).Field("m_unlockTrackDefinition").GetValue();
            if (def != null)
            {
                string id = Traverse.Create(def).Property("Id").GetValue<string>()
                            ?? Traverse.Create(def).Field("m_Id").GetValue<string>();
                if (!string.IsNullOrEmpty(id)) return id;
            }
            return track.gameObject.name;
        }

        private static bool AltarSpendPrefix(AltarProgressTrackBaseBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            string trackId = ReadTrackId(__instance);

            if (inst._net.IsGuest)
            {
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarSpendCandle,
                    StringArg1 = trackId
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim($"altar-spend:{trackId}", UnityEngine.Time.unscaledTime, 0.5))
            {
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarSpendCandle,
                StringArg1 = trackId
            }.Write);
            return true;
        }

        private static bool AltarEmbarkPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме выезд с Алтаря запускает Хост");
                    return false;
                }

                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarConfirmEmbark
                }.Write);
                return false;
            }

            return true;
        }

        private static bool AltarExitPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме выезд с Алтаря запускает Хост");
                    return false;
                }

                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarConfirmEmbark
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim("altar-embark", UnityEngine.Time.unscaledTime, 2.0))
            {
                return false;
            }

            inst._log.LogInfo("[CampaignSync] Хост выезжает с Алтаря Надежды -> синхронный выезд Гостя.");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarConfirmEmbark
            }.Write);
            return true;
        }

        private static bool SelectBossPrefix(object __0)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            string bossId = __0 != null
                ? (Traverse.Create(__0).Property("Id").GetValue<string>() ?? __0.ToString())
                : string.Empty;

            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме Исповедь выбирает Хост (ПКМ — пинг предложения)");
                    return false;
                }

                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarSelectBossConfession,
                    StringArg1 = bossId
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim("altar-confession", UnityEngine.Time.unscaledTime, 0.6))
            {
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarSelectBossConfession,
                StringArg1 = bossId
            }.Write);
            return true;
        }

        public void BroadcastCurrentCrossroadsRoster()
        {
            if (!_net.IsPartnerConnected) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;

            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected == null || selected.Count == 0) return;

            string encoded = string.Join(",", selected.Select(g => g.ToString()));
            _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = _net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsFullRosterSync,
                StringArg1 = encoded
            }.Write);
            CaptureCurrentCrossroadsOwnership();
        }

        private void ApplyRemoteCrossroadsFullRoster(string encodedGuids)
        {
            if (string.IsNullOrWhiteSpace(encodedGuids)) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;

            string[] parts = encodedGuids.Split(',');
            var target = new uint[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                uint.TryParse(parts[i].Trim(), out target[i]);
            }

            List<uint> current = SelectedActorGuidsRef(hs);
            int count = Math.Min(target.Length, current != null ? current.Count : target.Length);

            // First clear any slots whose hero moved or was removed so SetHeroSelection won't collide on duplicate guid
            for (int i = 0; i < count; i++)
            {
                if (current != null && current[i] != 0 && current[i] != target[i])
                {
                    AccessTools.Method(typeof(HeroSelectBhv), "ClearRosterIndex")?.Invoke(hs, new object[] { i });
                }
            }

            // Now populate exact target heroes into exact slots
            for (int i = 0; i < count; i++)
            {
                if (target[i] != 0 && (current == null || current[i] != target[i]))
                {
                    hs.SetHeroSelection(target[i], i, playNarration: false);
                }
            }

            CaptureCurrentCrossroadsOwnership();
        }

        private static bool AddToFirstPossibleSlotPrefix(HeroSelectBhv __instance, uint actorGuid, ref bool __result)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            var rules = inst._getRules();
            List<uint> current = SelectedActorGuidsRef(__instance);
            if (current == null) return true;

            // Find first empty slot owned by the local player
            int myEmptySlot = -1;
            for (int i = 0; i < current.Count; i++)
            {
                if (current[i] == 0 && rules.GetSlotOwner(i) == inst._net.LocalPeerId)
                {
                    myEmptySlot = i;
                    break;
                }
            }

            if (myEmptySlot < 0)
            {
                inst._pushToast("Оба ваших слота заняты! Кликните по своему слоту для замены героя.");
                __result = false;
                return false;
            }

            __instance.SetHeroSelection(actorGuid, myEmptySlot, playNarration: true);
            __result = true;
            return false;
        }

        private static bool SwapActorGuidsPrefix(HeroSelectBhv __instance, HeroSelectActorUIBhv rosterSlot1, HeroSelectActorUIBhv rosterSlot2)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (rosterSlot1 == null || rosterSlot2 == null) return true;

            var rules = inst._getRules();
            int idx1 = rosterSlot1.RosterIndex;
            int idx2 = rosterSlot2.RosterIndex;

            if (rules.GetSlotOwner(idx1) != inst._net.LocalPeerId || rules.GetSlotOwner(idx2) != inst._net.LocalPeerId)
            {
                inst._pushToast("Нельзя переносить героя в чужой слот на Перекрёстке!");
                return false;
            }

            return true;
        }

        private static bool ClearRosterIndexPrefix(int index)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (rules.GetSlotOwner(index) != inst._net.LocalPeerId)
            {
                inst._pushToast("Нельзя убирать героя из чужого слота!");
                return false;
            }

            return true;
        }

        private static bool ClearRosterWithGuidPrefix(HeroSelectBhv __instance, uint actorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            List<uint> current = SelectedActorGuidsRef(__instance);
            if (current != null)
            {
                int idx = current.IndexOf(actorGuid);
                if (idx >= 0 && inst._getRules().GetSlotOwner(idx) != inst._net.LocalPeerId)
                {
                    inst._pushToast("Нельзя убирать героя напарника!");
                    return false;
                }
            }

            return true;
        }

        private static void CrossroadsRosterChangedPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            inst.BroadcastCurrentCrossroadsRoster();
        }

        private static bool SetHeroSelectionPrefix(HeroSelectBhv __instance, uint replaceActorGuid, int index)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            byte slotOwner = rules.GetSlotOwner(index);
            if (slotOwner != inst._net.LocalPeerId)
            {
                string ownerTitle = slotOwner == SessionRules.HostPeerId ? "Хосту" : "Гостю";
                inst._pushToast($"Слот #{index + 1} принадлежит {ownerTitle} (ваши слоты выделены в HUD)");
                return false;
            }

            List<uint> current = SelectedActorGuidsRef(__instance);
            if (current != null && replaceActorGuid != 0 && current.Contains(replaceActorGuid))
            {
                int existingIdx = current.IndexOf(replaceActorGuid);
                if (existingIdx >= 0 && existingIdx != index && rules.GetSlotOwner(existingIdx) != inst._net.LocalPeerId)
                {
                    inst._pushToast("Этот герой уже выбран напарником!");
                    return false;
                }
            }

            inst._barrier.SetReady(inst._net.LocalPeerId, false);
            inst._net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
            {
                w.Put((byte)BarrierStage.CrossroadsEmbark);
                w.Put(inst._net.LocalPeerId);
                w.Put(false);
            });

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CampaignActionType.CrossroadsAssignHeroSlot,
                SlotIndex = index,
                ActorGuid = replaceActorGuid
            }.Write);

            inst.CaptureCurrentCrossroadsOwnership();
            return true;
        }

        private static bool HeroPathChangePrefix(string pathId)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return true;

            uint guid = hs.GetSpawnedActorGuid();
            inst.CaptureCurrentCrossroadsOwnership();
            if (guid != 0 && !inst._ownership.CanControlHero(inst._net.LocalPeerId, guid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Путь этого героя настраивает напарник!");
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CampaignActionType.CrossroadsSelectPath,
                ActorGuid = guid,
                StringArg1 = pathId ?? string.Empty
            }.Write);
            return true;
        }

        private static bool ChangeSkillEquippedPrefix(uint actorGuid, string skillId, bool isEquipped)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.HERO_SELECT)
            {
                inst.CaptureCurrentCrossroadsOwnership();
            }

            // In DRIVING or INN or FullSyncMode, allow skill equip changes to sync smoothly; on Crossroads enforce slot ownership
            if (mode == GameModeType.HERO_SELECT && actorGuid != 0 &&
                !inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Навыки этого героя на Перекрёстке выбирает его владелец!");
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsToggleSkillEquipped,
                ActorGuid = actorGuid,
                StringArg1 = skillId ?? string.Empty,
                BoolArg = isEquipped
            }.Write);
            return true;
        }

        private static bool ConfirmRosterSelectionPrefix(HeroSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме старт с Перекрёстка запускает Хост");
                    return false;
                }

                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsConfirmEmbark
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim("crossroads-embark", UnityEngine.Time.unscaledTime, 2.0))
            {
                return false;
            }

            inst.CaptureCurrentCrossroadsOwnership();
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsConfirmEmbark
            }.Write);
            return true;
        }
    }
}
