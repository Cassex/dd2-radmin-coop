using System;
using System.Linq;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Game;
using Assets.Code.Inn.Presentation;
using Assets.Code.UI;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Items;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Story;
using Assets.Code.UI.Widgets;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Sync.Combat;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.Sync.Inn
{
    public sealed class InnAndEconomySyncController
    {
        public static InnAndEconomySyncController Instance { get; private set; }

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly VoteCoordinator _votes;
        private readonly SpendApprovalQueue _spendQueue;
        private readonly ReadyBarrier _barrier;
        private readonly SoftJsonResyncService _softResync;
        private readonly CombatAndShrineSyncController _combatAndShrine;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private bool _applyingRemote;
        private int _actionSeq;

        public InnAndEconomySyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            VoteCoordinator votes,
            SpendApprovalQueue spendQueue,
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
            _votes = votes;
            _spendQueue = spendQueue;
            _barrier = barrier;
            _softResync = softResync;
            _combatAndShrine = combatAndShrine;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            _votes.VoteResolved += OnEncounterVoteResolved;
            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            // Store & Mastery Trainer (Economy)
            PatchIfFound(harmony, typeof(StoreInventoryItemBhv), "OnTryBuyItem", prefix: nameof(StoreBuyPrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillToUpgrade", prefix: nameof(SkillUpgradePrefix), postfix: nameof(PostEconomyMutationPostfix));
            PatchIfFound(harmony, typeof(InnUpgradeSkillsBhv), "ApplySkillToUnlock", prefix: nameof(SkillUnlockPrefix), postfix: nameof(PostEconomyMutationPostfix));

            // Equipment & Inn Rest Items (Data-level SoftJsonResync backed)
            PatchIfFound(harmony, typeof(PlayerInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(EquipFromBagPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(TrinketInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(UnequipTrinketPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(CombatInventoryItemBhv), "OnTryAutoTransfer", prefix: nameof(UnequipCombatItemPrefix), postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(InventoryItemBhv), "Swap", postfix: nameof(PostGearMutationPostfix));
            PatchIfFound(harmony, typeof(RestItemSlotBhv), "OnItemInput", postfix: nameof(PostEconomyMutationPostfix));

            // Shared Screens, Encounters, Lairs, Loot, Biome Selection
            PatchIfFound(harmony, typeof(StoryChoiceButtonBhv), "OnChoiceSelected", prefix: nameof(StoryChoicePrefix));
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

            // Inn Embark Barrier
            PatchIfFound(harmony, typeof(InnPresentationBhv), "OnEmbark", prefix: nameof(InnEmbarkGatePrefix));
            PatchIfFound(harmony, typeof(EmbarkUiBhv), "OnApplyAllRelationshipsButton", prefix: nameof(ApplyRelationshipsPrefix));
            PatchIfFound(harmony, typeof(EmbarkUiBhv), "OnEmbark", prefix: nameof(FinalEmbarkGatePrefix));
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
        {
            if (t == null) return;
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null) return;
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(InnAndEconomySyncController), postfix) : null);
        }

        public void OnModeChanged(GameModeType newMode)
        {
            if (newMode == GameModeType.INN || newMode == GameModeType.EMBARK)
            {
                if (_barrier.CurrentStage != BarrierStage.InnEmbark)
                {
                    _barrier.BeginStage(BarrierStage.InnEmbark);
                }
            }
        }

        public void ApplyIncomingCommand(InnEconomyCommandPacket pkt)
        {
            if (pkt == null) return;

            _applyingRemote = true;
            try
            {
                switch (pkt.ActionType)
                {
                    case InnEconomyActionType.BuyStoreItem:
                    {
                        var stock = UnityEngine.Object.FindObjectsOfType<StoreInventoryItemBhv>()
                            .FirstOrDefault(s => s != null && s.ItemIndex == pkt.SlotIndex);
                        stock?.OnTryBuyItem();
                        _pushToast($"{_net.PartnerName} купил предмет в Лавке ({pkt.ItemOrSkillId})");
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
                        else if (_net.IsHost)
                        {
                            _softResync.BroadcastAuthoritativeSoftPatch("trainer-upgrade");
                        }
                        _pushToast($"{_net.PartnerName} улучшил навык: {pkt.ItemOrSkillId}");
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
                        _pushToast($"{_net.PartnerName} открыл навык: {pkt.ItemOrSkillId}");
                        break;
                    }

                    case InnEconomyActionType.BiomeResultsContinue:
                    {
                        var res = UnityEngine.Object.FindObjectOfType<SubScreenBiomeResultsBhv>();
                        Traverse.Create(res).Method("HandleContinueButton").GetValue();
                        break;
                    }

                    case InnEconomyActionType.SelectNextBiome:
                    {
                        var biomeScreen = UnityEngine.Object.FindObjectOfType<SubScreenBiomeChoiceBhv>();
                        biomeScreen?.OnBiomeChoiceClick(pkt.SlotIndex);
                        _pushToast($"Выбран следующий регион (#{pkt.SlotIndex + 1})");
                        break;
                    }

                    case InnEconomyActionType.ApplyRelationships:
                    {
                        var embark = UnityEngine.Object.FindObjectOfType<EmbarkUiBhv>();
                        embark?.OnApplyAllRelationshipsButton();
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
                            Traverse.Create(innPres).Method("OnEmbark").GetValue();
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

        public void ExecuteApprovedGuestSpend(SpendRequest req)
        {
            if (req == null) return;

            _applyingRemote = true;
            try
            {
                switch (req.Kind)
                {
                    case SpendKind.ShopBuy:
                    {
                        var stock = UnityEngine.Object.FindObjectsOfType<StoreInventoryItemBhv>()
                            .FirstOrDefault(s => s != null && s.ItemIndex == req.SlotIndex);
                        stock?.OnTryBuyItem();
                        _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                        {
                            SenderPeerId = _net.LocalPeerId,
                            ActionType = InnEconomyActionType.BuyStoreItem,
                            SlotIndex = req.SlotIndex,
                            ItemOrSkillId = req.TargetId
                        }.Write);
                        break;
                    }

                    case SpendKind.SkillUpgrade:
                    {
                        var actor = SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a.ActorGuid == req.ActorGuid);
                        var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
                        if (actor != null && screen != null)
                        {
                            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillToUpgrade")
                                ?.Invoke(screen, new object[] { actor, req.TargetId, true });
                        }
                        _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                        {
                            SenderPeerId = _net.LocalPeerId,
                            ActionType = InnEconomyActionType.UpgradeHeroSkill,
                            ActorGuid = req.ActorGuid,
                            ItemOrSkillId = req.TargetId
                        }.Write);
                        break;
                    }

                    case SpendKind.SkillUnlock:
                    {
                        var actor = SoftJsonResyncService.GetPartyActors().FirstOrDefault(a => a.ActorGuid == req.ActorGuid);
                        var screen = UnityEngine.Object.FindObjectOfType<InnUpgradeSkillsBhv>();
                        if (actor != null && screen != null)
                        {
                            AccessTools.Method(typeof(InnUpgradeSkillsBhv), "ApplySkillToUnlock")
                                ?.Invoke(screen, new object[] { actor, req.TargetId, true });
                        }
                        _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                        {
                            SenderPeerId = _net.LocalPeerId,
                            ActionType = InnEconomyActionType.UnlockHeroSkill,
                            ActorGuid = req.ActorGuid,
                            ItemOrSkillId = req.TargetId
                        }.Write);
                        break;
                    }
                }

                if (_net.IsHost)
                {
                    _softResync.BroadcastAuthoritativeSoftPatch($"approved-{req.Kind}");
                }
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void OnEncounterVoteResolved(VoteResolution res)
        {
            if (res == null) return;

            if (res.Category == VoteCategory.EncounterChoice || res.Category == VoteCategory.ShrineHeroSelect)
            {
                if (res.WasCoinFlip)
                {
                    _pushToast($"Спор в событии (1:1) — монетка 50/50 выбрала вариант #{res.WinningOption + 1}!");
                }
                _applyingRemote = true;
                try
                {
                    ApplyStoryChoiceSelection(res.WinningOption, 0);
                }
                finally
                {
                    _applyingRemote = false;
                }
            }
            else if (res.Category == VoteCategory.RegionSelect)
            {
                if (res.WasCoinFlip)
                {
                    _pushToast($"Монетка 50/50 выбрала следующий регион #{res.WinningOption + 1}!");
                }
                _applyingRemote = true;
                try
                {
                    UnityEngine.Object.FindObjectOfType<SubScreenBiomeChoiceBhv>()?.OnBiomeChoiceClick(res.WinningOption);
                }
                finally
                {
                    _applyingRemote = false;
                }
            }
            else if (res.Category == VoteCategory.StagecoachUpgrade && res.ContextKey == "lair-dialog")
            {
                _applyingRemote = true;
                try
                {
                    var lair = UnityEngine.Object.FindObjectOfType<DungeonConfirmationDialogBhv>();
                    if (lair != null)
                    {
                        if (res.WinningOption == 0) lair.OnConfirm();
                        else lair.OnDecline();
                    }
                }
                finally
                {
                    _applyingRemote = false;
                }
            }
        }

        private void ApplyStoryChoiceSelection(int buttonIndex, uint actorGuid)
        {
            var buttons = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                .OrderBy(b => b.transform.GetSiblingIndex())
                .ToArray();

            StoryChoiceButtonBhv chosen = null;
            if (buttonIndex >= 0 && buttonIndex < buttons.Length)
            {
                chosen = buttons[buttonIndex];
            }
            else if (actorGuid != 0)
            {
                chosen = buttons.FirstOrDefault(b => Traverse.Create(b).Field("m_ActorGuid").GetValue<uint>() == actorGuid);
            }

            if (chosen != null)
            {
                uint chosenGuid = Traverse.Create(chosen).Field("m_ActorGuid").GetValue<uint>();
                string storyType = Traverse.Create(chosen).Field("m_StoryType").GetValue()?.ToString() ?? string.Empty;
                if (storyType.IndexOf("HeroStory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    storyType.IndexOf("Shrine", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _combatAndShrine.BeginHeroShrineForActor(chosenGuid);
                }
                AccessTools.Method(typeof(StoryChoiceButtonBhv), "OnChoiceSelected")?.Invoke(chosen, null);
            }
        }

        private bool SubmitOrGateEncounterDecision(VoteCategory category, string contextKey, int optionIndex, int optionCount, Action hostImmediateBroadcast)
        {
            var rules = _getRules();
            if (!rules.EncounterVotingEnabled)
            {
                if (_net.IsGuest)
                {
                    _pushToast("Решение принимает Хост (нажмите ПКМ для пинга своего варианта!)");
                    return false;
                }

                hostImmediateBroadcast?.Invoke();
                return true;
            }

            if (_net.IsHost)
            {
                if (_votes.ActiveVote == null || _votes.ActiveVote.Category != category || _votes.ActiveVote.ContextKey != contextKey)
                {
                    var snap = _votes.OpenDecision(category, contextKey, Math.Max(2, optionCount), rules);
                    _net.SendReliable(PacketType.VoteOpened, snap.Write);
                }

                var st = _votes.SubmitClick(SessionRules.HostPeerId, optionIndex, rules, _net.IsPartnerConnected, out var res);
                if (st == VoteSubmitStatus.RecordedWaitingPartner && _votes.ActiveVote != null)
                {
                    _net.SendReliable(PacketType.VoteStateUpdated, _votes.ActiveVote.Write);
                    _pushToast($"Ваш голос учтён (#{optionIndex + 1}). Ожидание Гостя...");
                }
                else if (res != null)
                {
                    _net.SendReliable(PacketType.VoteResolved, res.Write);
                }
            }
            else
            {
                _net.SendReliable(PacketType.VoteClickSubmitted, w =>
                {
                    w.Put((byte)category);
                    w.Put(optionIndex);
                });
                _pushToast($"Ваш голос (#{optionIndex + 1}) отправлен!");
            }

            return false;
        }

        private uint GetCurrentlyViewedCharacterSheetHeroGuid()
        {
            try
            {
                var sheet = UnityEngine.Object.FindObjectOfType<CharacterSheetUiBhv>();
                if (sheet != null)
                {
                    uint guid = Traverse.Create(sheet).Field("m_actorGuid").GetValue<uint>();
                    if (guid != 0) return guid;
                    var actor = Traverse.Create(sheet).Field("m_ActorInstance").GetValue<ActorInstance>()
                                ?? Traverse.Create(sheet).Property("ActorInstance").GetValue<ActorInstance>();
                    if (actor != null) return actor.ActorGuid;
                }
            }
            catch
            {
            }
            return 0;
        }

        private void ResetLocalInnReadyIfNeeded()
        {
            if (!_net.IsPartnerConnected || _barrier.CurrentStage != BarrierStage.InnEmbark) return;
            bool wasReady = _net.IsHost ? _barrier.HostReady : _barrier.GuestReady;
            if (wasReady)
            {
                _barrier.SetReady(_net.LocalPeerId, false);
                _net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
                {
                    w.Put((byte)BarrierStage.InnEmbark);
                    w.Put(_net.LocalPeerId);
                    w.Put(false);
                });
            }
        }

        private static bool StoreBuyPrefix(StoreInventoryItemBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            string itemId = __instance.Item != null
                ? (Traverse.Create(__instance.Item).Property("ItemId").GetValue<string>() ?? __instance.Item.ToString())
                : $"slot_{__instance.ItemIndex}";
            string priceText = Traverse.Create(__instance).Property("ItemPriceString").GetValue<string>() ?? "1";
            int.TryParse(new string(priceText.Where(char.IsDigit).ToArray()), out int cost);

            var rules = inst._getRules();
            if (inst._net.IsGuest && rules.RequireApprovalForGuestSpend)
            {
                var req = inst._spendQueue.Enqueue(SpendKind.ShopBuy, 0, __instance.ItemIndex, itemId, $"Покупка: {itemId}", cost, "Золото");
                inst._net.SendReliable(PacketType.SpendApprovalRequested, req.Write);
                inst._pushToast($"Запрос на покупку ({itemId}) отправлен Хосту");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.BuyStoreItem,
                SlotIndex = __instance.ItemIndex,
                ItemOrSkillId = itemId
            }.Write);
            return true;
        }

        private static bool SkillUpgradePrefix(ActorInstance actorInst, string skillId, bool spendCost)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || actorInst == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var rules = inst._getRules();
            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actorInst.ActorGuid, rules, inst._net.IsPartnerConnected))
            {
                inst._pushToast("Навыки этого героя прокачивает его владелец (ПКМ — предложить навык пингом)!");
                return false;
            }

            if (spendCost && inst._net.IsGuest && rules.RequireApprovalForGuestSpend)
            {
                var req = inst._spendQueue.Enqueue(SpendKind.SkillUpgrade, actorInst.ActorGuid, 0, skillId, $"{actorInst.ActorDataId}: {skillId}", 1, "Мастерство");
                inst._net.SendReliable(PacketType.SpendApprovalRequested, req.Write);
                inst._pushToast($"Запрос на трату 1 Мастерства ({skillId}) отправлен Хосту");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.UpgradeHeroSkill,
                ActorGuid = actorInst.ActorGuid,
                ItemOrSkillId = skillId
            }.Write);
            return true;
        }

        private static bool SkillUnlockPrefix(ActorInstance actorInst, string skillId, bool spendCost)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || actorInst == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            var rules = inst._getRules();
            if (!inst._ownership.CanControlHero(inst._net.LocalPeerId, actorInst.ActorGuid, rules, inst._net.IsPartnerConnected))
            {
                inst._pushToast("Этого героя настраивает напарник!");
                return false;
            }

            if (spendCost && inst._net.IsGuest && rules.RequireApprovalForGuestSpend)
            {
                var req = inst._spendQueue.Enqueue(SpendKind.SkillUnlock, actorInst.ActorGuid, 0, skillId, $"Открыть {skillId}", 1, "Мастерство");
                inst._net.SendReliable(PacketType.SpendApprovalRequested, req.Write);
                inst._pushToast("Запрос на открытие навыка отправлен Хосту");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.UnlockHeroSkill,
                ActorGuid = actorInst.ActorGuid,
                ItemOrSkillId = skillId
            }.Write);
            return true;
        }

        private static bool EquipFromBagPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            uint viewedHero = inst.GetCurrentlyViewedCharacterSheetHeroGuid();
            if (viewedHero != 0 && !inst._ownership.CanControlHero(inst._net.LocalPeerId, viewedHero, inst._getRules(), inst._net.IsPartnerConnected))
            {
                inst._pushToast("Снаряжение этого героя меняет его владелец!");
                return false;
            }
            inst.ResetLocalInnReadyIfNeeded();
            return true;
        }

        private static bool UnequipTrinketPrefix()
        {
            return EquipFromBagPrefix();
        }

        private static bool UnequipCombatItemPrefix()
        {
            return EquipFromBagPrefix();
        }

        private static void PostGearMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            inst.ResetLocalInnReadyIfNeeded();
            if (inst._net.IsHost)
            {
                inst._softResync.BroadcastAuthoritativeSoftPatch($"gear-{++inst._actionSeq}");
            }
            else
            {
                inst._softResync.ReportAndVerifyState($"gear-guest-{++inst._actionSeq}");
            }
        }

        private static void PostEconomyMutationPostfix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (inst._net.IsHost)
            {
                inst._softResync.BroadcastAuthoritativeSoftPatch($"econ-{++inst._actionSeq}");
            }
            else
            {
                inst._softResync.ReportAndVerifyState($"econ-guest-{++inst._actionSeq}");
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

            return inst.SubmitOrGateEncounterDecision(
                isShrine ? VoteCategory.ShrineHeroSelect : VoteCategory.EncounterChoice,
                $"story-{buttons.Length}",
                idx,
                buttons.Length,
                () =>
                {
                    if (isShrine) inst._combatAndShrine.BeginHeroShrineForActor(actorGuid);
                    inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                    {
                        SenderPeerId = SessionRules.HostPeerId,
                        ActionType = InnEconomyActionType.StoryChoiceSelect,
                        SlotIndex = idx,
                        ActorGuid = actorGuid
                    }.Write);
                });
        }

        private static bool LairConfirmPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.SubmitOrGateEncounterDecision(
                VoteCategory.StagecoachUpgrade,
                "lair-dialog",
                0,
                2,
                () => inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    ActionType = InnEconomyActionType.LairDecision,
                    BoolArg = true
                }.Write));
        }

        private static bool LairDeclinePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.SubmitOrGateEncounterDecision(
                VoteCategory.StagecoachUpgrade,
                "lair-dialog",
                1,
                2,
                () => inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    ActionType = InnEconomyActionType.LairDecision,
                    BoolArg = false
                }.Write));
        }

        private static bool LootSingleTakePrefix(LootInventoryItemBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            if (inst._net.IsGuest && !inst._getRules().EncounterVotingEnabled)
            {
                inst._pushToast("Сбор трофеев контролирует Хост (ПКМ — отметить предмет пингом)");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.LootTakeSingle,
                SlotIndex = __instance.ItemIndex
            }.Write);
            return true;
        }

        private static bool LootTakeAllPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest && !inst._getRules().EncounterVotingEnabled)
            {
                inst._pushToast("Трофеи забирает Хост");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.LootTakeAll
            }.Write);
            return true;
        }

        private static bool LootClosePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                inst._pushToast("Окно трофеев закрывает Хост");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = InnEconomyActionType.LootClose
            }.Write);
            return true;
        }

        private static bool BiomeResultsContinuePrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                return true; // Allow local closing of biome summary card without disrupting host
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = InnEconomyActionType.BiomeResultsContinue
            }.Write);
            return true;
        }

        private static bool BiomeChoiceClickPrefix(int selectedBiomeIndex)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false;

            return inst.SubmitOrGateEncounterDecision(
                VoteCategory.RegionSelect,
                "inn-biome-select",
                selectedBiomeIndex,
                4,
                () => inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    ActionType = InnEconomyActionType.SelectNextBiome,
                    SlotIndex = selectedBiomeIndex
                }.Write));
        }

        private static bool SafeConfirmationConfirmPrefix(ConfirmationDialogBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || __instance == null) return true;

            var type = __instance.DialogType;
            // CRITICAL FIX: Never broadcast local exit/main-menu dialogs (4, 5, 6) to partner!
            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRunMainMenu
                || type == CommonUiBhv.ConfirmationDialogType.AbandonRunExitGame
                || type == CommonUiBhv.ConfirmationDialogType.MainMenuExitGame)
            {
                inst._log.LogInfo($"[InnSync] Локальный выход ({type}) — корректное отключение без краша напарника.");
                inst._net.Stop("Игрок вышел в главное меню");
                return true;
            }

            if (type == CommonUiBhv.ConfirmationDialogType.AbandonRun && inst._net.IsGuest)
            {
                inst._pushToast("Прервать Экспедицию может только Хост");
                return false;
            }

            return true;
        }

        private static bool SafeConfirmationDeclinePrefix(ConfirmationDialogBhv __instance)
        {
            return true;
        }

        private static bool InnEmbarkGatePrefix()
        {
            return CheckEmbarkBarrierGate();
        }

        private static bool ApplyRelationshipsPrefix()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;
            if (inst._net.IsGuest) return false;

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = InnEconomyActionType.ApplyRelationships
            }.Write);
            return true;
        }

        private static bool FinalEmbarkGatePrefix()
        {
            return CheckEmbarkBarrierGate();
        }

        private static bool CheckEmbarkBarrierGate()
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst._net.IsGuest)
            {
                inst._barrier.SetReady(SessionRules.GuestPeerId, true);
                inst._net.SendReliable(PacketType.ReadyBarrierUpdate, w =>
                {
                    w.Put((byte)BarrierStage.InnEmbark);
                    w.Put(SessionRules.GuestPeerId);
                    w.Put(true);
                });
                inst._pushToast("Вы нажали «Готов к выезду»! Ждём отправки от Хоста.");
                return false;
            }

            if (!inst._barrier.IsGuestReadyOrOffline(inst._net.IsPartnerConnected))
            {
                inst._pushToast("Гость ещё готовится в Трактире! Дождитесь статуса «Гость: ГОТОВ».");
                return false;
            }

            inst._softResync.BroadcastAuthoritativeSoftPatch("pre-embark-sync");
            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = InnEconomyActionType.TriggerEmbark
            }.Write);
            return true;
        }
    }
}
