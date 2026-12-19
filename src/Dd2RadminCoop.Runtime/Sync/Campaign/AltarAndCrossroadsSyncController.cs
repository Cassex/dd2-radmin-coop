using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Boss;
using Assets.Code.Boss.Events;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.Library;
using Assets.Code.Profile;
using Assets.Code.UI;
using Assets.Code.UI.Events;
using Assets.Code.UI.HeroSelect;
using Assets.Code.UI.Screens;
using Assets.Code.Unlock;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;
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
            TryPatch(harmony, typeof(AltarItemRewardButtonBhv), "Purchase",
                prefix: nameof(AltarItemPurchasePrefix));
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
            TryPatch(harmony, typeof(CharacterSheetSkillButtonBhv), "OnClick",
                prefix: nameof(CharacterSheetSkillButtonOnClickPrefix));
            TryPatch(harmony, typeof(LoadoutSelectBhv), "OnClickSubmit",
                prefix: nameof(LoadoutSelectSubmitPrefix));
            TryPatch(harmony, typeof(EventActorChangeSkillEquipped), "Trigger",
                prefix: nameof(ChangeSkillEquippedPrefix));
            TryPatch(harmony, typeof(EventSelectBoss), "Trigger",
                prefix: nameof(SelectBossPrefix));
            TryPatch(harmony, typeof(Assets.Code.UI.Widgets.BossSelectWidgetBhv), "OnConfirm",
                prefix: nameof(BossConfirmPrefix));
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
                        ApplyRemoteCrossroadsFullRoster(pkt.SenderPeerId, pkt.StringArg1, applyAllSlots: pkt.BoolArg);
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
                        ActorInstance actor = null;
                        if (SingletonMonoBehaviour<Library<uint, ActorInstance>>.HasInstance(false)
                            && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance != null)
                        {
                            SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance.TryGetLibraryElement(pkt.ActorGuid, out actor);
                        }
                        if (actor == null)
                        {
                            actor = SoftJsonResyncService.GetPartyActors()
                                .FirstOrDefault(a => a != null && a.ActorGuid == pkt.ActorGuid);
                        }

                        if (actor != null)
                        {
                            actor.SetCombatSkillEquipped(pkt.StringArg1, pkt.BoolArg, true);
                        }
                        else
                        {
                            EventActorChangeSkillEquipped.Trigger(pkt.ActorGuid, pkt.StringArg1, pkt.BoolArg, refreshStats: true);
                        }

                        RefreshOpenSkillButtonsUi();
                        CoopDiagLog.Write("SKILL_EQUIP_APPLY", $"actor={pkt.ActorGuid} skill={pkt.StringArg1} equipped={pkt.BoolArg} foundActor={actor != null}");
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
                    if (!_arbiter.TryClaim($"altar-spend:{req.StringArg1}", now, 0.8))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put("Эта веха Алтаря уже обработана"));
                        return;
                    }

                    if (!string.IsNullOrEmpty(req.StringArg1) && req.StringArg1.StartsWith("ITEM_TABLE|", StringComparison.Ordinal))
                    {
                        string tableId = req.StringArg1.Substring("ITEM_TABLE|".Length);
                        string preRngB64 = CapturePreRngBase64();
                        _applyingRemote = true;
                        try
                        {
                            ApplyRemoteAltarItemPurchase(tableId, string.Empty);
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
                            StringArg1 = $"ITEM_TABLE|{tableId}|{preRngB64}"
                        }.Write);
                        break;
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

        private void ApplyRemoteAltarCandleSpend(string encodedArg)
        {
            if (string.IsNullOrEmpty(encodedArg)) return;

            if (encodedArg.StartsWith("ITEM_TABLE|", StringComparison.Ordinal))
            {
                string rest = encodedArg.Substring("ITEM_TABLE|".Length);
                int sep2 = rest.IndexOf('|');
                string tableId = sep2 > 0 ? rest.Substring(0, sep2) : rest;
                string rngB64 = sep2 > 0 ? rest.Substring(sep2 + 1) : string.Empty;
                ApplyRemoteAltarItemPurchase(tableId, rngB64);
                return;
            }

            string trackId = encodedArg;
            float spendValue = 1f;
            int sep = encodedArg.IndexOf('|');
            if (sep > 0)
            {
                trackId = encodedArg.Substring(0, sep);
                string rawVal = encodedArg.Substring(sep + 1);
                if (!float.TryParse(rawVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out spendValue)
                    || spendValue <= 0f)
                {
                    spendValue = 1f;
                }
            }

            try
            {
                var profile = SingletonMonoBehaviour<ProfileBhv>.HasInstance(false)
                    ? SingletonMonoBehaviour<ProfileBhv>.Instance?.GetCurrentProfile()
                    : null;

                bool spent = false;
                if (profile != null)
                {
                    spent = profile.TryUnlockTrackSpend(trackId, ProfileValueType.CANDLES, spendValue);
                    if (!spent)
                    {
                        // Mirror DD2's fallback: spend whatever candles remain on the profile if partial spend requested
                        float available = profile.ProfileValues != null ? profile.ProfileValues.GetValue(ProfileValueType.CANDLES) : 0f;
                        if (available > 0f)
                        {
                            spent = profile.TryUnlockTrackSpend(trackId, ProfileValueType.CANDLES, available);
                            if (spent) spendValue = available;
                        }
                    }
                }

                bool updatedUi = false;
                foreach (var track in UnityEngine.Object.FindObjectsOfType<AltarProgressTrackBaseBhv>())
                {
                    string id = ReadTrackId(track);
                    if (string.Equals(id, trackId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (spent)
                        {
                            Traverse.Create(track).Method("UpdateProgressTracks", spendValue).GetValue();
                            var cmd = Traverse.Create(track).Field("m_onTrackSpendCmd").GetValue<Action>();
                            cmd?.Invoke();
                        }
                        updatedUi = true;
                        break;
                    }
                }

                CoopDiagLog.Write("ALTAR_SPEND_APPLY", $"track={trackId} amount={spendValue} spent={spent} updatedUi={updatedUi}");
                if (spent)
                {
                    _pushToast($"Алтарь Надежды: потрачено {spendValue:0.#} свеч ({trackId})");
                }
                else
                {
                    _log.LogWarning($"[CampaignSync] Не удалось синхронизировать трату свеч на Алтаре: track={trackId}, amount={spendValue}");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CampaignSync] Ошибка ApplyRemoteAltarCandleSpend({encodedArg}): {ex.Message}");
            }
        }

        private void ApplyRemoteBossConfession(string bossId)
        {
            if (string.IsNullOrEmpty(bossId)) return;

            if (bossId == "CONFIRM_CONTRACT")
            {
                var widget = UnityEngine.Object.FindObjectOfType<Assets.Code.UI.Widgets.BossSelectWidgetBhv>();
                if (widget != null && widget.isActiveAndEnabled)
                {
                    AccessTools.Method(typeof(Assets.Code.UI.Widgets.BossSelectWidgetBhv), "OnConfirm")?.Invoke(widget, null);
                }
                CoopDiagLog.Write("BOSS_CONFIRM_APPLY", $"foundWidget={widget != null}");
                return;
            }

            try
            {
                var lib = SingletonMonoBehaviour<Library<string, BossDefinition>>.HasInstance(false)
                    ? SingletonMonoBehaviour<Library<string, BossDefinition>>.Instance
                    : null;
                if (lib != null && lib.TryGetLibraryElement(bossId, out BossDefinition def) && def != null)
                {
                    EventSelectBoss.Trigger(def);
                }
                CoopDiagLog.Write("BOSS_SELECT_APPLY", $"bossId={bossId}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CampaignSync] Ошибка ApplyRemoteBossConfession({bossId}): {ex.Message}");
            }

            _pushToast($"Выбрана Исповедь: {bossId}");
        }

        private static string ReadTrackId(AltarProgressTrackBaseBhv track)
        {
            if (track == null) return string.Empty;
            var def = Traverse.Create(track).Field("m_unlockTrackDefinition").GetValue<UnlockTrackDefinition>();
            if (def != null && !string.IsNullOrEmpty(def.m_Id))
            {
                return def.m_Id;
            }
            return track.gameObject.name;
        }

        private static string EncodeAltarSpend(string trackId, float spendValue)
        {
            return $"{trackId}|{spendValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }

        private static bool AltarSpendPrefix(AltarProgressTrackBaseBhv __instance, float spendValue)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            string trackId = ReadTrackId(__instance);
            string encoded = EncodeAltarSpend(trackId, spendValue);

            if (inst._net.IsGuest)
            {
                CoopDiagLog.Write("ALTAR_SPEND_REQ", $"track={trackId} amount={spendValue}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarSpendCandle,
                    StringArg1 = encoded
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim($"altar-spend:{trackId}", UnityEngine.Time.unscaledTime, 0.5))
            {
                return false;
            }

            CoopDiagLog.Write("ALTAR_SPEND_OUT", $"track={trackId} amount={spendValue}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarSpendCandle,
                StringArg1 = encoded
            }.Write);
            return true;
        }

        private static string CapturePreRngBase64()
        {
            try
            {
                JObject rngObj = SoftJsonResyncService.CaptureRandomContainersJson();
                if (rngObj == null) return string.Empty;
                byte[] compressed = SaveArchiveBundler.CompressUtf8(rngObj.ToString(Formatting.None));
                return Convert.ToBase64String(compressed);
            }
            catch
            {
                return string.Empty;
            }
        }

        private void ApplyRemoteAltarItemPurchase(string tableId, string preRngB64)
        {
            if (string.IsNullOrEmpty(tableId)) return;

            if (!string.IsNullOrEmpty(preRngB64))
            {
                try
                {
                    byte[] compressed = Convert.FromBase64String(preRngB64);
                    string json = SaveArchiveBundler.DecompressUtf8(compressed);
                    if (!string.IsNullOrEmpty(json))
                    {
                        SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(json));
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"[CampaignSync] Ошибка применения preRng для Алтаря: {ex.Message}");
                }
            }

            bool found = false;
            foreach (var btn in UnityEngine.Object.FindObjectsOfType<AltarItemRewardButtonBhv>())
            {
                if (btn == null) continue;
                string btnTableId = Traverse.Create(btn).Field("m_currentUnlockTableId").GetValue<string>();
                if (string.Equals(btnTableId, tableId, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    AccessTools.Method(typeof(AltarItemRewardButtonBhv), "Purchase")?.Invoke(btn, null);
                    try
                    {
                        AccessTools.Method(typeof(AltarItemRewardButtonBhv), "ResetPress")?.Invoke(btn, new object[] { true });
                        AccessTools.Method(typeof(AltarItemRewardButtonBhv), "OnHoverStopped")?.Invoke(btn, null);
                        AccessTools.Method(typeof(AltarItemRewardButtonBhv), "RefreshProgress")?.Invoke(btn, null);
                    }
                    catch
                    {
                    }
                    break;
                }
            }

            CoopDiagLog.Write("ALTAR_ITEM_APPLY", $"table={tableId} foundBtn={found} hasRng={!string.IsNullOrEmpty(preRngB64)}");
            if (!found)
            {
                _log.LogWarning($"[CampaignSync] Кнопка Поля трудов не найдена для table={tableId}");
            }
        }

        private static bool AltarItemPurchasePrefix(AltarItemRewardButtonBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            string tableId = Traverse.Create(__instance).Field("m_currentUnlockTableId").GetValue<string>() ?? string.Empty;
            if (string.IsNullOrEmpty(tableId)) return true;

            if (inst._net.IsGuest)
            {
                // Reset hold state immediately so Update() doesn't spam 8+ requests per click!
                try
                {
                    AccessTools.Method(typeof(AltarItemRewardButtonBhv), "ResetPress")?.Invoke(__instance, new object[] { true });
                }
                catch
                {
                }
                if (!inst._arbiter.TryClaim($"altar-item-req:{tableId}", UnityEngine.Time.unscaledTime, 0.8))
                {
                    return false;
                }

                CoopDiagLog.Write("ALTAR_ITEM_REQ", $"table={tableId}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarSpendCandle,
                    StringArg1 = $"ITEM_TABLE|{tableId}"
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim($"altar-item:{tableId}", UnityEngine.Time.unscaledTime, 0.8))
            {
                return false;
            }

            string preRngB64 = CapturePreRngBase64();
            CoopDiagLog.Write("ALTAR_ITEM_OUT", $"table={tableId} rngLen={preRngB64.Length}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarSpendCandle,
                StringArg1 = $"ITEM_TABLE|{tableId}|{preRngB64}"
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

        private static bool BossConfirmPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме Исповедь подтверждает Хост");
                    return false;
                }

                CoopDiagLog.Write("BOSS_CONFIRM_REQ", "guest confirm contract");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarSelectBossConfession,
                    StringArg1 = "CONFIRM_CONTRACT"
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim("altar-confession-confirm", UnityEngine.Time.unscaledTime, 0.8))
            {
                return false;
            }

            CoopDiagLog.Write("BOSS_CONFIRM_OUT", "host confirm contract");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarSelectBossConfession,
                StringArg1 = "CONFIRM_CONTRACT"
            }.Write);
            return true;
        }

        private static bool SelectBossPrefix(object __0)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            string bossId = string.Empty;
            if (__0 is BossDefinition bd)
            {
                bossId = bd.m_Id ?? string.Empty;
            }
            else if (__0 != null)
            {
                bossId = Traverse.Create(__0).Field("m_Id").GetValue<string>()
                    ?? Traverse.Create(__0).Property("Id").GetValue<string>()
                    ?? __0.ToString();
            }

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

        public void BroadcastCurrentCrossroadsRoster(bool isFullShuffle = false)
        {
            if (!_net.IsPartnerConnected) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;

            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected == null || selected.Count == 0) return;

            string encoded = string.Join(",", selected.Select(g => g.ToString()));
            CoopDiagLog.Write("CROSSROADS_OUT", $"slots=[{encoded}] shuffle={isFullShuffle}");
            _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = _net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsFullRosterSync,
                StringArg1 = encoded,
                BoolArg = isFullShuffle
            }.Write);
            CaptureCurrentCrossroadsOwnership();
        }

        private void ApplyRemoteCrossroadsFullRoster(byte senderPeerId, string encodedGuids, bool applyAllSlots)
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

            var rules = _getRules();
            List<uint> current = SelectedActorGuidsRef(hs);
            string beforeStr = current != null ? string.Join(",", current.Select(g => g.ToString())) : "null";
            int count = Math.Min(target.Length, current != null ? current.Count : target.Length);

            // CRITICAL: Only touch the sender's 2 owned slots (unless it's a full-party random shuffle),
            // so simultaneous picks by Host & Guest NEVER wipe out each other's slots!
            for (int i = 0; i < count; i++)
            {
                if (!applyAllSlots && rules.GetSlotOwner(i) != senderPeerId) continue;
                if (current != null && current[i] != 0 && current[i] != target[i])
                {
                    hs.ClearRosterIndex(i);
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (!applyAllSlots && rules.GetSlotOwner(i) != senderPeerId) continue;
                if (target[i] != 0 && (current == null || current[i] != target[i]))
                {
                    hs.SetHeroSelection(target[i], i, playNarration: false);
                }
            }

            string afterStr = current != null ? string.Join(",", current.Select(g => g.ToString())) : "null";
            CoopDiagLog.Write("CROSSROADS_APPLY", $"from={senderPeerId} before=[{beforeStr}] target=[{encodedGuids}] after=[{afterStr}] shuffle={applyAllSlots}");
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

        private static void CrossroadsRosterChangedPostfix(MethodBase __originalMethod)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            bool isRandom = __originalMethod != null && __originalMethod.Name == "OnRandomCompositionButton";
            inst.BroadcastCurrentCrossroadsRoster(isFullShuffle: isRandom);
        }

        private static bool SetHeroSelectionPrefix(HeroSelectBhv __instance, uint replaceActorGuid, int index)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            byte slotOwner = rules.GetSlotOwner(index);
            if (slotOwner != inst._net.LocalPeerId)
            {
                CoopDiagLog.Write("CROSSROADS_BLOCK", $"slot={index} owner={slotOwner} local={inst._net.LocalPeerId} actor={replaceActorGuid}");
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
                    CoopDiagLog.Write("CROSSROADS_BLOCK", $"duplicate actor={replaceActorGuid} already in partner slot={existingIdx}");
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

            // Note: CrossroadsRosterChangedPostfix broadcasts the clean CrossroadsFullRosterSync AFTER SetHeroSelection runs!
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

        private void EnsureOwnershipLoadedForMode(GameModeType mode)
        {
            if (mode == GameModeType.HERO_SELECT)
            {
                CaptureCurrentCrossroadsOwnership();
                return;
            }

            if (_ownership.Map.Count == 0)
            {
                var partyGuids = SoftJsonResyncService.GetPartyActors().Select(a => a.ActorGuid).ToArray();
                if (partyGuids.Length > 0)
                {
                    _ownership.AssignFromPartyOrder(partyGuids, _getRules());
                }
            }
        }

        private static void RefreshOpenSkillButtonsUi()
        {
            try
            {
                foreach (var sel in UnityEngine.Object.FindObjectsOfType<SkillSelectionBhv>())
                {
                    if (sel == null || !sel.isActiveAndEnabled) continue;
                    try { sel.RefreshButtons(); } catch { }
                }

                foreach (var btn in UnityEngine.Object.FindObjectsOfType<CharacterSheetSkillButtonBhv>())
                {
                    if (btn == null || !btn.isActiveAndEnabled) continue;
                    try { btn.Refresh(); } catch { }
                }
            }
            catch
            {
            }
        }

        private static bool CharacterSheetSkillButtonOnClickPrefix(CharacterSheetSkillButtonBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected || __instance == null)
            {
                return true;
            }

            ActorInstance actor = Traverse.Create(__instance).Property("ActorInstance").GetValue<ActorInstance>();
            if (actor == null || actor.ActorGuid == 0) return true;

            uint actorGuid = actor.ActorGuid;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);

            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Навыки этого героя выбирает его владелец!");
                return false;
            }

            return true;
        }

        private static bool LoadoutSelectSubmitPrefix(LoadoutSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            var actor = Traverse.Create(__instance).Field("m_actorInstance").GetValue<ActorInstance>();
            if (actor == null || actor.ActorGuid == 0) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);

            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actor.ActorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Наборы навыков этого героя меняет его владелец!");
                return false;
            }

            return true;
        }

        private static bool ChangeSkillEquippedPrefix(uint actorGuid, string skillId, bool isEquipped)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);

            // Only broadcast skill changes for heroes controlled by the local player (prevents internal init noise from overwriting partner's heroes)
            if (actorGuid != 0 && !inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                return true;
            }

            CoopDiagLog.Write("SKILL_EQUIP_OUT", $"mode={mode} actor={actorGuid} skill={skillId} equipped={isEquipped}");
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
