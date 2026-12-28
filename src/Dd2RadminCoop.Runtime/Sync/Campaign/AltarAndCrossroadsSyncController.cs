using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.AltarOfHope;
using Assets.Code.Boss;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.Item;
using Assets.Code.Item.Events;
using Assets.Code.Library;
using Assets.Code.Loadout;
using Assets.Code.Options;
using Assets.Code.Profile;
using Assets.Code.Rules;
using Assets.Code.Run;
using Assets.Code.Source;
using Assets.Code.UI;
using Assets.Code.UI.Events;
using Assets.Code.UI.HeroSelect;
using Assets.Code.UI.Options;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Assets.Code.Unlock;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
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

        private static readonly AccessTools.FieldRef<HeroSelectBhv, List<HeroSelectActorUIBhv>> HeroSelectRosterObjectsRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, List<HeroSelectActorUIBhv>>("m_HeroSelectRosterObjects");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, string> HeroSelectSelectedPathIdRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, string>("m_SelectedPathId");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, Dictionary<GameObject, string>> HeroSelectPathsAddedRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, Dictionary<GameObject, string>>("m_pathsAdded");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, ActorPathComparisonBhv> HeroSelectPathComparisonRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, ActorPathComparisonBhv>("m_pathComparisonBhv");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, Button> HeroSelectPathConfirmBtnRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, Button>("m_pathConfirmButton");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, TMP_InputField> HeroSelectTextInputRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, TMP_InputField>("m_textInput");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, string> HeroSelectLastValidNameRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, string>("m_lastValidName");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, Dictionary<uint, HeroSelectActorUIBhv>> HeroSelectActorBhvsRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, Dictionary<uint, HeroSelectActorUIBhv>>("m_heroSelectActorBhvs");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, Dictionary<uint, ActorBhv>> HeroSelectSpawnedCacheRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, Dictionary<uint, ActorBhv>>("m_spawnedActorCache");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, ActorBhv> HeroSelectSpawnedActorRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, ActorBhv>("m_SpawnedActor");

        private static readonly AccessTools.FieldRef<BossSelectWidgetBhv, SelectBossOptionBhv> BossSelectedOptionRef =
            AccessTools.FieldRefAccess<BossSelectWidgetBhv, SelectBossOptionBhv>("m_selectedOption");

        private static readonly AccessTools.FieldRef<BossSelectWidgetBhv, Button> BossContinueBtnRef =
            AccessTools.FieldRefAccess<BossSelectWidgetBhv, Button>("m_continueButton");

        private static readonly MethodInfo HeroSelectPopulatePathUiMethod =
            AccessTools.Method(typeof(HeroSelectBhv), "PopulatePathUI", new[] { typeof(ActorDataPath), typeof(ActorInstance) });

        private static readonly MethodInfo HeroSelectPopulateRankPipsMethod =
            AccessTools.Method(typeof(HeroSelectBhv), "PopulateRankPips", new[] { typeof(ActorInstance) });

        private static readonly MethodInfo HeroSelectPopulateActorMethod =
            AccessTools.Method(typeof(HeroSelectBhv), "PopulateActor", new[] { typeof(ActorInstance) });

        private static readonly MethodInfo HeroSelectSpawnActorMethod =
            AccessTools.Method(typeof(HeroSelectBhv), "SpawnActor", new[] { typeof(uint) });

        private static readonly MethodInfo HeroSelectRepopulatePartyLoadoutsMethod =
            AccessTools.Method(typeof(HeroSelectBhv), "RepopulatePartyLoadouts");

        private static readonly MethodInfo SkillLoadoutRepopulateMethod =
            AccessTools.Method(typeof(SkillLoadoutWidgetBhv), "RepopulateLoadouts");

        private static readonly AccessTools.FieldRef<PlayerLoadoutMgr, PlayerLoadoutSaveInstance> LoadoutMgrSaveInstRef =
            AccessTools.FieldRefAccess<PlayerLoadoutMgr, PlayerLoadoutSaveInstance>("m_SaveInstance");

        private static readonly AccessTools.FieldRef<PlayerLoadoutMgr, bool> LoadoutMgrHasChangedRef =
            AccessTools.FieldRefAccess<PlayerLoadoutMgr, bool>("m_HasChangedSinceLastSave");

        private static readonly AccessTools.FieldRef<ActorLoadout, uint> ActorLoadoutGuidRef =
            AccessTools.FieldRefAccess<ActorLoadout, uint>("m_ActorLoadoutGuid");

        private static readonly AccessTools.FieldRef<PartyLoadout, uint> PartyLoadoutGuidRef =
            AccessTools.FieldRefAccess<PartyLoadout, uint>("m_PartyLoadoutGuid");

        private static readonly AccessTools.FieldRef<LoadoutSelectBhv, ActorInstance> LoadoutSelectActorRef =
            AccessTools.FieldRefAccess<LoadoutSelectBhv, ActorInstance>("m_actorInstance");

        private static readonly AccessTools.FieldRef<LoadoutSelectBhv, ActorLoadout> LoadoutSelectSkillRef =
            AccessTools.FieldRefAccess<LoadoutSelectBhv, ActorLoadout>("m_skillLoadout");

        private static readonly AccessTools.FieldRef<LoadoutSelectBhv, PartyLoadout> LoadoutSelectPartyRef =
            AccessTools.FieldRefAccess<LoadoutSelectBhv, PartyLoadout>("m_partyLoadout");

        private static readonly AccessTools.FieldRef<LoadoutSelectBhv, TMP_InputField> LoadoutSelectInputRef =
            AccessTools.FieldRefAccess<LoadoutSelectBhv, TMP_InputField>("m_nameInputLabel");

        private static readonly AccessTools.FieldRef<LoadoutSelectBhv, string> LoadoutSelectLastNameRef =
            AccessTools.FieldRefAccess<LoadoutSelectBhv, string>("m_lastValidName");

        private static readonly AccessTools.FieldRef<SkillLoadoutWidgetBhv, ActorInstance> SkillLoadoutWidgetActorRef =
            AccessTools.FieldRefAccess<SkillLoadoutWidgetBhv, ActorInstance>("m_actorInstance");

        private static readonly AccessTools.FieldRef<CharacterSheetCosmeticsBhv, uint> CosmeticsCurActorGuidRef =
            AccessTools.FieldRefAccess<CharacterSheetCosmeticsBhv, uint>("m_curActorGuid");

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly ReadyBarrier _barrier;
        private readonly FirstWinsArbiter _arbiter;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private int _applyingRemoteDepth;
        private bool _applyingRemote => _applyingRemoteDepth > 0;
        private int _localCrossroadsMutationDepth;

        // Dual-signature Confession confirmation state
        private string _localBossSignedId;
        private string _remoteBossSignedId;
        private string _signedBossDisplayName;
        private bool _waitingPartnerBossSignature;

        // Overlay assets for Confession dual-signature barrier
        private Texture2D _sigDimTex;
        private Texture2D _sigPlateTex;
        private GUIStyle _sigTitleStyle;
        private GUIStyle _sigSubStyle;
        private GUIStyle _sigBannerStyle;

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
            // Altar of Hope: candles, items, embark/exit, and "Подпруда" (AltarOptionsSubscreenBhv / OptionsItemBhv)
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
            TryPatch(harmony, typeof(OptionsItemBhv), "OnOptionsToggle",
                prefix: nameof(AltarOptionTogglePrefix));
            TryPatch(harmony, typeof(AltarOptionsSubscreenBhv), "OnScreenPushed",
                postfix: nameof(AltarOptionsScreenPushedPostfix));

            // Crossroads: roster slots, swaps, clear, random, loadouts, path, rename dice, reset, skills, embark
            TryPatch(harmony, typeof(HeroSelectBhv), "SetHeroSelection",
                prefix: nameof(SetHeroSelectionPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "AddToFirstPossibleSlot",
                prefix: nameof(AddToFirstPossibleSlotPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "SwapActorGuidsAtRosterIndexes",
                prefix: nameof(SwapActorGuidsPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "ClearRosterIndex",
                prefix: nameof(ClearRosterIndexPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "ClearRosterSlotWithActorGuid",
                prefix: nameof(ClearRosterWithGuidPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "OnRandomCompositionButton",
                prefix: nameof(RandomCompositionPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "SetPartyLoadout",
                prefix: nameof(SetPartyLoadoutPrefix), postfix: nameof(CrossroadsRosterChangedPostfix), finalizer: nameof(CrossroadsRosterChangedFinalizer));
            TryPatch(harmony, typeof(HeroSelectBhv), "SetSelectedActorPath",
                prefix: nameof(HeroSelectSetPathPrefix));
            TryPatch(harmony, typeof(HeroSelectBhv), "RollNewActorName",
                postfix: nameof(HeroSelectRollNamePostfix));
            TryPatch(harmony, typeof(LibraryActors), "ResetActor",
                postfix: nameof(CrossroadsResetActorPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "ConfirmRosterSelection",
                prefix: nameof(ConfirmRosterSelectionPrefix));

            // Character Sheet skills, cosmetics & saved hero/party loadouts (Host-authoritative save in loadout_<profile>.json)
            TryPatch(harmony, typeof(CharacterSheetSkillButtonBhv), "OnClick",
                prefix: nameof(CharacterSheetSkillButtonOnClickPrefix));
            TryPatch(harmony, typeof(CharacterSheetCosmeticsBhv), "OnKitButtonPressed",
                prefix: nameof(CosmeticButtonPressedPrefix));
            TryPatch(harmony, typeof(CharacterSheetCosmeticsBhv), "OnPaletteButtonPressed",
                prefix: nameof(CosmeticButtonPressedPrefix));
            TryPatch(harmony, typeof(CharacterSheetCosmeticsBhv), "OnHeroSkinButtonPressed",
                prefix: nameof(CosmeticButtonPressedPrefix));
            TryPatch(harmony, typeof(LoadoutSelectBhv), "OnClickSubmit",
                prefix: nameof(LoadoutSelectSubmitPrefix), postfix: nameof(LoadoutSelectSubmitPostfix));
            TryPatch(harmony, typeof(LoadoutSelectBhv), "OnEditNameButtonPressed",
                prefix: nameof(LoadoutEditNameButtonPrefix));
            TryPatch(harmony, typeof(LoadoutSelectBhv), "OnEditNameComplete",
                prefix: nameof(LoadoutRenamePrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "OnAddLoadoutButton",
                prefix: nameof(PartyLoadoutAddPrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(HeroSelectBhv), "OnDeleteLoadoutButton",
                prefix: nameof(PartyLoadoutDeletePrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(SkillLoadoutWidgetBhv), "OnAddLoadoutButton",
                prefix: nameof(SkillLoadoutAddPrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(SkillLoadoutWidgetBhv), "OnSaveLoadout",
                prefix: nameof(SkillLoadoutAddPrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(SkillLoadoutWidgetBhv), "OnDeleteLoadoutButton",
                prefix: nameof(SkillLoadoutDeletePrefix), postfix: nameof(HostLoadoutMutatedPostfix));
            TryPatch(harmony, typeof(EventActorChangeSkillEquipped), "Trigger",
                prefix: nameof(ChangeSkillEquippedPrefix));

            // Confession / Act selection & dual-signature barrier
            TryPatch(harmony, typeof(BossSelectWidgetBhv), "OnBossSelect",
                postfix: nameof(BossOptionSelectedPostfix));
            TryPatch(harmony, typeof(BossSelectWidgetBhv), "OnConfirm",
                prefix: nameof(BossConfirmPrefix));
        }

        private void TryPatch(Harmony harmony, Type targetType, string methodName, string prefix = null, string postfix = null, string finalizer = null)
        {
            try
            {
                MethodInfo method = AccessTools.Method(targetType, methodName);
                if (method == null)
                {
                    _log.LogWarning(ModLoc.T(
                        $"[CampaignSync] Method {targetType.Name}.{methodName} not found.",
                        $"[CampaignSync] Метод {targetType.Name}.{methodName} не найден."));
                    return;
                }
                HarmonyMethod pre = prefix != null ? new HarmonyMethod(typeof(AltarAndCrossroadsSyncController), prefix) : null;
                HarmonyMethod post = postfix != null ? new HarmonyMethod(typeof(AltarAndCrossroadsSyncController), postfix) : null;
                HarmonyMethod fin = finalizer != null ? new HarmonyMethod(typeof(AltarAndCrossroadsSyncController), finalizer) : null;
                harmony.Patch(method, prefix: pre, postfix: post, finalizer: fin);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Failed to patch {targetType?.Name}.{methodName}: {ex.Message}",
                    $"[CampaignSync] Ошибка патча {targetType?.Name}.{methodName}: {ex.Message}"));
            }
        }

        public void Reset()
        {
            _localCrossroadsMutationDepth = 0;
            _cachedBossSelectWidget = null;
            _nextBossWidgetFindAt = 0f;
            ClearBossSignatureState(restoreButtons: true);
        }

        public void DisposeResources()
        {
            if (_sigDimTex != null) { UnityEngine.Object.Destroy(_sigDimTex); _sigDimTex = null; }
            if (_sigPlateTex != null) { UnityEngine.Object.Destroy(_sigPlateTex); _sigPlateTex = null; }
            _cachedBossSelectWidget = null;
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        private BossSelectWidgetBhv _cachedBossSelectWidget;
        private float _nextBossWidgetFindAt;

        private BossSelectWidgetBhv GetCachedBossSelectWidget()
        {
            if (_cachedBossSelectWidget != null && _cachedBossSelectWidget.isActiveAndEnabled)
            {
                return _cachedBossSelectWidget;
            }
            if (Time.unscaledTime < _nextBossWidgetFindAt) return null;
            _nextBossWidgetFindAt = Time.unscaledTime + 0.25f;
            _cachedBossSelectWidget = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
            return _cachedBossSelectWidget;
        }

        public void OnModeChanged(GameModeType newMode)
        {
            _localCrossroadsMutationDepth = 0;
            ClearBossSignatureState(restoreButtons: false);

            if (newMode == GameModeType.ALTAR_OF_HOPE)
            {
                _barrier.BeginStage(BarrierStage.AltarEmbark);
                if (_net.IsHost && _net.IsPartnerConnected)
                {
                    BroadcastAltarOptionsSnapshot();
                }
            }
            else if (newMode == GameModeType.HERO_SELECT)
            {
                _barrier.BeginStage(BarrierStage.CrossroadsEmbark);
                CaptureCurrentCrossroadsOwnership();
                if (_net.IsHost && _net.IsPartnerConnected)
                {
                    BroadcastLoadoutsSnapshot(saveToDiskFirst: false);
                }
            }
            else if (newMode == GameModeType.INN)
            {
                if (_net.IsHost && _net.IsPartnerConnected)
                {
                    BroadcastLoadoutsSnapshot(saveToDiskFirst: false);
                }
            }
        }

        public void CaptureCurrentCrossroadsOwnership(bool forceBroadcast = false)
        {
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;
            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected == null) return;

            var activeGuids = new List<uint>(selected.Count);
            for (int i = 0; i < selected.Count; i++)
            {
                if (selected[i] != 0) activeGuids.Add(selected[i]);
            }

            if (activeGuids.Count == 0)
            {
                if (!_net.IsGuest)
                {
                    _ownership.Clear();
                }
                return;
            }

            if (Dd2RadminCoopRuntime.Instance != null)
            {
                Dd2RadminCoopRuntime.Instance.ReconcileOwnershipWithActiveParty(forceBroadcast: forceBroadcast, explicitGuids: activeGuids);
            }
            else if (!_net.IsGuest)
            {
                bool changed = _ownership.ReconcileWithParty(activeGuids);
                if ((changed || forceBroadcast) && _net.IsHost && _net.IsPartnerConnected)
                {
                    _net.SendReliable(PacketType.HeroOwnershipSync, _ownership.Write);
                }
            }
        }

        public void ApplyIncomingCommand(CampaignCommandPacket pkt)
        {
            if (pkt == null) return;

            // Host first-wins arbitration for Guest requests
            if (_net.IsHost)
            {
                if (pkt.IsRequestToHost)
                {
                    HandleGuestRequestOnHost(pkt);
                    return;
                }

                // Host strictly rejects un-arbitrated Host-only commits from Guest (e.g., SyncLoadoutsSnapshot).
                bool allowedPeerToHost = pkt.ActionType == CampaignActionType.BossConfessionSign
                    || pkt.ActionType == CampaignActionType.AltarSelectBossConfession
                    || pkt.ActionType == CampaignActionType.AltarToggleOption
                    || pkt.ActionType == CampaignActionType.CrossroadsToggleSkillEquipped
                    || pkt.ActionType == CampaignActionType.CrossroadsSyncHeroState
                    || pkt.ActionType == CampaignActionType.CrossroadsResetHero;
                if (!allowedPeerToHost)
                {
                    _log.LogWarning(ModLoc.T(
                        $"[CampaignSync] Rejected packet {pkt.ActionType} from Guest with IsRequestToHost=false.",
                        $"[CampaignSync] Отклонён пакет {pkt.ActionType} от Гостя с IsRequestToHost=false."));
                    return;
                }

                if ((pkt.ActionType == CampaignActionType.CrossroadsToggleSkillEquipped
                        || pkt.ActionType == CampaignActionType.CrossroadsSyncHeroState
                        || pkt.ActionType == CampaignActionType.CrossroadsResetHero)
                    && pkt.ActorGuid != 0)
                {
                    GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                    EnsureOwnershipLoadedForMode(mode);
                    bool guestOwnsOrUnassigned = mode == GameModeType.HERO_SELECT
                        ? !_ownership.Map.ContainsKey(pkt.ActorGuid) || _ownership.CanControlHero(SessionRules.GuestPeerId, pkt.ActorGuid, _getRules(), partnerConnected: true)
                        : _ownership.CanControlHero(SessionRules.GuestPeerId, pkt.ActorGuid, _getRules(), partnerConnected: true);
                    if (!guestOwnsOrUnassigned)
                    {
                        _log.LogWarning(ModLoc.T(
                            $"[CampaignSync] Rejected Guest attempt to modify non-owned hero {pkt.ActorGuid} ({pkt.ActionType}).",
                            $"[CampaignSync] Отклонена попытка Гостя изменить чужого героя {pkt.ActorGuid} ({pkt.ActionType})."));
                        return;
                    }
                }
            }

            _applyingRemoteDepth++;
            try
            {
                switch (pkt.ActionType)
                {
                    case CampaignActionType.AltarSpendCandle:
                        ApplyRemoteAltarCandleSpend(pkt.StringArg1);
                        break;

                    case CampaignActionType.AltarToggleOption:
                        ApplyRemoteAltarOption(pkt.StringArg1, pkt.BoolArg, fromPartner: pkt.SenderPeerId != _net.LocalPeerId);
                        break;

                    case CampaignActionType.AltarSyncAllOptions:
                        ApplyRemoteAltarOptionsSnapshot(pkt.StringArg1);
                        break;

                    case CampaignActionType.AltarSelectBossConfession:
                        ApplyRemoteBossOptionSelected(pkt.StringArg1, pkt.SenderPeerId);
                        break;

                    case CampaignActionType.BossConfessionSign:
                        ApplyRemoteBossSignature(pkt.SenderPeerId, pkt.StringArg1);
                        break;

                    case CampaignActionType.BossConfessionCommit:
                        ApplyRemoteBossCommit(pkt.StringArg1);
                        break;

                    case CampaignActionType.CrossroadsAssignHeroSlot:
                    {
                        var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                        if (hs != null)
                        {
                            hs.SetHeroSelection(pkt.ActorGuid, pkt.SlotIndex, playNarration: false);
                            CaptureCurrentCrossroadsOwnership();
                            _barrier.SetReady(pkt.SenderPeerId, false);
                            _pushToast(ModLoc.T(
                                $"Partner placed hero in slot #{pkt.SlotIndex + 1}",
                                $"Напарник выбрал героя в слот #{pkt.SlotIndex + 1}"));
                        }
                        break;
                    }

                    case CampaignActionType.CrossroadsFullRosterSync:
                    {
                        ApplyRemoteCrossroadsFullRoster(pkt.SenderPeerId, pkt.StringArg1, applyAllSlots: pkt.BoolArg);
                        break;
                    }

                    case CampaignActionType.CrossroadsSelectPreviewHero:
                    {
                        ApplyRemoteCrossroadsPreviewHero(pkt.ActorGuid);
                        break;
                    }

                    case CampaignActionType.SyncLoadoutsSnapshot:
                    {
                        ApplyRemoteLoadoutsSnapshot(pkt.StringArg1);
                        break;
                    }

                    case CampaignActionType.CrossroadsSelectPath:
                    {
                        ApplyRemoteCrossroadsPath(pkt.ActorGuid, pkt.StringArg1, fromPartner: pkt.SenderPeerId != _net.LocalPeerId);
                        break;
                    }

                    case CampaignActionType.CrossroadsSyncHeroState:
                    {
                        ApplyRemoteCrossroadsHeroState(pkt.ActorGuid, pkt.StringArg1);
                        break;
                    }

                    case CampaignActionType.CrossroadsResetHero:
                    {
                        ApplyRemoteCrossroadsResetHero(pkt.ActorGuid, fromPartner: pkt.SenderPeerId != _net.LocalPeerId);
                        break;
                    }

                    case CampaignActionType.CrossroadsToggleSkillEquipped:
                    {
                        ActorInstance actor = FindActorInstance(pkt.ActorGuid);
                        if (actor != null)
                        {
                            actor.SetCombatSkillEquipped(pkt.StringArg1, pkt.BoolArg, true);
                        }
                        else
                        {
                            EventActorChangeSkillEquipped.Trigger(pkt.ActorGuid, pkt.StringArg1, pkt.BoolArg, refreshStats: true);
                        }

                        RefreshOpenSkillButtonsUi();
                        RefreshCrossroadsHeroPipsIfViewing(pkt.ActorGuid, actor);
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
                        _log.LogInfo(ModLoc.T(
                            "[CampaignSync] Received Altar of Hope departure command.",
                            "[CampaignSync] Получена команда выезда с Алтаря Надежды."));
                        TriggerLocalAltarExit();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error applying command {pkt.ActionType}: {ex}",
                    $"[CampaignSync] Ошибка применения команды {pkt.ActionType}: {ex}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private void HandleGuestRequestOnHost(CampaignCommandPacket req)
        {
            var rules = _getRules();
            double now = Time.unscaledTime;

            switch (req.ActionType)
            {
                case CampaignActionType.AltarSpendCandle:
                {
                    bool isItemTable = !string.IsNullOrEmpty(req.StringArg1)
                        && req.StringArg1.StartsWith("ITEM_TABLE|", StringComparison.Ordinal);
                    string normalizedKey;
                    if (isItemTable)
                    {
                        string tId = req.StringArg1.Substring("ITEM_TABLE|".Length).Split('|')[0];
                        normalizedKey = $"altar-item:{tId}";
                    }
                    else
                    {
                        string trackId = (req.StringArg1 ?? string.Empty).Split('|')[0];
                        normalizedKey = $"altar-spend:{trackId}";
                    }
                    if (!_arbiter.TryClaim(normalizedKey, now, 0.8))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "This Altar node has already been processed",
                            "Эта веха Алтаря уже обработана")));
                        return;
                    }

                    if (isItemTable)
                    {
                        string tableId = req.StringArg1.Substring("ITEM_TABLE|".Length);
                        string preRngB64 = CapturePreRngBase64();
                        _applyingRemoteDepth++;
                        try
                        {
                            ApplyRemoteAltarItemPurchase(tableId, string.Empty);
                        }
                        finally
                        {
                            _applyingRemoteDepth--;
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

                    _applyingRemoteDepth++;
                    try
                    {
                        ApplyRemoteAltarCandleSpend(req.StringArg1);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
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

                case CampaignActionType.AltarToggleOption:
                {
                    if (string.IsNullOrEmpty(req.StringArg1)) return;
                    if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "Only the Host can change Altar options in this mode",
                            "В текущем режиме модификаторы Подпруды меняет Хост")));
                        BroadcastAltarOptionsSnapshot();
                        return;
                    }

                    if (!_arbiter.TryClaim($"altar-opt:{req.StringArg1}", now, 0.25)) return;

                    _applyingRemoteDepth++;
                    try
                    {
                        ApplyRemoteAltarOption(req.StringArg1, req.BoolArg, fromPartner: true);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }

                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.AltarToggleOption,
                        StringArg1 = req.StringArg1,
                        BoolArg = req.BoolArg
                    }.Write);
                    break;
                }

                case CampaignActionType.AltarSelectBossConfession:
                {
                    _applyingRemoteDepth++;
                    try
                    {
                        ApplyRemoteBossOptionSelected(req.StringArg1, req.SenderPeerId);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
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
                    if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "Wait for your partner to finish loading before embarking",
                            "Дождитесь загрузки напарника перед выездом")));
                        return;
                    }
                    if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "Only the Host can depart from the Altar in this mode",
                            "В текущем режиме выезд с Алтаря запускает Хост")));
                        return;
                    }
                    if (!_arbiter.TryClaim("altar-embark", now, 2.0)) return;

                    _log.LogInfo(ModLoc.T(
                        "[CampaignSync] Guest initiated Altar of Hope departure -> synchronized exit for both.",
                        "[CampaignSync] Гость инициировал выезд с Алтаря Надежды (FullSyncMode) -> синхронный выезд обоих."));
                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.AltarConfirmEmbark
                    }.Write);

                    _applyingRemoteDepth++;
                    try
                    {
                        TriggerLocalAltarExit();
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }
                    break;
                }

                case CampaignActionType.CrossroadsAssignHeroSlot:
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs == null) return;

                    _applyingRemoteDepth++;
                    try
                    {
                        if (req.SlotIndex == -1 && req.ActorGuid != 0)
                        {
                            hs.AddToFirstPossibleSlot(req.ActorGuid);
                        }
                        else if (req.SlotIndex == -2 && req.ActorGuid != 0)
                        {
                            hs.ClearRosterSlotWithActorGuid(req.ActorGuid);
                        }
                        else if (req.SlotIndex >= 0 && req.ActorGuid == 0)
                        {
                            ClearRosterSlotWithVisual(hs, req.SlotIndex);
                        }
                        else if (req.SlotIndex >= 0 && req.ActorGuid != 0)
                        {
                            hs.SetHeroSelection(req.ActorGuid, req.SlotIndex, playNarration: false);
                        }
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }

                    _barrier.SetReady(req.SenderPeerId, false);
                    BroadcastCurrentCrossroadsRoster(isFullShuffle: true);
                    break;
                }

                case CampaignActionType.CrossroadsSelectPath:
                {
                    if (req.ActorGuid == 0 || string.IsNullOrEmpty(req.StringArg1)) return;
                    EnsureOwnershipLoadedForMode(ProfileCheckpointCoordinator.GetCurrentGameMode());
                    if (_ownership.Map.ContainsKey(req.ActorGuid)
                        && !_ownership.CanControlHero(SessionRules.GuestPeerId, req.ActorGuid, _getRules(), _net.IsPartnerConnected))
                    {
                        _log.LogWarning(ModLoc.T(
                            $"[AltarCrossroads] Rejected Guest attempt to change Path of non-owned hero (guid={req.ActorGuid}).",
                            $"[AltarCrossroads] Отклонена попытка Гостя сменить путь чужого героя (guid={req.ActorGuid})."));
                        return;
                    }
                    if (!_arbiter.TryClaim($"cr-path:{req.ActorGuid}", now, 0.25)) return;

                    _applyingRemoteDepth++;
                    try
                    {
                        ApplyRemoteCrossroadsPath(req.ActorGuid, req.StringArg1, fromPartner: true);
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }

                    _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = req.SenderPeerId,
                        IsRequestToHost = false,
                        ActionType = CampaignActionType.CrossroadsSelectPath,
                        ActorGuid = req.ActorGuid,
                        StringArg1 = req.StringArg1
                    }.Write);
                    break;
                }

                case CampaignActionType.CrossroadsSelectPreviewHero:
                {
                    // Tabs/preview hero selection are always asynchronous in v2.
                    break;
                }

                case CampaignActionType.LoadoutMutationRequest:
                {
                    HandleLoadoutMutationRequestOnHost(req);
                    break;
                }

                case CampaignActionType.CrossroadsFullRosterSync:
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs == null) return;

                    string cmd = req.StringArg1 ?? string.Empty;
                    _applyingRemoteDepth++;
                    try
                    {
                        if (cmd == "RANDOM")
                        {
                            hs.OnRandomCompositionButton();
                        }
                        else if (cmd.StartsWith("SWAP|", StringComparison.Ordinal))
                        {
                            string[] parts = cmd.Split('|');
                            if (parts.Length == 3
                                && int.TryParse(parts[1], out int idx1)
                                && int.TryParse(parts[2], out int idx2))
                            {
                                List<uint> current = SelectedActorGuidsRef(hs);
                                if (current != null && idx1 >= 0 && idx2 >= 0 && idx1 < current.Count && idx2 < current.Count && idx1 != idx2)
                                {
                                    uint g1 = current[idx1];
                                    uint g2 = current[idx2];
                                    if (g1 != 0) ClearRosterSlotWithVisual(hs, idx1);
                                    if (g2 != 0) ClearRosterSlotWithVisual(hs, idx2);
                                    if (g2 != 0) hs.SetHeroSelection(g2, idx1, playNarration: false);
                                    if (g1 != 0) hs.SetHeroSelection(g1, idx2, playNarration: false);
                                }
                            }
                        }
                        else if (cmd.StartsWith("LOADOUT|", StringComparison.Ordinal))
                        {
                            string raw = cmd.Substring("LOADOUT|".Length);
                            var guids = new List<uint>(4);
                            foreach (string part in raw.Split(','))
                            {
                                if (uint.TryParse(part.Trim(), out uint g))
                                {
                                    guids.Add(g);
                                }
                            }
                            if (guids.Count > 0)
                            {
                                hs.SetPartyLoadout(guids);
                            }
                        }
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }

                    _barrier.SetReady(req.SenderPeerId, false);
                    BroadcastCurrentCrossroadsRoster(isFullShuffle: true);
                    break;
                }

                case CampaignActionType.CrossroadsConfirmEmbark:
                {
                    if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "Wait for your partner to finish loading before embarking",
                            "Дождитесь загрузки напарника перед выездом")));
                        return;
                    }
                    if (!rules.CanTriggerEmbark(SessionRules.GuestPeerId))
                    {
                        _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                            "Only the Host can embark from the Crossroads in this mode",
                            "В текущем режиме старт с Перекрёстка запускает Хост")));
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

                    _applyingRemoteDepth++;
                    try
                    {
                        UnityEngine.Object.FindObjectOfType<HeroSelectBhv>()?.ConfirmRosterSelection();
                    }
                    finally
                    {
                        _applyingRemoteDepth--;
                    }
                    break;
                }
            }
        }

        // =========================================================================
        // ALTAR OF HOPE: PODPRUDA (ALTAR OPTIONS SUBSCREEN) SYNC
        // =========================================================================

        public void BroadcastAltarOptionsSnapshot()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;

            try
            {
                var allOpts = CustomEnum<OptionsValue>.GetInstances();
                if (allOpts == null) return;

                var entries = new List<string>();
                for (int i = 0; i < allOpts.Count; i++)
                {
                    OptionsValue opt = allOpts[i];
                    if (opt == null || opt.m_optionGroup != OptionsValue.OptionGroup.ALTAR) continue;
                    bool val = ReadAltarOptionBool(opt);
                    entries.Add($"{opt.GetName()}={(val ? "1" : "0")}");
                }

                if (entries.Count == 0) return;

                string payload = string.Join(";", entries);
                CoopDiagLog.Write("ALTAR_OPTS_SNAPSHOT_OUT", payload);
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.AltarSyncAllOptions,
                    StringArg1 = payload
                }.Write);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error broadcasting Altar options: {ex.Message}",
                    $"[CampaignSync] Ошибка отправки настроек Подпруды: {ex.Message}"));
            }
        }

        private static bool ReadAltarOptionBool(OptionsValue opt)
        {
            if (opt == null) return false;
            switch (opt.m_saveType)
            {
                case OptionsValue.OptionSaveType.PROFILE:
                {
                    var profile = SingletonMonoBehaviour<ProfileBhv>.HasInstance(false)
                        ? SingletonMonoBehaviour<ProfileBhv>.Instance?.GetCurrentProfile()
                        : null;
                    if (profile != null) return profile.GetBoolValue(opt);
                    return OptionsGame.Instance != null && OptionsGame.Instance.ProfileOptions != null
                        && OptionsGame.Instance.ProfileOptions.GetBoolValue(opt);
                }
                case OptionsValue.OptionSaveType.RUN:
                {
                    var runBhv = SingletonMonoBehaviour<RunBhv>.HasInstance(false) ? SingletonMonoBehaviour<RunBhv>.Instance : null;
                    if (runBhv != null && runBhv.RunOptions != null) return runBhv.RunOptions.GetBoolValue(opt);
                    return false;
                }
                case OptionsValue.OptionSaveType.DEVICE:
                {
                    var dev = SingletonMonoBehaviour<OptionsDeviceBhv>.HasInstance(false) ? SingletonMonoBehaviour<OptionsDeviceBhv>.Instance : null;
                    return dev != null && dev.GetBoolPref(opt);
                }
                default:
                    return OptionsGame.Instance != null && OptionsGame.Instance.ProfileOptions != null
                        && OptionsGame.Instance.ProfileOptions.GetBoolValue(opt);
            }
        }

        private static OptionsValue FindAltarOptionByName(string optionName)
        {
            if (string.IsNullOrEmpty(optionName)) return null;
            var allOpts = CustomEnum<OptionsValue>.GetInstances();
            if (allOpts == null) return null;
            for (int i = 0; i < allOpts.Count; i++)
            {
                OptionsValue opt = allOpts[i];
                if (opt != null
                    && opt.m_optionGroup == OptionsValue.OptionGroup.ALTAR
                    && string.Equals(opt.GetName(), optionName, StringComparison.OrdinalIgnoreCase))
                {
                    return opt;
                }
            }
            return null;
        }

        private void ApplyRemoteAltarOption(string optionName, bool newValue, bool fromPartner)
        {
            OptionsValue opt = FindAltarOptionByName(optionName);
            if (opt == null)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Altar option '{optionName}' not found.",
                    $"[CampaignSync] Не найдена опция Подпруды '{optionName}'."));
                return;
            }

            ApplyAltarOptionLocally(opt, newValue);
            CoopDiagLog.Write("ALTAR_OPT_APPLY", $"opt={optionName} val={newValue}");

            if (fromPartner)
            {
                string label = ResolveAltarOptionDisplayName(opt);
                _pushToast(ModLoc.T(
                    $"Altar Options: '{label}' — {(newValue ? "ON" : "OFF")}",
                    $"Подпруда: «{label}» — {(newValue ? "ВКЛ" : "ВЫКЛ")}"));
            }
        }

        private void ApplyRemoteAltarOptionsSnapshot(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return;
            string[] pairs = payload.Split(';');
            int applied = 0;
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq <= 0 || eq >= pairs[i].Length - 1) continue;
                string name = pairs[i].Substring(0, eq).Trim();
                bool val = pairs[i].Substring(eq + 1).Trim() == "1";
                OptionsValue opt = FindAltarOptionByName(name);
                if (opt != null)
                {
                    ApplyAltarOptionLocally(opt, val);
                    applied++;
                }
            }
            CoopDiagLog.Write("ALTAR_OPTS_SNAPSHOT_APPLY", $"count={applied}");
        }

        private static void ApplyAltarOptionLocally(OptionsValue opt, bool newValue)
        {
            if (opt == null) return;

            try
            {
                if (opt.m_saveType == OptionsValue.OptionSaveType.GAME)
                {
                    OptionsGame.Instance?.ProfileOptions?.SetBoolValue(opt, newValue);
                }
                else if (opt.m_saveType == OptionsValue.OptionSaveType.DEVICE)
                {
                    if (SingletonMonoBehaviour<OptionsDeviceBhv>.HasInstance(false))
                    {
                        SingletonMonoBehaviour<OptionsDeviceBhv>.Instance?.SaveBoolPref(opt, newValue);
                    }
                }
                else if (opt.m_saveType == OptionsValue.OptionSaveType.RUN)
                {
                    if (SingletonMonoBehaviour<RunBhv>.HasInstance(false))
                    {
                        SingletonMonoBehaviour<RunBhv>.Instance?.RunOptions?.SetBoolValue(opt, newValue);
                    }
                }
                else if (opt.m_saveType == OptionsValue.OptionSaveType.PROFILE)
                {
                    OptionsGame.Instance?.ProfileOptions?.SetBoolValue(opt, newValue);
                    if (SingletonMonoBehaviour<ProfileBhv>.HasInstance(false))
                    {
                        SingletonMonoBehaviour<ProfileBhv>.Instance?.GetCurrentProfile()?.SetBoolValue(opt, newValue);
                    }
                }

                EventOptionsValueChanged.Trigger(opt);

                foreach (var item in UnityEngine.Object.FindObjectsOfType<OptionsItemBhv>())
                {
                    if (item == null || item.OptionValue != opt) continue;
                    var toggle = item.GetComponentInChildren<Toggle>(true);
                    if (toggle != null)
                    {
                        toggle.SetIsOnWithoutNotify(newValue);
                    }
                    try { item.Refresh(false); } catch { }
                }

                if (ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.ALTAR_OF_HOPE)
                {
                    try { SaveUtils.SaveCurrentProfile(); } catch { }
                }
            }
            catch
            {
            }
        }

        private static string ResolveAltarOptionDisplayName(OptionsValue opt)
        {
            if (opt == null) return string.Empty;
            try
            {
                foreach (var item in UnityEngine.Object.FindObjectsOfType<OptionsItemBhv>())
                {
                    if (item != null && item.OptionValue == opt)
                    {
                        var lbl = Traverse.Create(item).Field("m_optionNameLabel").GetValue<TextMeshProUGUI>();
                        if (lbl != null && !string.IsNullOrWhiteSpace(lbl.text))
                        {
                            return lbl.text.Trim();
                        }
                    }
                }
            }
            catch
            {
            }
            return opt.GetName();
        }

        private static bool AltarOptionTogglePrefix(OptionsItemBhv __instance, GameObject parent)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            OptionsValue optVal = __instance.OptionValue;
            if (optVal == null || optVal.m_optionGroup != OptionsValue.OptionGroup.ALTAR) return true;

            Toggle toggle = parent != null
                ? parent.GetComponentInChildren<Toggle>()
                : __instance.GetComponentInChildren<Toggle>();
            if (toggle == null) return true;

            bool newVal = toggle.isOn;
            string optName = optVal.GetName();

            if (inst._net.IsGuest)
            {
                var rules = inst._getRules();
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    inst._applyingRemoteDepth++;
                    try { toggle.SetIsOnWithoutNotify(!newVal); }
                    finally { inst._applyingRemoteDepth--; }
                    inst._pushToast(ModLoc.T(
                        "Only the Host can change Altar options in this mode",
                        "В этом режиме модификаторы Подпруды меняет Хост"));
                    return false;
                }

                // Revert visually until Host commits authoritative state
                inst._applyingRemoteDepth++;
                try { toggle.SetIsOnWithoutNotify(!newVal); }
                finally { inst._applyingRemoteDepth--; }

                CoopDiagLog.Write("ALTAR_OPT_REQ", $"opt={optName} val={newVal}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.AltarToggleOption,
                    StringArg1 = optName,
                    BoolArg = newVal
                }.Write);
                return false;
            }

            CoopDiagLog.Write("ALTAR_OPT_OUT", $"opt={optName} val={newVal}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarToggleOption,
                StringArg1 = optName,
                BoolArg = newVal
            }.Write);
            return true;
        }

        private static void AltarOptionsScreenPushedPostfix()
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsHost || !inst._net.IsPartnerConnected) return;
            inst.BroadcastAltarOptionsSnapshot();
        }

        // =========================================================================
        // CONFESSION / ACT SELECTION & DUAL-SIGNATURE BARRIER
        // =========================================================================

        private void ClearBossSignatureState(bool restoreButtons)
        {
            bool wasWaiting = _waitingPartnerBossSignature;
            _localBossSignedId = null;
            _remoteBossSignedId = null;
            _signedBossDisplayName = null;
            _waitingPartnerBossSignature = false;

            if (restoreButtons && wasWaiting)
            {
                var widget = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
                if (widget != null)
                {
                    SetBossWidgetButtonsInteractable(widget, true);
                }
            }
        }

        private static void SetBossWidgetButtonsInteractable(BossSelectWidgetBhv widget, bool interactable)
        {
            if (widget == null) return;
            try
            {
                foreach (var btn in widget.GetComponentsInChildren<Button>(true))
                {
                    if (btn != null) btn.interactable = interactable;
                }
            }
            catch
            {
            }
        }

        private static SelectBossOptionBhv FindBossOptionWidget(BossSelectWidgetBhv widget, string bossId)
        {
            if (widget == null || string.IsNullOrEmpty(bossId)) return null;
            foreach (var opt in widget.GetComponentsInChildren<SelectBossOptionBhv>(true))
            {
                if (opt == null) continue;
                BossDefinition def = opt.GetBossDefinition();
                if (def != null && string.Equals(def.m_Id, bossId, StringComparison.OrdinalIgnoreCase))
                {
                    return opt;
                }
            }
            return null;
        }

        private static string ExtractBossOptionDisplayName(SelectBossOptionBhv option, string fallbackId)
        {
            if (option != null)
            {
                try
                {
                    var tmp = option.GetComponentInChildren<TMP_Text>();
                    if (tmp != null && !string.IsNullOrWhiteSpace(tmp.text))
                    {
                        return tmp.text.Trim();
                    }
                }
                catch
                {
                }
            }
            return fallbackId ?? string.Empty;
        }

        public string GetActiveBossSelectId()
        {
            try
            {
                var widget = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
                if (widget == null || !widget.isActiveAndEnabled || !widget.gameObject.activeInHierarchy) return string.Empty;
                SelectBossOptionBhv cur = BossSelectedOptionRef(widget);
                return cur?.GetBossDefinition()?.m_Id ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public void BroadcastBossSelectStateIfActive()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            string bossId = GetActiveBossSelectId();
            if (!string.IsNullOrEmpty(bossId))
            {
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.AltarSelectBossConfession,
                    StringArg1 = bossId
                }.Write);
            }
            if (!string.IsNullOrEmpty(_localBossSignedId))
            {
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.BossConfessionSign,
                    StringArg1 = _localBossSignedId
                }.Write);
            }
        }

        public bool ApplyBossOptionSelectionForCatchup(string bossId)
        {
            if (string.IsNullOrEmpty(bossId)) return false;
            _applyingRemoteDepth++;
            try
            {
                return SelectBossOptionLocally(bossId, out _);
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private bool SelectBossOptionLocally(string bossId, out SelectBossOptionBhv matchedOption)
        {
            matchedOption = null;
            if (string.IsNullOrEmpty(bossId)) return false;

            var widget = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
            if (widget == null || !widget.isActiveAndEnabled) return false;

            matchedOption = FindBossOptionWidget(widget, bossId);
            if (matchedOption == null) return false;

            SelectBossOptionBhv cur = BossSelectedOptionRef(widget);
            if (cur != matchedOption)
            {
                matchedOption.OnSelected();
            }
            return true;
        }

        private void ApplyRemoteBossOptionSelected(string bossId, byte senderPeerId)
        {
            if (string.IsNullOrEmpty(bossId)) return;

            bool hadPendingForDifferent = (!string.IsNullOrEmpty(_localBossSignedId) && !string.Equals(_localBossSignedId, bossId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(_remoteBossSignedId) && !string.Equals(_remoteBossSignedId, bossId, StringComparison.OrdinalIgnoreCase));

            if (hadPendingForDifferent)
            {
                ClearBossSignatureState(restoreButtons: true);
                if (senderPeerId != _net.LocalPeerId)
                {
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} selected another chapter — signatures reset",
                        $"{_net.PartnerName} выбрал другую главу — подписи сброшены"));
                }
            }

            if (SelectBossOptionLocally(bossId, out var matched))
            {
                string label = ExtractBossOptionDisplayName(matched, bossId);
                CoopDiagLog.Write("BOSS_OPTION_APPLY", $"bossId={bossId} label='{label}'");
            }
        }

        private void ApplyRemoteBossSignature(byte senderPeerId, string bossId)
        {
            if (string.IsNullOrEmpty(bossId)) return;

            _remoteBossSignedId = bossId;
            SelectBossOptionLocally(bossId, out var matched);
            string label = ExtractBossOptionDisplayName(matched, bossId);
            CoopDiagLog.Write("BOSS_SIGN_IN", $"from={senderPeerId} bossId={bossId} localSigned={_localBossSignedId}");

            if (string.Equals(_localBossSignedId, bossId, StringComparison.OrdinalIgnoreCase))
            {
                // Both players have now signed the exact same chapter!
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = _net.LocalPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.BossConfessionCommit,
                    StringArg1 = bossId
                }.Write);
                ExecuteBossConfirmLocally(bossId);
                return;
            }

            _signedBossDisplayName = label;
            _pushToast(ModLoc.T(
                $"{_net.PartnerName} signed chapter '{label}' — add your signature!",
                $"{_net.PartnerName} подписал главу «{label}» — поставьте Вашу подпись!"));
        }

        private float _lastBossCommitExecutedAt = -10f;

        private void ApplyRemoteBossCommit(string bossId)
        {
            if (Time.unscaledTime - _lastBossCommitExecutedAt < 2.0f) return;
            CoopDiagLog.Write("BOSS_COMMIT_IN", $"bossId={bossId}");
            ExecuteBossConfirmLocally(bossId);
        }

        private void ExecuteBossConfirmLocally(string bossId)
        {
            if (Time.unscaledTime - _lastBossCommitExecutedAt < 2.0f) return;
            _lastBossCommitExecutedAt = Time.unscaledTime;
            ClearBossSignatureState(restoreButtons: true);

            var widget = UnityEngine.Object.FindObjectOfType<BossSelectWidgetBhv>();
            if (widget == null || !widget.isActiveAndEnabled) return;
            _applyingRemoteDepth++;
            try
            {
                if (!string.IsNullOrEmpty(bossId))
                {
                    SelectBossOptionLocally(bossId, out _);
                }
                SetBossWidgetButtonsInteractable(widget, true);
                AccessTools.Method(typeof(BossSelectWidgetBhv), "OnConfirm")?.Invoke(widget, null);
                CoopDiagLog.Write("BOSS_CONFIRM_EXEC", $"bossId={bossId}");
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private static void BossOptionSelectedPostfix(BossSelectWidgetBhv __instance, SelectBossOptionBhv selectedOption)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || selectedOption == null) return;

            BossDefinition def = selectedOption.GetBossDefinition();
            if (def == null || string.IsNullOrEmpty(def.m_Id)) return;

            string bossId = def.m_Id;
            if (!string.IsNullOrEmpty(inst._remoteBossSignedId)
                && !string.Equals(inst._remoteBossSignedId, bossId, StringComparison.OrdinalIgnoreCase))
            {
                inst.ClearBossSignatureState(restoreButtons: true);
            }

            CoopDiagLog.Write("BOSS_OPTION_OUT", $"bossId={bossId}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = inst._net.IsGuest,
                ActionType = CampaignActionType.AltarSelectBossConfession,
                StringArg1 = bossId
            }.Write);
        }

        private static bool BossConfirmPrefix(BossSelectWidgetBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            SelectBossOptionBhv selectedOpt = BossSelectedOptionRef(__instance);
            BossDefinition def = selectedOpt?.GetBossDefinition();
            if (def == null || string.IsNullOrEmpty(def.m_Id)) return true;

            string bossId = def.m_Id;
            string label = ExtractBossOptionDisplayName(selectedOpt, bossId);

            if (inst._waitingPartnerBossSignature)
            {
                return false;
            }

            inst._localBossSignedId = bossId;
            inst._signedBossDisplayName = label;

            CoopDiagLog.Write("BOSS_SIGN_OUT", $"bossId={bossId} remoteSigned={inst._remoteBossSignedId}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.BossConfessionSign,
                StringArg1 = bossId
            }.Write);

            if (string.Equals(inst._remoteBossSignedId, bossId, StringComparison.OrdinalIgnoreCase))
            {
                // Companion already signed this exact chapter -> both proceed immediately!
                inst._lastBossCommitExecutedAt = Time.unscaledTime;
                inst.ClearBossSignatureState(restoreButtons: false);
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = inst._net.LocalPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.BossConfessionCommit,
                    StringArg1 = bossId
                }.Write);
                return true;
            }

            // First signer: block input and wait for companion's signature!
            inst._waitingPartnerBossSignature = true;
            SetBossWidgetButtonsInteractable(__instance, false);
            return false;
        }

        public void DrawBossSignatureOverlayOnGui()
        {
            if (!_net.IsPartnerConnected)
            {
                if (_waitingPartnerBossSignature || !string.IsNullOrEmpty(_remoteBossSignedId))
                {
                    ClearBossSignatureState(restoreButtons: true);
                }
                return;
            }

            if (!_waitingPartnerBossSignature && string.IsNullOrEmpty(_remoteBossSignedId)) return;

            var widget = GetCachedBossSelectWidget();
            if (widget == null || !widget.isActiveAndEnabled)
            {
                ClearBossSignatureState(restoreButtons: false);
                return;
            }

            EnsureSignatureOverlayAssets();

            if (_waitingPartnerBossSignature)
            {
                int dots = ((int)(Time.unscaledTime * 2.5f)) % 4;
                string dotStr = new string('.', dots);

                float w = 440f;
                float h = string.IsNullOrEmpty(_signedBossDisplayName) ? 116f : 140f;
                Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
                Rect cancelBtn = new Rect(box.x + (box.width - 140f) * 0.5f, box.yMax - 40f, 140f, 28f);

                if (Event.current != null && Event.current.type == EventType.Repaint)
                {
                    GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _sigDimTex);

                    GUI.Box(box, GUIContent.none, _sigTitleStyle);
                    GUI.Label(new Rect(box.x + 14f, box.y + 18f, box.width - 28f, 30f),
                        ModLoc.T($"Waiting for partner's signature{dotStr}", $"Ожидание подписи компаньона{dotStr}"), _sigTitleStyle);

                    if (!string.IsNullOrEmpty(_signedBossDisplayName))
                    {
                        GUI.Label(new Rect(box.x + 14f, box.y + 52f, box.width - 28f, 26f),
                            ModLoc.T($"Selected chapter: {_signedBossDisplayName}", $"Выбранная глава: {_signedBossDisplayName}"), _sigSubStyle);
                    }
                }

                if (GUI.Button(cancelBtn, ModLoc.T("Cancel", "Отмена")))
                {
                    ClearBossSignatureState(restoreButtons: true);
                    _pushToast(ModLoc.T("Cancelled waiting for partner's signature", "Ожидание подписи компаньона отменено"));
                    return;
                }

                if (Event.current != null)
                {
                    EventType et = Event.current.type;
                    if ((et == EventType.MouseDown || et == EventType.MouseUp || et == EventType.MouseDrag
                        || et == EventType.ScrollWheel || et == EventType.KeyDown || et == EventType.KeyUp)
                        && !cancelBtn.Contains(Event.current.mousePosition))
                    {
                        Event.current.Use();
                    }
                }
                return;
            }

            // Companion already signed, local player hasn't signed yet -> non-blocking prompt banner
            if (Event.current != null && Event.current.type != EventType.Repaint) return;

            string partnerName = string.IsNullOrWhiteSpace(_net.PartnerName) ? ModLoc.T("Partner", "Компаньон") : _net.PartnerName;
            string prompt = string.IsNullOrEmpty(_signedBossDisplayName)
                ? ModLoc.T($"{partnerName} signed — confirm the selected chapter", $"{partnerName} поставил подпись — подтвердите выбранную главу")
                : ModLoc.T($"{partnerName} signed '{_signedBossDisplayName}' — add your signature", $"{partnerName} подписал «{_signedBossDisplayName}» — поставьте Вашу подпись");

            float bw = Mathf.Clamp(prompt.Length * 8.2f + 44f, 360f, Screen.width - 40f);
            Rect banner = new Rect((Screen.width - bw) * 0.5f, Screen.height - 62f, bw, 38f);
            GUI.Box(banner, prompt, _sigBannerStyle);
        }

        private void EnsureSignatureOverlayAssets()
        {
            if (_sigDimTex == null)
            {
                _sigDimTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _sigDimTex.SetPixel(0, 0, new Color(0.02f, 0.02f, 0.03f, 0.54f));
                _sigDimTex.Apply();
                _sigDimTex.hideFlags = HideFlags.HideAndDontSave;
            }
            if (_sigPlateTex == null)
            {
                const int size = 24;
                _sigPlateTex = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                Color outer = new Color(0.03f, 0.02f, 0.02f, 0.98f);
                Color trim = new Color(0.78f, 0.60f, 0.28f, 0.96f);
                Color bg = new Color(0.07f, 0.06f, 0.05f, 0.95f);
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        bool isOuter = x == 0 || x == size - 1 || y == 0 || y == size - 1;
                        bool isTrim = x == 1 || x == size - 2 || y == 1 || y == size - 2;
                        _sigPlateTex.SetPixel(x, y, isOuter ? outer : (isTrim ? trim : bg));
                    }
                }
                _sigPlateTex.Apply();
            }
            if (_sigTitleStyle == null)
            {
                _sigTitleStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 17,
                    fontStyle = FontStyle.Bold,
                    border = new RectOffset(4, 4, 4, 4),
                    padding = new RectOffset(14, 14, 10, 10)
                };
                _sigTitleStyle.normal.background = _sigPlateTex;
                _sigTitleStyle.normal.textColor = new Color(0.96f, 0.84f, 0.52f, 1f);
            }
            if (_sigSubStyle == null)
            {
                _sigSubStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 13,
                    fontStyle = FontStyle.Normal
                };
                _sigSubStyle.normal.textColor = new Color(0.84f, 0.79f, 0.70f, 1f);
            }
            if (_sigBannerStyle == null)
            {
                _sigBannerStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 14,
                    fontStyle = FontStyle.Bold,
                    border = new RectOffset(4, 4, 4, 4),
                    padding = new RectOffset(14, 14, 6, 6)
                };
                _sigBannerStyle.normal.background = _sigPlateTex;
                _sigBannerStyle.normal.textColor = new Color(0.96f, 0.86f, 0.56f, 1f);
            }
        }

        // =========================================================================
        // ALTAR OF HOPE: CANDLES, ITEMS, EMBARK
        // =========================================================================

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
            _applyingRemoteDepth++;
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
                _applyingRemoteDepth--;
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
                    if (!updatedUi)
                    {
                        try { SaveUtils.SaveCurrentProfile(); } catch { }
                    }
                    _pushToast(ModLoc.T(
                        $"Altar of Hope: spent {spendValue:0.#} candles ({trackId})",
                        $"Алтарь Надежды: потрачено {spendValue:0.#} свеч ({trackId})"));
                }
                else
                {
                    _log.LogWarning(ModLoc.T(
                        $"[CampaignSync] Failed to sync Altar candle spend: track={trackId}, amount={spendValue}",
                        $"[CampaignSync] Не удалось синхронизировать трату свеч на Алтаре: track={trackId}, amount={spendValue}"));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error in ApplyRemoteAltarCandleSpend({encodedArg}): {ex.Message}",
                    $"[CampaignSync] Ошибка ApplyRemoteAltarCandleSpend({encodedArg}): {ex.Message}"));
            }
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

            if (!inst._arbiter.TryClaim($"altar-spend:{trackId}", Time.unscaledTime, 0.5))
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
                    _log.LogWarning(ModLoc.T(
                        $"[CampaignSync] Error applying preRng for Altar: {ex.Message}",
                        $"[CampaignSync] Ошибка применения preRng для Алтаря: {ex.Message}"));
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
                // Headless fallback for Free Mode (FullSyncMode=false) when partner is on a different Altar subscreen
                ApplyRemoteAltarItemPurchaseHeadless(tableId);
            }
        }

        private void ApplyRemoteAltarItemPurchaseHeadless(string tableId)
        {
            try
            {
                var profile = SingletonMonoBehaviour<ProfileBhv>.HasInstance(false)
                    ? SingletonMonoBehaviour<ProfileBhv>.Instance?.GetCurrentProfile()
                    : null;
                if (profile == null) return;

                if (profile.HasPossibleUnlockTableRoll(tableId))
                {
                    var costDef = profile.GetUnlockTableCost(tableId);
                    var unlockedIds = profile.TryUnlockTableRoll(tableId, SourceType.RUN, ignoreCost: false);
                    if (unlockedIds != null && unlockedIds.Count > 0)
                    {
                        var itemLib = SingletonMonoBehaviour<Library<string, ItemDefinition>>.HasInstance(false)
                            ? SingletonMonoBehaviour<Library<string, ItemDefinition>>.Instance
                            : null;
                        var gt = Singleton<GameTypeMgr>.Instance;
                        var inv = gt?.PlayerInventory;
                        var libItem = LibraryItem.LibraryItemInstance;

                        string firstItemId = null;
                        foreach (string unlockId in unlockedIds)
                        {
                            var itemIds = libItem?.GetItemIdsForUnlockId(unlockId);
                            if (itemIds != null && itemLib != null && inv != null)
                            {
                                foreach (string itemId in itemIds)
                                {
                                    if (firstItemId == null) firstItemId = itemId;
                                    if (itemLib.TryGetLibraryElement(itemId, out ItemDefinition def) && def != null)
                                    {
                                        inv.AddItemsWithOverflow(def, def.m_maxQty, false);
                                    }
                                }
                            }
                        }

                        try
                        {
                            int costCandles = costDef != null ? Mathf.RoundToInt(costDef.GetProfileValueValue(1f)) : 0;
                            EventItemUnlocked.Trigger(firstItemId ?? unlockedIds[0], tableId, costCandles);
                        }
                        catch
                        {
                        }
                        try { SaveUtils.SaveCurrentProfile(); } catch { }
                        RefreshAltarUnlockedItemsUi();
                        CoopDiagLog.Write("ALTAR_ITEM_HEADLESS", $"table={tableId} unlocked={unlockedIds.Count}");
                        _pushToast(ModLoc.T(
                            $"Altar of Hope: unlocked item ({tableId})",
                            $"Алтарь Надежды: открыт предмет ({tableId})"));
                        return;
                    }
                }

                // Try repeatable item fallback if tableId encodes an ItemType name
                if (SingletonMonoBehaviour<AltarOfHopeBhv>.HasInstance(false) && SingletonMonoBehaviour<AltarOfHopeBhv>.Instance != null)
                {
                    foreach (var it in CustomEnum<ItemType>.GetInstances())
                    {
                        if (it != null && tableId.IndexOf(it.GetName(), StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string bought = SingletonMonoBehaviour<AltarOfHopeBhv>.Instance.TryPurchaseRepeatableItem(it);
                            if (!string.IsNullOrEmpty(bought))
                            {
                                try { SaveUtils.SaveCurrentProfile(); } catch { }
                                RefreshAltarUnlockedItemsUi();
                                CoopDiagLog.Write("ALTAR_ITEM_HEADLESS_REPEAT", $"table={tableId} item={bought}");
                                _pushToast(ModLoc.T(
                                    $"Altar of Hope: received item ({bought})",
                                    $"Алтарь Надежды: получен предмет ({bought})"));
                                return;
                            }
                        }
                    }
                }

                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Headless Working Fields purchase failed for table={tableId}",
                    $"[CampaignSync] Фоновая покупка Поля трудов не смогла применить table={tableId}"));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error in headless Working Fields purchase ({tableId}): {ex.Message}",
                    $"[CampaignSync] Ошибка фоновой покупки Поля трудов ({tableId}): {ex.Message}"));
            }
        }

        private static void RefreshAltarUnlockedItemsUi()
        {
            try
            {
                foreach (var itemScreen in UnityEngine.Object.FindObjectsOfType<AltarItemSubScreenBhv>())
                {
                    if (itemScreen == null || !itemScreen.isActiveAndEnabled) continue;
                    AccessTools.Method(typeof(AltarItemSubScreenBhv), "RefreshProgress", Type.EmptyTypes)?.Invoke(itemScreen, null);
                }
                foreach (var collection in UnityEngine.Object.FindObjectsOfType<AltarCollectionSubscreenBhv>())
                {
                    if (collection == null || !collection.isActiveAndEnabled) continue;
                    var filter = Traverse.Create(collection).Field("m_currentFilterBhv").GetValue()
                        ?? Traverse.Create(collection).Field("m_defaultFilter").GetValue();
                    if (filter != null)
                    {
                        AccessTools.Method(typeof(AltarCollectionSubscreenBhv), "PopulateItems")?.Invoke(collection, new[] { filter });
                    }
                }
                CoopDiagLog.Write("ALTAR_COLLECTION_REFRESH", "Refreshed active Altar item/collection views.");
            }
            catch (Exception ex)
            {
                Instance?._log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error refreshing Altar unlocked items UI: {ex.Message}",
                    $"[CampaignSync] Ошибка обновления списка открытых предметов Алтаря: {ex.Message}"));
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
                try
                {
                    AccessTools.Method(typeof(AltarItemRewardButtonBhv), "ResetPress")?.Invoke(__instance, new object[] { true });
                }
                catch
                {
                }
                if (!inst._arbiter.TryClaim($"altar-item-req:{tableId}", Time.unscaledTime, 0.8))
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

            if (!inst._arbiter.TryClaim($"altar-item:{tableId}", Time.unscaledTime, 0.8))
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
                    inst._pushToast(ModLoc.T(
                        "Only the Host can depart from the Altar in this mode",
                        "В этом режиме выезд с Алтаря запускает Хост"));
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

            if (inst._net.IsHost && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                inst._pushToast(ModLoc.T(
                    "Please wait — partner is still connecting and loading the scene...",
                    "Подождите — напарник ещё подключается и загружает сцену..."));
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
                    inst._pushToast(ModLoc.T(
                        "Only the Host can depart from the Altar in this mode",
                        "В этом режиме выезд с Алтаря запускает Хост"));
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

            if (inst._net.IsHost && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                inst._pushToast(ModLoc.T(
                    "Please wait — partner is still connecting and loading the scene...",
                    "Подождите — напарник ещё подключается и загружает сцену..."));
                return false;
            }

            if (!inst._arbiter.TryClaim("altar-embark", Time.unscaledTime, 2.0))
            {
                return false;
            }

            inst._log.LogInfo(ModLoc.T(
                "[CampaignSync] Host departing Altar of Hope -> synchronized Guest departure.",
                "[CampaignSync] Хост выезжает с Алтаря Надежды -> синхронный выезд Гостя."));
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.AltarConfirmEmbark
            }.Write);
            return true;
        }

        // =========================================================================
        // CROSSROADS: ROSTER, PATH, SKILLS, RENAME, COSMETICS, RESET, LOADOUTS
        // =========================================================================

        private static ActorInstance FindActorInstance(uint actorGuid)
        {
            if (actorGuid == 0) return null;
            if (SingletonMonoBehaviour<Library<uint, ActorInstance>>.HasInstance(false)
                && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance != null
                && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance.TryGetLibraryElement(actorGuid, out ActorInstance found)
                && found != null)
            {
                return found;
            }

            return SoftJsonResyncService.GetPartyActors()
                .FirstOrDefault(a => a != null && a.ActorGuid == actorGuid);
        }

        public void BroadcastCurrentCrossroadsRoster(bool isFullShuffle = false)
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null) return;

            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected == null || selected.Count == 0) return;

            string encoded = string.Join(",", selected.Select(g => g.ToString()));
            CoopDiagLog.Write("CROSSROADS_OUT", $"slots=[{encoded}] shuffle={isFullShuffle}");
            _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsFullRosterSync,
                StringArg1 = encoded,
                BoolArg = true
            }.Write);
            CaptureCurrentCrossroadsOwnership(forceBroadcast: true);

            if (isFullShuffle)
            {
                // Sync path, skills, name and cosmetics for every selected hero (e.g. after Party Loadout / Random / ForceSync)
                for (int i = 0; i < selected.Count; i++)
                {
                    if (selected[i] != 0)
                    {
                        BroadcastCrossroadsHeroState(selected[i]);
                    }
                }
            }
        }

        public void BroadcastCrossroadsHeroState(uint actorGuid)
        {
            if (!_net.IsPartnerConnected || actorGuid == 0) return;
            ActorInstance actor = FindActorInstance(actorGuid);
            if (actor == null) return;

            try
            {
                var skillIds = actor.GetBaseEquippedCombatSkillIds();
                var payload = new JObject
                {
                    ["path"] = actor.ActorDataPath != null ? (actor.ActorDataPath.Id ?? string.Empty) : string.Empty,
                    ["name"] = actor.ActorName ?? string.Empty,
                    ["pal"] = actor.ActorPaletteId ?? string.Empty,
                    ["kit"] = actor.ActorWeaponKitId ?? string.Empty,
                    ["skin"] = actor.ActorSkinId ?? string.Empty,
                    ["skills"] = skillIds != null ? new JArray(skillIds) : new JArray()
                };

                string json = payload.ToString(Formatting.None);
                CoopDiagLog.Write("CROSSROADS_HERO_STATE_OUT", $"actor={actorGuid} path={payload["path"]} skills={skillIds?.Count ?? 0}");
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = _net.LocalPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.CrossroadsSyncHeroState,
                    ActorGuid = actorGuid,
                    StringArg1 = json
                }.Write);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error sending hero {actorGuid} state: {ex.Message}",
                    $"[CampaignSync] Ошибка отправки состояния героя {actorGuid}: {ex.Message}"));
            }
        }

        private void ApplyRemoteCrossroadsHeroState(uint actorGuid, string json)
        {
            if (actorGuid == 0 || string.IsNullOrWhiteSpace(json)) return;
            ActorInstance actor = FindActorInstance(actorGuid);
            if (actor == null) return;

            try
            {
                JObject obj = JObject.Parse(json);
                string pathId = obj["path"]?.Value<string>() ?? string.Empty;
                string name = obj["name"]?.Value<string>() ?? string.Empty;
                string pal = obj["pal"]?.Value<string>() ?? string.Empty;
                string kit = obj["kit"]?.Value<string>() ?? string.Empty;
                string skin = obj["skin"]?.Value<string>() ?? string.Empty;

                if (!string.IsNullOrEmpty(pathId)
                    && (actor.ActorDataPath == null || !string.Equals(actor.ActorDataPath.Id, pathId, StringComparison.OrdinalIgnoreCase)))
                {
                    ApplyRemoteCrossroadsPath(actorGuid, pathId, fromPartner: false);
                }

                if (obj["skills"] is JArray skillsArr)
                {
                    var skillList = skillsArr.Select(t => t.Value<string>()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                    actor.UnequipAllPossibleCombatSkills();
                    if (skillList.Count > 0)
                    {
                        actor.SetBaseCombatSkillIdsEquipped(skillList);
                    }
                    try { EventActorChangeSkillEquipped.Trigger(actorGuid, string.Empty, true, true); } catch { }
                }

                if (!string.IsNullOrEmpty(name) && !string.Equals(actor.ActorName, name, StringComparison.Ordinal))
                {
                    actor.SetActorName(name);
                    EventHeroNameChanged.Trigger(actorGuid);
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs != null && hs.isActiveAndEnabled && hs.GetSpawnedActorGuid() == actorGuid)
                    {
                        var inp = HeroSelectTextInputRef(hs);
                        if (inp != null) inp.text = name;
                        HeroSelectLastValidNameRef(hs) = name;
                    }
                }

                bool cosmeticsChanged = !string.Equals(actor.ActorPaletteId ?? string.Empty, pal, StringComparison.Ordinal)
                    || !string.Equals(actor.ActorWeaponKitId ?? string.Empty, kit, StringComparison.Ordinal)
                    || !string.Equals(actor.ActorSkinId ?? string.Empty, skin, StringComparison.Ordinal);

                if (cosmeticsChanged)
                {
                    var tr = Traverse.Create(actor);
                    tr.Field("m_ActorPaletteId").SetValue(string.IsNullOrEmpty(pal) ? null : pal);
                    tr.Field("m_ActorWeaponKitId").SetValue(string.IsNullOrEmpty(kit) ? null : kit);
                    tr.Field("m_ActorSkinId").SetValue(string.IsNullOrEmpty(skin) ? null : skin);

                    foreach (var bhv in UnityEngine.Object.FindObjectsOfType<ActorBhv>())
                    {
                        if (bhv != null && bhv.isActiveAndEnabled && bhv.GetActorGuid() == actorGuid)
                        {
                            try { bhv.RefreshCosmetics(); } catch { }
                        }
                    }
                    EventActorChangedCosmetics.Trigger(actorGuid);
                }

                actor.RefreshStats();
                RefreshOpenSkillButtonsUi();
                RefreshCrossroadsHeroPipsIfViewing(actorGuid, actor);
                RefreshOpenCharacterSheetForActor(actorGuid);
                CoopDiagLog.Write("CROSSROADS_HERO_STATE_APPLY", $"actor={actorGuid} path={pathId} name={name}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error applying hero {actorGuid} state: {ex.Message}",
                    $"[CampaignSync] Ошибка применения состояния героя {actorGuid}: {ex.Message}"));
            }
        }

        private void ApplyRemoteCrossroadsPath(uint actorGuid, string pathId, bool fromPartner)
        {
            if (actorGuid == 0 || string.IsNullOrEmpty(pathId)) return;

            ActorInstance actor = FindActorInstance(actorGuid);
            if (actor == null) return;

            if (!SingletonMonoBehaviour<Library<string, ActorDataPath>>.HasInstance(false)
                || SingletonMonoBehaviour<Library<string, ActorDataPath>>.Instance == null
                || !SingletonMonoBehaviour<Library<string, ActorDataPath>>.Instance.TryGetLibraryElement(pathId, out ActorDataPath pathDef)
                || pathDef == null)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Hero Path '{pathId}' not found in Library<string, ActorDataPath>.",
                    $"[CampaignSync] Не найден Путь героя '{pathId}' в Library<string, ActorDataPath>."));
                return;
            }

            actor.SetActorPath(pathDef, true);
            actor.RefreshStats();

            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs != null && hs.isActiveAndEnabled && hs.GetSpawnedActorGuid() == actorGuid)
            {
                HeroSelectSelectedPathIdRef(hs) = pathId;
                try { HeroSelectPopulatePathUiMethod?.Invoke(hs, new object[] { pathDef, actor }); } catch { }
                try { HeroSelectPathComparisonRef(hs)?.SetNewActivePath(pathDef); } catch { }

                var confirmBtn = HeroSelectPathConfirmBtnRef(hs);
                if (confirmBtn != null) confirmBtn.interactable = false;

                var pathsAdded = HeroSelectPathsAddedRef(hs);
                if (pathsAdded != null)
                {
                    foreach (var kv in pathsAdded)
                    {
                        if (kv.Key == null) continue;
                        var btn = kv.Key.GetComponent<HighlightableIconButtonBhv>();
                        if (btn == null) continue;
                        if (string.Equals(kv.Value, pathId, StringComparison.OrdinalIgnoreCase)) btn.Select();
                        else btn.Deselect();
                    }
                }

                try { HeroSelectPopulateRankPipsMethod?.Invoke(hs, new object[] { actor }); } catch { }
                EventHeroSelectPathChange.Trigger(pathId);
            }

            RefreshOpenCharacterSheetForActor(actorGuid);
            RefreshOpenSkillButtonsUi();

            CoopDiagLog.Write("CROSSROADS_PATH_APPLY", $"actor={actorGuid} path={pathId}");
            if (fromPartner)
            {
                string heroLabel = !string.IsNullOrWhiteSpace(actor.ActorName) ? actor.ActorName : actor.ActorDataId;
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} changed Path of {heroLabel} ({pathId})",
                    $"{_net.PartnerName} сменил Путь героя {heroLabel} ({pathId})"));
            }
        }

        private void ApplyRemoteCrossroadsResetHero(uint actorGuid, bool fromPartner)
        {
            if (actorGuid == 0) return;

            try
            {
                LibraryActors.LibraryActorsInstance?.ResetActor(actorGuid);
                ActorInstance actor = FindActorInstance(actorGuid);
                if (actor != null)
                {
                    actor.SetActorArt(null);
                    actor.SetActorPalette((ResourceActorPalette)null);
                }

                var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                if (hs != null && hs.isActiveAndEnabled)
                {
                    var uiMap = HeroSelectActorBhvsRef(hs);
                    if (uiMap != null && uiMap.TryGetValue(actorGuid, out var uiBhv) && uiBhv != null)
                    {
                        uiBhv.ResetMemoryObj();
                    }

                    if (hs.GetSpawnedActorGuid() == actorGuid && actor != null)
                    {
                        if (HeroSelectPopulateActorMethod?.Invoke(hs, new object[] { actor }) is System.Collections.IEnumerator co)
                        {
                            hs.StartCoroutine(co);
                        }

                        var cache = HeroSelectSpawnedCacheRef(hs);
                        cache?.Remove(actorGuid);

                        ActorBhv oldSpawned = HeroSelectSpawnedActorRef(hs);
                        if (oldSpawned != null)
                        {
                            UnityEngine.Object.Destroy(oldSpawned.gameObject);
                        }

                        HeroSelectSpawnActorMethod?.Invoke(hs, new object[] { actorGuid });
                        ActorBhv newSpawned = HeroSelectSpawnedActorRef(hs);
                        if (cache != null && newSpawned != null)
                        {
                            cache[actorGuid] = newSpawned;
                        }
                    }
                }

                EventActorChangedCosmetics.Trigger(actorGuid);
                RefreshOpenCharacterSheetForActor(actorGuid);
                RefreshOpenSkillButtonsUi();
                CoopDiagLog.Write("CROSSROADS_RESET_APPLY", $"actor={actorGuid}");

                if (fromPartner)
                {
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} reset hero at the Crossroads",
                        $"{_net.PartnerName} сбросил героя на Перекрёстке"));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CampaignSync] Error resetting hero {actorGuid}: {ex.Message}",
                    $"[CampaignSync] Ошибка сброса героя {actorGuid}: {ex.Message}"));
            }
        }

        private static void ClearRosterSlotWithVisual(HeroSelectBhv hs, int index)
        {
            if (hs == null || index < 0) return;

            List<uint> selected = SelectedActorGuidsRef(hs);
            if (selected == null || index >= selected.Count) return;

            hs.ClearRosterIndex(index);

            // HeroSelectBhv.ClearRosterIndex does not clear m_HeroSelectRosterObjects[index];
            // reset the visual slot explicitly so stale portraits never linger.
            List<HeroSelectActorUIBhv> rosterObjects = HeroSelectRosterObjectsRef(hs);
            if (rosterObjects != null && index < rosterObjects.Count && rosterObjects[index] != null)
            {
                rosterObjects[index].Populate(0, null, null);
            }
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

            List<uint> current = SelectedActorGuidsRef(hs);
            string beforeStr = current != null ? string.Join(",", current.Select(g => g.ToString())) : "null";
            int count = Math.Min(target.Length, current != null ? current.Count : target.Length);

            // Host-authoritative 4-slot apply: clear all changed slots first so swaps/reorders never collide on duplicate GUIDs.
            for (int i = 0; i < count; i++)
            {
                if (current != null && current[i] != 0 && current[i] != target[i])
                {
                    ClearRosterSlotWithVisual(hs, i);
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (target[i] != 0 && (current == null || current[i] != target[i]))
                {
                    hs.SetHeroSelection(target[i], i, playNarration: false);
                }
            }

            string afterStr = current != null ? string.Join(",", current.Select(g => g.ToString())) : "null";
            CoopDiagLog.Write("CROSSROADS_APPLY", $"from={senderPeerId} before=[{beforeStr}] target=[{encodedGuids}] after=[{afterStr}]");
        }

        private static bool AddToFirstPossibleSlotPrefix(HeroSelectBhv __instance, uint actorGuid, ref bool __result)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0)
                {
                    __result = false;
                    return false;
                }

                CoopDiagLog.Write("CROSSROADS_REQ", $"addFirst actor={actorGuid}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsAssignHeroSlot,
                    ActorGuid = actorGuid,
                    SlotIndex = -1
                }.Write);
                __result = true;
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static bool SwapActorGuidsPrefix(HeroSelectBhv __instance, HeroSelectActorUIBhv rosterSlot1, HeroSelectActorUIBhv rosterSlot2)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (rosterSlot1 == null || rosterSlot2 == null) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                int idx1 = rosterSlot1.RosterIndex;
                int idx2 = rosterSlot2.RosterIndex;
                CoopDiagLog.Write("CROSSROADS_REQ", $"swap {idx1}<->{idx2}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsFullRosterSync,
                    StringArg1 = $"SWAP|{idx1}|{idx2}"
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static bool ClearRosterIndexPrefix(int index)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                CoopDiagLog.Write("CROSSROADS_REQ", $"clearIdx={index}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsAssignHeroSlot,
                    ActorGuid = 0,
                    SlotIndex = index
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static bool ClearRosterWithGuidPrefix(HeroSelectBhv __instance, uint actorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                CoopDiagLog.Write("CROSSROADS_REQ", $"clearGuid={actorGuid}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsAssignHeroSlot,
                    ActorGuid = actorGuid,
                    SlotIndex = -2
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static bool RandomCompositionPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                CoopDiagLog.Write("CROSSROADS_REQ", "random");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsFullRosterSync,
                    StringArg1 = "RANDOM"
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static bool SetPartyLoadoutPrefix(IReadOnlyList<uint> loadoutGuids)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || loadoutGuids == null) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                string encoded = string.Join(",", loadoutGuids.Select(g => g.ToString()));
                CoopDiagLog.Write("CROSSROADS_REQ", $"loadout=[{encoded}]");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsFullRosterSync,
                    StringArg1 = "LOADOUT|" + encoded
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        private static void CrossroadsRosterChangedPostfix(MethodBase __originalMethod)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || !inst._net.IsHost) return;

            // Decrement happens in CrossroadsRosterChangedFinalizer; at outer-most exit depth is 1.
            if (inst._localCrossroadsMutationDepth > 1)
            {
                return;
            }

            inst._barrier.SetReady(SessionRules.HostPeerId, false);
            inst._net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
            {
                w.Put((byte)BarrierStage.CrossroadsEmbark);
                w.Put(SessionRules.HostPeerId);
                w.Put(false);
            });

            bool isFullShuffle = __originalMethod != null
                && (__originalMethod.Name == "OnRandomCompositionButton" || __originalMethod.Name == "SetPartyLoadout");
            inst.BroadcastCurrentCrossroadsRoster(isFullShuffle: isFullShuffle);
        }

        private static Exception CrossroadsRosterChangedFinalizer(Exception __exception)
        {
            var inst = Instance;
            if (inst != null && inst._localCrossroadsMutationDepth > 0)
            {
                inst._localCrossroadsMutationDepth--;
            }
            return __exception;
        }

        private static bool SetHeroSelectionPrefix(HeroSelectBhv __instance, uint replaceActorGuid, int index)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                if (inst._localCrossroadsMutationDepth > 0) return false;
                CoopDiagLog.Write("CROSSROADS_REQ", $"setSlot={index} actor={replaceActorGuid}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsAssignHeroSlot,
                    ActorGuid = replaceActorGuid,
                    SlotIndex = index
                }.Write);
                return false;
            }

            inst._localCrossroadsMutationDepth++;
            return true;
        }

        public void ApplyRemoteCrossroadsPreviewHero(uint actorGuid)
        {
            if (actorGuid == 0) return;
            var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
            if (hs == null || !hs.isActiveAndEnabled) return;
            if (hs.GetSpawnedActorGuid() == actorGuid) return;
            if (hs.SelectingRosterSlot) return;

            HeroSelectActorUIBhv heroObj = hs.GetHeroSelectObject(actorGuid);
            if (heroObj == null) return;
            _applyingRemoteDepth++;
            try
            {
                hs.OnActorSelected(heroObj, false);
                CoopDiagLog.Write("CROSSROADS_PREVIEW_APPLY", $"actor={actorGuid}");
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private static bool HeroSelectSetPathPrefix(HeroSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            uint guid = __instance.GetSpawnedActorGuid();
            string pathId = HeroSelectSelectedPathIdRef(__instance) ?? string.Empty;
            if (guid == 0 || string.IsNullOrEmpty(pathId)) return true;

            inst.EnsureOwnershipLoadedForMode(GameModeType.HERO_SELECT);
            if (!inst.CanCustomizeHeroInMode(GameModeType.HERO_SELECT, guid))
            {
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can change their Path (or via AFK)!",
                    "Путь этого героя меняет его владелец (или через AFK)!"));
                return false;
            }

            if (inst._net.IsGuest)
            {
                CoopDiagLog.Write("CROSSROADS_PATH_REQ", $"actor={guid} path={pathId}");
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.CrossroadsSelectPath,
                    ActorGuid = guid,
                    StringArg1 = pathId
                }.Write);
                return false;
            }

            CoopDiagLog.Write("CROSSROADS_PATH_OUT", $"actor={guid} path={pathId}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsSelectPath,
                ActorGuid = guid,
                StringArg1 = pathId
            }.Write);
            return true;
        }

        private static void HeroSelectRollNamePostfix(HeroSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return;

            uint guid = __instance.GetSpawnedActorGuid();
            if (guid != 0)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                inst.EnsureOwnershipLoadedForMode(mode);
                if (!inst.CanCustomizeHeroInMode(mode, guid))
                {
                    return;
                }
                // HeroSelectBhv.RollNewActorName does not fire EventHeroNameChanged; trigger it so InnSync broadcasts the new name!
                EventHeroNameChanged.Trigger(guid);
            }
        }

        private static void CrossroadsResetActorPostfix(uint resetActorGuid)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || resetActorGuid == 0) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.HERO_SELECT) return;
            inst.EnsureOwnershipLoadedForMode(GameModeType.HERO_SELECT);
            if (!inst.CanCustomizeHeroInMode(GameModeType.HERO_SELECT, resetActorGuid))
            {
                return;
            }

            CoopDiagLog.Write("CROSSROADS_RESET_OUT", $"actor={resetActorGuid}");
            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = false,
                ActionType = CampaignActionType.CrossroadsResetHero,
                ActorGuid = resetActorGuid
            }.Write);

            // Follow up with exact post-reset state (rolled name, default path, skills)
            inst.BroadcastCrossroadsHeroState(resetActorGuid);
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

        private bool CanCustomizeHeroInMode(GameModeType mode, uint actorGuid)
        {
            if (actorGuid == 0) return true;

            // On Crossroads, heroes not yet assigned into the 4-slot party can be customized freely by either player!
            if (mode == GameModeType.HERO_SELECT && !_ownership.TryGetOwner(actorGuid, out _))
            {
                return true;
            }

            return _ownership.CanControlHero(_net.LocalPeerId, actorGuid, _getRules(), _net.IsPartnerConnected);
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

        private static void RefreshCrossroadsHeroPipsIfViewing(uint actorGuid, ActorInstance actor)
        {
            if (actorGuid == 0 || actor == null) return;
            try
            {
                var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                if (hs != null && hs.isActiveAndEnabled && hs.GetSpawnedActorGuid() == actorGuid)
                {
                    HeroSelectPopulateRankPipsMethod?.Invoke(hs, new object[] { actor });
                }
            }
            catch
            {
            }
        }

        private static void RefreshOpenCharacterSheetForActor(uint actorGuid)
        {
            if (actorGuid == 0) return;
            try
            {
                foreach (var sheet in UnityEngine.Object.FindObjectsOfType<CharacterSheetUiBhv>())
                {
                    if (sheet != null && sheet.isActiveAndEnabled && sheet.ActorGuid == actorGuid)
                    {
                        AccessTools.Method(typeof(CharacterSheetUiBhv), "PopulateSheet")?.Invoke(sheet, null);
                    }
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

            if (!inst.CanCustomizeHeroInMode(mode, actorGuid))
            {
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can select their skills!",
                    "Навыки этого героя выбирает его владелец!"));
                return false;
            }

            return true;
        }

        private static bool CosmeticButtonPressedPrefix(CharacterSheetCosmeticsBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            uint actorGuid = CosmeticsCurActorGuidRef(__instance);
            if (actorGuid == 0) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);

            if (!inst.CanCustomizeHeroInMode(mode, actorGuid))
            {
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can change their cosmetics (or via AFK)!",
                    "Косметику этого героя меняет его владелец (или через AFK)!"));
                return false;
            }

            return true;
        }

        // =========================================================================
        // PARTY & SKILL LOADOUTS (AUTHORITATIVE SAVE IN HOST PROFILE loadout_N.json)
        // =========================================================================

        public void BroadcastLoadoutsSnapshot(bool saveToDiskFirst)
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            if (!SingletonMonoBehaviour<PlayerLoadoutMgr>.HasInstance(false)) return;
            var mgr = SingletonMonoBehaviour<PlayerLoadoutMgr>.Instance;
            if (mgr == null) return;

            try
            {
                var saveInst = LoadoutMgrSaveInstRef(mgr);
                if (saveInst == null) return;

                if (saveToDiskFirst)
                {
                    LoadoutMgrHasChangedRef(mgr) = true;
                    try { SaveUtils.SavePlayerLoadoutManager(); } catch (Exception ex) { _log.LogWarning(ModLoc.T($"[LoadoutSync] Error saving loadout to Host profile: {ex.Message}", $"[LoadoutSync] Ошибка сохранения loadout в профиль Хоста: {ex.Message}")); }
                }

                JToken token = saveInst.ToJson();
                if (token == null) return;

                byte[] compressed = SaveArchiveBundler.CompressUtf8(token.ToString(Formatting.None));
                string b64 = Convert.ToBase64String(compressed);
                CoopDiagLog.Write("LOADOUTS_SNAPSHOT_OUT", $"bytes={compressed.Length} saved={saveToDiskFirst}");
                _net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    ActionType = CampaignActionType.SyncLoadoutsSnapshot,
                    StringArg1 = b64
                }.Write);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[LoadoutSync] Error sending loadouts snapshot: {ex.Message}",
                    $"[LoadoutSync] Ошибка отправки снимка сочетаний: {ex.Message}"));
            }
        }

        private void ApplyRemoteLoadoutsSnapshot(string b64)
        {
            if (_net.IsHost || !SaveSandboxPatch.IsSandboxActive) return;
            if (string.IsNullOrEmpty(b64)) return;
            if (!SingletonMonoBehaviour<PlayerLoadoutMgr>.HasInstance(false)) return;
            var mgr = SingletonMonoBehaviour<PlayerLoadoutMgr>.Instance;
            if (mgr == null) return;

            try
            {
                byte[] compressed = Convert.FromBase64String(b64);
                string json = SaveArchiveBundler.DecompressUtf8(compressed);
                if (string.IsNullOrEmpty(json)) return;

                JToken token = JToken.Parse(json);
                PlayerLoadoutSaveInstance restored = PlayerLoadoutSaveInstance.FromJson(token);
                if (restored == null) return;

                LoadoutMgrSaveInstRef(mgr) = restored;
                LoadoutMgrHasChangedRef(mgr) = true;
                try { SaveUtils.SavePlayerLoadoutManager(); } catch { }

                RefreshOpenLoadoutUis();
                CoopDiagLog.Write("LOADOUTS_SNAPSHOT_APPLY", $"bytes={compressed.Length}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[LoadoutSync] Error applying loadouts snapshot: {ex.Message}",
                    $"[LoadoutSync] Ошибка применения снимка сочетаний: {ex.Message}"));
            }
        }

        private static void RefreshOpenLoadoutUis()
        {
            try
            {
                var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                if (hs != null && hs.isActiveAndEnabled)
                {
                    HeroSelectRepopulatePartyLoadoutsMethod?.Invoke(hs, null);
                }

                foreach (var sw in UnityEngine.Object.FindObjectsOfType<SkillLoadoutWidgetBhv>())
                {
                    if (sw != null && sw.isActiveAndEnabled)
                    {
                        SkillLoadoutRepopulateMethod?.Invoke(sw, null);
                    }
                }
            }
            catch
            {
            }
        }

        private static string SanitizeLoadoutName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 40));
            foreach (char c in raw.Trim())
            {
                if (c < 32 || c == '<' || c == '>' || c == '|') continue;
                sb.Append(c);
                if (sb.Length >= 40) break;
            }
            return sb.ToString().Trim();
        }

        private void HandleLoadoutMutationRequestOnHost(CampaignCommandPacket req)
        {
            if (req == null || string.IsNullOrEmpty(req.StringArg1)) return;
            if (!SingletonMonoBehaviour<PlayerLoadoutMgr>.HasInstance(false)) return;
            var mgr = SingletonMonoBehaviour<PlayerLoadoutMgr>.Instance;
            if (mgr == null) return;

            string cmd = req.StringArg1;
            _applyingRemoteDepth++;
            try
            {
                if (cmd == "ADD_PARTY")
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs == null) return;
                    List<uint> selected = SelectedActorGuidsRef(hs);
                    if (selected == null || selected.Any(g => g == 0)) return;
                    int maxNum = SingletonMonoBehaviour<ProfileBhv>.HasInstance(false) && SingletonMonoBehaviour<ProfileBhv>.Instance != null
                        ? SingletonMonoBehaviour<ProfileBhv>.Instance.m_MaxNumLoadouts
                        : 20;
                    if (mgr.GetPartyLoadouts().Count >= maxNum) return;

                    mgr.AddPartyLoadout(selected);
                    RefreshOpenLoadoutUis();
                    BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                    _pushToast(ModLoc.T(
                        $"{_net.PartnerName} saved a party loadout",
                        $"{_net.PartnerName} сохранил сочетание отряда"));
                }
                else if (cmd.StartsWith("DEL_PARTY|", StringComparison.Ordinal))
                {
                    if (uint.TryParse(cmd.Substring("DEL_PARTY|".Length), out uint loGuid))
                    {
                        PartyLoadout lo = mgr.GetPartyLoadout(loGuid);
                        if (lo != null)
                        {
                            mgr.RemovePartyLoadout(lo);
                            RefreshOpenLoadoutUis();
                            BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                            _pushToast(ModLoc.T(
                                $"{_net.PartnerName} deleted a party loadout",
                                $"{_net.PartnerName} удалил сочетание отряда"));
                        }
                    }
                }
                else if (cmd.StartsWith("REN_PARTY|", StringComparison.Ordinal))
                {
                    string[] parts = cmd.Split(new[] { '|' }, 3);
                    if (parts.Length == 3 && uint.TryParse(parts[1], out uint loGuid))
                    {
                        PartyLoadout lo = mgr.GetPartyLoadout(loGuid);
                        string cleanName = SanitizeLoadoutName(parts[2]);
                        if (lo != null && !string.IsNullOrWhiteSpace(cleanName))
                        {
                            lo.SetName(cleanName);
                            RefreshOpenLoadoutUis();
                            BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                        }
                    }
                }
                else if (cmd.StartsWith("APPLY_PARTY|", StringComparison.Ordinal))
                {
                    if (uint.TryParse(cmd.Substring("APPLY_PARTY|".Length), out uint loGuid))
                    {
                        PartyLoadout lo = mgr.GetPartyLoadout(loGuid);
                        var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                        if (lo != null && hs != null)
                        {
                            List<uint> guids = lo.GetPartyActorGuidsFromLoadoutAndSetLoadouts();
                            if (guids != null && guids.Count > 0)
                            {
                                hs.SetPartyLoadout(guids);
                                _barrier.SetReady(req.SenderPeerId, false);
                                BroadcastCurrentCrossroadsRoster(isFullShuffle: true);
                            }
                        }
                    }
                }
                else if (cmd.StartsWith("ADD_ACTOR|", StringComparison.Ordinal))
                {
                    if (uint.TryParse(cmd.Substring("ADD_ACTOR|".Length), out uint actorGuid))
                    {
                        EnsureOwnershipLoadedForMode(ProfileCheckpointCoordinator.GetCurrentGameMode());
                        if (_ownership.Map.ContainsKey(actorGuid)
                            && !_ownership.CanControlHero(SessionRules.GuestPeerId, actorGuid, _getRules(), _net.IsPartnerConnected))
                        {
                            _log.LogWarning(ModLoc.T(
                                $"[LoadoutSync] Rejected Guest attempt to save loadout for non-owned hero (guid={actorGuid}).",
                                $"[LoadoutSync] Отклонена попытка Гостя сохранить лоудаут чужого героя (guid={actorGuid})."));
                            return;
                        }
                        ActorInstance actor = FindActorInstance(actorGuid);
                        if (actor == null) return;
                        int maxSkills = RulesManager.GetRules<HeroRules>()?.m_MaxNumSkillLoadouts ?? 20;
                        if (mgr.GetActorLoadouts(actor.ActorDataId, false).Count >= maxSkills) return;

                        mgr.AddActorLoadout(actor, false, false);
                        RefreshOpenLoadoutUis();
                        BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                        _pushToast(ModLoc.T(
                            $"{_net.PartnerName} saved a skill loadout ({actor.ActorName})",
                            $"{_net.PartnerName} сохранил сочетание навыков ({actor.ActorName})"));
                    }
                }
                else if (cmd.StartsWith("DEL_ACTOR|", StringComparison.Ordinal))
                {
                    if (uint.TryParse(cmd.Substring("DEL_ACTOR|".Length), out uint loGuid))
                    {
                        ActorLoadout lo = mgr.GetActorLoadout(loGuid);
                        if (lo != null)
                        {
                            mgr.RemoveActorLoadout(lo);
                            RefreshOpenLoadoutUis();
                            BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                            _pushToast(ModLoc.T(
                                $"{_net.PartnerName} deleted a skill loadout",
                                $"{_net.PartnerName} удалил сочетание навыков"));
                        }
                    }
                }
                else if (cmd.StartsWith("REN_ACTOR|", StringComparison.Ordinal))
                {
                    string[] parts = cmd.Split(new[] { '|' }, 3);
                    if (parts.Length == 3 && uint.TryParse(parts[1], out uint loGuid))
                    {
                        ActorLoadout lo = mgr.GetActorLoadout(loGuid);
                        string cleanName = SanitizeLoadoutName(parts[2]);
                        if (lo != null && !string.IsNullOrWhiteSpace(cleanName))
                        {
                            lo.SetName(cleanName);
                            RefreshOpenLoadoutUis();
                            BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[LoadoutSync] Error handling loadout request '{cmd}': {ex.Message}",
                    $"[LoadoutSync] Ошибка обработки запроса сочетания '{cmd}': {ex.Message}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private static bool PartyLoadoutAddPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (!inst._net.IsGuest) return true;

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                IsRequestToHost = true,
                ActionType = CampaignActionType.LoadoutMutationRequest,
                StringArg1 = "ADD_PARTY"
            }.Write);
            return false;
        }

        private static bool PartyLoadoutDeletePrefix(LoadoutSelectBhv loadoutSelect)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || loadoutSelect == null) return true;
            if (!inst._net.IsGuest) return true;

            PartyLoadout lo = LoadoutSelectPartyRef(loadoutSelect);
            if (lo == null) return true;
            uint loGuid = PartyLoadoutGuidRef(lo);

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                IsRequestToHost = true,
                ActionType = CampaignActionType.LoadoutMutationRequest,
                StringArg1 = $"DEL_PARTY|{loGuid}"
            }.Write);
            return false;
        }

        private static bool SkillLoadoutAddPrefix(SkillLoadoutWidgetBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            ActorInstance actor = SkillLoadoutWidgetActorRef(__instance);
            if (actor == null || actor.ActorGuid == 0) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);
            if (!inst.CanCustomizeHeroInMode(mode, actor.ActorGuid))
            {
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can save skill loadouts (or via AFK)!",
                    "Сохранять сочетания навыков этого героя может только его владелец (или через AFK)!"));
                return false;
            }

            if (!inst._net.IsGuest) return true;

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                IsRequestToHost = true,
                ActionType = CampaignActionType.LoadoutMutationRequest,
                StringArg1 = $"ADD_ACTOR|{actor.ActorGuid}"
            }.Write);
            return false;
        }

        private static bool SkillLoadoutDeletePrefix(LoadoutSelectBhv loadoutSelect)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || loadoutSelect == null) return true;

            ActorInstance actor = LoadoutSelectActorRef(loadoutSelect);
            if (actor != null && actor.ActorGuid != 0)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                inst.EnsureOwnershipLoadedForMode(mode);
                if (!inst.CanCustomizeHeroInMode(mode, actor.ActorGuid))
                {
                    inst._pushToast(ModLoc.T(
                        "Only this hero's owner can delete skill loadouts (or via AFK)!",
                        "Удалять сочетания навыков этого героя может только его владелец (или через AFK)!"));
                    return false;
                }
            }

            if (!inst._net.IsGuest) return true;

            ActorLoadout lo = LoadoutSelectSkillRef(loadoutSelect);
            if (lo == null) return true;
            uint loGuid = ActorLoadoutGuidRef(lo);

            inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                IsRequestToHost = true,
                ActionType = CampaignActionType.LoadoutMutationRequest,
                StringArg1 = $"DEL_ACTOR|{loGuid}"
            }.Write);
            return false;
        }

        private static bool LoadoutEditNameButtonPrefix(LoadoutSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            ActorInstance actor = LoadoutSelectActorRef(__instance);
            if (actor != null && actor.ActorGuid != 0)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                inst.EnsureOwnershipLoadedForMode(mode);
                if (!inst.CanCustomizeHeroInMode(mode, actor.ActorGuid))
                {
                    inst._pushToast(ModLoc.T(
                        "Only this hero's owner can rename skill loadouts (or via AFK)!",
                        "Переименовывать сочетания навыков этого героя может только его владелец (или через AFK)!"));
                    return false;
                }
            }

            return true;
        }

        private static bool LoadoutRenamePrefix(LoadoutSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            ActorInstance actor = LoadoutSelectActorRef(__instance);
            if (actor != null && actor.ActorGuid != 0)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                inst.EnsureOwnershipLoadedForMode(mode);
                if (!inst.CanCustomizeHeroInMode(mode, actor.ActorGuid))
                {
                    var inp = LoadoutSelectInputRef(__instance);
                    string oldName = LoadoutSelectLastNameRef(__instance);
                    if (inp != null && !string.IsNullOrEmpty(oldName)) inp.text = oldName;
                    inst._pushToast(ModLoc.T(
                        "Only this hero's owner can rename skill loadouts (or via AFK)!",
                        "Переименовывать сочетания навыков этого героя может только его владелец (или через AFK)!"));
                    return false;
                }
            }

            if (!inst._net.IsGuest) return true;

            var input = LoadoutSelectInputRef(__instance);
            string newName = (input != null ? input.text : null) ?? LoadoutSelectLastNameRef(__instance) ?? string.Empty;
            newName = newName.Replace("|", string.Empty).Trim();
            if (string.IsNullOrEmpty(newName)) return true;

            ActorLoadout skillLo = LoadoutSelectSkillRef(__instance);
            if (skillLo != null)
            {
                uint loGuid = ActorLoadoutGuidRef(skillLo);
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.LoadoutMutationRequest,
                    StringArg1 = $"REN_ACTOR|{loGuid}|{newName}"
                }.Write);
                return true; // Let local input field unfocus cleanly; Host snapshot immediately overwrites with authoritative state
            }

            PartyLoadout partyLo = LoadoutSelectPartyRef(__instance);
            if (partyLo != null)
            {
                uint loGuid = PartyLoadoutGuidRef(partyLo);
                inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    ActionType = CampaignActionType.LoadoutMutationRequest,
                    StringArg1 = $"REN_PARTY|{loGuid}|{newName}"
                }.Write);
            }
            return true;
        }

        private static void HostLoadoutMutatedPostfix(bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || !inst._net.IsHost) return;
            inst.BroadcastLoadoutsSnapshot(saveToDiskFirst: true);
        }

        private static bool LoadoutSelectSubmitPrefix(LoadoutSelectBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            ActorInstance actor = LoadoutSelectActorRef(__instance);
            if (actor != null && actor.ActorGuid != 0)
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                inst.EnsureOwnershipLoadedForMode(mode);

                if (!inst.CanCustomizeHeroInMode(mode, actor.ActorGuid))
                {
                    inst._pushToast(ModLoc.T(
                        "Only this hero's owner can apply skill loadouts (or via AFK)!",
                        "Сочетания навыков этого героя применяет его владелец (или через AFK)!"));
                    return false;
                }
                return true;
            }

            // Party loadout submit on Guest: forward by PartyLoadoutGuid to Host so Host applies BOTH roster AND saved hero paths/skills!
            if (inst._net.IsGuest)
            {
                PartyLoadout partyLo = LoadoutSelectPartyRef(__instance);
                if (partyLo != null)
                {
                    uint loGuid = PartyLoadoutGuidRef(partyLo);
                    inst._net.SendReliable(PacketType.AltarAndCrossroadsCommand, new CampaignCommandPacket
                    {
                        SenderPeerId = SessionRules.GuestPeerId,
                        IsRequestToHost = true,
                        ActionType = CampaignActionType.LoadoutMutationRequest,
                        StringArg1 = $"APPLY_PARTY|{loGuid}"
                    }.Write);
                    return false;
                }
            }

            return true;
        }

        private static void LoadoutSelectSubmitPostfix(LoadoutSelectBhv __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return;

            ActorInstance actor = LoadoutSelectActorRef(__instance);
            if (actor != null && actor.ActorGuid != 0)
            {
                inst.BroadcastCrossroadsHeroState(actor.ActorGuid);
            }
        }

        private static bool ChangeSkillEquippedPrefix(uint actorGuid, string skillId, bool isEquipped)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || SoftJsonResyncService.IsApplyingPatch || !inst._net.IsPartnerConnected) return true;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            inst.EnsureOwnershipLoadedForMode(mode);

            if (actorGuid != 0 && !inst.CanCustomizeHeroInMode(mode, actorGuid))
            {
                inst._pushToast(ModLoc.T(
                    "Only this hero's owner can change their skills!",
                    "Навыки этого героя меняет его владелец!"));
                return false;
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
                    inst._pushToast(ModLoc.T(
                        "Only the Host can embark from the Crossroads in this mode",
                        "В этом режиме старт с Перекрёстка запускает Хост"));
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

            if (inst._net.IsHost && Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsHostWaitingForGuestLoad)
            {
                inst._pushToast(ModLoc.T(
                    "Please wait — partner is still connecting and loading the scene...",
                    "Подождите — напарник ещё подключается и загружает сцену..."));
                return false;
            }

            if (!inst._arbiter.TryClaim("crossroads-embark", Time.unscaledTime, 2.0))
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
