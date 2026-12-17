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
        private readonly SpendApprovalQueue _spendQueue;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;

        public AltarAndCrossroadsSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            ReadyBarrier barrier,
            SpendApprovalQueue spendQueue,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _ownership = ownership;
            _barrier = barrier;
            _spendQueue = spendQueue;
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
                prefix: nameof(SetHeroSelectionPrefix));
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
                        _log.LogInfo("[CampaignSync] Получена команда выезда с Алтаря Надежды от Хоста.");
                        var altarUi = UnityEngine.Object.FindObjectOfType<AltarOfHopeUiBhv>();
                        if (altarUi != null)
                        {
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
            var rules = inst._getRules();

            if (inst._net.IsGuest && rules.RequireApprovalForGuestSpend)
            {
                var req = inst._spendQueue.Enqueue(SpendKind.AltarCandleSpend, 0, 0, trackId, $"Ветка Алтаря: {trackId}", 1, "Свечи");
                inst._net.SendReliable(PacketType.SpendApprovalRequested, req.Write);
                inst._pushToast("Запрос на трату Свечей отправлен Хосту");
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CampaignActionType.AltarSpendCandle,
                StringArg1 = trackId
            }.Write);
            return true;
        }

        private static bool AltarEmbarkPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                inst._barrier.SetReady(SessionRules.GuestPeerId, true);
                inst._net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
                {
                    w.Put((byte)BarrierStage.AltarEmbark);
                    w.Put(SessionRules.GuestPeerId);
                    w.Put(true);
                });
                inst._pushToast("Вы нажали «Готов» на Алтаре Надежды! Ждём выезда Хоста.");
                return false;
            }

            if (!inst._barrier.IsGuestReadyOrOffline(inst._net.IsPartnerConnected))
            {
                inst._pushToast("Дождитесь, пока Гость нажмёт «Готов» на Алтаре Надежды!");
                return false;
            }

            return true;
        }

        private static bool AltarExitPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                return false;
            }

            inst._log.LogInfo("[CampaignSync] Хост выезжает с Алтаря Надежды -> синхронный выезд Гостя.");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = CampaignActionType.AltarConfirmEmbark
            }.Write);
            return true;
        }

        private static bool SelectBossPrefix(object __0)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                inst._pushToast("Исповедь выбирает Хост (используйте ПКМ для пинга предложения)");
                return false;
            }

            string bossId = __0 != null
                ? (Traverse.Create(__0).Property("Id").GetValue<string>() ?? __0.ToString())
                : string.Empty;

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CampaignActionType.AltarSelectBossConfession,
                StringArg1 = bossId
            }.Write);
            return true;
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

            if (ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.HERO_SELECT)
            {
                inst.CaptureCurrentCrossroadsOwnership();
            }

            if (actorGuid != 0 && !inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Боевые навыки этого героя выбирает его владелец!");
                return false;
            }

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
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

            if (inst._net.IsGuest)
            {
                inst._barrier.SetReady(SessionRules.GuestPeerId, true);
                inst._net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
                {
                    w.Put((byte)BarrierStage.CrossroadsEmbark);
                    w.Put(SessionRules.GuestPeerId);
                    w.Put(true);
                });
                inst._pushToast("Вы подтвердили готовность на Перекрёстке! Ждём старта от Хоста.");
                return false;
            }

            if (!inst._barrier.IsGuestReadyOrOffline(inst._net.IsPartnerConnected))
            {
                inst._pushToast("Гость ещё выбирает героев/навыки (ждём кнопку «Готов» от Гостя)!");
                return false;
            }

            inst.CaptureCurrentCrossroadsOwnership();
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = CampaignActionType.CrossroadsConfirmEmbark
            }.Write);
            return true;
        }
    }
}
