using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.Inn.Events;
using Assets.Code.Inn.Presentation;
using Assets.Code.Item;
using Assets.Code.Item.Events;
using Assets.Code.Library;
using Assets.Code.Math;
using Assets.Code.Run;
using Assets.Code.Source;
using Assets.Code.Story;
using Assets.Code.Story.Events;
using Assets.Code.UI;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Events;
using Assets.Code.UI.Items;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Story;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using Assets.Code.Video;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using TMPro;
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

        private static readonly AccessTools.FieldRef<RestWidgetBhv, InventoryItemBhv> RestStagingItemRef =
            AccessTools.FieldRefAccess<RestWidgetBhv, InventoryItemBhv>("m_stagingItem");

        private static readonly AccessTools.FieldRef<RestWidgetBhv, List<RestItemSlotBhv>> RestStagingTargetsRef =
            AccessTools.FieldRefAccess<RestWidgetBhv, List<RestItemSlotBhv>>("m_currStagingTargets");

        private static readonly AccessTools.FieldRef<RestWidgetBhv, List<RestItemSlotBhv>> RestHeroSlotsRef =
            AccessTools.FieldRefAccess<RestWidgetBhv, List<RestItemSlotBhv>>("m_heroItemSlots");

        private static readonly AccessTools.FieldRef<RestWidgetBhv, bool> RestIsPartyItemRef =
            AccessTools.FieldRefAccess<RestWidgetBhv, bool>("m_isPartyItem");

        private static readonly AccessTools.FieldRef<GameOverScreenWidgetBhv, UiScreenBhv> GameOverUiScreenRef =
            AccessTools.FieldRefAccess<GameOverScreenWidgetBhv, UiScreenBhv>("m_uiScreenBhv");

        private static readonly MethodInfo RestLockStagedItemMethod =
            AccessTools.Method(typeof(RestWidgetBhv), "LockStagedItem");

        private static readonly MethodInfo RestClearStagingMethod =
            AccessTools.Method(typeof(RestWidgetBhv), "ClearStagingItemAndEndDragging");

        private static readonly MethodInfo RestApplyEffects7Method =
            AccessTools.Method(typeof(RestWidgetBhv), "ApplyEffects", new[]
            {
                typeof(ActorInstance),
                typeof(ActorInstance),
                typeof(ItemDefinition),
                typeof(IReadOnlyList<Assets.Code.Source.SourceDefinition<Assets.Code.Effect.EffectDefinition>>),
                typeof(IReadOnlyList<Assets.Code.Source.SourceDefinition<Assets.Code.Effect.EffectDefinition>>),
                typeof(int),
                typeof(ActorDataEffects)
            });

        private static readonly AccessTools.FieldRef<GameTypeMgr, Assets.Code.Player.PlayerItemInventory> GamePlayerInvRef =
            AccessTools.FieldRefAccess<GameTypeMgr, Assets.Code.Player.PlayerItemInventory>("m_PlayerInventory");

        private static readonly AccessTools.FieldRef<GameTypeMgr, Assets.Code.Game.StageCoach.StageCoach> GameStageCoachRef =
            AccessTools.FieldRefAccess<GameTypeMgr, Assets.Code.Game.StageCoach.StageCoach>("m_StageCoach");

        private static readonly AccessTools.FieldRef<RunValueTransactionButtonBhv, SourceDefinition<RunValueTransactionDefinition>> RvTxButtonSourceRef =
            AccessTools.FieldRefAccess<RunValueTransactionButtonBhv, SourceDefinition<RunValueTransactionDefinition>>("m_sourceRunValueTransaction");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, SkillSelectionBhv> TrainerSkillSelectionRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, SkillSelectionBhv>("m_skillSelectionBhv");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, uint> TrainerActiveActorGuidRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, uint>("m_activeActorGuid");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, Dictionary<ActorInstance, List<string>>> TrainerSkillsToUpgradeRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, Dictionary<ActorInstance, List<string>>>("m_skillsToUpgrade");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, Dictionary<ActorInstance, List<string>>> TrainerSkillsToUnlockRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, Dictionary<ActorInstance, List<string>>>("m_skillsToUnlock");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, GameObject> TrainerSelectedPathObjRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, GameObject>("m_selectedPathObj");

        private static readonly AccessTools.FieldRef<InnUpgradeSkillsBhv, Dictionary<GameObject, string>> TrainerPathsAddedRef =
            AccessTools.FieldRefAccess<InnUpgradeSkillsBhv, Dictionary<GameObject, string>>("m_pathsAdded");

        private static readonly MethodInfo TrainerTrySelectSkillMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "TrySelectSkillToUnlock");

        private static readonly MethodInfo TrainerUpdatePointLabelMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "UpdateSkillPointLabel");

        private static readonly MethodInfo TrainerOnResetPressedMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "OnResetPressed");

        private static readonly MethodInfo TrainerSelectPathMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "SelectPath");

        private static readonly MethodInfo TrainerPurchasePathMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "PurchasePathChange");

        private static readonly MethodInfo UpgradeSkillButtonUpgradeMethod =
            AccessTools.Method(typeof(UpgradeSkillButton), "UpgradeSkill");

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
        private float _pendingHostRunValuePatchAt = -1f;

        // Authoritative Story (Assistance / Hospital / Academic / Shrine) choice sync
        private StoryChoicesSyncPacket _pendingStoryChoices;
        private bool _storyChoicesAppliedForCurrentStory;
        private float _guestWaitingStoryChoicesSince = -1f;
        private InnEconomyCommandPacket _pendingStorySelection;
        private float _pendingStorySelectionQueuedAt;
        private float _pendingEnterNodeInteractUntil = -1f;
        private float _pendingGameResultsContinueUntil = -1f;
        private float _pendingDoomResetContinueUntil = -1f;
        private float _pendingTorchCompletionContinueUntil = -1f;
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
            // Store, Mastery Trainer, Wainwright Repair & Hospital
            PatchIfFound(harmony, typeof(StoreInventoryItemBhv), "OnTryBuyItem", prefix: nameof(StoreBuyPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(UpgradeSkillButton), "UpgradeSkill", prefix: nameof(TrainerUpgradeSkillPrefix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "OnResetPressed", prefix: nameof(TrainerResetSkillsPrefix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "PurchasePathChange", prefix: nameof(TrainerPurchasePathPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillUpgrades", postfix: nameof(PostTrainerCommitPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillUnlocks", postfix: nameof(PostTrainerCommitPostfix));
            PatchIfFound(harmony, typeof(RunValueTransactionButtonBhv), "OnClick", prefix: nameof(StageCoachRepairClickPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(RunValues), "SetValue", postfix: nameof(RunValuesSetValuePostfix));

            // Hero & Stagecoach Renaming and Hero Cosmetics (Palette / Weapon Kit)
            PatchIfFound(harmony, typeof(EventHeroNameChanged), "Trigger", postfix: nameof(HeroNameChangedPostfix));
            PatchIfFound(harmony, typeof(StageCoachConfigUiBhv), "OnEditNameComplete", postfix: nameof(StageCoachNameCompletePostfix));
            PatchIfFound(harmony, typeof(EventActorChangedCosmetics), "Trigger", postfix: nameof(HeroCosmeticsChangedPostfix));

            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedMinorHealButton", prefix: nameof(HospitalMinorHealPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedFullHealButton", prefix: nameof(HospitalFullHealPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedDiseaseBuyButton", prefix: nameof(HospitalCureDiseasePrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksLockButton", prefix: nameof(HospitalLockQuirkPrefix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksRemoveButton", prefix: nameof(HospitalRemoveQuirkPrefix));

            // Equipment (Peer gear sync via SoftJsonResyncService)
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(TrinketInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(CombatInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(InventoryItemBhv), "Swap", postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnDiscardItem", postfix: nameof(PostGearMutationPostfix));
            // Inn Food & Rest Items (Host-authoritative command + pre-RNG + soft patch so food buffs & affinity match 100%)
            PatchIfFound(harmony, typeof(RestWidgetBhv), "LockStagedItem", prefix: nameof(RestItemLockStagedPrefix), postfix: nameof(PostRestItemMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "SwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSafeSwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSwapFromWithMaxQty", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "AddItemToSlot", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveSingleItemAt", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveItemAt", postfix: nameof(PostInventoryDataMutationPostfix));

            // Key Decisions: Encounters, Lairs, Loot, Biome Selection, Relationships, Embark, End-of-Run / Mountain Boss Victory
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

            // Mountain Boss Victory / Candles Tally Continue button (GameOverScreenWidgetBhv, DoomResetScreenWidgetBhv, TorchCompletionWidgetBhv) & Outro Cinematic Skip
            PatchIfFound(harmony, typeof(UiScreenBhv), "TryCloseScreen", prefix: nameof(UiScreenTryClosePrefix));
            PatchIfFound(harmony, typeof(VideoPlayerControllerBhv), "OnEndCinematic", postfix: nameof(VideoEndCinematicPostfix));

            // Safe ConfirmationDialog filter (prevents index=5 AbandonRunExitGame IMainInstaller crash!)
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnConfirmPressed", prefix: nameof(SafeConfirmationConfirmPrefix));
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnDeclinePressed", prefix: nameof(SafeConfirmationDeclinePrefix));

            // Inn Embark & Relationships
            PatchIfFound(harmony, typeof(InnPresentationBhv), "OnEmbark", prefix: nameof(InnEmbarkGatePrefix));
            PatchIfFound(harmony, typeof(EmbarkUiBhv), "OnApplyAllRelationshipsButton", prefix: nameof(ApplyRelationshipsPrefix));
            PatchIfFound(harmony, typeof(EmbarkRelationshipBtnBhv), "OnRelationshipButtonPressed", prefix: nameof(EmbarkRelationshipBtnPrefix));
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
            if (newMode != GameModeType.DRIVING && newMode != GameModeType.LOADING)
            {
                _pendingGameResultsContinueUntil = -1f;
                _pendingDoomResetContinueUntil = -1f;
                _pendingTorchCompletionContinueUntil = -1f;
            }
            _lastHostStoryChoicesPacket = null;
            _pendingGearPatchAt = -1f;
            _pendingHostRunValuePatchAt = -1f;
            _cachedStoryBhv = null;
            _nextStoryCheckTime = 0f;

            if (newMode == GameModeType.INN && _net.IsHost && _net.IsPartnerConnected)
            {
                // Align wheels, armor, affinity, buffs & mastery points upon arriving at Inn
                _pendingHostRunValuePatchAt = Time.unscaledTime + 0.35f;
            }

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
                _pendingGameResultsContinueUntil = -1f;
                _pendingDoomResetContinueUntil = -1f;
                _pendingTorchCompletionContinueUntil = -1f;
                _pendingGearPatchAt = -1f;
                _pendingHostRunValuePatchAt = -1f;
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

            if (_pendingGameResultsContinueUntil > 0f)
            {
                if (Time.unscaledTime > _pendingGameResultsContinueUntil)
                {
                    _pendingGameResultsContinueUntil = -1f;
                }
                else if (TryCloseGameResultsNow())
                {
                    _pendingGameResultsContinueUntil = -1f;
                }
            }

            if (_pendingDoomResetContinueUntil > 0f)
            {
                if (Time.unscaledTime > _pendingDoomResetContinueUntil)
                {
                    _pendingDoomResetContinueUntil = -1f;
                }
                else if (TryCloseWidgetScreenNow<DoomResetScreenWidgetBhv>())
                {
                    _pendingDoomResetContinueUntil = -1f;
                }
            }

            if (_pendingTorchCompletionContinueUntil > 0f)
            {
                if (Time.unscaledTime > _pendingTorchCompletionContinueUntil)
                {
                    _pendingTorchCompletionContinueUntil = -1f;
                }
                else if (TryCloseWidgetScreenNow<TorchCompletionWidgetBhv>())
                {
                    _pendingTorchCompletionContinueUntil = -1f;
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

            if (_pendingHostRunValuePatchAt > 0f && Time.unscaledTime >= _pendingHostRunValuePatchAt)
            {
                _pendingHostRunValuePatchAt = -1f;
                if (_net.IsHost && !SoftJsonResyncService.IsApplyingPatch && !_applyingRemote)
                {
                    _softResync.BroadcastAuthoritativeSoftPatch($"runvalues-{++_actionSeq}");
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

            string subKey = req.ItemOrSkillId ?? string.Empty;
            bool isCloseSubEconomy = req.ActionType == InnEconomyActionType.CloseSubScreen
                && (subKey.StartsWith("RepairStageCoach", StringComparison.Ordinal)
                    || subKey.StartsWith("Trainer", StringComparison.Ordinal)
                    || subKey.StartsWith("Rename", StringComparison.Ordinal));

            bool isEconomyAction = req.ActionType == InnEconomyActionType.BuyStoreItem
                || req.ActionType == InnEconomyActionType.UseInnItem
                || req.ActionType == InnEconomyActionType.UpgradeHeroSkill
                || req.ActionType == InnEconomyActionType.UnlockHeroSkill
                || isCloseSubEconomy;

            bool isEmbarkAction = req.ActionType == InnEconomyActionType.TriggerEmbark
                || (req.ActionType == InnEconomyActionType.CloseSubScreen && subKey == "InnEmbarkConfirm");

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

            // CRITICAL: Before entering EMBARK (where AffinityManager rolls relationships using RandomIdentifier.AFFINITY),
            // send Host's exact AffinityManager + RNG bundle FIRST on ReliableOrdered Channel 0!
            if (isEmbarkAction)
            {
                _pendingGearPatchAt = -1f;
                _pendingHostRunValuePatchAt = -1f;
                _softResync.BroadcastAuthoritativeSoftPatch("pre-embark-sync");
            }

            string commitItemOrSkillId = req.ItemOrSkillId;
            if (req.ActionType == InnEconomyActionType.UseInnItem)
            {
                // Capture Host's exact pre-RNG BEFORE applying the Inn/Food item so Guest rolls identical random targets/chances/affinity
                string preRngB64 = CapturePreRngBase64();
                ParseRestItemPayload(req.ItemOrSkillId, out string itemId, out uint[] targetGuids, out _);
                commitItemOrSkillId = EncodeRestItemPayload(itemId, targetGuids, preRngB64);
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
                ItemOrSkillId = commitItemOrSkillId,
                BoolArg = req.BoolArg
            };
            _net.SendReliable(PacketType.InnAndEconomyCommand, commit.Write);

            if (!isEmbarkAction && (isEconomyAction || req.ActionType == InnEconomyActionType.LootTakeSingle || req.ActionType == InnEconomyActionType.LootTakeAll))
            {
                if (req.ActionType != InnEconomyActionType.UpgradeHeroSkill
                    && !(req.ActionType == InnEconomyActionType.CloseSubScreen && subKey == "TrainerResetSkills")
                    && !(req.ActionType == InnEconomyActionType.CloseSubScreen && subKey.StartsWith("Rename", StringComparison.Ordinal)))
                {
                    _pendingGearPatchAt = -1f;
                    _softResync.BroadcastAuthoritativeSoftPatch($"guest-{req.ActionType}-{++_actionSeq}");
                }
            }
        }

        private static string BuildClaimKey(InnEconomyCommandPacket pkt)
        {
            switch (pkt.ActionType)
            {
                case InnEconomyActionType.BuyStoreItem:
                    return $"buy:{pkt.SlotIndex}:{pkt.ItemOrSkillId}";
                case InnEconomyActionType.UseInnItem:
                    return $"rest:{pkt.SlotIndex}:{pkt.ActorGuid}";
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
                case InnEconomyActionType.CloseSubScreen:
                    return $"close-sub:{pkt.ItemOrSkillId}";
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

                    case InnEconomyActionType.UseInnItem:
                    {
                        ApplyRemoteRestItem(pkt, fromPartner);
                        break;
                    }

                    case InnEconomyActionType.UpgradeHeroSkill:
                    {
                        ApplyRemoteTrainerSkillUpgrade(pkt.ActorGuid, pkt.ItemOrSkillId, fromPartner);
                        break;
                    }

                    case InnEconomyActionType.UnlockHeroSkill:
                    {
                        ApplyRemoteTrainerSkillUpgrade(pkt.ActorGuid, pkt.ItemOrSkillId, fromPartner);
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
                        else if (pkt.ItemOrSkillId == "GameResultsContinue")
                        {
                            if (!TryCloseGameResultsNow())
                            {
                                _pendingGameResultsContinueUntil = Time.unscaledTime + 20.0f;
                                _log.LogInfo("[InnSync] Команда «Продолжить» (итоги/свечки/победа) поставлена в очередь до открытия экрана.");
                            }
                        }
                        else if (pkt.ItemOrSkillId == "DoomResetContinue")
                        {
                            if (!TryCloseWidgetScreenNow<DoomResetScreenWidgetBhv>())
                            {
                                _pendingDoomResetContinueUntil = Time.unscaledTime + 12.0f;
                            }
                        }
                        else if (pkt.ItemOrSkillId == "TorchCompletionContinue")
                        {
                            if (!TryCloseWidgetScreenNow<TorchCompletionWidgetBhv>())
                            {
                                _pendingTorchCompletionContinueUntil = Time.unscaledTime + 12.0f;
                            }
                        }
                        else if (pkt.ItemOrSkillId == "SkipCinematic")
                        {
                            TrySkipCinematicNow();
                        }
                        else if (pkt.ItemOrSkillId == "EndRunCashOut" || pkt.ItemOrSkillId == "AbandonRunConfirm")
                        {
                            ApplyRemoteRunEnd(isCashOut: pkt.ItemOrSkillId == "EndRunCashOut");
                        }
                        else if (pkt.ItemOrSkillId == "EmbarkRelBtn")
                        {
                            ApplyRemoteEmbarkRelationshipButton(pkt.SlotIndex);
                        }
                        else if (pkt.ItemOrSkillId == "RepairStageCoachWheel" || pkt.ItemOrSkillId == "RepairStageCoachArmor")
                        {
                            ApplyRemoteStageCoachRepair(pkt.ItemOrSkillId == "RepairStageCoachWheel", fromPartner);
                        }
                        else if (pkt.ItemOrSkillId == "TrainerResetSkills")
                        {
                            ApplyRemoteTrainerReset(fromPartner);
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("TrainerPurchasePath|", StringComparison.Ordinal))
                        {
                            string pathId = pkt.ItemOrSkillId.Substring("TrainerPurchasePath|".Length);
                            ApplyRemoteTrainerPurchasePath(pkt.ActorGuid, pathId, fromPartner);
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("RenameHero|", StringComparison.Ordinal))
                        {
                            string newName = pkt.ItemOrSkillId.Substring("RenameHero|".Length);
                            ApplyRemoteHeroRename(pkt.ActorGuid, newName);
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("RenameCoach|", StringComparison.Ordinal))
                        {
                            string newName = pkt.ItemOrSkillId.Substring("RenameCoach|".Length);
                            ApplyRemoteStageCoachRename(newName);
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("SyncCosmetics|", StringComparison.Ordinal))
                        {
                            ApplyRemoteHeroCosmetics(pkt.ActorGuid, pkt.ItemOrSkillId.Substring("SyncCosmetics|".Length));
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
                    _pushToast("В текущем режиме ключевые решения принимает Хост");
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

        private static bool TrainerUpgradeSkillPrefix(UpgradeSkillButton __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            ActorInstance actor = Traverse.Create(__instance).Property("ActorInstance").GetValue<ActorInstance>();
            if (actor == null || actor.ActorGuid == 0) return true;

            inst.EnsureOwnershipLoaded();
            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actor.ActorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Улучшать навыки этого героя может только его владелец!");
                return false;
            }

            string skillId = Traverse.Create(__instance).Field("m_SkillId").GetValue<string>() ?? string.Empty;
            if (string.IsNullOrEmpty(skillId)) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.UpgradeHeroSkill,
                ActorGuid = actor.ActorGuid,
                ItemOrSkillId = skillId
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static bool TrainerResetSkillsPrefix(InnUpgradeSkillsBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            inst.EnsureOwnershipLoaded();
            // Block reset if staged skills belong to partner's hero(es) that the local player cannot control
            var toUpgrade = TrainerSkillsToUpgradeRef(__instance);
            var toUnlock = TrainerSkillsToUnlockRef(__instance);
            bool hasPartnerStaged = false;
            if (toUpgrade != null)
            {
                foreach (var kv in toUpgrade)
                {
                    if (kv.Key != null && kv.Value != null && kv.Value.Count > 0
                        && !inst._ownership.CanControlHero(inst._net.LocalPeerId, kv.Key.ActorGuid, inst._getRules(), inst._net.IsPartnerConnected))
                    {
                        hasPartnerStaged = true;
                        break;
                    }
                }
            }
            if (!hasPartnerStaged && toUnlock != null)
            {
                foreach (var kv in toUnlock)
                {
                    if (kv.Key != null && kv.Value != null && kv.Value.Count > 0
                        && !inst._ownership.CanControlHero(inst._net.LocalPeerId, kv.Key.ActorGuid, inst._getRules(), inst._net.IsPartnerConnected))
                    {
                        hasPartnerStaged = true;
                        break;
                    }
                }
            }

            if (hasPartnerStaged)
            {
                inst._pushToast("Сброс затрагивает навыки героя напарника — попросите напарника сбросить их!");
                return false;
            }

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "TrainerResetSkills"
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static bool TrainerPurchasePathPrefix(InnUpgradeSkillsBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            uint actorGuid = TrainerActiveActorGuidRef(__instance);
            inst.EnsureOwnershipLoaded();
            if (actorGuid != 0 && !inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Путь этого героя меняет его владелец!");
                return false;
            }

            GameObject selectedObj = TrainerSelectedPathObjRef(__instance);
            var pathsAdded = TrainerPathsAddedRef(__instance);
            if (selectedObj == null || pathsAdded == null || !pathsAdded.TryGetValue(selectedObj, out string pathId) || string.IsNullOrEmpty(pathId))
            {
                return true;
            }

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ActorGuid = actorGuid,
                ItemOrSkillId = "TrainerPurchasePath|" + pathId
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static void PostTrainerCommitPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;
            if (inst._net.IsHost)
            {
                inst._pendingHostRunValuePatchAt = Time.unscaledTime + 0.12f;
            }
        }

        private static bool StageCoachRepairClickPrefix(RunValueTransactionButtonBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var srcDef = RvTxButtonSourceRef(__instance);
            RunValueType rvt = srcDef?.Definition?.m_RunValueType;
            if (rvt == null) return true;

            string repairKey = null;
            if (rvt == RunValueType.STAGE_COACH_WHEELS) repairKey = "RepairStageCoachWheel";
            else if (rvt == RunValueType.STAGE_COACH_ARMOR) repairKey = "RepairStageCoachArmor";
            if (repairKey == null) return true;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = repairKey
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static void RunValuesSetValuePostfix(RunValueType runValueType)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected || !inst._net.IsHost) return;

            // Ignore RunValues initialization during save/scene loading transitions
            var gm = Singleton<GameModeMgr>.Instance;
            if (gm != null && gm.IsChangingState()) return;
            if (!ProfileCheckpointCoordinator.IsInPlayableCampaignMode(ProfileCheckpointCoordinator.GetCurrentGameMode())) return;

            if (runValueType == RunValueType.STAGE_COACH_WHEELS || runValueType == RunValueType.STAGE_COACH_ARMOR)
            {
                // Debounce long enough (0.55s) for Guest's RoadEventBhv.RunInteractionSequence coroutine to finish
                // BEFORE Host's authoritative SetValue soft patch lands (prevents double wheel/armor loss!).
                inst._pendingHostRunValuePatchAt = Time.unscaledTime + 0.55f;
            }
        }

        private static void HeroNameChangedPostfix(uint actorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected || actorGuid == 0) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            if (actor == null) return;
            string name = actor.ActorName;
            if (string.IsNullOrEmpty(name)) return;

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ActorGuid = actorGuid,
                ItemOrSkillId = "RenameHero|" + name
            }.Write);
        }

        private static void StageCoachNameCompletePostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;

            var gt = Singleton<GameTypeMgr>.Instance;
            var coach = gt != null ? GameStageCoachRef(gt) : null;
            string name = coach?.GetStageCoachName();
            if (string.IsNullOrEmpty(name)) return;

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "RenameCoach|" + name
            }.Write);
        }

        private static void HeroCosmeticsChangedPostfix(uint actorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected || actorGuid == 0) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            if (actor == null) return;

            string paletteId = actor.ActorPaletteId ?? string.Empty;
            string kitId = actor.ActorWeaponKitId ?? string.Empty;
            string skinId = actor.ActorSkinId ?? string.Empty;

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ActorGuid = actorGuid,
                ItemOrSkillId = $"SyncCosmetics|{paletteId}|{kitId}|{skinId}"
            }.Write);
        }

        private static bool EmbarkRelationshipBtnPrefix(EmbarkRelationshipBtnBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var buttons = UnityEngine.Object.FindObjectsOfType<EmbarkRelationshipBtnBhv>()
                .Where(b => b != null && b.isActiveAndEnabled)
                .OrderBy(b => b.transform.GetSiblingIndex())
                .ToArray();
            int idx = Array.IndexOf(buttons, __instance);
            if (idx < 0) idx = 0;

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                SlotIndex = idx,
                ItemOrSkillId = "EmbarkRelBtn"
            }, isEconomyAction: false, isEmbarkAction: false);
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

            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRun)
            {
                if (inst._net.IsGuest)
                {
                    inst._pushToast("Прервать Экспедицию может только Хост");
                    return false;
                }

                // Host confirmed ending/abandoning the run (Inn "End Expedition" -> CASH_OUT, or Pause menu -> ABANDONED).
                // Notify Guest so both enter the Candles Tally screen (GameOverScreenWidgetBhv) together.
                bool isInnCashOut = ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.INN
                    && UnityEngine.Object.FindObjectOfType<SubScreenInnEndRunBhv>() != null;
                inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = isInnCashOut ? "EndRunCashOut" : "AbandonRunConfirm",
                    BoolArg = true
                }.Write);
                return true;
            }

            if (type == CommonUiBhv.ConfirmationDialogType.InnEmbark)
            {
                CoopDiagLog.Write("CONFIRM_DIALOG_OUT", $"type=InnEmbark confirm=True isHost={inst._net.IsHost}");
                if (inst._net.IsHost)
                {
                    if (!inst._arbiter.TryClaim("close-sub:InnEmbarkConfirm", Time.unscaledTime, 2.0))
                    {
                        return false;
                    }
                    // Send AffinityManager + RNG BEFORE InnEmbarkConfirm so both roll identical Embark relationships!
                    inst._pendingGearPatchAt = -1f;
                    inst._pendingHostRunValuePatchAt = -1f;
                    inst._softResync.BroadcastAuthoritativeSoftPatch("pre-embark-sync");
                    inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                    {
                        SenderPeerId = SessionRules.HostPeerId,
                        IsRequestToHost = false,
                        ActionType = InnEconomyActionType.CloseSubScreen,
                        ItemOrSkillId = "InnEmbarkConfirm",
                        BoolArg = true
                    }.Write);
                    return true;
                }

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

            if (inst._net.IsHost)
            {
                if (!inst._arbiter.TryClaim("inn-embark", Time.unscaledTime, 2.0))
                {
                    return false;
                }

                // CRITICAL: Send Host's exact AffinityManager + RandomIdentifier.AFFINITY RNG BEFORE TriggerEmbark
                // on ReliableOrdered Channel 0 so Guest rolls the EXACT SAME relationships upon entering EMBARK!
                inst._pendingGearPatchAt = -1f;
                inst._pendingHostRunValuePatchAt = -1f;
                inst._softResync.BroadcastAuthoritativeSoftPatch("pre-embark-sync");

                inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = InnEconomyActionType.TriggerEmbark
                }.Write);
                return true;
            }

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.TriggerEmbark
            }, isEconomyAction: false, isEmbarkAction: true);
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

        // --- Mountain Boss Victory / Candles Tally / Outro Cinematic Sync ---

        private static bool UiScreenTryClosePrefix(UiScreenBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            if (__instance.ScreenState == UiScreenState.Closing || __instance.ScreenState == UiScreenState.Closed) return true;
            if (__instance.IsBlockingCloseAction || !__instance.IsAllowedToClose) return true;

            string syncKey = null;
            if (__instance.GetComponentInChildren<GameOverScreenWidgetBhv>(true) != null)
            {
                syncKey = "GameResultsContinue";
            }
            else if (__instance.GetComponentInChildren<DoomResetScreenWidgetBhv>(true) != null)
            {
                syncKey = "DoomResetContinue";
            }
            else if (__instance.GetComponentInChildren<TorchCompletionWidgetBhv>(true) != null)
            {
                syncKey = "TorchCompletionContinue";
            }

            if (syncKey == null) return true;

            CoopDiagLog.Write("RESULTS_CONTINUE_OUT", $"key={syncKey} isHost={inst._net.IsHost}");
            inst._log.LogInfo($"[InnSync] Нажата кнопка «Продолжить» ({syncKey}) — синхронизирую с напарником.");
            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = syncKey
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static void VideoEndCinematicPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;

            // Only sync skip/end if Host or allowed by FullSyncMode so both players reach GameResults together after Mountain Boss victory
            if (!inst._net.IsHost && !inst._getRules().CanTriggerKeyDecision(SessionRules.GuestPeerId)) return;

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = inst._net.IsGuest,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "SkipCinematic"
            }.Write);
        }

        private bool TryCloseGameResultsNow()
        {
            var widget = UnityEngine.Object.FindObjectOfType<GameOverScreenWidgetBhv>();
            if (widget == null) return false;

            UiScreenBhv screen = GameOverUiScreenRef(widget) ?? widget.GetComponentInParent<UiScreenBhv>();
            if (screen == null) return false;

            if (screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed) return true;
            if (screen.ScreenState != UiScreenState.Open) return false;
            if (screen.IsBlockingCloseAction || !screen.IsAllowedToClose) return false;

            _applyingRemote = true;
            try
            {
                screen.TryCloseScreen();
                bool closed = screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed;
                if (closed)
                {
                    _log.LogInfo("[InnSync] Применена команда «Продолжить» на экране итогов/свечек.");
                }
                return closed;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка закрытия экрана итогов/свечек: {ex.Message}");
                return false;
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private bool TryCloseWidgetScreenNow<TWidget>() where TWidget : MonoBehaviour
        {
            var widget = UnityEngine.Object.FindObjectOfType<TWidget>();
            if (widget == null) return false;

            UiScreenBhv screen = widget.GetComponentInParent<UiScreenBhv>();
            if (screen == null) return false;

            if (screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed) return true;
            if (screen.ScreenState != UiScreenState.Open) return false;
            if (screen.IsBlockingCloseAction || !screen.IsAllowedToClose) return false;

            _applyingRemote = true;
            try
            {
                screen.TryCloseScreen();
                return screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка закрытия экрана {typeof(TWidget).Name}: {ex.Message}");
                return false;
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void TrySkipCinematicNow()
        {
            try
            {
                if (!SingletonMonoBehaviour<VideoPlayerControllerBhv>.HasInstance(false)) return;
                var vp = SingletonMonoBehaviour<VideoPlayerControllerBhv>.Instance;
                if (vp == null) return;

                var tr = Traverse.Create(vp);
                if (tr.Field("m_currentVideoClipData").GetValue() == null) return;

                // Force vanilla VideoPlayerControllerBhv.Update() skip completion path so all callbacks (TriggerGameOver) fire cleanly
                tr.Field("m_isSkippable").SetValue(true);
                tr.Field("m_skipButtonDown").SetValue(true);
                tr.Field("m_skipButtonHoldTime").SetValue(2.0f);
                _log.LogInfo("[InnSync] Синхронно завершён финальный видеоролик по команде напарника.");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Предупреждение при пропуске видеоролика: {ex.Message}");
            }
        }

        private void ApplyRemoteRunEnd(bool isCashOut)
        {
            try
            {
                // First try confirming an already-open AbandonRun dialog if present
                foreach (var dlg in UnityEngine.Object.FindObjectsOfType<ConfirmationDialogBhv>())
                {
                    if (dlg == null || !dlg.isActiveAndEnabled) continue;
                    if (dlg.DialogType == CommonUiBhv.ConfirmationDialogType.AbandonRun)
                    {
                        AccessTools.Method(typeof(ConfirmationDialogBhv), "OnConfirmPressed")?.Invoke(dlg, null);
                        return;
                    }
                }

                // Otherwise trigger RunScoreManager directly so Guest enters the exact same Candles Tally screen
                if (SingletonMonoBehaviour<RunBhv>.HasInstance(false) && SingletonMonoBehaviour<RunBhv>.Instance != null)
                {
                    var rsm = SingletonMonoBehaviour<RunBhv>.Instance.RunScoreManager;
                    if (rsm != null && !rsm.IsGameOver())
                    {
                        rsm.SetGameOver(isCashOut ? GameOverReason.CASH_OUT : GameOverReason.ABANDON);
                        rsm.TriggerGameOver(skipTransition: false, abandoned: !isCashOut);
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка синхронного завершения экспедиции: {ex.Message}");
            }
        }

        // --- Authoritative Inn Food & Rest Item Sync ---

        private static bool RestItemLockStagedPrefix(RestWidgetBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            InventoryItemBhv staging = RestStagingItemRef(__instance);
            if (staging == null || staging.Item == null) return true;

            ItemDefinition itemDef = staging.Item.GetItemDefinition();
            if (itemDef == null) return true;

            string itemId = itemDef.m_id ?? string.Empty;
            int slotIndex = staging.ItemIndex;
            bool isPartyItem = RestIsPartyItemRef(__instance);

            var targets = RestStagingTargetsRef(__instance);
            var targetGuids = new List<uint>();
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var slot = targets[i];
                    if (slot != null)
                    {
                        uint g = slot.GetTargetActorGuid();
                        if (g != 0) targetGuids.Add(g);
                    }
                }
            }

            string preRngB64 = inst._net.IsHost ? CapturePreRngBase64() : string.Empty;
            var pkt = new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.UseInnItem,
                SlotIndex = slotIndex,
                ActorGuid = targetGuids.Count > 0 ? targetGuids[0] : 0u,
                TargetActorGuid = targetGuids.Count > 1 ? targetGuids[1] : 0u,
                BoolArg = isPartyItem,
                ItemOrSkillId = EncodeRestItemPayload(itemId, targetGuids.ToArray(), preRngB64)
            };

            bool proceed = inst.DispatchFirstWinsAction(pkt, isEconomyAction: true, isEmbarkAction: false);
            if (!proceed)
            {
                // Guest is waiting for Host's first-wins commit: clear drag/staging state cleanly so item doesn't stick to cursor
                try
                {
                    RestClearStagingMethod?.Invoke(__instance, null);
                }
                catch
                {
                }
            }
            return proceed;
        }

        private static void PostRestItemMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (inst._net.IsHost)
            {
                inst._pendingGearPatchAt = -1f;
                inst._softResync.BroadcastAuthoritativeSoftPatch($"inn-rest-{++inst._actionSeq}");
            }
        }

        private void ApplyRemoteRestItem(InnEconomyCommandPacket pkt, bool fromPartner)
        {
            ParseRestItemPayload(pkt.ItemOrSkillId, out string itemId, out uint[] targetGuids, out string preRngB64);

            // Apply Host's exact pre-RNG BEFORE applying item effects/random targeting so food buffs, disease rolls & affinity match bit-for-bit
            if (!string.IsNullOrEmpty(preRngB64))
            {
                ApplyPreRngBase64(preRngB64);
            }

            bool appliedViaWidget = false;
            var restWidget = UnityEngine.Object.FindObjectOfType<RestWidgetBhv>();
            if (restWidget != null && restWidget.isActiveAndEnabled)
            {
                var invItems = UnityEngine.Object.FindObjectsOfType<PlayerInventoryItemBhv>();
                PlayerInventoryItemBhv itemUi = invItems.FirstOrDefault(i => i != null && i.ItemIndex == pkt.SlotIndex && i.Item != null);
                if (itemUi == null && !string.IsNullOrEmpty(itemId))
                {
                    itemUi = invItems.FirstOrDefault(i => i != null && i.Item != null && string.Equals(i.Item.GetItemDefinition()?.m_id, itemId, StringComparison.OrdinalIgnoreCase));
                }

                if (itemUi != null)
                {
                    var heroSlots = RestHeroSlotsRef(restWidget);
                    var stagingTargets = RestStagingTargetsRef(restWidget);
                    if (heroSlots != null && stagingTargets != null)
                    {
                        stagingTargets.Clear();
                        if (targetGuids.Length > 0)
                        {
                            for (int i = 0; i < targetGuids.Length; i++)
                            {
                                uint g = targetGuids[i];
                                var slot = heroSlots.FirstOrDefault(s => s != null && s.GetTargetActorGuid() == g);
                                if (slot != null) stagingTargets.Add(slot);
                            }
                        }
                        else if (pkt.BoolArg)
                        {
                            foreach (var slot in heroSlots)
                            {
                                if (slot != null && slot.IsActive) stagingTargets.Add(slot);
                            }
                        }

                        if (stagingTargets.Count > 0 || pkt.BoolArg)
                        {
                            RestStagingItemRef(restWidget) = itemUi;
                            RestIsPartyItemRef(restWidget) = pkt.BoolArg;
                            RestLockStagedItemMethod?.Invoke(restWidget, null);
                            appliedViaWidget = true;
                        }
                    }
                }
            }

            if (!appliedViaWidget)
            {
                ApplyRemoteRestItemHeadless(pkt.SlotIndex, itemId, targetGuids, pkt.BoolArg, restWidget);
            }

            if (fromPartner)
            {
                _pushToast($"{_net.PartnerName} применил предмет в Трактире ({itemId})");
            }
        }

        private void ApplyRemoteRestItemHeadless(int slotIndex, string itemId, uint[] targetGuids, bool isPartyItem, RestWidgetBhv anyWidget)
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                var inv = gt != null ? GamePlayerInvRef(gt) : null;
                if (inv == null) return;

                IReadOnlyItemInstance itemInst = inv.GetItemOrDefault(slotIndex, null);
                int resolvedSlot = slotIndex;
                if (itemInst == null || (!string.IsNullOrEmpty(itemId) && !string.Equals(itemInst.GetItemDefinition()?.m_id, itemId, StringComparison.OrdinalIgnoreCase)))
                {
                    var allItems = inv.GetItems();
                    for (int i = 0; i < allItems.Count; i++)
                    {
                        if (allItems[i] != null && string.Equals(allItems[i].GetItemDefinition()?.m_id, itemId, StringComparison.OrdinalIgnoreCase))
                        {
                            itemInst = allItems[i];
                            resolvedSlot = i;
                            break;
                        }
                    }
                }

                ItemDefinition itemDef = itemInst?.GetItemDefinition();
                if (itemDef == null) return;

                var party = SoftJsonResyncService.GetPartyActors();
                var targets = new List<ActorInstance>();
                if (targetGuids != null && targetGuids.Length > 0)
                {
                    for (int i = 0; i < targetGuids.Length; i++)
                    {
                        uint g = targetGuids[i];
                        var a = party.FirstOrDefault(p => p != null && p.ActorGuid == g);
                        if (a != null) targets.Add(a);
                    }
                }
                else if (isPartyItem)
                {
                    foreach (var p in party)
                    {
                        if (p != null) targets.Add(p);
                    }
                }

                if (itemDef.m_isRandomTarget && targets.Count > itemDef.m_numberOfTargets)
                {
                    ListUtils.Randomize(targets, RandomIdentifier.INN);
                    targets.RemoveRange(itemDef.m_numberOfTargets, targets.Count - itemDef.m_numberOfTargets);
                }

                if (RestApplyEffects7Method != null)
                {
                    RestWidgetBhv targetObj = anyWidget ?? Resources.FindObjectsOfTypeAll<RestWidgetBhv>().FirstOrDefault();
                    if (targetObj != null)
                    {
                        foreach (var actor in targets)
                        {
                            var actorDataEffects = actor.ActorData.GetDataContainerSum<ActorDataEffects>();
                            RestApplyEffects7Method.Invoke(targetObj, new object[]
                            {
                                actor, actor, itemDef, itemDef.GetEffects(), itemDef.GetApplyLimitEffects(), itemDef.m_effectApplyLimit, actorDataEffects
                            });
                        }

                        for (int i = 0; i < targets.Count; i++)
                        {
                            for (int j = 0; j < targets.Count; j++)
                            {
                                if (i == j) continue;
                                RestApplyEffects7Method.Invoke(targetObj, new object[]
                                {
                                    targets[i], targets[j], itemDef, itemDef.GetCombinationEffects(), itemDef.GetCombinationApplyLimitEffects(), itemDef.m_combinationEffectApplyLimit, null
                                });
                            }
                        }

                        foreach (var actor in party)
                        {
                            if (actor == null) continue;
                            RestApplyEffects7Method.Invoke(targetObj, new object[]
                            {
                                actor, actor, itemDef, itemDef.GetPartyEffects(), itemDef.GetPartyApplyLimitEffects(), itemDef.m_partyEffectApplyLimit, null
                            });
                        }
                    }
                }

                foreach (var actor in targets)
                {
                    actor.RecordItemUseHistory(itemDef);
                    EventRestItemApplied.Trigger(actor.ActorGuid, itemDef.ToString());
                }

                EventInventoryItemConsumed.Trigger(inv, itemDef);
                if (itemInst.IsConsumable())
                {
                    inv.RemoveSingleItemAt(resolvedSlot);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка фонового применения предмета в Трактире ({itemId}): {ex.Message}");
            }
        }

        private static string EncodeRestItemPayload(string itemId, uint[] targetGuids, string preRngB64)
        {
            string guidsCsv = targetGuids != null && targetGuids.Length > 0
                ? string.Join(",", targetGuids)
                : string.Empty;
            return $"{itemId ?? string.Empty}|{guidsCsv}|{preRngB64 ?? string.Empty}";
        }

        private static void ParseRestItemPayload(string raw, out string itemId, out uint[] targetGuids, out string preRngB64)
        {
            itemId = string.Empty;
            targetGuids = Array.Empty<uint>();
            preRngB64 = string.Empty;
            if (string.IsNullOrEmpty(raw)) return;

            string[] parts = raw.Split(new[] { '|' }, 3);
            itemId = parts.Length > 0 ? parts[0] : string.Empty;
            if (parts.Length > 1 && !string.IsNullOrEmpty(parts[1]))
            {
                string[] gStrs = parts[1].Split(',');
                var list = new List<uint>(gStrs.Length);
                for (int i = 0; i < gStrs.Length; i++)
                {
                    if (uint.TryParse(gStrs[i], out uint g) && g != 0) list.Add(g);
                }
                targetGuids = list.ToArray();
            }
            if (parts.Length > 2)
            {
                preRngB64 = parts[2];
            }
        }

        private static string CapturePreRngBase64()
        {
            try
            {
                JObject rngObj = SoftJsonResyncService.CaptureRandomContainersJson();
                byte[] comp = SaveArchiveBundler.CompressUtf8(rngObj.ToString(Newtonsoft.Json.Formatting.None));
                return Convert.ToBase64String(comp);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void ApplyPreRngBase64(string rngB64)
        {
            if (string.IsNullOrEmpty(rngB64)) return;
            try
            {
                byte[] comp = Convert.FromBase64String(rngB64);
                string json = SaveArchiveBundler.DecompressUtf8(comp);
                if (!string.IsNullOrEmpty(json))
                {
                    SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(json));
                }
            }
            catch
            {
            }
        }

        private void EnsureOwnershipLoaded()
        {
            if (_ownership.Map.Count == 0)
            {
                var partyGuids = SoftJsonResyncService.GetPartyActors().Select(a => a.ActorGuid).ToArray();
                if (partyGuids.Length > 0)
                {
                    if (Dd2RadminCoopRuntime.Instance != null)
                    {
                        Dd2RadminCoopRuntime.Instance.ReconcileOwnershipWithActiveParty(forceBroadcast: false, explicitGuids: partyGuids);
                    }
                    else
                    {
                        _ownership.ReconcileWithParty(partyGuids);
                    }
                }
            }
        }

        private static ActorInstance FindActorByGuid(uint actorGuid)
        {
            if (actorGuid == 0) return null;
            if (SingletonMonoBehaviour<Library<uint, ActorInstance>>.HasInstance(false)
                && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance != null
                && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance.TryGetLibraryElement(actorGuid, out ActorInstance libActor)
                && libActor != null)
            {
                return libActor;
            }
            return SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a != null && a.ActorGuid == actorGuid);
        }

        private void ApplyRemoteTrainerSkillUpgrade(uint actorGuid, string skillId, bool fromPartner)
        {
            if (actorGuid == 0 || string.IsNullOrEmpty(skillId)) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            bool applied = false;

            if (screen != null && screen.isActiveAndEnabled && TrainerActiveActorGuidRef(screen) == actorGuid)
            {
                var skillSel = TrainerSkillSelectionRef(screen);
                SkillButtonBhv skillBtn = skillSel != null ? skillSel.GetSkillButton(skillId) : null;
                var upgBtn = skillBtn != null ? skillBtn.GetComponent<UpgradeSkillButton>() : null;
                if (upgBtn == null)
                {
                    upgBtn = UnityEngine.Object.FindObjectsOfType<UpgradeSkillButton>()
                        .FirstOrDefault(b => b != null && b.isActiveAndEnabled
                            && Traverse.Create(b).Property("ActorInstance").GetValue<ActorInstance>()?.ActorGuid == actorGuid
                            && string.Equals(Traverse.Create(b).Field("m_SkillId").GetValue<string>(), skillId, StringComparison.OrdinalIgnoreCase));
                }

                if (upgBtn != null && UpgradeSkillButtonUpgradeMethod != null)
                {
                    UpgradeSkillButtonUpgradeMethod.Invoke(upgBtn, null);
                    try { upgBtn.Refresh(); } catch { }
                    applied = true;
                }
            }

            if (!applied && actor != null)
            {
                var anyScreen = screen ?? Resources.FindObjectsOfTypeAll<InnUpgradeSkillsBhv>()
                    .FirstOrDefault(s => s != null && s.gameObject.scene.IsValid());
                if (anyScreen != null && TrainerTrySelectSkillMethod != null)
                {
                    TrainerTrySelectSkillMethod.Invoke(anyScreen, new object[] { actor, skillId });
                    TrainerUpdatePointLabelMethod?.Invoke(anyScreen, null);
                    try { EventUpdatePlayerCurrency.Trigger(); } catch { }
                    applied = true;
                }
            }

            if (fromPartner && applied)
            {
                _pushToast($"{_net.PartnerName} улучшил навык: {skillId}");
            }
        }

        private void ApplyRemoteTrainerReset(bool fromPartner)
        {
            var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            if (screen != null)
            {
                TrainerOnResetPressedMethod?.Invoke(screen, null);
                if (fromPartner)
                {
                    _pushToast($"{_net.PartnerName} сбросил выбранные улучшения навыков");
                }
            }
        }

        private void ApplyRemoteTrainerPurchasePath(uint actorGuid, string pathId, bool fromPartner)
        {
            if (string.IsNullOrEmpty(pathId)) return;

            var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
            bool applied = false;
            if (screen != null && screen.isActiveAndEnabled && TrainerActiveActorGuidRef(screen) == actorGuid)
            {
                var pathsAdded = TrainerPathsAddedRef(screen);
                if (pathsAdded != null)
                {
                    foreach (var kv in pathsAdded)
                    {
                        if (kv.Key != null && string.Equals(kv.Value, pathId, StringComparison.OrdinalIgnoreCase))
                        {
                            TrainerSelectPathMethod?.Invoke(screen, new object[] { kv.Key });
                            TrainerPurchasePathMethod?.Invoke(screen, null);
                            applied = true;
                            break;
                        }
                    }
                }
            }

            if (!applied && actorGuid != 0)
            {
                ActorInstance actor = FindActorByGuid(actorGuid);
                if (actor != null
                    && SingletonMonoBehaviour<Library<string, ActorDataPath>>.HasInstance(false)
                    && SingletonMonoBehaviour<Library<string, ActorDataPath>>.Instance != null
                    && SingletonMonoBehaviour<Library<string, ActorDataPath>>.Instance.TryGetLibraryElement(pathId, out ActorDataPath pathDef)
                    && pathDef != null)
                {
                    actor.SetActorPath(pathDef, true);
                    actor.RefreshStats();
                    applied = true;
                }
            }

            if (applied)
            {
                foreach (var sheet in UnityEngine.Object.FindObjectsOfType<CharacterSheetUiBhv>())
                {
                    if (sheet != null && sheet.isActiveAndEnabled && sheet.ActorGuid == actorGuid)
                    {
                        try { AccessTools.Method(typeof(CharacterSheetUiBhv), "PopulateSheet")?.Invoke(sheet, null); } catch { }
                    }
                }
                foreach (var sel in UnityEngine.Object.FindObjectsOfType<SkillSelectionBhv>())
                {
                    if (sel != null && sel.isActiveAndEnabled)
                    {
                        try { sel.RefreshButtons(); } catch { }
                    }
                }
            }

            if (fromPartner && applied)
            {
                _pushToast($"{_net.PartnerName} сменил Путь героя ({pathId})");
            }
        }

        private void ApplyRemoteStageCoachRepair(bool isWheel, bool fromPartner)
        {
            RunValueType targetType = isWheel ? RunValueType.STAGE_COACH_WHEELS : RunValueType.STAGE_COACH_ARMOR;
            bool clicked = false;
            foreach (var btn in UnityEngine.Object.FindObjectsOfType<RunValueTransactionButtonBhv>())
            {
                if (btn == null || !btn.isActiveAndEnabled) continue;
                var src = RvTxButtonSourceRef(btn);
                if (src?.Definition?.m_RunValueType == targetType)
                {
                    btn.OnClick();
                    clicked = true;
                    break;
                }
            }

            if (fromPartner && clicked)
            {
                _pushToast(isWheel
                    ? $"{_net.PartnerName} починил колесо дилижанса"
                    : $"{_net.PartnerName} починил броню дилижанса");
            }
        }

        private void ApplyRemoteEmbarkRelationshipButton(int buttonIndex)
        {
            var buttons = UnityEngine.Object.FindObjectsOfType<EmbarkRelationshipBtnBhv>()
                .Where(b => b != null && b.isActiveAndEnabled)
                .OrderBy(b => b.transform.GetSiblingIndex())
                .ToArray();
            if (buttonIndex >= 0 && buttonIndex < buttons.Length)
            {
                buttons[buttonIndex].OnRelationshipButtonPressed();
            }
        }

        private void ApplyRemoteHeroRename(uint actorGuid, string newName)
        {
            if (actorGuid == 0 || string.IsNullOrEmpty(newName)) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            if (actor == null) return;

            actor.SetActorName(newName);
            EventHeroNameChanged.Trigger(actorGuid);

            foreach (var titleUi in UnityEngine.Object.FindObjectsOfType<CharacterSheetActorTitleUiBhv>())
            {
                if (titleUi == null || !titleUi.isActiveAndEnabled) continue;
                var uiActor = Traverse.Create(titleUi).Field("m_actorInstance").GetValue<ActorInstance>();
                if (uiActor != null && uiActor.ActorGuid == actorGuid)
                {
                    var field = Traverse.Create(titleUi).Field("m_nameInputField").GetValue<TMP_InputField>();
                    if (field != null) field.text = newName;
                    Traverse.Create(titleUi).Field("m_lastValidName").SetValue(newName);
                }
            }

            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs != null && hs.isActiveAndEnabled && hs.GetSpawnedActorGuid() == actorGuid)
            {
                var field = Traverse.Create(hs).Field("m_textInput").GetValue<TMP_InputField>();
                if (field != null) field.text = newName;
                Traverse.Create(hs).Field("m_lastValidName").SetValue(newName);
            }
        }

        private void ApplyRemoteStageCoachRename(string newName)
        {
            if (string.IsNullOrEmpty(newName)) return;

            var gt = Singleton<GameTypeMgr>.Instance;
            var coach = gt != null ? GameStageCoachRef(gt) : null;
            coach?.SetStageCoachName(newName);

            foreach (var scUi in UnityEngine.Object.FindObjectsOfType<StageCoachConfigUiBhv>())
            {
                if (scUi == null || !scUi.isActiveAndEnabled) continue;
                var field = Traverse.Create(scUi).Field("m_coachNameInputLabel").GetValue<TMP_InputField>();
                if (field != null) field.text = newName;
                Traverse.Create(scUi).Field("m_lastValidName").SetValue(newName);
            }
        }

        private void ApplyRemoteHeroCosmetics(uint actorGuid, string payload)
        {
            if (actorGuid == 0 || payload == null) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            if (actor == null) return;

            string[] parts = payload.Split('|');
            string paletteId = parts.Length > 0 ? parts[0] : string.Empty;
            string kitId = parts.Length > 1 ? parts[1] : string.Empty;
            string skinId = parts.Length > 2 ? parts[2] : string.Empty;

            try
            {
                var tr = Traverse.Create(actor);
                tr.Field("m_ActorPaletteId").SetValue(string.IsNullOrEmpty(paletteId) ? null : paletteId);
                tr.Field("m_ActorWeaponKitId").SetValue(string.IsNullOrEmpty(kitId) ? null : kitId);
                tr.Field("m_ActorSkinId").SetValue(string.IsNullOrEmpty(skinId) ? null : skinId);

                foreach (var bhv in UnityEngine.Object.FindObjectsOfType<ActorBhv>())
                {
                    if (bhv == null || !bhv.isActiveAndEnabled) continue;
                    if (bhv.GetActorGuid() == actorGuid)
                    {
                        try { bhv.RefreshCosmetics(); } catch { }
                    }
                }

                foreach (var cosUi in UnityEngine.Object.FindObjectsOfType<CharacterSheetCosmeticsBhv>())
                {
                    if (cosUi == null || !cosUi.isActiveAndEnabled) continue;
                    try
                    {
                        AccessTools.Method(typeof(CharacterSheetCosmeticsBhv), "UpdateToggleStates")?.Invoke(cosUi, new object[] { actor });
                    }
                    catch
                    {
                    }
                }

                EventActorChangedCosmetics.Trigger(actorGuid);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[InnSync] Ошибка синхронизации косметики героя {actorGuid}: {ex.Message}");
            }
        }
    }
}
