using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Game;
using Assets.Code.Inn.Presentation;
using Assets.Code.Item;
using Assets.Code.Story;
using Assets.Code.Story.Events;
using Assets.Code.UI;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Items;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Story;
using Assets.Code.UI.Widgets;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;
using Dd2RadminCoop.Plugin.Sync.Combat;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.Sync.Inn
{
    public sealed class InnAndEconomySyncController
    {
        public static InnAndEconomySyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<StoryCalculation, Dictionary<uint, StoryChoiceDefinition>> StoryChoicesMapRef =
            AccessTools.FieldRefAccess<StoryCalculation, Dictionary<uint, StoryChoiceDefinition>>("m_StoryChoices");

        private static readonly AccessTools.FieldRef<StoryStateMachine, StoryCalculation> StorySmCalcRef =
            AccessTools.FieldRefAccess<StoryStateMachine, StoryCalculation>("m_StoryCalculation");

        private static readonly AccessTools.FieldRef<StoryStateMachine, StoryState> StorySmStateRef =
            AccessTools.FieldRefAccess<StoryStateMachine, StoryState>("m_CurrentState");

        private static readonly Type StoryBhvType = AccessTools.TypeByName("Assets.Code.Story.StoryBhv");
        private static readonly MethodInfo StoryIsRunningMethod =
            StoryBhvType != null ? AccessTools.Method(StoryBhvType, "IsRunning") : null;

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly FirstWinsArbiter _arbiter;
        private readonly ReadyBarrier _barrier;
        private readonly SoftJsonResyncService _softResync;
        private readonly CombatAndShrineSyncController _combatAndShrine;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;
        private int _actionSeq;
        private float _pendingGearPatchAt = -1f;

        // Authoritative Story (Assistance / Hospital / Academic / Shrine) choice sync
        private StoryChoicesSyncPacket _pendingStoryChoices;
        private bool _storyChoicesAppliedForCurrentStory;
        private float _guestWaitingStoryChoicesSince = -1f;
        private InnEconomyCommandPacket _pendingStorySelection;
        private float _pendingStorySelectionQueuedAt;
        private float _pendingEnterNodeInteractUntil = -1f;
        private StoryChoicesSyncPacket _lastHostStoryChoicesPacket;
        private UnityEngine.Object _cachedStoryBhv;
        private float _nextStoryCheckTime;

        public InnAndEconomySyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            FirstWinsArbiter arbiter,
            ReadyBarrier barrier,
            SoftJsonResyncService softResync,
            CombatAndShrineSyncController combatAndShrine,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _ownership = ownership;
            _arbiter = arbiter;
            _barrier = barrier;
            _softResync = softResync;
            _combatAndShrine = combatAndShrine;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            // Store, Mastery Trainer & Hospital (Economy — both players, Host first-wins)
            PatchIfFound(harmony, typeof(StoreInventoryItemBhv), "OnTryBuyItem", prefix: nameof(StoreBuyPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillToUpgrade", prefix: nameof(SkillUpgradePrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillToUnlock", prefix: nameof(SkillUnlockPrefix), postfix: nameof(PostEconomyMutationPostfix));

            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedMinorHealButton", prefix: nameof(HospitalMinorHealPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedFullHealButton", prefix: nameof(HospitalFullHealPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedDiseaseBuyButton", prefix: nameof(HospitalCureDiseasePrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksLockButton", prefix: nameof(HospitalLockQuirkPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksRemoveButton", prefix: nameof(HospitalRemoveQuirkPrefix));

            // Equipment & Inn Rest Items (Peer gear sync via SoftJsonResyncService)
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(TrinketInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(CombatInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(InventoryItemBhv), "Swap", postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(RestItemSlotBhv), "OnItemInput", postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnDiscardItem", postfix: nameof(PostGearMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "SwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSafeSwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSwapFromWithMaxQty", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "AddItemToSlot", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveSingleItemAt", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveItemAt", postfix: nameof(PostInventoryDataMutationPostfix));

            // Key Decisions: Encounters, Lairs, Loot, Biome Selection, Relationships, Embark
            MethodInfo genChoices = AccessTools.Method(typeof(StoryCalculation), "GenerateStoryChoices", Type.EmptyTypes);
            if (genChoices != null)
            {
                harmony.Patch(genChoices, postfix: new HarmonyMethod(typeof(InnAndEconomySyncController), nameof(GenerateStoryChoicesPostfix)));
            }
            PatchIfFound(harmony, typeof(StoryStateMachine), "Update", prefix: nameof(StoryStateMachineUpdatePrefix));
            PatchIfFound(harmony, typeof(StoryChoiceButtonBhv), "OnChoiceSelected", prefix: nameof(StoryChoicePrefix));
            PatchIfFound(harmony, typeof(EnterNodeScreenWidgetBhv), "OnInteractButton", prefix: nameof(EnterNodeInteractPrefix));
            PatchIfFound(harmony, typeof(DungeonConfirmationDialogBhv), "OnConfirm", prefix: nameof(LairConfirmPrefix));
            PatchIfFound(harmony, typeof(DungeonConfirmationDialogBhv), "OnDecline", prefix: nameof(LairDeclinePrefix));
            PatchIfFound(harmony, typeof(LootInventoryItemBhv), "OnSubmit", prefix: nameof(LootSingleTakePrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(LootUiControllerBhv), "ButtonTakeAll", prefix: nameof(LootTakeAllPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(LootUiControllerBhv), "ButtonClose", prefix: nameof(LootClosePrefix));
            PatchIfFound(harmony, typeof(SubScreenBiomeResultsBhv), "HandleContinueButton", prefix: nameof(BiomeResultsContinuePrefix));
            PatchIfFound(harmony, typeof(SubScreenBiomeChoiceBhv), "OnBiomeChoiceClick", prefix: nameof(BiomeChoiceClickPrefix));

            // Safe ConfirmationDialog filter (prevents index=5 AbandonRunExitGame IMainInstaller crash!)
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnConfirmPressed", prefix: nameof(SafeConfirmationConfirmPrefix));
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnDeclinePressed", prefix: nameof(SafeConfirmationDeclinePrefix));

            // Inn Embark
            PatchIfFound(harmony, typeof(InnPresentationBhv), "OnEmbark", prefix: nameof(InnEmbarkGatePrefix));
            PatchIfFound(harmony, typeof(EmbarkUiBhv), "OnApplyAllRelationshipsButton", prefix: nameof(ApplyRelationshipsPrefix));
            PatchIfFound(harmony, typeof(EmbarkUiBhv), "OnEmbark", prefix: nameof(FinalEmbarkGatePrefix));
        }

        private void PatchAllOverloads(Harmony harmony, Type t, string method, string postfix)
        {
            if (t == null || string.IsNullOrEmpty(postfix)) return;
            var hm = new HarmonyMethod(typeof(InnAndEconomySyncController), postfix);
            foreach (MethodInfo mi in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (mi.Name != method) continue;
                try
                {
                    harmony.Patch(mi, postfix: hm);
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"[InnSync] Не удалось пропатчить {t.Name}.{method}: {ex.Message}");
                }
            }
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
        {
            if (t == null) return;
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null)
            {
                _log.LogWarning($"[InnSync] Метод {t.Name}.{method} не найден.");
                return;
            }
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), postfix) : null);
        }

        public void OnModeChanged(GameModeType newMode)
        {
            _pendingStoryChoices = null;
            _storyChoicesAppliedForCurrentStory = false;
            _guestWaitingStoryChoicesSince = -1f;
            _pendingStorySelection = null;
            _pendingEnterNodeInteractUntil = -1f;
            _lastHostStoryChoicesPacket = null;
            _pendingGearPatchAt = -1f;
            _cachedStoryBhv = null;
            _nextStoryCheckTime = 0f;

            if (newMode == GameModeType.INN || newMode == GameModeType.EMBARK)
            {
                if (_barrier.CurrentStage != BarrierStage.InnEmbark)
                {
                    _barrier.BeginStage(BarrierStage.InnEmbark);
                }
            }
        }

        public void Tick()
        {
            if (!_net.IsPartnerConnected)
            {
                _pendingStorySelection = null;
                _pendingStoryChoices = null;
                _pendingEnterNodeInteractUntil = -1f;
                _pendingGearPatchAt = -1f;
                return;
            }

            if (_pendingEnterNodeInteractUntil > 0f)
            {
                if (Time.unscaledTime > _pendingEnterNodeInteractUntil)
                {
                    _pendingEnterNodeInteractUntil = -1f;
                }
                else if (TryTriggerEnterNodeInteractNow())
                {
                    _pendingEnterNodeInteractUntil = -1f;
                }
            }

            if (_pendingGearPatchAt > 0f && Time.unscaledTime >= _pendingGearPatchAt)
            {
                _pendingGearPatchAt = -1f;
                if (!SoftJsonResyncService.IsApplyingPatch && !_applyingRemote)
                {
                    _softResync.BroadcastPeerGearPatch($"gear-{++_actionSeq}");
                }
            }

            // Reset story sync flags once story finishes (throttled to 4 Hz, cached Type/MethodInfo/instance)
            if ((_storyChoicesAppliedForCurrentStory || _lastHostStoryChoicesPacket != null)
                && Time.unscaledTime >= _nextStoryCheckTime)
            {
                _nextStoryCheckTime = Time.unscaledTime + 0.25f;
                if (!IsStoryCurrentlyRunning())
                {
                    _storyChoicesAppliedForCurrentStory = false;
                    _guestWaitingStoryChoicesSince = -1f;
                    _lastHostStoryChoicesPacket = null;
                }
            }

            // Retry deferred StoryChoiceSelect once Guest's StoryScreenBhv & StoryChoiceButtonBhv have spawned
            if (_pendingStorySelection != null)
            {
                if (Time.unscaledTime - _pendingStorySelectionQueuedAt > 6.0f)
                {
                    _pendingStorySelection = null;
                }
                else if (TryApplyStoryChoiceSelectionNow(_pendingStorySelection.SlotIndex, _pendingStorySelection.ActorGuid))
                {
                    _pendingStorySelection = null;
                }
            }
        }

        public void OnStoryChoicesSyncReceived(StoryChoicesSyncPacket pkt)
        {
            if (!_net.IsGuest || pkt == null) return;
            _pendingStoryChoices = pkt;
            _log.LogInfo($"[InnSync] Получены точные варианты события Хоста ({pkt.ActorGuids?.Length ?? 0} героев).");
        }

        private bool IsStoryCurrentlyRunning()
        {
            try
            {
                if (StoryBhvType == null || StoryIsRunningMethod == null) return false;
                if (_cachedStoryBhv == null)
                {
                    _cachedStoryBhv = UnityEngine.Object.FindObjectOfType(StoryBhvType);
                }
                if (_cachedStoryBhv == null) return false;
                object res = StoryIsRunningMethod.Invoke(_cachedStoryBhv, null);
                return res is bool b && b;
            }
            catch
            {
                return false;
            }
        }

        public void ApplyIncomingCommand(InnEconomyCommandPacket pkt)
        {
            if (pkt == null) return;

            if (_net.IsHost && pkt.IsRequestToHost)
            {
                HandleGuestRequestOnHost(pkt);
                return;
            }

            ExecuteCommandLocally(pkt);
        }

        public void ApplyIncomingHospitalCommand(HospitalServicePacket pkt)
        {
            if (pkt == null) return;

            if (_net.IsHost && pkt.IsRequestToHost)
            {
                string key = $"hospital:{pkt.Kind}:{pkt.ActorGuid}:{pkt.QuirkId}";
                if (!_arbiter.TryClaim(key, Time.unscaledTime, 0.8))
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put("Эта услуга Госпиталя уже применена"));
                    return;
                }

                ExecuteHospitalServiceLocally(pkt);
                _net.SendReliable(PacketType.HospitalServiceCommand, new HospitalServicePacket
                {
                    SenderPeerId = pkt.SenderPeerId,
                    IsRequestToHost = false,
                    Kind = pkt.Kind,
                    ActorGuid = pkt.ActorGuid,
                    QuirkId = pkt.QuirkId
                }.Write);
                _softResync.BroadcastAuthoritativeSoftPatch($"hospital-{pkt.Kind}");
                return;
            }

            ExecuteHospitalServiceLocally(pkt);
        }

        private void HandleGuestRequestOnHost(InnEconomyCommandPacket req)
        {
            var rules = _getRules();
            double now = Time.unscaledTime;

            bool isEconomyAction = req.ActionType == InnEconomyActionType.BuyStoreItem
                || req.ActionType == InnEconomyActionType.UpgradeHeroSkill
                || req.ActionType == InnEconomyActionType.UnlockHeroSkill;

            bool isEmbarkAction = req.ActionType == InnEconomyActionType.TriggerEmbark;

            if (!isEconomyAction)
            {
                bool allowed = isEmbarkAction
                    ? rules.CanTriggerEmbark(SessionRules.GuestPeerId)
                    : rules.CanTriggerKeyDecision(SessionRules.GuestPeerId);

                if (!allowed)
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put("В текущем режиме ключевые решения принимает Хост"));
                    return;
                }
            }

            string claimKey = BuildClaimKey(req);
            double ttl = isEmbarkAction ? 2.0 : 0.75;
            if (!_arbiter.TryClaim(claimKey, now, ttl))
            {
                _net.SendReliable(PacketType.ToastNotice, w => w.Put("Напарник уже выполнил это действие"));
                return;
            }

            ExecuteCommandLocally(req);

            var commit = new InnEconomyCommandPacket
            {
                SenderPeerId = req.SenderPeerId,
                IsRequestToHost = false,
                ActionType = req.ActionType,
                ActorGuid = req.ActorGuid,
                TargetActorGuid = req.TargetActorGuid,
                SlotIndex = req.SlotIndex,
                ItemOrSkillId = req.ItemOrSkillId,
                BoolArg = req.BoolArg
            };
            _net.SendReliable(PacketType.InnAndEconomyCommand, commit.Write);

            if (isEconomyAction || req.ActionType == InnEconomyActionType.LootTakeSingle || req.ActionType == InnEconomyActionType.LootTakeAll || isEmbarkAction)
            {
                _softResync.BroadcastAuthoritativeSoftPatch($"guest-{req.ActionType}-{++_actionSeq}");
            }
        }

        private static string BuildClaimKey(InnEconomyCommandPacket pkt)
        {
            switch (pkt.ActionType)
            {
                case InnEconomyActionType.BuyStoreItem:
                    return $"buy:{pkt.SlotIndex}:{pkt.ItemOrSkillId}";
                case InnEconomyActionType.UpgradeHeroSkill:
                    return $"upg:{pkt.ActorGuid}:{pkt.ItemOrSkillId}";
                case InnEconomyActionType.UnlockHeroSkill:
                    return $"unl:{pkt.ActorGuid}:{pkt.ItemOrSkillId}";
                case InnEconomyActionType.StoryChoiceSelect:
                    return "story-choice";
                case InnEconomyActionType.LairDecision:
                    return "lair-decision";
                case InnEconomyActionType.LootTakeSingle:
                    return $"loot-item:{pkt.SlotIndex}";
                case InnEconomyActionType.LootTakeAll:
                    return "loot-all";
                case InnEconomyActionType.LootClose:
                    return "loot-close";
                case InnEconomyActionType.BiomeResultsContinue:
                    return "biome-results";
                case InnEconomyActionType.SelectNextBiome:
                    return "select-biome";
                case InnEconomyActionType.ApplyRelationships:
                    return "apply-rel";
                case InnEconomyActionType.TriggerEmbark:
                    return "inn-embark";
                default:
                    return $"inn-{pkt.ActionType}";
            }
        }

        private void ExecuteCommandLocally(InnEconomyCommandPacket pkt)
        {
            _applyingRemote = true;
            try
            {
                bool fromPartner = pkt.SenderPeerId != _net.LocalPeerId;
                switch (pkt.ActionType)
                {
                    case InnEconomyActionType.BuyStoreItem:
                    {
                        var stock = UnityEngine.Object.FindObjectsOfType<StoreInventoryItemBhv>()
                            .FirstOrDefault(s => s != null && s.ItemIndex == pkt.SlotIndex);
                        stock?.OnTryBuyItem();
                        if (fromPartner) _pushToast($"{_net.PartnerName} купил предмет в Лавке ({pkt.ItemOrSkillId})");
                        break;
                    }

                    case InnEconomyActionType.UpgradeHeroSkill:
                    {
                        var actor = SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a.ActorGuid == pkt.ActorGuid);
                        var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
                        if (actor != null && screen != null)
                        {
                            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillToUpgrade")
                                ?.Invoke(screen, new object[] { actor, pkt.ItemOrSkillId, true });
                        }
                        if (fromPartner) _pushToast($"{_net.PartnerName} улучшил навык: {pkt.ItemOrSkillId}");
                        break;
                    }

                    case InnEconomyActionType.UnlockHeroSkill:
                    {
                        var actor = SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a.ActorGuid == pkt.ActorGuid);
                        var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
                        if (actor != null && screen != null)
                        {
                            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillToUnlock")
                                ?.Invoke(screen, new object[] { actor, pkt.ItemOrSkillId, true });
                        }
                        if (fromPartner) _pushToast($"{_net.PartnerName} открыл навык: {pkt.ItemOrSkillId}");
                        break;
                    }

                    case InnEconomyActionType.BiomeResultsContinue:
                    {
                        var res = UnityEngine.Object.FindObjectOfType<SubScreenBiomeResultsBhv>();
                        if (res != null) Traverse.Create(res).Method("HandleContinueButton").GetValue();
                        break;
                    }

                    case InnEconomyActionType.SelectNextBiome:
                    {
                        var biomeScreen = UnityEngine.Object.FindObjectOfType<SubScreenBiomeChoiceBhv>();
                        biomeScreen?.OnBiomeChoiceClick(pkt.SlotIndex);
                        if (fromPartner) _pushToast($"{_net.PartnerName} выбрал следующий регион (#{pkt.SlotIndex + 1})");
                        break;
                    }

                    case InnEconomyActionType.ApplyRelationships:
                    {
                        UnityEngine.Object.FindObjectOfType<EmbarkUiBhv>()?.OnApplyAllRelationshipsButton();
                        break;
                    }

                    case InnEconomyActionType.TriggerEmbark:
                    {
                        var embark = UnityEngine.Object.FindObjectOfType<EmbarkUiBhv>();
                        if (embark != null)
                        {
                            embark.OnEmbark();
                        }
                        else
                        {
                            var innPres = UnityEngine.Object.FindObjectOfType<InnPresentationBhv>();
                            if (innPres != null) Traverse.Create(innPres).Method("OnEmbark").GetValue();
                        }
                        break;
                    }

                    case InnEconomyActionType.LootTakeSingle:
                    {
                        var lootItem = UnityEngine.Object.FindObjectsOfType<LootInventoryItemBhv>()
                            .FirstOrDefault(i => i != null && i.ItemIndex == pkt.SlotIndex);
                        lootItem?.OnSubmit(null);
                        break;
                    }

                    case InnEconomyActionType.LootTakeAll:
                    {
                        UnityEngine.Object.FindObjectOfType<LootUiControllerBhv>()?.ButtonTakeAll();
                        break;
                    }

                    case InnEconomyActionType.LootClose:
                    {
                        UnityEngine.Object.FindObjectOfType<LootUiControllerBhv>()?.ButtonClose();
                        break;
                    }

                    case InnEconomyActionType.StoryChoiceSelect:
                    {
                        ApplyStoryChoiceSelection(pkt.SlotIndex, pkt.ActorGuid);
                        break;
                    }

                    case InnEconomyActionType.LairDecision:
                    {
                        var lair = UnityEngine.Object.FindObjectOfType<DungeonConfirmationDialogBhv>();
                        if (lair != null)
                        {
                            if (pkt.BoolArg) lair.OnConfirm();
                            else lair.OnDecline();
                        }
                        break;
                    }

                    case InnEconomyActionType.CloseSubScreen:
                    {
                        if (pkt.ItemOrSkillId == "HeroStoryContinue")
                        {
                            _combatAndShrine.ApplyRemoteShrineContinue();
                        }
                        else if (pkt.ItemOrSkillId == "EnterNodeInteract")
                        {
                            if (!TryTriggerEnterNodeInteractNow())
                            {
                                _pendingEnterNodeInteractUntil = Time.unscaledTime + 8.0f;
                            }
                        }
                        else if (pkt.ItemOrSkillId == "InnEmbarkConfirm" || pkt.ItemOrSkillId == "InnEmbarkDecline")
                        {
                            bool confirm = pkt.ItemOrSkillId == "InnEmbarkConfirm";
                            bool applied = false;
                            foreach (var dlg in UnityEngine.Object.FindObjectsOfType<ConfirmationDialogBhv>())
                            {
                                if (dlg == null || !dlg.isActiveAndEnabled) continue;
                                if (dlg.DialogType == CommonUiBhv.ConfirmationDialogType.InnEmbark)
                                {
                                    AccessTools.Method(typeof(ConfirmationDialogBhv), confirm ? "OnConfirmPressed" : "OnDeclinePressed")?.Invoke(dlg, null);
                                    applied = true;
                                    break;
                                }
                            }
                            CoopDiagLog.Write("CONFIRM_DIALOG_APPLY", $"type=InnEmbark confirm={confirm} applied={applied}");
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка применения команды {pkt.ActionType}: {ex}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void ExecuteHospitalServiceLocally(HospitalServicePacket pkt)
        {
            var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
            if (hosp == null) return;

            _applyingRemote = true;
            try
            {
                if (pkt.ActorGuid != 0)
                {
                    var actor = SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a.ActorGuid == pkt.ActorGuid);
                    if (actor != null)
                    {
                        Traverse.Create(hosp).Field("m_selectedActor").SetValue(actor);
                    }
                }

                if (!string.IsNullOrEmpty(pkt.QuirkId))
                {
                    SelectMatchingQuirkInHospital(hosp, pkt.QuirkId);
                }

                switch (pkt.Kind)
                {
                    case HospitalServiceKind.MinorHeal:
                        AccessTools.Method(typeof(HospitalScreenBhv), "HandleOnClickedMinorHealButton")?.Invoke(hosp, null);
                        break;
                    case HospitalServiceKind.FullHeal:
                        AccessTools.Method(typeof(HospitalScreenBhv), "HandleOnClickedFullHealButton")?.Invoke(hosp, null);
                        break;
                    case HospitalServiceKind.CureDisease:
                        AccessTools.Method(typeof(HospitalScreenBhv), "HandleOnClickedDiseaseBuyButton")?.Invoke(hosp, null);
                        break;
                    case HospitalServiceKind.LockQuirk:
                        AccessTools.Method(typeof(HospitalScreenBhv), "HandleOnClickedQuirksLockButton")?.Invoke(hosp, null);
                        break;
                    case HospitalServiceKind.RemoveQuirk:
                        AccessTools.Method(typeof(HospitalScreenBhv), "HandleOnClickedQuirksRemoveButton")?.Invoke(hosp, null);
                        break;
                }

                if (pkt.SenderPeerId != _net.LocalPeerId)
                {
                    _pushToast($"{_net.PartnerName} воспользовался услугой Госпиталя");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка услуги Госпиталя {pkt.Kind}: {ex.Message}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private static void SelectMatchingQuirkInHospital(HospitalScreenBhv hosp, string quirkId)
        {
            try
            {
                var tr = Traverse.Create(hosp);
                var lists = new[]
                {
                    tr.Field("m_negativeQuirks").GetValue() as System.Collections.IEnumerable,
                    tr.Field("m_positiveQuirks").GetValue() as System.Collections.IEnumerable
                };

                foreach (var list in lists)
                {
                    if (list == null) continue;
                    foreach (object q in list)
                    {
                        if (q == null) continue;
                        string id = ExtractQuirkId(q);
                        if (string.Equals(id, quirkId, StringComparison.OrdinalIgnoreCase))
                        {
                            tr.Field("m_selectedQuirkToTreat").SetValue(q);
                            return;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static string ExtractQuirkId(object quirkObj)
        {
            if (quirkObj == null) return string.Empty;
            try
            {
                var tr = Traverse.Create(quirkObj);
                string id = tr.Property("QuirkId").GetValue<string>()
                            ?? tr.Property("Id").GetValue<string>()
                            ?? tr.Field("m_quirkId").GetValue<string>()
                            ?? tr.Field("m_Id").GetValue<string>();
                if (!string.IsNullOrEmpty(id)) return id;
            }
            catch
            {
            }
            return quirkObj.ToString();
        }

        private void ApplyStoryChoiceSelection(int buttonIndex, uint actorGuid)
        {
            if (!TryApplyStoryChoiceSelectionNow(buttonIndex, actorGuid))
            {
                // Guest's Story screen hasn't spawned buttons yet (arrived slightly later than Host) -> queue & apply automatically!
                _pendingStorySelection = new InnEconomyCommandPacket
                {
                    ActionType = InnEconomyActionType.StoryChoiceSelect,
                    SlotIndex = buttonIndex,
                    ActorGuid = actorGuid
                };
                _pendingStorySelectionQueuedAt = Time.unscaledTime;
                _log.LogInfo($"[InnSync] Выбор события (actorGuid={actorGuid}, idx={buttonIndex}) поставлен в очередь до открытия экрана у Гостя.");
            }
        }

        private bool TryApplyStoryChoiceSelectionNow(int buttonIndex, uint actorGuid)
        {
            var buttons = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                .Where(b => b != null && b.isActiveAndEnabled)
                .OrderBy(b => b.transform.GetSiblingIndex())
                .ToArray();

            if (buttons.Length == 0) return false;

            // Match by exact ActorGuid FIRST (immune to ordering differences!)
            StoryChoiceButtonBhv chosen = null;
            if (actorGuid != 0)
            {
                chosen = buttons.FirstOrDefault(b => Traverse.Create(b).Field("m_ActorGuid").GetValue<uint>() == actorGuid);
            }
            if (chosen == null && buttonIndex >= 0 && buttonIndex < buttons.Length)
            {
                chosen = buttons[buttonIndex];
            }

            if (chosen == null) return false;

            _applyingRemote = true;
            try
            {
                uint chosenGuid = Traverse.Create(chosen).Field("m_ActorGuid").GetValue<uint>();
                StoryType storyType = Traverse.Create(chosen).Field("m_StoryType").GetValue<StoryType>();
                string storyTypeStr = storyType?.ToString() ?? string.Empty;
                if (storyTypeStr.IndexOf("HeroStory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    storyTypeStr.IndexOf("Shrine", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _combatAndShrine.BeginHeroShrineForActor(chosenGuid);
                }

                bool hoverable = Traverse.Create(chosen).Property("Hoverable").GetValue<bool>();
                if (hoverable)
                {
                    AccessTools.Method(typeof(StoryChoiceButtonBhv), "OnChoiceSelected")?.Invoke(chosen, null);
                }
                else if (storyType != null && chosenGuid != 0)
                {
                    // Fallback: fire EventSelectStoryChoice directly so Guest NEVER gets stuck on an Assistance screen
                    EventSelectStoryChoice.Trigger(storyType, chosenGuid);
                }
                return true;
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private static void GenerateStoryChoicesPostfix(StoryCalculation __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsHost || __instance == null) return;

            try
            {
                var map = StoryChoicesMapRef(__instance);
                if (map == null || map.Count == 0) return;

                var guids = new List<uint>(map.Count);
                var ids = new List<string>(map.Count);
                foreach (var kv in map)
                {
                    if (kv.Value == null) continue;
                    string defId = Traverse.Create(kv.Value).Field("m_Id").GetValue<string>();
                    if (!string.IsNullOrEmpty(defId))
                    {
                        guids.Add(kv.Key);
                        ids.Add(defId);
                    }
                }

                byte[] rngBytes = Array.Empty<byte>();
                try
                {
                    JObject rngObj = SoftJsonResyncService.CaptureRandomContainersJson();
                    rngBytes = SaveArchiveBundler.CompressUtf8(rngObj.ToString(Newtonsoft.Json.Formatting.None));
                }
                catch
                {
                }

                var storyPkt = new StoryChoicesSyncPacket
                {
                    ActorGuids = guids.ToArray(),
                    ChoiceIds = ids.ToArray(),
                    RngBundleCompressed = rngBytes
                };
                inst._lastHostStoryChoicesPacket = storyPkt;
                inst._net.SendReliable(PacketType.StoryChoicesSync, storyPkt.Write);
                inst._log.LogInfo($"[InnSync] Отправлены точные варианты события Хоста ({guids.Count} героев).");
            }
            catch (Exception ex)
            {
                inst._log.LogWarning($"[InnSync] Ошибка отправки StoryChoicesSync: {ex.Message}");
            }
        }

        private static bool StoryStateMachineUpdatePrefix(StoryStateMachine __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsGuest || __instance == null) return true;

            try
            {
                StoryState state = StorySmStateRef(__instance);
                if (state == StoryState.START && !inst._storyChoicesAppliedForCurrentStory)
                {
                    if (inst._pendingStoryChoices != null)
                    {
                        ApplyHostStoryChoicesToCalc(StorySmCalcRef(__instance), inst._pendingStoryChoices, inst._log);
                        inst._pendingStoryChoices = null;
                        inst._storyChoicesAppliedForCurrentStory = true;
                        inst._guestWaitingStoryChoicesSince = -1f;
                        return true;
                    }

                    if (inst._guestWaitingStoryChoicesSince < 0f)
                    {
                        inst._guestWaitingStoryChoicesSince = Time.unscaledTime;
                    }

                    if (Time.unscaledTime - inst._guestWaitingStoryChoicesSince < 1.5f)
                    {
                        return false; // Wait briefly for Host's exact hero choices before entering StoryState.CHOOSE
                    }

                    inst._storyChoicesAppliedForCurrentStory = true;
                    inst._guestWaitingStoryChoicesSince = -1f;
                }
            }
            catch
            {
            }

            return true;
        }

        private static void ApplyHostStoryChoicesToCalc(StoryCalculation calc, StoryChoicesSyncPacket pkt, ManualLogSource log)
        {
            if (calc == null || pkt == null) return;

            if (pkt.RngBundleCompressed != null && pkt.RngBundleCompressed.Length > 0)
            {
                try
                {
                    string json = SaveArchiveBundler.DecompressUtf8(pkt.RngBundleCompressed);
                    if (!string.IsNullOrEmpty(json))
                    {
                        SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(json));
                    }
                }
                catch
                {
                }
            }

            var map = StoryChoicesMapRef(calc);
            var lib = LibraryStoryChoice.LibraryStoryChoiceInstance;
            if (map == null || lib == null || pkt.ActorGuids == null || pkt.ChoiceIds == null) return;

            map.Clear();
            int len = Math.Min(pkt.ActorGuids.Length, pkt.ChoiceIds.Length);
            for (int i = 0; i < len; i++)
            {
                if (lib.TryGetLibraryElement(pkt.ChoiceIds[i], out StoryChoiceDefinition def) && def != null)
                {
                    map[pkt.ActorGuids[i]] = def;
                }
            }
            log.LogInfo($"[InnSync] Применены точные варианты события Хоста ({map.Count} героев) до открытия UI выбора.");
        }

        private bool DispatchFirstWinsAction(InnEconomyCommandPacket pkt, bool isEconomyAction, bool isEmbarkAction)
        {
            var rules = _getRules();
            if (!isEconomyAction)
            {
                bool allowed = isEmbarkAction
                    ? rules.CanTriggerEmbark(_net.LocalPeerId)
                    : rules.CanTriggerKeyDecision(_net.LocalPeerId);

                if (!allowed)
                {
                    _pushToast("В текущем режиме ключевые решения принимает Хост (ПКМ — пинг)");
                    return false;
                }
            }

            if (_net.IsGuest)
            {
                pkt.SenderPeerId = SessionRules.GuestPeerId;
                pkt.IsRequestToHost = true;
                _net.SendReliable(PacketType.InnAndEconomyCommand, pkt.Write);
                return false; // Wait for Host first-wins commit
            }

            string claimKey = BuildClaimKey(pkt);
            double ttl = isEmbarkAction ? 2.0 : 0.75;
            if (!_arbiter.TryClaim(claimKey, Time.unscaledTime, ttl))
            {
                return false;
            }

            pkt.SenderPeerId = SessionRules.HostPeerId;
            pkt.IsRequestToHost = false;
            _net.SendReliable(PacketType.InnAndEconomyCommand, pkt.Write);
            return true;
        }

        private bool DispatchHospitalService(HospitalScreenBhv hosp, HospitalServiceKind kind)
        {
            if (hosp == null) return true;
            var actor = Traverse.Create(hosp).Field("m_selectedActor").GetValue<ActorInstance>();
            object quirk = Traverse.Create(hosp).Field("m_selectedQuirkToTreat").GetValue();
            uint actorGuid = actor != null ? actor.ActorGuid : 0u;
            string quirkId = ExtractQuirkId(quirk);

            if (_net.IsGuest)
            {
                _net.SendReliable(PacketType.HospitalServiceCommand, new HospitalServicePacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    Kind = kind,
                    ActorGuid = actorGuid,
                    QuirkId = quirkId
                }.Write);
                return false;
            }

            string claimKey = $"hospital:{kind}:{actorGuid}:{quirkId}";
            if (!_arbiter.TryClaim(claimKey, Time.unscaledTime, 0.8))
            {
                return false;
            }

            _net.SendReliable(PacketType.HospitalServiceCommand, new HospitalServicePacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                Kind = kind,
                ActorGuid = actorGuid,
                QuirkId = quirkId
            }.Write);
            return true;
        }

        // --- Harmony Prefixes & Postfixes ---

        private static bool StoreBuyPrefix(StoreInventoryItemBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            string itemId = __instance.Item != null
                ? (Traverse.Create(__instance.Item).Property("ItemId").GetValue<string>() ?? __instance.Item.ToString())
                : $"slot_{__instance.ItemIndex}";

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.BuyStoreItem,
                SlotIndex = __instance.ItemIndex,
                ItemOrSkillId = itemId
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static bool SkillUpgradePrefix(ActorInstance actorInst, string skillId, bool spendCost)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || actorInst == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.UpgradeHeroSkill,
                ActorGuid = actorInst.ActorGuid,
                ItemOrSkillId = skillId ?? string.Empty
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static bool SkillUnlockPrefix(ActorInstance actorInst, string skillId, bool spendCost)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || actorInst == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.UnlockHeroSkill,
                ActorGuid = actorInst.ActorGuid,
                ItemOrSkillId = skillId ?? string.Empty
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static bool HospitalMinorHealPrefix(HospitalScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            return inst.DispatchHospitalService(__instance, HospitalServiceKind.MinorHeal);
        }

        private static bool HospitalFullHealPrefix(HospitalScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            return inst.DispatchHospitalService(__instance, HospitalServiceKind.FullHeal);
        }

        private static bool HospitalCureDiseasePrefix(HospitalScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            return inst.DispatchHospitalService(__instance, HospitalServiceKind.CureDisease);
        }

        private static bool HospitalLockQuirkPrefix(HospitalScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            return inst.DispatchHospitalService(__instance, HospitalServiceKind.LockQuirk);
        }

        private static bool HospitalRemoveQuirkPrefix(HospitalScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            return inst.DispatchHospitalService(__instance, HospitalServiceKind.RemoveQuirk);
        }

        private static bool GearInputPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;
            return true;
        }

        private static void PostGearMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;
            inst._pendingGearPatchAt = Time.unscaledTime + 0.08f;
        }

        private static void PostInventoryDataMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != GameModeType.INN && mode != GameModeType.EMBARK && mode != GameModeType.DRIVING && mode != GameModeType.HERO_SELECT) return;
            inst._pendingGearPatchAt = Time.unscaledTime + 0.08f;
        }

        private static void PostEconomyMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (inst._net.IsHost)
            {
                inst._softResync.BroadcastAuthoritativeSoftPatch($"econ-{++inst._actionSeq}");
            }
        }

        private static bool StoryChoicePrefix(StoryChoiceButtonBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var buttons = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                .OrderBy(b => b.transform.GetSiblingIndex())
                .ToArray();
            int idx = Array.IndexOf(buttons, __instance);
            if (idx < 0) idx = 0;

            uint actorGuid = Traverse.Create(__instance).Field("m_ActorGuid").GetValue<uint>();
            string storyType = Traverse.Create(__instance).Field("m_StoryType").GetValue()?.ToString() ?? string.Empty;
            bool isShrine = storyType.IndexOf("HeroStory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            storyType.IndexOf("Shrine", StringComparison.OrdinalIgnoreCase) >= 0;

            bool proceed = inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.StoryChoiceSelect,
                SlotIndex = idx,
                ActorGuid = actorGuid
            }, isEconomyAction: false, isEmbarkAction: false);

            if (proceed && isShrine)
            {
                inst._combatAndShrine.BeginHeroShrineForActor(actorGuid);
            }
            return proceed;
        }

        private static bool LairConfirmPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.LairDecision,
                BoolArg = true
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool LairDeclinePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.LairDecision,
                BoolArg = false
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool LootSingleTakePrefix(LootInventoryItemBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.LootTakeSingle,
                SlotIndex = __instance.ItemIndex
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool LootTakeAllPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.LootTakeAll
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool LootClosePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.LootClose
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool BiomeResultsContinuePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.BiomeResultsContinue
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool BiomeChoiceClickPrefix(int selectedBiomeIndex)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.SelectNextBiome,
                SlotIndex = selectedBiomeIndex
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool SafeConfirmationConfirmPrefix(ConfirmationDialogBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            var type = __instance.DialogType;
            // Never broadcast local exit/main-menu dialogs (4, 5, 6) to partner!
            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRunMainMenu
                || type == CommonUiBhv.ConfirmationDialogType.AbandonRunExitGame
                || type == CommonUiBhv.ConfirmationDialogType.MainMenuExitGame)
            {
                inst._log.LogInfo($"[InnSync] Локальный выход ({type}) — корректное отключение без краша напарника.");
                if (inst._net.IsGuest)
                {
                    SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
                }
                inst._net.Stop("Игрок вышел в главное меню");
                return true;
            }

            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRun && inst._net.IsGuest)
            {
                inst._pushToast("Прервать Экспедицию может только Хост");
                return false;
            }

            if (type == CommonUiBhv.ConfirmationDialogType.InnEmbark)
            {
                CoopDiagLog.Write("CONFIRM_DIALOG_OUT", $"type=InnEmbark confirm=True isHost={inst._net.IsHost}");
                return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
                {
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "InnEmbarkConfirm",
                    BoolArg = true
                }, isEconomyAction: false, isEmbarkAction: true);
            }

            return true;
        }

        private static bool SafeConfirmationDeclinePrefix(ConfirmationDialogBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            if (__instance.DialogType == CommonUiBhv.ConfirmationDialogType.InnEmbark)
            {
                CoopDiagLog.Write("CONFIRM_DIALOG_OUT", $"type=InnEmbark confirm=False isHost={inst._net.IsHost}");
                return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
                {
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "InnEmbarkDecline",
                    BoolArg = false
                }, isEconomyAction: false, isEmbarkAction: false);
            }

            return true;
        }

        private static bool InnEmbarkGatePrefix()
        {
            return DispatchEmbark();
        }

        private static bool ApplyRelationshipsPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.ApplyRelationships
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static bool FinalEmbarkGatePrefix()
        {
            return DispatchEmbark();
        }

        private static bool DispatchEmbark()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            bool proceed = inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.TriggerEmbark
            }, isEconomyAction: false, isEmbarkAction: true);

            if (proceed && inst._net.IsHost)
            {
                inst._softResync.BroadcastAuthoritativeSoftPatch("pre-embark-sync");
            }
            return proceed;
        }

        public void BroadcastActiveStoryIfRunning()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected || !IsStoryCurrentlyRunning()) return;

            if (_lastHostStoryChoicesPacket != null)
            {
                _net.SendReliable(PacketType.StoryChoicesSync, _lastHostStoryChoicesPacket.Write);
            }

            _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "EnterNodeInteract"
            }.Write);

            CoopDiagLog.Write("STORY_CATCHUP_OUT", $"hasChoices={_lastHostStoryChoicesPacket != null} actors={_lastHostStoryChoicesPacket?.ActorGuids?.Length ?? 0}");
            _log.LogInfo("[InnSync] Хост уже в диалоге встречи — отправлена команда открытия и варианты выбора Гостю.");
        }

        private bool TryTriggerEnterNodeInteractNow()
        {
            if (IsStoryCurrentlyRunning()) return true;

            var widget = UnityEngine.Object.FindObjectOfType<EnterNodeScreenWidgetBhv>();
            if (widget == null || !widget.isActiveAndEnabled) return false;

            _applyingRemote = true;
            try
            {
                CoopDiagLog.Write("ENTER_NODE_APPLY", "Triggering EnterNodeScreenWidgetBhv.OnInteractButton()");
                AccessTools.Method(typeof(EnterNodeScreenWidgetBhv), "OnInteractButton")?.Invoke(widget, null);
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка нажатия кнопки входа в узел: {ex.Message}");
                return false;
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private static bool EnterNodeInteractPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            CoopDiagLog.Write("ENTER_NODE_CLICK", $"isHost={inst._net.IsHost}");
            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "EnterNodeInteract"
            }, isEconomyAction: false, isEmbarkAction: false);
        }
    }
}
