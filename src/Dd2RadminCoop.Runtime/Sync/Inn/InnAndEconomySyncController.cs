using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Campaign;
using Assets.Code.Cost;
using Assets.Code.Game;
using Assets.Code.Game.Events;
using Assets.Code.Inn;
using Assets.Code.Inn.Events;
using Assets.Code.Inn.Presentation;
using Assets.Code.Item;
using Assets.Code.Item.Events;
using Assets.Code.Library;
using Assets.Code.Math;
using Assets.Code.Quirk;
using Assets.Code.Rules;
using Assets.Code.Run;
using Assets.Code.Skill;
using Assets.Code.Skill.Events;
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
using Dd2RadminCoop.Core.Localization;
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

        private static readonly AccessTools.FieldRef<LootInventoryWidgetBhv, LootInventoryItemContainerBhv> LootWidgetContainerRef =
            AccessTools.FieldRefAccess<LootInventoryWidgetBhv, LootInventoryItemContainerBhv>("m_itemContainerBhv");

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

        private static readonly MethodInfo TrainerRefreshResetButtonMethod =
            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "RefreshResetButton");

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

        private int _applyingRemoteDepth;
        private bool _applyingRemote => _applyingRemoteDepth > 0;
        private int _actionSeq;
        private float _pendingGearPatchAt = -1f;
        private float _pendingHostRunValuePatchAt = -1f;
        private float _lastTrainerCommitSentAt = -1f;
        private IReadOnlyItemInstance[] _pendingHostLootItems;
        private float _pendingHostLootAt = -1f;

        // Mutual confirmation dialog for Inn "Забрать надежду" (SubScreenInnEndRunBhv.OnEndRun)
        private enum CollectHopePromptState
        {
            None = 0,
            LocalWaiting = 1,
            PartnerProposed = 2
        }

        private CollectHopePromptState _collectHopeState = CollectHopePromptState.None;
        private Texture2D _hopeDimTex;
        private Texture2D _hopePanelTex;
        private Texture2D _hopeBtnTex;
        private Texture2D _hopeBtnHoverTex;
        private Texture2D _hopeAcceptTex;
        private Texture2D _hopeAcceptHoverTex;
        private GUIStyle _hopePanelStyle;
        private GUIStyle _hopeTitleStyle;
        private GUIStyle _hopeBodyStyle;
        private GUIStyle _hopeBtnStyle;
        private GUIStyle _hopeAcceptBtnStyle;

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
        private float _pendingAutoConfirmInnEmbarkUntil = -1f;
        private StoryChoicesSyncPacket _lastHostStoryChoicesPacket;
        private UnityEngine.Object _cachedStoryBhv;
        private float _nextStoryCheckTime;
        private float _nextPendingRetryAt;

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

            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedMinorHealButton", prefix: nameof(HospitalMinorHealPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedFullHealButton", prefix: nameof(HospitalFullHealPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedDiseaseBuyButton", prefix: nameof(HospitalCureDiseasePrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksLockButton", prefix: nameof(HospitalLockQuirkPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(HospitalScreenBhv), "HandleOnClickedQuirksRemoveButton", prefix: nameof(HospitalRemoveQuirkPrefix), postfix: nameof(PostEconomyMutationPostfix));

            // Equipment (Ownership+AFK protection for hero trinkets/combat items + Peer gear sync via SoftJsonResyncService)
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(GearInputPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "TryAutoTransferTrinket", prefix: nameof(PlayerBagToHeroTransferPrefix));
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "TryAutoTransferCombatItem", prefix: nameof(PlayerBagToHeroTransferPrefix));
            PatchIfFound(harmony, typeof(TrinketInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(HeroSlotAutoTransferPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(CombatInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(HeroSlotAutoTransferPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(InventoryItemBhv), "Swap", prefix: nameof(GearSwapPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnDiscardItem", postfix: nameof(PostGearMutationPostfix));
            // Inn Food & Rest Items (Host-authoritative command + pre-RNG + soft patch so food buffs & affinity match 100%)
            PatchIfFound(harmony, typeof(RestWidgetBhv), "LockStagedItem", prefix: nameof(RestItemLockStagedPrefix), postfix: nameof(PostRestItemMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "SwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSafeSwapItems", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "DoSwapFromWithMaxQty", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "AddItemToSlot", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveSingleItemAt", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchAllOverloads(harmony, typeof(ItemInventory), "RemoveItemAt", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchIfFound(harmony, typeof(Assets.Code.Game.StageCoach.StageCoach), "SelectNextStageCoachSkin", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchIfFound(harmony, typeof(Assets.Code.Game.StageCoach.StageCoach), "SelectPreviousStageCoachSkin", postfix: nameof(PostInventoryDataMutationPostfix));
            PatchIfFound(harmony, typeof(Assets.Code.Game.StageCoach.StageCoach), "SetStageCoachName", postfix: nameof(PostInventoryDataMutationPostfix));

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
            PatchIfFound(harmony, typeof(CommonUiBhv), "ShowLoot", prefix: nameof(CommonUiShowLootPrefix));
            PatchIfFound(harmony, typeof(SubScreenBiomeResultsBhv), "HandleContinueButton", prefix: nameof(BiomeResultsContinuePrefix));
            PatchIfFound(harmony, typeof(SubScreenBiomeChoiceBhv), "OnBiomeChoiceClick", prefix: nameof(BiomeChoiceClickPrefix));

            // Mountain Boss Victory / Candles Tally Continue button (GameOverScreenWidgetBhv, DoomResetScreenWidgetBhv, TorchCompletionWidgetBhv) & Outro Cinematic Skip
            PatchIfFound(harmony, typeof(UiScreenBhv), "TryCloseScreen", prefix: nameof(UiScreenTryClosePrefix));
            PatchIfFound(harmony, typeof(VideoPlayerControllerBhv), "OnEndCinematic", postfix: nameof(VideoEndCinematicPostfix));

            // Safe ConfirmationDialog filter (prevents index=5 AbandonRunExitGame IMainInstaller crash!)
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnConfirmPressed", prefix: nameof(SafeConfirmationConfirmPrefix));
            PatchIfFound(harmony, typeof(ConfirmationDialogBhv), "OnDeclinePressed", prefix: nameof(SafeConfirmationDeclinePrefix));
            PatchIfFound(harmony, typeof(SubScreenInnEndRunBhv), "OnEndRun", prefix: nameof(InnEndRunCollectHopePrefix));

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
                    _log.LogWarning(ModLoc.T(
                        $"[InnSync] Failed to patch {t.Name}.{method}: {ex.Message}",
                        $"[InnSync] Не удалось пропатчить {t.Name}.{method}: {ex.Message}"));
                }
            }
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
        {
            if (t == null) return;
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Method {t.Name}.{method} not found.",
                    $"[InnSync] Метод {t.Name}.{method} не найден."));
                return;
            }
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), postfix) : null);
        }

        public void Reset()
        {
            _pendingStoryChoices = null;
            _storyChoicesAppliedForCurrentStory = false;
            _guestWaitingStoryChoicesSince = -1f;
            _pendingStorySelection = null;
            _pendingStorySelectionQueuedAt = 0f;
            _pendingEnterNodeInteractUntil = -1f;
            _pendingGameResultsContinueUntil = -1f;
            _pendingDoomResetContinueUntil = -1f;
            _pendingTorchCompletionContinueUntil = -1f;
            _pendingAutoConfirmInnEmbarkUntil = -1f;
            _pendingGearPatchAt = -1f;
            _pendingHostRunValuePatchAt = -1f;
            _pendingHostLootItems = null;
            _pendingHostLootAt = -1f;
            _collectHopeState = CollectHopePromptState.None;
            _lastHostStoryChoicesPacket = null;
            _cachedStoryBhv = null;
            _nextStoryCheckTime = 0f;
        }

        public void OnModeChanged(GameModeType newMode)
        {
            _pendingStoryChoices = null;
            _storyChoicesAppliedForCurrentStory = false;
            _guestWaitingStoryChoicesSince = -1f;
            _pendingStorySelection = null;
            _pendingEnterNodeInteractUntil = -1f;
            _pendingAutoConfirmInnEmbarkUntil = -1f;
            if (newMode != GameModeType.DRIVING && newMode != GameModeType.LOADING && newMode != GameModeType.RESULTS)
            {
                _pendingGameResultsContinueUntil = -1f;
                _pendingDoomResetContinueUntil = -1f;
                _pendingTorchCompletionContinueUntil = -1f;
            }
            _lastHostStoryChoicesPacket = null;
            _pendingGearPatchAt = -1f;
            _pendingHostRunValuePatchAt = -1f;
            _pendingHostLootItems = null;
            _pendingHostLootAt = -1f;
            if (newMode != GameModeType.INN)
            {
                _collectHopeState = CollectHopePromptState.None;
            }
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
                _pendingHostLootItems = null;
                _pendingHostLootAt = -1f;
                _collectHopeState = CollectHopePromptState.None;
                return;
            }

            bool retryTickDue = Time.unscaledTime >= _nextPendingRetryAt;
            if (retryTickDue)
            {
                _nextPendingRetryAt = Time.unscaledTime + 0.2f;
            }

            if (retryTickDue && _pendingEnterNodeInteractUntil > 0f)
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

            if (retryTickDue && _pendingGameResultsContinueUntil > 0f)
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

            if (retryTickDue && _pendingDoomResetContinueUntil > 0f)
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

            if (retryTickDue && _pendingTorchCompletionContinueUntil > 0f)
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

            if (retryTickDue && _pendingAutoConfirmInnEmbarkUntil > 0f)
            {
                if (Time.unscaledTime > _pendingAutoConfirmInnEmbarkUntil)
                {
                    _pendingAutoConfirmInnEmbarkUntil = -1f;
                }
                else if (TryConfirmOpenInnEmbarkDialog())
                {
                    _pendingAutoConfirmInnEmbarkUntil = -1f;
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
            if (retryTickDue && _pendingStorySelection != null)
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
            _log.LogInfo(ModLoc.T(
                $"[InnSync] Received Host exact story choices ({pkt.ActorGuids?.Length ?? 0} heroes).",
                $"[InnSync] Получены точные варианты события Хоста ({pkt.ActorGuids?.Length ?? 0} героев)."));
            // If Guest is still sitting on the big node title button (e.g. after checkpoint catch-up), enter the story node automatically.
            if (pkt.ActorGuids != null && pkt.ActorGuids.Length > 0)
            {
                TryTriggerEnterNodeInteractNow();
            }
        }

        public bool IsStoryCurrentlyRunning()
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

            if (_net.IsHost)
            {
                if (pkt.IsRequestToHost)
                {
                    HandleGuestRequestOnHost(pkt);
                    return;
                }

                string sub = pkt.ItemOrSkillId ?? string.Empty;
                bool isAllowedPeerSignal = pkt.ActionType == InnEconomyActionType.CloseSubScreen
                    && (sub == "CollectHopePropose"
                        || sub == "CollectHopeApprove"
                        || sub == "CollectHopeDecline"
                        || sub == "CollectHopeCancel"
                        || sub == "HeroStoryContinue"
                        || sub.StartsWith("RenameHero|", StringComparison.Ordinal)
                        || sub.StartsWith("RenameCoach|", StringComparison.Ordinal)
                        || sub.StartsWith("SyncCosmetics|", StringComparison.Ordinal));
                if (!isAllowedPeerSignal)
                {
                    _log.LogWarning(ModLoc.T(
                        $"[InnSync] Rejected packet {pkt.ActionType} ('{sub}') from Guest with IsRequestToHost=false.",
                        $"[InnSync] Отклонён пакет {pkt.ActionType} ('{sub}') от Гостя с IsRequestToHost=false."));
                    return;
                }

                if ((sub.StartsWith("RenameHero|", StringComparison.Ordinal) || sub.StartsWith("SyncCosmetics|", StringComparison.Ordinal))
                    && pkt.ActorGuid != 0)
                {
                    EnsureOwnershipLoaded();
                    if (!_ownership.CanControlHero(SessionRules.GuestPeerId, pkt.ActorGuid, _getRules(), _net.IsPartnerConnected))
                    {
                        _log.LogWarning(ModLoc.T(
                            $"[InnSync] Rejected Guest attempt to modify non-owned hero {pkt.ActorGuid} ('{sub}').",
                            $"[InnSync] Отклонена попытка Гостя изменить чужого героя {pkt.ActorGuid} ('{sub}')."));
                        return;
                    }
                }
                if (sub == "HeroStoryContinue" && _combatAndShrine.ActiveShrineOwnerPeerId.HasValue)
                {
                    byte owner = _combatAndShrine.ActiveShrineOwnerPeerId.Value;
                    var rules = _getRules();
                    if (owner != SessionRules.GuestPeerId && !(owner == SessionRules.HostPeerId && rules.HostAfkDelegated))
                    {
                        _log.LogWarning(ModLoc.T(
                            "[InnSync] Rejected HeroStoryContinue from non-owner of Shrine.",
                            "[InnSync] Отклонён HeroStoryContinue от не-владельца Святилища."));
                        return;
                    }
                }
            }

            ExecuteCommandLocally(pkt);
        }

        public void ApplyIncomingHospitalCommand(HospitalServicePacket pkt)
        {
            if (pkt == null) return;

            if (_net.IsHost)
            {
                if (!pkt.IsRequestToHost)
                {
                    _log.LogWarning(ModLoc.T(
                        "[InnSync] Rejected Hospital packet from Guest with IsRequestToHost=false.",
                        "[InnSync] Отклонён пакет Госпиталя от Гостя с IsRequestToHost=false."));
                    return;
                }

                EnsureOwnershipLoaded();
                if (pkt.ActorGuid != 0 && !_ownership.CanControlHero(SessionRules.GuestPeerId, pkt.ActorGuid, _getRules(), _net.IsPartnerConnected))
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                        "Only this hero's owner can heal/change quirks!",
                        "Лечить/менять черты этого героя может только его владелец!")));
                    return;
                }

                string key = $"hospital:{pkt.Kind}:{pkt.ActorGuid}:{pkt.QuirkId}";
                if (!_arbiter.TryClaim(key, Time.unscaledTime, 0.8))
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                        "This Hospital service has already been applied",
                        "Эта услуга Госпиталя уже применена")));
                    return;
                }

                ExecuteHospitalServiceLocally(pkt);
                _net.SendReliable(PacketType.HospitalServiceCommand, new HospitalServicePacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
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

            if (isEmbarkAction && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                    "Wait for your partner to finish loading before embarking",
                    "Дождитесь загрузки напарника перед выездом")));
                return;
            }

            if (!isEconomyAction)
            {
                bool allowed = isEmbarkAction
                    ? rules.CanTriggerEmbark(SessionRules.GuestPeerId)
                    : rules.CanTriggerKeyDecision(SessionRules.GuestPeerId);

                if (!allowed)
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                        "Only the Host makes key decisions in this mode",
                        "В текущем режиме ключевые решения принимает Хост")));
                    return;
                }
            }

            if (req.ActionType == InnEconomyActionType.UpgradeHeroSkill
                || req.ActionType == InnEconomyActionType.UnlockHeroSkill
                || (req.ActionType == InnEconomyActionType.CloseSubScreen && subKey.StartsWith("TrainerPurchasePath|", StringComparison.Ordinal))
                || (req.ActionType == InnEconomyActionType.CloseSubScreen && subKey == "TrainerResetSkills"))
            {
                EnsureOwnershipLoaded();
                if (req.ActorGuid != 0 && !_ownership.CanControlHero(SessionRules.GuestPeerId, req.ActorGuid, _getRules(), _net.IsPartnerConnected))
                {
                    _log.LogWarning(ModLoc.T(
                        $"[InnSync] Rejected Guest request for non-owned hero ({req.ActionType}/{subKey}, actor={req.ActorGuid}).",
                        $"[InnSync] Отклонён запрос Гостя на управление чужим героем ({req.ActionType}/{subKey}, actor={req.ActorGuid})."));
                    return;
                }
            }

            string claimKey = BuildClaimKey(req);
            double ttl = isEmbarkAction ? 2.0 : 0.75;
            if (!_arbiter.TryClaim(claimKey, now, ttl))
            {
                _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                    "Your partner already performed this action",
                    "Напарник уже выполнил это действие")));
                return;
            }

            // CRITICAL: Before entering EMBARK (where AffinityManager rolls relationships using RandomIdentifier.AFFINITY)
            // or entering a road node (Cache / Story / Study / Oasis where Loot/Story rolls RNG),
            // send Host's exact state + RNG bundle FIRST on ReliableOrdered Channel 0!
            if (isEmbarkAction || (req.ActionType == InnEconomyActionType.CloseSubScreen && subKey == "EnterNodeInteract"))
            {
                _pendingGearPatchAt = -1f;
                _pendingHostRunValuePatchAt = -1f;
                _softResync.BroadcastAuthoritativeSoftPatch(isEmbarkAction ? "pre-embark-sync" : "pre-enter-node");
            }

            string commitItemOrSkillId = req.ItemOrSkillId;
            if (req.ActionType == InnEconomyActionType.UseInnItem)
            {
                // Capture Host's exact pre-RNG BEFORE applying the Inn/Food item so Guest rolls identical random targets/chances/affinity
                string preRngB64 = CapturePreRngBase64();
                ParseRestItemPayload(req.ItemOrSkillId, out string itemId, out uint[] targetGuids, out _);
                commitItemOrSkillId = EncodeRestItemPayload(itemId, targetGuids, preRngB64);
            }

            if (req.ActionType == InnEconomyActionType.CloseSubScreen && subKey == "EnterNodeInteract")
            {
                // CRITICAL: Only commit EnterNodeInteract to Guest if Host actually entered (or is already inside) the node!
                // Otherwise Guest enters Altar/Node alone while Host stays outside in DRIVING.
                if (!TryTriggerEnterNodeInteractNow())
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                        "Wait a second — Host is not at the node entrance yet",
                        "Подождите секунду — Хост ещё не у входа в точку")));
                    return;
                }
            }
            else if (!ExecuteCommandLocally(req))
            {
                _log.LogInfo(ModLoc.T(
                    $"[InnSync] Guest command {req.ActionType} ({subKey}) did not execute on Host — commit not broadcast.",
                    $"[InnSync] Команда Гостя {req.ActionType} ({subKey}) не выполнилась на Хосте — commit не рассылается."));
                return;
            }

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

        private bool ExecuteCommandLocally(InnEconomyCommandPacket pkt)
        {
            _applyingRemoteDepth++;
            try
            {
                bool fromPartner = pkt.SenderPeerId != _net.LocalPeerId;
                bool succeeded = true;
                switch (pkt.ActionType)
                {
                    case InnEconomyActionType.BuyStoreItem:
                    {
                        var stock = UnityEngine.Object.FindObjectsOfType<StoreInventoryItemBhv>()
                            .FirstOrDefault(s => s != null && s.ItemIndex == pkt.SlotIndex);
                        if (stock != null)
                        {
                            stock.OnTryBuyItem();
                        }
                        else
                        {
                            succeeded = ApplyRemoteStoreBuyHeadless(pkt.SlotIndex, pkt.ItemOrSkillId);
                        }
                        if (fromPartner && succeeded) _pushToast(ModLoc.T(
                            $"{_net.PartnerName} bought an item at the Store ({pkt.ItemOrSkillId})",
                            $"{_net.PartnerName} купил предмет в Лавке ({pkt.ItemOrSkillId})"));
                        break;
                    }

                    case InnEconomyActionType.UseInnItem:
                    {
                        ApplyRemoteRestItem(pkt, fromPartner);
                        break;
                    }

                    case InnEconomyActionType.UpgradeHeroSkill:
                    {
                        succeeded = ApplyRemoteTrainerSkillUpgrade(pkt.ActorGuid, pkt.ItemOrSkillId, fromPartner);
                        break;
                    }

                    case InnEconomyActionType.UnlockHeroSkill:
                    {
                        succeeded = ApplyRemoteTrainerSkillUpgrade(pkt.ActorGuid, pkt.ItemOrSkillId, fromPartner);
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
                        if (fromPartner) _pushToast(ModLoc.T(
                            $"{_net.PartnerName} chose the next region (#{pkt.SlotIndex + 1})",
                            $"{_net.PartnerName} выбрал следующий регион (#{pkt.SlotIndex + 1})"));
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
                        else if (pkt.ItemOrSkillId == "SyncShrineContext")
                        {
                            if (!_net.IsHost && pkt.ActorGuid != 0)
                            {
                                _combatAndShrine.RestoreShrineContext(pkt.ActorGuid, (byte)pkt.SlotIndex);
                            }
                        }
                        else if (pkt.ItemOrSkillId == "EnterNodeInteract")
                        {
                            if (!TryTriggerEnterNodeInteractNow())
                            {
                                _pendingEnterNodeInteractUntil = Time.unscaledTime + 8.0f;
                            }
                        }
                        else if (pkt.ItemOrSkillId == "LootConfirmYes" || pkt.ItemOrSkillId == "LootConfirmNo")
                        {
                            bool confirm = pkt.ItemOrSkillId == "LootConfirmYes";
                            bool applied = false;
                            foreach (var dlg in UnityEngine.Object.FindObjectsOfType<ConfirmationDialogBhv>())
                            {
                                if (dlg == null || !dlg.isActiveAndEnabled) continue;
                                if (dlg.DialogType == CommonUiBhv.ConfirmationDialogType.InnEmbark
                                    || dlg.DialogType == CommonUiBhv.ConfirmationDialogType.AbandonRun
                                    || dlg.DialogType == CommonUiBhv.ConfirmationDialogType.AbandonRunMainMenu
                                    || dlg.DialogType == CommonUiBhv.ConfirmationDialogType.AbandonRunExitGame
                                    || dlg.DialogType == CommonUiBhv.ConfirmationDialogType.MainMenuExitGame)
                                {
                                    continue;
                                }
                                AccessTools.Method(typeof(ConfirmationDialogBhv), confirm ? "OnConfirmPressed" : "OnDeclinePressed")?.Invoke(dlg, null);
                                applied = true;
                                break;
                            }
                            if (!applied && confirm
                                && SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                                && SingletonMonoBehaviour<CommonUiBhv>.Instance != null
                                && SingletonMonoBehaviour<CommonUiBhv>.Instance.IsLootActive)
                            {
                                // Sync outcome over modal click: if the "Leave?" popup wasn't open here, close loot directly.
                                SingletonMonoBehaviour<CommonUiBhv>.Instance.HideLoot();
                                applied = true;
                                CoopDiagLog.Write("LOOT_HIDE_FALLBACK", "Closed loot window directly without modal popup.");
                            }
                            CoopDiagLog.Write("CONFIRM_DIALOG_APPLY", $"type=Loot confirm={confirm} applied={applied}");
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
                            if (!applied && confirm)
                            {
                                // Sync outcome over modal click: if the Embark confirmation popup wasn't open here, trigger Embark directly.
                                var embark = UnityEngine.Object.FindObjectOfType<EmbarkUiBhv>();
                                if (embark != null)
                                {
                                    embark.OnEmbark();
                                    applied = true;
                                }
                                else
                                {
                                    var innPres = UnityEngine.Object.FindObjectOfType<InnPresentationBhv>();
                                    if (innPres != null)
                                    {
                                        Traverse.Create(innPres).Method("OnEmbark").GetValue();
                                        applied = true;
                                    }
                                }
                                if (applied && !TryConfirmOpenInnEmbarkDialog())
                                {
                                    _pendingAutoConfirmInnEmbarkUntil = Time.unscaledTime + 2.0f;
                                }
                                CoopDiagLog.Write("CONFIRM_DIALOG_FALLBACK", $"type=InnEmbark applied={applied}");
                            }
                            CoopDiagLog.Write("CONFIRM_DIALOG_APPLY", $"type=InnEmbark confirm={confirm} applied={applied}");
                        }
                        else if (pkt.ItemOrSkillId == "GameResultsContinue")
                        {
                            if (!TryCloseGameResultsNow())
                            {
                                _pendingGameResultsContinueUntil = Time.unscaledTime + 20.0f;
                                _log.LogInfo(ModLoc.T(
                                    "[InnSync] 'Continue' command (results/candles/victory) queued until screen opens.",
                                    "[InnSync] Команда «Продолжить» (итоги/свечки/победа) поставлена в очередь до открытия экрана."));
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
                        else if (pkt.ItemOrSkillId == "CollectHopePropose"
                            || pkt.ItemOrSkillId == "CollectHopeApprove"
                            || pkt.ItemOrSkillId == "CollectHopeDecline"
                            || pkt.ItemOrSkillId == "CollectHopeCancel")
                        {
                            HandleRemoteCollectHopeSignal(pkt.ItemOrSkillId);
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("SyncLootWindow|", StringComparison.Ordinal))
                        {
                            ApplyRemoteLootWindow(pkt.ItemOrSkillId.Substring("SyncLootWindow|".Length));
                        }
                        else if (pkt.ItemOrSkillId == "EndRunCashOut" || pkt.ItemOrSkillId == "AbandonRunConfirm")
                        {
                            _collectHopeState = CollectHopePromptState.None;
                            ApplyRemoteRunEnd(isCashOut: pkt.ItemOrSkillId == "EndRunCashOut");
                        }
                        else if (pkt.ItemOrSkillId == "EmbarkRelBtn")
                        {
                            ApplyRemoteEmbarkRelationshipButton(pkt.SlotIndex);
                        }
                        else if (pkt.ItemOrSkillId == "RepairStageCoachWheel" || pkt.ItemOrSkillId == "RepairStageCoachArmor")
                        {
                            succeeded = ApplyRemoteStageCoachRepair(pkt.ItemOrSkillId == "RepairStageCoachWheel", fromPartner);
                        }
                        else if (pkt.ItemOrSkillId == "TrainerResetSkills")
                        {
                            ApplyRemoteTrainerReset(fromPartner);
                        }
                        else if (pkt.ItemOrSkillId == "TrainerCommit")
                        {
                            ApplyRemoteTrainerCommit();
                        }
                        else if (!string.IsNullOrEmpty(pkt.ItemOrSkillId) && pkt.ItemOrSkillId.StartsWith("TrainerPurchasePath|", StringComparison.Ordinal))
                        {
                            string pathId = pkt.ItemOrSkillId.Substring("TrainerPurchasePath|".Length);
                            succeeded = ApplyRemoteTrainerPurchasePath(pkt.ActorGuid, pathId, fromPartner);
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
                return succeeded;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error applying command {pkt.ActionType}: {ex}",
                    $"[InnSync] Ошибка применения команды {pkt.ActionType}: {ex}"));
                return false;
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private void ExecuteHospitalServiceLocally(HospitalServicePacket pkt)
        {
            ParseHospitalQuirkPayload(pkt.QuirkId, out string cleanQuirkId, out int goldCost, out int healAmount);

            var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
            if (hosp == null || !hosp.isActiveAndEnabled)
            {
                ExecuteHospitalServiceHeadless(pkt, cleanQuirkId, goldCost, healAmount);
                return;
            }

            _applyingRemoteDepth++;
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

                if (!string.IsNullOrEmpty(cleanQuirkId))
                {
                    SelectMatchingQuirkInHospital(hosp, cleanQuirkId);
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
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} used a Hospital service",
                        $"{_net.PartnerName} воспользовался услугой Госпиталя"));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Hospital service error {pkt.Kind}: {ex.Message}",
                    $"[InnSync] Ошибка услуги Госпиталя {pkt.Kind}: {ex.Message}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private void ExecuteHospitalServiceHeadless(HospitalServicePacket pkt, string quirkId, int goldCost, int healAmount)
        {
            _applyingRemoteDepth++;
            try
            {
                ActorInstance actor = FindActorByGuid(pkt.ActorGuid);
                if (actor == null) return;

                var gt = Singleton<GameTypeMgr>.Instance;
                var inv = gt?.PlayerInventory;
                var goldDef = RulesManager.GetRules<InventoryRules>()?.GOLD;

                // On Host, NEVER trust client-supplied goldCost/healAmount — resolve from open HospitalScreenBhv if present,
                // otherwise fail closed if cost is zero/unknown when the service requires payment.
                if (_net.IsHost)
                {
                    var liveHosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>()
                        ?? Resources.FindObjectsOfTypeAll<HospitalScreenBhv>().FirstOrDefault(h => h != null && h.gameObject.scene.IsValid());
                    if (liveHosp != null)
                    {
                        goldCost = ReadHospitalServiceGoldCost(liveHosp, pkt.Kind);
                        if (pkt.Kind == HospitalServiceKind.MinorHeal)
                        {
                            try
                            {
                                float pct = Traverse.Create(liveHosp).Field("m_minorHealPercent").GetValue<float>();
                                healAmount = Traverse.Create(liveHosp).Method("CalculateHealAmount", pct).GetValue<int>();
                            }
                            catch { }
                        }
                    }
                    if (goldCost < 0) return;
                }

                if (goldCost > 0 && inv != null && goldDef != null)
                {
                    if (inv.GetItemQty(goldDef) < goldCost) return;
                    inv.RemoveItem(goldDef, goldCost);
                }

                switch (pkt.Kind)
                {
                    case HospitalServiceKind.MinorHeal:
                    {
                        float amt = healAmount > 0 ? healAmount : Mathf.Ceil(actor.CurrentHpMax * 0.5f);
                        actor.ApplyHealthHeal(amt, false, SourceType.HOSPITAL, false);
                        EventHospitalHealActor.Trigger(actor.ActorGuid, false);
                        break;
                    }
                    case HospitalServiceKind.FullHeal:
                    {
                        float amt = Mathf.Max(0f, Mathf.Ceil(actor.CurrentHpMax) - actor.HpRaw);
                        if (amt > 0f) actor.ApplyHealthHeal(amt, false, SourceType.HOSPITAL, false);
                        EventHospitalHealActor.Trigger(actor.ActorGuid, true);
                        break;
                    }
                    case HospitalServiceKind.CureDisease:
                    {
                        var qc = actor.QuirkContainer;
                        if (qc != null)
                        {
                            QuirkInstance target = FindMatchingQuirkInstance(qc, quirkId, wantDisease: true);
                            if (target != null)
                            {
                                string defId = target.Definition?.Id ?? quirkId ?? string.Empty;
                                qc.Remove(target, SourceType.HOSPITAL, string.Empty, 0u, false);
                                EventHospitalDiseaseTreated.Trigger(actor.ActorGuid, defId);
                            }
                        }
                        break;
                    }
                    case HospitalServiceKind.LockQuirk:
                    {
                        var qc = actor.QuirkContainer;
                        if (qc != null)
                        {
                            QuirkInstance target = FindMatchingQuirkInstance(qc, quirkId, wantDisease: false);
                            if (target != null)
                            {
                                string defId = target.Definition?.Id ?? quirkId ?? string.Empty;
                                target.Lock();
                                EventHospitalQuirkTreated.Trigger(actor.ActorGuid, defId, true);
                            }
                        }
                        break;
                    }
                    case HospitalServiceKind.RemoveQuirk:
                    {
                        var qc = actor.QuirkContainer;
                        if (qc != null)
                        {
                            QuirkInstance target = FindMatchingQuirkInstance(qc, quirkId, wantDisease: false);
                            if (target != null)
                            {
                                string defId = target.Definition?.Id ?? quirkId ?? string.Empty;
                                qc.Remove(target, SourceType.HOSPITAL, string.Empty, 0u, false);
                                EventHospitalQuirkTreated.Trigger(actor.ActorGuid, defId, false);
                            }
                        }
                        break;
                    }
                }

                actor.RefreshStats();
                try { EventUpdatePlayerCurrency.Trigger(); } catch { }
                CoopDiagLog.Write("HOSPITAL_HEADLESS", $"kind={pkt.Kind} actor={pkt.ActorGuid} quirk={quirkId} cost={goldCost}");

                if (pkt.SenderPeerId != _net.LocalPeerId)
                {
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} used a Hospital service",
                        $"{_net.PartnerName} воспользовался услугой Госпиталя"));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Headless Hospital service error {pkt.Kind}: {ex.Message}",
                    $"[InnSync] Ошибка фоновой услуги Госпиталя {pkt.Kind}: {ex.Message}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private static QuirkInstance FindMatchingQuirkInstance(QuirkContainer qc, string quirkId, bool wantDisease)
        {
            if (qc == null) return null;
            try
            {
                var all = qc.GetInstances();
                if (all == null) return null;
                foreach (var qi in all)
                {
                    if (qi == null) continue;
                    string id = qi.Definition?.Id ?? string.Empty;
                    if (!string.IsNullOrEmpty(quirkId) && string.Equals(id, quirkId, StringComparison.OrdinalIgnoreCase))
                    {
                        return qi;
                    }
                }
                if (wantDisease)
                {
                    foreach (var qi in all)
                    {
                        if (qi?.Definition != null && qi.Definition.IsDisease) return qi;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static void ParseHospitalQuirkPayload(string raw, out string quirkId, out int goldCost, out int healAmount)
        {
            quirkId = string.Empty;
            goldCost = 0;
            healAmount = 0;
            if (string.IsNullOrEmpty(raw)) return;

            string[] parts = raw.Split('|');
            quirkId = parts[0] ?? string.Empty;
            for (int i = 1; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("cost=", StringComparison.Ordinal))
                {
                    int.TryParse(parts[i].Substring("cost=".Length), out goldCost);
                }
                else if (parts[i].StartsWith("heal=", StringComparison.Ordinal))
                {
                    int.TryParse(parts[i].Substring("heal=".Length), out healAmount);
                }
            }
        }

        private bool ApplyRemoteStoreBuyHeadless(int slotIndex, string itemId)
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                var playerInv = gt?.PlayerInventory;
                var storeInv = Singleton<InnBhv>.Instance?.GetInnInstance()?.StoreInventory;
                if (playerInv == null || storeInv == null) return false;

                int resolvedSlot = slotIndex;
                IReadOnlyItemInstance item = null;
                try { item = storeInv.GetItem(slotIndex); } catch { }
                if (item == null || (!string.IsNullOrEmpty(itemId) && !string.Equals(item.GetItemDefinition()?.m_id, itemId, StringComparison.OrdinalIgnoreCase)))
                {
                    var all = storeInv.GetItems();
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] != null && string.Equals(all[i].GetItemDefinition()?.m_id, itemId, StringComparison.OrdinalIgnoreCase))
                        {
                            item = all[i];
                            resolvedSlot = i;
                            break;
                        }
                    }
                }

                if (item == null || item.GetQty() <= 0) return false;
                var costDef = item.BuyCostDefinition;
                float mult = 1f;
                try
                {
                    var rdm = gt.RunDataManager;
                    if (rdm != null)
                    {
                        mult = rdm.GetStatValue(RunStatType.STORE_COST_BUY_MULTIPLIER, item.GetItemType().GetName());
                    }
                }
                catch
                {
                }

                if (costDef != null && !CostCalculation.AttemptSpendCost(costDef, mult, SourceType.STORE))
                {
                    return false;
                }

                ItemInstance taken = storeInv.TakeItemQty(resolvedSlot, 1);
                if (taken == null) return false;
                ItemDefinition def = taken.GetItemDefinition();
                if (def != null)
                {
                    playerInv.AddItemsWithOverflow(def, 1, false);
                    try { EventInventoryItemPurchased.Trigger(def, false); } catch { }
                }

                try { EventUpdatePlayerCurrency.Trigger(); } catch { }
                CoopDiagLog.Write("STORE_BUY_HEADLESS", $"slot={resolvedSlot} item={itemId}");
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Headless Store purchase error ({itemId}): {ex.Message}",
                    $"[InnSync] Ошибка фоновой покупки в Лавке ({itemId}): {ex.Message}"));
                return false;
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
                _log.LogInfo(ModLoc.T(
                    $"[InnSync] Story choice (actorGuid={actorGuid}, idx={buttonIndex}) queued until Guest screen opens.",
                    $"[InnSync] Выбор события (actorGuid={actorGuid}, idx={buttonIndex}) поставлен в очередь до открытия экрана у Гостя."));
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

            _applyingRemoteDepth++;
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
                _applyingRemoteDepth--;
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
                inst._log.LogInfo(ModLoc.T(
                    $"[InnSync] Sent exact Host story choices ({guids.Count} heroes).",
                    $"[InnSync] Отправлены точные варианты события Хоста ({guids.Count} героев)."));
            }
            catch (Exception ex)
            {
                inst._log.LogWarning(ModLoc.T(
                    $"[InnSync] Error sending StoryChoicesSync: {ex.Message}",
                    $"[InnSync] Ошибка отправки StoryChoicesSync: {ex.Message}"));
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
            log.LogInfo(ModLoc.T(
                $"[InnSync] Applied exact Host story choices ({map.Count} heroes) before choice UI opened.",
                $"[InnSync] Применены точные варианты события Хоста ({map.Count} героев) до открытия UI выбора."));
        }

        private bool DispatchFirstWinsAction(InnEconomyCommandPacket pkt, bool isEconomyAction, bool isEmbarkAction)
        {
            var rules = _getRules();
            if (isEmbarkAction && _net.IsHost && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                _pushToast(ModLoc.T(
                    "Wait for your partner to finish loading before embarking",
                    "Дождитесь загрузки напарника перед выездом"));
                return false;
            }

            if (!isEconomyAction)
            {
                bool allowed = isEmbarkAction
                    ? rules.CanTriggerEmbark(_net.LocalPeerId)
                    : rules.CanTriggerKeyDecision(_net.LocalPeerId);

                if (!allowed)
                {
                    _pushToast(ModLoc.T(
                        "Only the Host makes key decisions in this mode",
                        "В текущем режиме ключевые решения принимает Хост"));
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
            if (kind == HospitalServiceKind.CureDisease && quirk == null)
            {
                quirk = Traverse.Create(hosp).Field("m_ActiveDiseaseQuirk").GetValue();
            }
            uint actorGuid = actor != null ? actor.ActorGuid : 0u;
            EnsureOwnershipLoaded();
            if (actorGuid != 0 && !_ownership.CanControlHero(_net.LocalPeerId, actorGuid, _getRules(), _net.IsPartnerConnected))
            {
                _pushToast(ModLoc.T(
                    "Only this hero's owner can heal/change quirks!",
                    "Лечить/менять черты этого героя может только его владелец!"));
                return false;
            }
            string quirkId = ExtractQuirkId(quirk);

            int goldCost = ReadHospitalServiceGoldCost(hosp, kind);
            int healAmt = 0;
            if (kind == HospitalServiceKind.MinorHeal)
            {
                try
                {
                    float pct = Traverse.Create(hosp).Field("m_minorHealPercent").GetValue<float>();
                    healAmt = Traverse.Create(hosp).Method("CalculateHealAmount", pct).GetValue<int>();
                }
                catch { }
            }
            string encodedQuirk = $"{quirkId}|cost={goldCost}|heal={healAmt}";

            if (_net.IsGuest)
            {
                _net.SendReliable(PacketType.HospitalServiceCommand, new HospitalServicePacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    Kind = kind,
                    ActorGuid = actorGuid,
                    QuirkId = encodedQuirk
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
                QuirkId = encodedQuirk
            }.Write);
            return true;
        }

        private static int ReadHospitalServiceGoldCost(HospitalScreenBhv hosp, HospitalServiceKind kind)
        {
            if (hosp == null) return 0;
            try
            {
                var tr = Traverse.Create(hosp);
                var goldDef = RulesManager.GetRules<InventoryRules>()?.GOLD;
                if (kind == HospitalServiceKind.MinorHeal)
                {
                    var costDef = tr.Method("GetMinorHealCost").GetValue<CostDefinition>();
                    float mult = 1f;
                    var gt = Singleton<GameTypeMgr>.Instance;
                    if (costDef != null && gt?.RunDataManager != null)
                    {
                        mult = gt.RunDataManager.GetStatValue(RunStatType.STORE_COST_BUY_MULTIPLIER, costDef.m_Id);
                    }
                    return costDef != null ? costDef.GetItemQty(mult) : 0;
                }
                if (kind == HospitalServiceKind.FullHeal)
                {
                    var costDef = tr.Method("GetFullHealCost").GetValue<CostDefinition>();
                    float mult = costDef != null ? tr.Method("GetFullHealCostMultiplier", costDef).GetValue<float>() : 1f;
                    return costDef != null ? costDef.GetItemQty(mult) : 0;
                }

                Type treatType = typeof(HospitalScreenBhv).GetNestedType("TreatmentType", BindingFlags.Public | BindingFlags.NonPublic);
                if (treatType != null)
                {
                    string enumName = kind == HospitalServiceKind.CureDisease
                        ? "DISEASE"
                        : (kind == HospitalServiceKind.LockQuirk ? "LOCK" : "REMOVE");
                    foreach (object ev in Enum.GetValues(treatType))
                    {
                        if (ev.ToString().IndexOf(enumName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return tr.Method("CalculateActiveCost", new[] { treatType }, new[] { ev }).GetValue<int>();
                        }
                    }
                }
            }
            catch
            {
            }
            return 0;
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
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can upgrade their skills!",
                    "Улучшать навыки этого героя может только его владелец!"));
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
                inst._pushToast(ModLoc.T(
                    "Reset affects your partner's hero skills — ask your partner to reset them!",
                    "Сброс затрагивает навыки героя напарника — попросите напарника сбросить их!"));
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
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can change their Path!",
                    "Путь этого героя меняет его владелец!"));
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

        private static void PostTrainerCommitPostfix(bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;

            // Both ApplySkillUpgrades and ApplySkillUnlocks fire back-to-back on Trainer close; debounce to 1 commit packet.
            float now = Time.unscaledTime;
            if (now - inst._lastTrainerCommitSentAt < 0.08f) return;
            inst._lastTrainerCommitSentAt = now;

            if (inst._net.IsHost)
            {
                // CRITICAL: Tell Guest to commit & clear its staged m_skillsToUpgrade/m_skillsToUnlock BEFORE SoftResync lands,
                // otherwise Guest keeps stale staged skills and displays (HERO_UPGRADE_POINTS - NumSelectedSkills) + Reset button!
                inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "TrainerCommit"
                }.Write);
                inst._pendingHostRunValuePatchAt = now + 0.12f;
            }
            else
            {
                // Independent tabs in v2: Guest closing Trainer commits staged upgrades locally -> tell Host to flush & resync!
                inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "TrainerCommit"
                }.Write);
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

            try
            {
                var rv = Singleton<GameTypeMgr>.Instance?.RunValues;
                if (rv != null && !rv.CanDoTransaction(srcDef))
                {
                    return false;
                }
            }
            catch
            {
            }

            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = repairKey
            }, isEconomyAction: true, isEmbarkAction: false);
        }

        private static void RunValuesSetValuePostfix(RunValueType runValueType, bool __runOriginal)
        {
            if (!__runOriginal) return;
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
            else if (runValueType == RunValueType.HERO_UPGRADE_POINTS)
            {
                // Immediately flush authoritative mastery points from Host to prevent transient mismatch on Guest.
                inst._pendingHostRunValuePatchAt = Time.unscaledTime + 0.15f;
            }
        }

        private static void HeroNameChangedPostfix(uint actorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected || actorGuid == 0) return;

            ActorInstance actor = FindActorByGuid(actorGuid);
            if (actor == null) return;
            inst.EnsureOwnershipLoaded();
            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                return;
            }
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
            inst.EnsureOwnershipLoaded();
            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actorGuid, inst._getRules(), inst._net.IsPartnerConnected))
            {
                return;
            }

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

        private static uint FindHeroGuidForInventory(ItemInventory inv)
        {
            if (inv == null) return 0u;
            var party = SoftJsonResyncService.GetPartyActors();
            for (int i = 0; i < party.Count; i++)
            {
                ActorInstance actor = party[i];
                if (actor == null) continue;
                if (ReferenceEquals(actor.GetTrinketInventory(), inv) || ReferenceEquals(actor.GetCombatSkillInventory(), inv))
                {
                    return actor.ActorGuid;
                }
            }
            return 0u;
        }

        private bool CanEditHeroGear(uint actorGuid)
        {
            if (actorGuid == 0) return true;
            EnsureOwnershipLoaded();
            if (_ownership.CanControlHero(_net.LocalPeerId, actorGuid, _getRules(), _net.IsPartnerConnected))
            {
                return true;
            }
            _pushToast(ModLoc.T(
                "Only this hero's owner can change their gear (or via AFK)!",
                "Снаряжение этого героя меняет его владелец (или через AFK)!"));
            return false;
        }

        private static bool HeroSlotAutoTransferPrefix(InventoryItemBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            uint ownerGuid = FindHeroGuidForInventory(__instance.ItemContainer?.Inventory);
            return inst.CanEditHeroGear(ownerGuid);
        }

        private static bool PlayerBagToHeroTransferPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null)
            {
                uint targetGuid = SingletonMonoBehaviour<CommonUiBhv>.Instance.ActiveCharacterSheetActorGuid;
                if (targetGuid != 0)
                {
                    return inst.CanEditHeroGear(targetGuid);
                }
            }
            return true;
        }

        private static bool GearSwapPrefix(InventoryItemBhv __instance, Assets.Code.UI.Dragging.DragElementBhv sourceBhv)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            uint guidA = __instance != null ? FindHeroGuidForInventory(__instance.ItemContainer?.Inventory) : 0u;
            if (guidA != 0 && !inst.CanEditHeroGear(guidA))
            {
                return false;
            }

            if (sourceBhv is InventoryItemBhv other)
            {
                uint guidB = FindHeroGuidForInventory(other.ItemContainer?.Inventory);
                if (guidB != 0 && guidB != guidA && !inst.CanEditHeroGear(guidB))
                {
                    return false;
                }
            }

            return true;
        }

        private static void PostGearMutationPostfix(bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;
            inst._pendingGearPatchAt = Time.unscaledTime + 0.08f;
        }

        private static void PostInventoryDataMutationPostfix(bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode != GameModeType.INN && mode != GameModeType.EMBARK && mode != GameModeType.DRIVING && mode != GameModeType.HERO_SELECT && mode != GameModeType.RESULTS) return;
            inst._pendingGearPatchAt = Time.unscaledTime + 0.08f;
        }

        private static void PostEconomyMutationPostfix(bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (inst._net.IsHost)
            {
                inst._softResync.BroadcastAuthoritativeSoftPatch($"econ-{++inst._actionSeq}");
            }
        }

        private bool TryConfirmOpenInnEmbarkDialog()
        {
            foreach (var dlg in UnityEngine.Object.FindObjectsOfType<ConfirmationDialogBhv>())
            {
                if (dlg == null || !dlg.isActiveAndEnabled) continue;
                if (dlg.DialogType == CommonUiBhv.ConfirmationDialogType.InnEmbark)
                {
                    _applyingRemoteDepth++;
                    try
                    {
                        AccessTools.Method(typeof(ConfirmationDialogBhv), "OnConfirmPressed")?.Invoke(dlg, null);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }
                    return true;
                }
            }
            return false;
        }

        private static bool StoryChoicePrefix(StoryChoiceButtonBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var buttons = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                .Where(b => b != null && b.isActiveAndEnabled)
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
                inst._log.LogInfo(ModLoc.T(
                    $"[InnSync] Local exit ({type}) — clean disconnect without crashing partner.",
                    $"[InnSync] Локальный выход ({type}) — корректное отключение без краша напарника."));
                if (inst._net.IsGuest)
                {
                    SaveSandboxPatch.DeactivateGuestSandboxAndRestorePersonalProfile();
                }
                inst._net.Stop(ModLoc.T("Player exited to main menu", "Игрок вышел в главное меню"));
                return true;
            }

            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRun)
            {
                if (inst._net.IsGuest)
                {
                    inst._pushToast(ModLoc.T(
                        "Only the Host can abandon the Expedition",
                        "Прервать Экспедицию может только Хост"));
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

            if (IsLootConfirmationDialogOpen(type))
            {
                CoopDiagLog.Write("CONFIRM_DIALOG_OUT", $"type=Loot({type}) confirm=True isHost={inst._net.IsHost}");
                return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
                {
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "LootConfirmYes",
                    BoolArg = true
                }, isEconomyAction: false, isEmbarkAction: false);
            }

            return true;
        }

        private static bool IsLootConfirmationDialogOpen(CommonUiBhv.ConfirmationDialogType type)
        {
            if (type == CommonUiBhv.ConfirmationDialogType.InnEmbark
                || type == CommonUiBhv.ConfirmationDialogType.AbandonRun
                || type == CommonUiBhv.ConfirmationDialogType.AbandonRunMainMenu
                || type == CommonUiBhv.ConfirmationDialogType.AbandonRunExitGame
                || type == CommonUiBhv.ConfirmationDialogType.MainMenuExitGame)
            {
                return false;
            }
            return SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false)
                && SingletonMonoBehaviour<CommonUiBhv>.Instance != null
                && SingletonMonoBehaviour<CommonUiBhv>.Instance.IsLootActive;
        }

        private static bool InnEndRunCollectHopePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            if (inst._collectHopeState == CollectHopePromptState.LocalWaiting)
            {
                return false;
            }

            if (inst._collectHopeState == CollectHopePromptState.PartnerProposed)
            {
                inst.ApprovePartnerCollectHope();
                return false;
            }

            inst._collectHopeState = CollectHopePromptState.LocalWaiting;
            inst.SendCollectHopeSignal("CollectHopePropose");
            CoopDiagLog.Write("COLLECT_HOPE_PROPOSE_OUT", $"isHost={inst._net.IsHost}");
            return false;
        }

        private void SendCollectHopeSignal(string signalKey)
        {
            if (!_net.IsPartnerConnected || string.IsNullOrEmpty(signalKey)) return;
            _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = _net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = signalKey
            }.Write);
        }

        private void HandleRemoteCollectHopeSignal(string signalKey)
        {
            CoopDiagLog.Write("COLLECT_HOPE_SIGNAL_IN", $"key={signalKey} state={_collectHopeState} isHost={_net.IsHost}");
            string partnerName = string.IsNullOrWhiteSpace(_net.PartnerName) ? ModLoc.T("Partner", "Компаньон") : _net.PartnerName;

            if (signalKey == "CollectHopePropose")
            {
                if (_collectHopeState == CollectHopePromptState.LocalWaiting)
                {
                    // Both proposed simultaneously -> commit cash-out immediately!
                    _collectHopeState = CollectHopePromptState.None;
                    if (_net.IsHost)
                    {
                        CommitCollectHopeCashOutOnHost();
                    }
                    return;
                }

                _collectHopeState = CollectHopePromptState.PartnerProposed;
                _pushToast(ModLoc.T(
                    $"{partnerName} proposes ending the expedition ('Collect Hope')",
                    $"{partnerName} предлагает завершить поход («Забрать надежду»)"));
                return;
            }

            if (signalKey == "CollectHopeCancel")
            {
                if (_collectHopeState == CollectHopePromptState.PartnerProposed)
                {
                    _collectHopeState = CollectHopePromptState.None;
                    _pushToast(ModLoc.T(
                        $"{partnerName} cancelled ending the expedition",
                        $"{partnerName} отменил предложение завершить поход"));
                }
                return;
            }

            if (signalKey == "CollectHopeDecline")
            {
                if (_collectHopeState == CollectHopePromptState.LocalWaiting)
                {
                    _collectHopeState = CollectHopePromptState.None;
                    _pushToast(ModLoc.T(
                        $"{partnerName} declined ending the expedition",
                        $"{partnerName} отклонил завершение похода"));
                }
                return;
            }

            if (signalKey == "CollectHopeApprove")
            {
                if (_net.IsHost && _collectHopeState == CollectHopePromptState.LocalWaiting)
                {
                    _collectHopeState = CollectHopePromptState.None;
                    CommitCollectHopeCashOutOnHost();
                }
            }
        }

        private void CancelLocalCollectHope()
        {
            if (_collectHopeState != CollectHopePromptState.LocalWaiting) return;
            _collectHopeState = CollectHopePromptState.None;
            SendCollectHopeSignal("CollectHopeCancel");
            _pushToast(ModLoc.T(
                "Cancelled ending the expedition",
                "Предложение завершить поход отменено"));
            CoopDiagLog.Write("COLLECT_HOPE_CANCEL_OUT", $"isHost={_net.IsHost}");
        }

        private void DeclinePartnerCollectHope()
        {
            if (_collectHopeState != CollectHopePromptState.PartnerProposed) return;
            _collectHopeState = CollectHopePromptState.None;
            SendCollectHopeSignal("CollectHopeDecline");
            _pushToast(ModLoc.T(
                "You declined ending the expedition",
                "Вы отклонили завершение похода"));
            CoopDiagLog.Write("COLLECT_HOPE_DECLINE_OUT", $"isHost={_net.IsHost}");
        }

        private void ApprovePartnerCollectHope()
        {
            if (_collectHopeState != CollectHopePromptState.PartnerProposed) return;
            _collectHopeState = CollectHopePromptState.None;
            CoopDiagLog.Write("COLLECT_HOPE_APPROVE_OUT", $"isHost={_net.IsHost}");

            if (_net.IsHost)
            {
                CommitCollectHopeCashOutOnHost();
            }
            else
            {
                SendCollectHopeSignal("CollectHopeApprove");
            }
        }

        private void CommitCollectHopeCashOutOnHost()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            _pendingGearPatchAt = -1f;
            _pendingHostRunValuePatchAt = -1f;
            _softResync.BroadcastAuthoritativeSoftPatch("pre-cashout-sync");
            _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "EndRunCashOut",
                BoolArg = true
            }.Write);
            _applyingRemoteDepth++;
            try
            {
                ApplyRemoteRunEnd(isCashOut: true);
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        public void DrawCollectHopeDialogOnGui()
        {
            if (_collectHopeState == CollectHopePromptState.None) return;

            if (!_net.IsPartnerConnected || ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.INN)
            {
                _collectHopeState = CollectHopePromptState.None;
                return;
            }

            EnsureCollectHopeOverlayAssets();

            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _hopeDimTex);

            float w = Mathf.Min(460f, Screen.width - 32f);
            float h = 164f;
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

            GUI.Box(box, GUIContent.none, _hopePanelStyle);

            if (_collectHopeState == CollectHopePromptState.LocalWaiting)
            {
                int dots = ((int)(Time.unscaledTime * 2.5f)) % 4;
                string dotStr = new string('.', dots);

                GUI.Label(new Rect(box.x + 18f, box.y + 22f, box.width - 36f, 34f),
                    ModLoc.T($"Waiting for partner's confirmation{dotStr}", $"Ожидание подтверждения Компаньоном{dotStr}"), _hopeTitleStyle);
                GUI.Label(new Rect(box.x + 18f, box.y + 58f, box.width - 36f, 36f),
                    ModLoc.T("Proposed to end the expedition and Collect Hope.", "Предложено завершить поход и забрать надежду."), _hopeBodyStyle);

                float btnW = 160f;
                float btnH = 36f;
                Rect cancelRect = new Rect(box.x + (box.width - btnW) * 0.5f, box.y + box.height - btnH - 20f, btnW, btnH);
                if (GUI.Button(cancelRect, ModLoc.T("Cancel", "Отменить"), _hopeBtnStyle))
                {
                    CancelLocalCollectHope();
                }
            }
            else if (_collectHopeState == CollectHopePromptState.PartnerProposed)
            {
                string partnerName = string.IsNullOrWhiteSpace(_net.PartnerName) ? ModLoc.T("Partner", "Компаньон") : _net.PartnerName;

                GUI.Label(new Rect(box.x + 18f, box.y + 22f, box.width - 36f, 34f),
                    ModLoc.T("Partner proposes to end the expedition", "Компаньон предлагает завершить поход"), _hopeTitleStyle);
                GUI.Label(new Rect(box.x + 18f, box.y + 58f, box.width - 36f, 36f),
                    ModLoc.T($"{partnerName} clicked 'Collect Hope'. End the expedition?", $"{partnerName} нажал «Забрать надежду». Завершить экспедицию?"), _hopeBodyStyle);

                float btnW = 136f;
                float btnH = 36f;
                float gap = 22f;
                float startX = box.x + (box.width - (btnW * 2f + gap)) * 0.5f;
                float btnY = box.y + box.height - btnH - 20f;

                if (GUI.Button(new Rect(startX, btnY, btnW, btnH), ModLoc.T("Yes", "Да"), _hopeAcceptBtnStyle))
                {
                    ApprovePartnerCollectHope();
                }
                if (GUI.Button(new Rect(startX + btnW + gap, btnY, btnW, btnH), ModLoc.T("No", "Нет"), _hopeBtnStyle))
                {
                    DeclinePartnerCollectHope();
                }
            }

            // Consume unhandled input events so clicks/scrolls don't bleed into the game UI behind the modal
            if (Event.current != null)
            {
                EventType et = Event.current.type;
                if (et == EventType.MouseDown || et == EventType.MouseUp || et == EventType.MouseDrag || et == EventType.ScrollWheel)
                {
                    Event.current.Use();
                }
            }
        }

        private void EnsureCollectHopeOverlayAssets()
        {
            if (_hopeDimTex == null)
            {
                _hopeDimTex = MakeSolidTexture(new Color(0f, 0f, 0f, 0.62f));
            }
            if (_hopePanelTex == null)
            {
                _hopePanelTex = MakeSolidTexture(new Color(0.08f, 0.08f, 0.11f, 0.96f));
            }
            if (_hopeBtnTex == null)
            {
                _hopeBtnTex = MakeSolidTexture(new Color(0.18f, 0.14f, 0.15f, 0.98f));
            }
            if (_hopeBtnHoverTex == null)
            {
                _hopeBtnHoverTex = MakeSolidTexture(new Color(0.28f, 0.18f, 0.19f, 1.0f));
            }
            if (_hopeAcceptTex == null)
            {
                _hopeAcceptTex = MakeSolidTexture(new Color(0.26f, 0.21f, 0.11f, 0.98f));
            }
            if (_hopeAcceptHoverTex == null)
            {
                _hopeAcceptHoverTex = MakeSolidTexture(new Color(0.38f, 0.30f, 0.14f, 1.0f));
            }
            if (_hopePanelStyle == null)
            {
                _hopePanelStyle = new GUIStyle(GUI.skin.box);
                _hopePanelStyle.normal.background = _hopePanelTex;
                _hopePanelStyle.border = new RectOffset(2, 2, 2, 2);
            }
            if (_hopeTitleStyle == null)
            {
                _hopeTitleStyle = new GUIStyle(GUI.skin.label);
                _hopeTitleStyle.alignment = TextAnchor.MiddleCenter;
                _hopeTitleStyle.fontSize = 16;
                _hopeTitleStyle.fontStyle = FontStyle.Bold;
                _hopeTitleStyle.normal.textColor = new Color(0.95f, 0.84f, 0.56f, 1f);
            }
            if (_hopeBodyStyle == null)
            {
                _hopeBodyStyle = new GUIStyle(GUI.skin.label);
                _hopeBodyStyle.alignment = TextAnchor.MiddleCenter;
                _hopeBodyStyle.fontSize = 13;
                _hopeBodyStyle.wordWrap = true;
                _hopeBodyStyle.normal.textColor = new Color(0.86f, 0.86f, 0.90f, 1f);
            }
            if (_hopeBtnStyle == null)
            {
                _hopeBtnStyle = new GUIStyle(GUI.skin.button);
                _hopeBtnStyle.fontSize = 14;
                _hopeBtnStyle.fontStyle = FontStyle.Bold;
                _hopeBtnStyle.normal.background = _hopeBtnTex;
                _hopeBtnStyle.hover.background = _hopeBtnHoverTex;
                _hopeBtnStyle.active.background = _hopeBtnHoverTex;
                _hopeBtnStyle.normal.textColor = new Color(0.94f, 0.88f, 0.86f, 1f);
                _hopeBtnStyle.hover.textColor = Color.white;
            }
            if (_hopeAcceptBtnStyle == null)
            {
                _hopeAcceptBtnStyle = new GUIStyle(_hopeBtnStyle);
                _hopeAcceptBtnStyle.normal.background = _hopeAcceptTex;
                _hopeAcceptBtnStyle.hover.background = _hopeAcceptHoverTex;
                _hopeAcceptBtnStyle.active.background = _hopeAcceptHoverTex;
                _hopeAcceptBtnStyle.normal.textColor = new Color(0.98f, 0.88f, 0.58f, 1f);
                _hopeAcceptBtnStyle.hover.textColor = new Color(1f, 0.95f, 0.72f, 1f);
            }
        }

        private static Texture2D MakeSolidTexture(Color c)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.SetPixel(0, 0, c);
            tex.Apply();
            return tex;
        }

        public void DisposeResources()
        {
            DestroyTex(ref _hopeDimTex);
            DestroyTex(ref _hopePanelTex);
            DestroyTex(ref _hopeBtnTex);
            DestroyTex(ref _hopeBtnHoverTex);
            DestroyTex(ref _hopeAcceptTex);
            DestroyTex(ref _hopeAcceptHoverTex);
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        private static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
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

            if (IsLootConfirmationDialogOpen(__instance.DialogType))
            {
                CoopDiagLog.Write("CONFIRM_DIALOG_OUT", $"type=Loot({__instance.DialogType}) confirm=False isHost={inst._net.IsHost}");
                return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
                {
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "LootConfirmNo",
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

            if (inst._net.IsHost && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                inst._pushToast(ModLoc.T(
                    "Please wait — partner is still connecting and loading the scene...",
                    "Подождите — напарник ещё подключается и загружает сцену..."));
                return false;
            }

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
                if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
                {
                    inst._pushToast(ModLoc.T(
                    "Please wait — partner is still connecting and loading the scene...",
                    "Подождите — напарник ещё подключается и загружает сцену..."));
                    return false;
                }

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

        private static bool IsEnterNodeWidgetVisible()
        {
            var widget = UnityEngine.Object.FindObjectOfType<EnterNodeScreenWidgetBhv>();
            return widget != null && widget.isActiveAndEnabled && widget.gameObject.activeInHierarchy;
        }

        public void BroadcastActiveStoryIfRunning()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected || !IsStoryCurrentlyRunning()) return;
            // If Host is still sitting on the node entry prompt (e.g. Altar / Crossroads / Node title screen),
            // Host is NOT inside a story dialog — never force Guest to press EnterNodeInteract alone!
            if (IsEnterNodeWidgetVisible()) return;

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
            _log.LogInfo(ModLoc.T(
                "[InnSync] Host already inside encounter dialog — sent enter command and choices to Guest.",
                "[InnSync] Хост уже в диалоге встречи — отправлена команда открытия и варианты выбора Гостю."));
        }

        public void BroadcastActiveLootIfOpen()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            try
            {
                var lootWidget = UnityEngine.Object.FindObjectOfType<LootInventoryWidgetBhv>();
                if (lootWidget == null || !lootWidget.isActiveAndEnabled || !lootWidget.gameObject.activeInHierarchy) return;
                var container = LootWidgetContainerRef(lootWidget);
                if (container == null || container.Inventory == null) return;

                var arr = new JArray();
                ItemInventory inv = container.Inventory;
                int total = inv.GetNumberOfTotalSlots();
                for (int i = 0; i < total; i++)
                {
                    var item = inv.GetItem(i);
                    if (item is ItemInstance ii && ItemUtils.IsValid(ii))
                    {
                        JToken tok = ii.ToJson();
                        if (tok != null) arr.Add(tok);
                    }
                }

                byte[] compressed = SaveArchiveBundler.CompressUtf8(arr.ToString(Newtonsoft.Json.Formatting.None));
                string b64 = Convert.ToBase64String(compressed);
                _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = InnEconomyActionType.CloseSubScreen,
                    ItemOrSkillId = "SyncLootWindow|" + b64
                }.Write);
                CoopDiagLog.Write("LOOT_CATCHUP_OUT", $"count={arr.Count} bytes={compressed.Length}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error broadcasting active loot window: {ex.Message}",
                    $"[InnSync] Ошибка рассылки активного окна лута: {ex.Message}"));
            }
        }

        public bool TryTriggerEnterNodeInteractNow()
        {
            // CRITICAL: Check the visible EnterNodeScreenWidgetBhv FIRST!
            // If the node entry button (Altar / Crossroads / Road node) is actively on screen, we are OUTSIDE the node
            // and MUST press it — even if a background StoryBhv.IsRunning() still reports true!
            var widget = UnityEngine.Object.FindObjectOfType<EnterNodeScreenWidgetBhv>();
            if (widget != null && widget.isActiveAndEnabled && widget.gameObject.activeInHierarchy)
            {
                _applyingRemoteDepth++;
                try
                {
                    CoopDiagLog.Write("ENTER_NODE_APPLY", "Triggering EnterNodeScreenWidgetBhv.OnInteractButton()");
                    AccessTools.Method(typeof(EnterNodeScreenWidgetBhv), "OnInteractButton")?.Invoke(widget, null);
                    return true;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ModLoc.T(
                        $"[InnSync] Error clicking enter-node button: {ex.Message}",
                        $"[InnSync] Ошибка нажатия кнопки входа в узел: {ex.Message}"));
                    return false;
                }
                finally
                {
                    _applyingRemoteDepth--;
                }
            }

            // Widget is not visible — check if we are already inside the node
            if (IsStoryCurrentlyRunning()) return true;
            var hosp = UnityEngine.Object.FindObjectOfType<HospitalScreenBhv>();
            if (hosp != null && hosp.isActiveAndEnabled && hosp.gameObject.activeInHierarchy) return true;
            var store = UnityEngine.Object.FindObjectOfType<StoreUiBhv>();
            if (store != null && store.isActiveAndEnabled && store.gameObject.activeInHierarchy) return true;
            var loot = UnityEngine.Object.FindObjectOfType<LootInventoryWidgetBhv>();
            if (loot != null && loot.isActiveAndEnabled && loot.gameObject.activeInHierarchy) return true;

            return false;
        }

        public bool TryOpenPendingLootWindowFallback()
        {
            if (!_net.IsGuest || _pendingHostLootItems == null) return false;
            if (!SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) || SingletonMonoBehaviour<CommonUiBhv>.Instance == null) return false;
            var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
            if (cui.IsLootActive) return true;

            try
            {
                IReadOnlyItemInstance[] items = _pendingHostLootItems;
                _pendingHostLootItems = null;
                _pendingHostLootAt = -1f;
                _applyingRemoteDepth++;
                try
                {
                    cui.ShowLoot(
                        Assets.Code.Loot.LootReason.NODE,
                        string.Empty,
                        items,
                        0, 0, 0, 0,
                        false, null, null,
                        default(Assets.Code.Combat.CombatSource),
                        string.Empty, null, string.Empty, 0u, null, 0);
                }
                finally
                {
                    _applyingRemoteDepth--;
                }
                CoopDiagLog.Write("LOOT_CATCHUP_OPEN", $"count={items.Length}");
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error in fallback loot window open: {ex.Message}",
                    $"[InnSync] Ошибка fallback-открытия окна лута: {ex.Message}"));
                return false;
            }
        }

        public bool TryRetriggerStuckNearbyRoadNode()
        {
            try
            {
                var vehicle = UnityEngine.Object.FindObjectOfType<Assets.Code.Game.StageCoach.StageCoachVehicleControlBhv>();
                if (vehicle == null) return false;
                Vector3 coachPos = vehicle.transform.position;

                Assets.Code.Map.Generation.TileNodeBhv nearest = null;
                float bestDist = 40f;
                foreach (var tn in UnityEngine.Object.FindObjectsOfType<Assets.Code.Map.Generation.TileNodeBhv>())
                {
                    if (tn == null || !tn.isActiveAndEnabled) continue;
                    if (tn.GetTriggeredState() != TriggerState.Triggered) continue;
                    float d = Vector3.Distance(coachPos, tn.transform.position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        nearest = tn;
                    }
                }

                if (nearest == null) return false;

                AccessTools.Method(typeof(Assets.Code.Map.Generation.TileNodeBhv), "SetTriggerState")
                    ?.Invoke(nearest, new object[] { TriggerState.None });
                var colField = AccessTools.Field(typeof(Assets.Code.Map.Generation.TileNodeBhv), "m_collisionCount");
                if (colField != null)
                {
                    int curCount = (int)colField.GetValue(nearest);
                    if (curCount <= 0)
                    {
                        colField.SetValue(nearest, 1);
                    }
                }
                CoopDiagLog.Write("ROAD_NODE_RETRIGGER", $"node={nearest.name} dist={bestDist:F1}");
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error re-triggering road node: {ex.Message}",
                    $"[InnSync] Ошибка повторного запуска узла дороги: {ex.Message}"));
                return false;
            }
        }

        private static bool EnterNodeInteractPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsHost)
            {
                // Align RNG & inventory BEFORE entering Cache / Story / Study / Oasis so both clients roll identically
                inst._pendingGearPatchAt = -1f;
                inst._pendingHostRunValuePatchAt = -1f;
                inst._softResync.BroadcastAuthoritativeSoftPatch("pre-enter-node");
            }

            CoopDiagLog.Write("ENTER_NODE_CLICK", $"isHost={inst._net.IsHost}");
            return inst.DispatchFirstWinsAction(new InnEconomyCommandPacket
            {
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "EnterNodeInteract"
            }, isEconomyAction: false, isEmbarkAction: false);
        }

        private static void CommonUiShowLootPrefix(ref IReadOnlyItemInstance[] items)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;

            if (inst._net.IsHost)
            {
                try
                {
                    var arr = new JArray();
                    if (items != null)
                    {
                        for (int i = 0; i < items.Length; i++)
                        {
                            if (items[i] is ItemInstance ii)
                            {
                                JToken tok = ii.ToJson();
                                if (tok != null) arr.Add(tok);
                            }
                        }
                    }

                    byte[] compressed = SaveArchiveBundler.CompressUtf8(arr.ToString(Newtonsoft.Json.Formatting.None));
                    string b64 = Convert.ToBase64String(compressed);
                    inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                    {
                        SenderPeerId = SessionRules.HostPeerId,
                        IsRequestToHost = false,
                        ActionType = InnEconomyActionType.CloseSubScreen,
                        ItemOrSkillId = "SyncLootWindow|" + b64
                    }.Write);
                    CoopDiagLog.Write("LOOT_WINDOW_OUT", $"count={arr.Count} bytes={compressed.Length}");
                }
                catch (Exception ex)
                {
                    inst._log.LogWarning(ModLoc.T(
                        $"[InnSync] Error sending loot window rewards: {ex.Message}",
                        $"[InnSync] Ошибка отправки наград окна лута: {ex.Message}"));
                }
                return;
            }

            // Guest: if Host's exact loot items already arrived before ShowLoot ran, inject them immediately!
            if (inst._pendingHostLootItems != null && Time.unscaledTime - inst._pendingHostLootAt <= 5.0f)
            {
                items = inst._pendingHostLootItems;
                inst._pendingHostLootItems = null;
                inst._pendingHostLootAt = -1f;
                CoopDiagLog.Write("LOOT_WINDOW_INJECT", $"count={items.Length}");
            }
        }

        private void ApplyRemoteLootWindow(string payloadB64)
        {
            if (!_net.IsGuest || string.IsNullOrEmpty(payloadB64)) return;

            try
            {
                byte[] compressed = Convert.FromBase64String(payloadB64);
                string json = SaveArchiveBundler.DecompressUtf8(compressed);
                if (string.IsNullOrEmpty(json)) return;

                var arr = JArray.Parse(json);
                var hostList = new List<ItemInstance>(arr.Count);
                for (int i = 0; i < arr.Count; i++)
                {
                    ItemInstance parsed = ItemInstance.FromJson(arr[i]);
                    if (parsed != null)
                    {
                        hostList.Add(parsed);
                    }
                }

                // Check if Guest's LootInventoryWidgetBhv is ALREADY open on screen
                var lootWidget = UnityEngine.Object.FindObjectOfType<LootInventoryWidgetBhv>();
                var container = lootWidget != null && lootWidget.isActiveAndEnabled ? LootWidgetContainerRef(lootWidget) : null;
                if (container != null && container.Inventory != null)
                {
                    ItemInventory localInv = container.Inventory;
                    if (DoesLootInventoryMatch(localInv, hostList))
                    {
                        CoopDiagLog.Write("LOOT_WINDOW_MATCH", $"count={hostList.Count}");
                        return;
                    }
                    _applyingRemoteDepth++;
                    try
                    {
                        localInv.Reset(hostList, condense: false);
                        container.SetAllItemsDirty();
                        container.MarkForRepopulate();
                        AccessTools.Method(container.GetType(), "Repopulate")?.Invoke(container, null);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }

                    CoopDiagLog.Write("LOOT_WINDOW_PATCH", $"replacedWith={hostList.Count}");
                    return;
                }

                // Loot screen not open on Guest yet -> queue so CommonUiShowLootPrefix injects Host's exact items!
                _pendingHostLootItems = hostList.Cast<IReadOnlyItemInstance>().ToArray();
                _pendingHostLootAt = Time.unscaledTime;
                CoopDiagLog.Write("LOOT_WINDOW_QUEUED", $"count={hostList.Count}");
                // If Guest is still sitting on the big node title button (e.g. after checkpoint catch-up), enter the node automatically.
                if (_net.IsGuest)
                {
                    TryTriggerEnterNodeInteractNow();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error syncing rewards window: {ex.Message}",
                    $"[InnSync] Ошибка синхронизации окна наград: {ex.Message}"));
            }
        }

        private static bool DoesLootInventoryMatch(ItemInventory localInv, List<ItemInstance> hostList)
        {
            if (localInv == null || hostList == null) return false;
            var localValid = new List<IReadOnlyItemInstance>();
            int total = localInv.GetNumberOfTotalSlots();
            for (int i = 0; i < total; i++)
            {
                var item = localInv.GetItem(i);
                if (ItemUtils.IsValid(item))
                {
                    localValid.Add(item);
                }
            }

            if (localValid.Count != hostList.Count) return false;
            for (int i = 0; i < hostList.Count; i++)
            {
                string localId = localValid[i]?.GetItemDefinition()?.m_id;
                string hostId = hostList[i]?.GetItemDefinition()?.m_id;
                if (!string.Equals(localId, hostId, StringComparison.Ordinal)) return false;
                if (localValid[i].GetQty() != hostList[i].GetQty()) return false;
            }
            return true;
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
            inst._log.LogInfo(ModLoc.T(
                $"[InnSync] Clicked 'Continue' ({syncKey}) — syncing with partner.",
                $"[InnSync] Нажата кнопка «Продолжить» ({syncKey}) — синхронизирую с напарником."));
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

            _applyingRemoteDepth++;
            try
            {
                screen.TryCloseScreen();
                bool closed = screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed;
                if (closed)
                {
                    _log.LogInfo(ModLoc.T(
                        "[InnSync] Applied 'Continue' command on results/candles screen.",
                        "[InnSync] Применена команда «Продолжить» на экране итогов/свечек."));
                }
                return closed;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error closing results/candles screen: {ex.Message}",
                    $"[InnSync] Ошибка закрытия экрана итогов/свечек: {ex.Message}"));
                return false;
            }
            finally
            {
                _applyingRemoteDepth--;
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

            _applyingRemoteDepth++;
            try
            {
                screen.TryCloseScreen();
                return screen.ScreenState == UiScreenState.Closing || screen.ScreenState == UiScreenState.Closed;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error closing {typeof(TWidget).Name}: {ex.Message}",
                    $"[InnSync] Ошибка закрытия экрана {typeof(TWidget).Name}: {ex.Message}"));
                return false;
            }
            finally
            {
                _applyingRemoteDepth--;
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
                _log.LogInfo(ModLoc.T(
                    "[InnSync] Synchronously skipped ending cinematic on partner command.",
                    "[InnSync] Синхронно завершён финальный видеоролик по команде напарника."));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Warning skipping cinematic: {ex.Message}",
                    $"[InnSync] Предупреждение при пропуске видеоролика: {ex.Message}"));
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

                // Close SubScreenInnEndRunBhv if open (matching vanilla <OnEndRun>b__14_0)
                if (isCashOut)
                {
                    var endRunScreen = UnityEngine.Object.FindObjectOfType<SubScreenInnEndRunBhv>();
                    if (endRunScreen != null && endRunScreen.isActiveAndEnabled)
                    {
                        try { endRunScreen.ToggleVisibility(); } catch { }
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
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error syncing end-run completion: {ex.Message}",
                    $"[InnSync] Ошибка синхронного завершения экспедиции: {ex.Message}"));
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
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} used an Inn item ({itemId})",
                    $"{_net.PartnerName} применил предмет в Трактире ({itemId})"));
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
                    RestWidgetBhv targetObj = anyWidget ?? Resources.FindObjectsOfTypeAll<RestWidgetBhv>()
                        .FirstOrDefault(w => w != null && w.gameObject.scene.IsValid());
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
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Headless Inn item use error ({itemId}): {ex.Message}",
                    $"[InnSync] Ошибка фонового применения предмета в Трактире ({itemId}): {ex.Message}"));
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

        private bool ApplyRemoteTrainerSkillUpgrade(uint actorGuid, string skillId, bool fromPartner)
        {
            if (actorGuid == 0 || string.IsNullOrEmpty(skillId)) return false;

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
                    TrainerRefreshResetButtonMethod?.Invoke(anyScreen, null);
                    try { EventUpdatePlayerCurrency.Trigger(); } catch { }
                    applied = true;
                }
                else
                {
                    // Headless fallback when Trainer subscreen was never instantiated on this peer (Free Mode)
                    try
                    {
                        var unlock = SkillUtils.GetUnlockFromSkillId(skillId);
                        if (unlock != null && unlock.CostDefinition != null
                            && CostCalculation.AttemptSpendCost(unlock.CostDefinition, SourceType.INN))
                        {
                            actor.UnlockSkill(unlock, SourceType.INN);
                            EventSkillUpgradeCommitted.Trigger(skillId, actor.ActorGuid);
                            applied = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ModLoc.T(
                            $"[InnSync] Headless skill upgrade error {skillId}: {ex.Message}",
                            $"[InnSync] Ошибка фонового улучшения навыка {skillId}: {ex.Message}"));
                    }
                }
            }

            if (fromPartner && applied)
            {
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} upgraded skill: {skillId}",
                    $"{_net.PartnerName} улучшил навык: {skillId}"));
            }
            return applied;
        }

        private void ApplyRemoteTrainerCommit()
        {
            try
            {
                var anyScreen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>()
                    ?? Resources.FindObjectsOfTypeAll<InnUpgradeSkillsBhv>()
                        .FirstOrDefault(s => s != null && s.gameObject.scene.IsValid());
                if (anyScreen != null)
                {
                    AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillUpgrades")?.Invoke(anyScreen, null);
                    AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillUnlocks")?.Invoke(anyScreen, null);
                    TrainerUpdatePointLabelMethod?.Invoke(anyScreen, null);
                    TrainerRefreshResetButtonMethod?.Invoke(anyScreen, null);
                    try { EventUpdatePlayerCurrency.Trigger(); } catch { }
                    foreach (var btn in UnityEngine.Object.FindObjectsOfType<UpgradeSkillButton>())
                    {
                        if (btn != null && btn.isActiveAndEnabled)
                        {
                            try { btn.Refresh(); } catch { }
                        }
                    }
                }
                if (_net.IsHost)
                {
                    _pendingHostRunValuePatchAt = Time.unscaledTime + 0.10f;
                }
            }
            catch
            {
            }
        }

        private void ApplyRemoteTrainerReset(bool fromPartner)
        {
            var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>()
                ?? Resources.FindObjectsOfTypeAll<InnUpgradeSkillsBhv>()
                    .FirstOrDefault(s => s != null && s.gameObject.scene.IsValid());
            if (screen != null)
            {
                TrainerOnResetPressedMethod?.Invoke(screen, null);
                if (fromPartner)
                {
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} reset pending skill upgrades",
                        $"{_net.PartnerName} сбросил выбранные улучшения навыков"));
                }
            }
        }

        private bool ApplyRemoteTrainerPurchasePath(uint actorGuid, string pathId, bool fromPartner)
        {
            if (string.IsNullOrEmpty(pathId)) return false;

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
                    if (_net.IsHost)
                    {
                        var innDef = Singleton<InnBhv>.Instance?.GetInnInstance()?.GetInnDefinition();
                        var costDef = innDef?.ActorDataPathChangeCost;
                        var rdm = Singleton<GameTypeMgr>.Instance?.RunDataManager;
                        if (costDef != null && rdm != null)
                        {
                            float mult = rdm.GetStatValue(RunStatType.STORE_COST_BUY_MULTIPLIER, InnFeatureType.ACTOR_PATH_CHANGE.GetName());
                            if (!CostCalculation.AttemptSpendCost(costDef, mult, SourceType.INN))
                            {
                                _log.LogInfo(ModLoc.T(
                                    $"[InnSync] Insufficient funds for Path change '{pathId}' (actor={actorGuid}).",
                                    $"[InnSync] Недостаточно средств для смены пути '{pathId}' (actor={actorGuid})."));
                                return false;
                            }
                        }
                    }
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
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} changed hero Path ({pathId})",
                    $"{_net.PartnerName} сменил Путь героя ({pathId})"));
            }
            return applied;
        }

        private bool ApplyRemoteStageCoachRepair(bool isWheel, bool fromPartner)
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

            if (!clicked)
            {
                foreach (var btn in Resources.FindObjectsOfTypeAll<RunValueTransactionButtonBhv>())
                {
                    if (btn == null || !btn.gameObject.scene.IsValid()) continue;
                    var src = RvTxButtonSourceRef(btn);
                    if (src?.Definition?.m_RunValueType == targetType)
                    {
                        btn.OnClick();
                        clicked = true;
                        break;
                    }
                }
            }

            if (fromPartner && clicked)
            {
                _pushToast(isWheel
                    ? ModLoc.T($"{_net.PartnerName} repaired a stagecoach wheel", $"{_net.PartnerName} починил колесо дилижанса")
                    : ModLoc.T($"{_net.PartnerName} repaired stagecoach armor", $"{_net.PartnerName} починил броню дилижанса"));
            }
            return clicked;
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
                _log.LogWarning(ModLoc.T(
                    $"[InnSync] Error syncing cosmetics for hero {actorGuid}: {ex.Message}",
                    $"[InnSync] Ошибка синхронизации косметики героя {actorGuid}: {ex.Message}"));
            }
        }
    }
}
